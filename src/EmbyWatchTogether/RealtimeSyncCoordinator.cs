using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Net;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugins.WatchTogether
{
    // Single owner of invitation, binding and timeline. No network I/O inside the decision lock.
    public sealed partial class RealtimeSyncCoordinator : IDisposable
    {
        private sealed class Member
        {
            public IWebSocketConnection Socket;
            public string User, Device, Session, RoomId, Invite;
            public SyncInput Sample;
            public long Seq, Accepted, LastSeen, SampleAt, Confirmed, AlignedMedia, BindUntil;
            public EventHandler<EventArgs> Closed;
            public readonly Queue<WebSocketMessage<SyncOutput>> Outbox = new Queue<WebSocketMessage<SyncOutput>>();
            public Task Sending = Task.CompletedTask;
            public bool Draining;
            public bool FollowPrimary;
            public ReportClock Clock;
        }

        private readonly object _gate = new object();
        private readonly RoomManager _rooms;
        private readonly ISessionManager _sessions;
        private readonly IJsonSerializer _json;
        private readonly Func<string> _server;
        private readonly Func<long> _now;
        private readonly Dictionary<Guid, Member> _connections = new Dictionary<Guid, Member>();
        private readonly Dictionary<string, Timeline> _active = new Dictionary<string, Timeline>(StringComparer.OrdinalIgnoreCase);
        private readonly Timer _expiry;
        private readonly SyncNotificationDispatcher _notifications = new SyncNotificationDispatcher();
        private readonly IMessageIssuer _issuer;
        private readonly Func<string, string> _language;
        private bool _disposed, _pauseOnStop = true, _notifyStop = true, _notifyActions = true;

        public RealtimeSyncCoordinator(RoomManager rooms, ISessionManager sessions, IJsonSerializer json,
            Func<string> serverId, Func<long> monotonicMs = null, IMessageIssuer messageIssuer = null,
            Func<string, string> notificationLanguage = null)
        {
            _rooms = rooms;
            _sessions = sessions ?? throw new ArgumentNullException(nameof(sessions));
            _json = json ?? throw new ArgumentNullException(nameof(json));
            _server = serverId;
            _issuer = messageIssuer;
            _language = notificationLanguage;
            var elapsed = Stopwatch.StartNew();
            _now = monotonicMs ?? (() => elapsed.ElapsedMilliseconds);
            _expiry = new Timer(_ => Sweep(), null, Timeout.Infinite, Timeout.Infinite);
            rooms.RealtimeSync = this;
            rooms.RoomWakeRequested += RefreshMembership;
        }

        internal Task NotificationsIdle => _notifications.WhenIdle;
        public int ActiveConnectionCount { get { lock (_gate) return _connections.Count; } }
        public int ActiveRealtimeRoomCount { get { lock (_gate) return _active.Count; } }
        public bool IsRoomRealtimeActive(string id) { lock (_gate) return _active.ContainsKey(id); }

        public void UpdateOptions(SyncEngineOptions options)
        {
            lock (_gate)
            {
                _pauseOnStop = options.PauseOtherOnPlaybackStop;
                _notifyStop = options.NotifyOtherOnPlaybackStop;
                _notifyActions = options.NotifyOnSyncActions;
            }
        }

        private bool ValidRoom(Room room) => room != null && room.JoinedParticipantUserIds.Count == 2 &&
            Same(room.ServerId, _server());

        private void Invite(Member m, Room room, bool followPrimary = false)
        {
            m.RoomId = room?.Id;
            m.FollowPrimary = followPrimary;
            m.Invite = NewId();
            m.LastSeen = _now();
            m.BindUntil = room == null ? 0 : m.LastSeen + LoadMs;
            m.Sample = null;
            m.Clock = null;
            m.Seq = m.Accepted = m.Confirmed = m.AlignedMedia = 0;
            Queue(m, "Invite", new SyncOutput
            {
                Mode = room == null ? "dormant" : "bind", RoomId = m.RoomId, InviteId = m.Invite,
                IsPrimary = room != null && Same(room.PrimaryUserId, m.User)
            });
        }

        private const int FirstReportWindowMs = 3000;

        private void RefreshMembership() => Wake(null);

        internal void Wake(string user, bool playbackStarted = false)
        {
            lock (_gate)
            {
                if (_disposed) return;
                MatchMembers(user, playbackStarted);
                Schedule();
            }
        }

        private void MatchMembers(string user, bool playbackStarted)
        {
            // Membership is unique across rooms. Index one snapshot per wake instead
            // of scanning every room and every other socket for each device.
            var rooms = _rooms.ListRooms();
            var pairs = new Dictionary<string, (Room Room, string Peer)>(rooms.Count * 2, StringComparer.OrdinalIgnoreCase);
            foreach (var room in rooms)
            {
                if (!ValidRoom(room)) continue;
                var ids = room.ParticipantUserIds;
                pairs[ids[0]] = (room, ids[1]);
                pairs[ids[1]] = (room, ids[0]);
            }
            foreach (var t in _active.Values.ToArray())
                if (!pairs.TryGetValue(t.Primary.User, out var pair) || pair.Room != t.Room)
                    End(t, "membership_changed");

            Room scope = null;
            if (user != null)
            {
                if (!pairs.TryGetValue(user, out var pair) || _active.ContainsKey(pair.Room.Id)) return;
                scope = pair.Room;
            }
            // Sending an invitation may disconnect a blocked socket, so collect
            // candidates before mutating the connection registry.
            var waiting = new List<(Member Member, Room Room, string Peer)>();
            var online = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in _connections.Values)
            {
                pairs.TryGetValue(m.User, out var pair);
                if (scope != null && scope != pair.Room) continue;
                if (pair.Room == null && m.RoomId == null) continue;
                if (pair.Room != null && _active.ContainsKey(pair.Room.Id)) continue;
                waiting.Add((m, pair.Room, pair.Peer));
                if (pair.Room != null && m.Socket.State == WebSocketState.Open) online.Add(m.User);
            }
            foreach (var (m, candidate, peer) in waiting)
            {
                var room = online.Contains(peer) ? candidate : null;
                if (scope != null && room == null) continue;
                if (!Same(m.RoomId, room?.Id)) Invite(m, room);
                else if (playbackStarted && room != null) Invite(m, room, m.FollowPrimary);
            }
        }

        private void Register(IWebSocketConnection socket, string user, SyncInput input)
        {
            var device = ExtractDeviceIdFromQuery(socket) ?? input.DeviceId;
            if (string.IsNullOrWhiteSpace(device) || device.Length > 128) return;
            if (_connections.TryGetValue(socket.Id, out var existing))
            {
                if (!Same(existing.User, user) || !Same(existing.Device, device)) return;
                if (existing.RoomId != null && _active.ContainsKey(existing.RoomId)) return;
            }
            else
            {
                var m = new Member { Socket = socket, User = user, Device = device, Session = input.SessionId };
                m.Closed = (_, __) => Disconnect(m);
                socket.Closed += m.Closed;
                _connections.Add(socket.Id, m);
                existing = m;
            }
            MatchMembers(user, false);
            // A lone device or an extra device in a running pair stays dormant.
            if (existing.Invite == null) Invite(existing, null);
        }

        public Task ProcessMessageAsync(WebSocketMessageInfo message)
        {
            var socket = message?.Connection;
            var userId = socket?.User?.Id ?? Guid.Empty;
            if (userId == Guid.Empty || socket.State != WebSocketState.Open ||
                string.IsNullOrWhiteSpace(message.Data) || message.Data.Length > RealtimeSyncProtocol.MaxPayloadChars ||
                (!string.IsNullOrEmpty(message.ServerId) && !Same(message.ServerId, _server()))) return Task.CompletedTask;
            const string prefix = RealtimeSyncProtocol.Prefix;
            bool register = Same(message.MessageType, prefix + "Register");
            bool report = Same(message.MessageType, prefix + "Report");
            if (!register && !report && !Same(message.MessageType, prefix + "Intent")) return Task.CompletedTask;
            SyncInput input;
            try { input = _json.DeserializeFromString<SyncInput>(message.Data); }
            catch { return Task.CompletedTask; }
            if (input == null || input.Version != RealtimeSyncProtocol.Version ||
                input.PositionMs < 0 || input.PositionMs > 31536000000L || input.SampleAgeMs < 0 ||
                input.SampleAgeMs > LeaseMs || input.ItemId?.Length > 128 || input.MediaSourceId?.Length > 128 ||
                input.PlaybackId?.Length > 128) return Task.CompletedTask;
            var user = userId.ToString("N");
            lock (_gate)
            {
                if (_disposed) return Task.CompletedTask;
                if (register)
                {
                    Register(socket, user, input);
                    Schedule();
                }
                else if (_connections.TryGetValue(socket.Id, out var m) && m.Socket == socket && Same(m.User, user) &&
                    m.RoomId != null && Same(m.RoomId, input.RoomId) && m.Invite == input.InviteId && input.Seq > m.Seq)
                {
                    var room = _rooms.GetRoom(m.RoomId);
                    if (!ValidRoom(room) || !room.IsJoined(user)) return Task.CompletedTask;
                    _active.TryGetValue(room.Id, out var timeline);
                    long before = timeline?.NextCheck ?? long.MaxValue;
                    Receive(room, timeline, m, input, report);
                    // A renewal may move the deadline later. The armed timer can
                    // safely wake early and recheck leases, including other rooms.
                    if (timeline == null || m.RoomId == null || timeline.NextCheck < before) Schedule();
                }
            }
            return Task.CompletedTask;
        }

        private void Receive(Room room, Timeline t, Member m, SyncInput input, bool report)
        {
            long now = _now();
            if (t != null && !t.Members.Contains(m)) return;
            if (t != null && input.Epoch != t.Epoch)
            {
                // The stop and the first Target can cross on the wire. Only the
                // still-unanswered sample from this invitation can be withdrawn.
                if (report && input.Phase == "released" && string.IsNullOrEmpty(input.Epoch) &&
                    string.IsNullOrEmpty(m.Sample.Epoch) && m.Seq == m.Sample.Seq &&
                    input.PlaybackId == m.Sample.PlaybackId)
                    End(t, "released");
                return;
            }
            if (t == null && (!report || !string.IsNullOrEmpty(input.Epoch))) return;
            if (t != null && Expire(t, now)) return;
            m.Seq = input.Seq;
            m.LastSeen = now;
            if (!report)
            {
                if (input.Action == "stop")
                {
                    if (t.MatchesStop(m, input))
                        End(t, input.Reason == "playback_stopped" ? "playback_stopped" : "left", m);
                    return;
                }
                if (input.BaseRev <= 0 || input.BaseRev > t.Rev) return;
                m.Accepted = input.Seq;
                if (t.Accept(input.Action, m, input, now))
                {
                    Broadcast(t, now);
                    Notice(t, ActionToNoticeText(input.Action), m);
                }
                else SendTarget(t, m, now);
                return;
            }

            if (input.Phase == "failed" || input.Phase == "released")
            {
                if (t != null && input.MediaRev == t.MediaRev) End(t, input.Phase);
                else if (t == null) Invite(m, null);
                return;
            }
            if (input.Phase != "ready" && input.Phase != "seeking" && input.Phase != "loading" && input.Phase != "idle") return;
            if (t != null && (input.MediaRev > t.MediaRev || input.ReceivedRev > t.Rev || input.AppliedRev > input.ReceivedRev)) return;
            if (t != null && input.MediaRev < t.MediaRev)
            {
                // Old media can renew the lease while a native load finishes, never overwrite current observations.
                SendTarget(t, m, now, m.Seq);
                return;
            }
            m.Sample = input;
            m.SampleAt = m.Clock?.SampleTime(input, now) ?? now - input.SampleAgeMs;
            if (t == null)
            {
                TryBind(room, m, now);
                return;
            }
            if (input.MediaRev == t.MediaRev && input.Phase == "ready" && !t.IsCurrent(m))
            {
                End(t, "different_item");
                return;
            }

            var previousHold = t.Hold;
            if (t.Observe(m, now))
            {
                Broadcast(t, now, m);
                if (t.Hold == "buffering") Notice(t, "正在等待另一端载入，准备好后会自动继续", m);
                else if (previousHold == "buffering" && !t.Paused) Notice(t, "对方已缓冲完成，继续播放", m);
            }
            else SendTarget(t, m, now, m.Seq);
            if (t.Completion != null && t.Deadline == 0 && t.Members.All(x => x.Confirmed == t.Rev))
            {
                Notice(t, t.Completion);
                t.Completion = null;
            }
        }

        private void TryBind(Room room, Member member, long now)
        {
            // Decide from the entire room, independently of which device sent the last report.
            Member host = null, peer = null;
            foreach (var m in _connections.Values)
            {
                if (m.RoomId != room.Id || m.Socket.State != WebSocketState.Open || m.BindUntil <= now) continue;
                // Give other invited devices one handshake window to identify an ambiguous pair.
                if (m.Sample == null && now - m.LastSeen < FirstReportWindowMs) return;
                if (m.Sample?.PositionMs == null || string.IsNullOrWhiteSpace(m.Sample.ItemId) ||
                    m.Sample.Phase == "idle" || string.IsNullOrEmpty(m.Sample.PlaybackId) || now - m.SampleAt >= LeaseMs) continue;
                if (Same(room.PrimaryUserId, m.User))
                {
                    if (host != null) return;
                    host = m;
                }
                else
                {
                    if (peer != null) return;
                    peer = m;
                }
            }
            if (host == null || peer == null) return;
            // Startup may expose zero before a resume seek lands. Keep loading devices
            // in the ambiguity check, but wait for the primary's usable playback clock.
            if (host.Sample.Phase != "ready" || host.Sample.Buffering) return;
            bool different = !Same(host.Sample.ItemId, peer.Sample.ItemId) ||
                !Same(host.Sample.MediaSourceId ?? "", peer.Sample.MediaSourceId ?? "");
            if (different && !peer.FollowPrimary) return;
            if (!ValidRate(host.Sample.BaseRate) ||
                (host.Sample.BaseRate != 1 && (!host.Sample.CanSetRate || !peer.Sample.CanSetRate))) return;
            var t = new Timeline(room, host, peer, now);
            if (different) t.Hold = "resync";
            foreach (var m in t.Members) m.Clock = new ReportClock();
            host.BindUntil = peer.BindUntil = 0;
            _active.Add(room.Id, t);
            foreach (var other in _connections.Values.Where(x => x.RoomId == room.Id && !t.Members.Contains(x)).ToArray())
                Invite(other, null);
            Broadcast(t, now, member);
        }

        private void Broadcast(Timeline t, long now, Member echo = null)
        {
            foreach (var member in t.Members)
                SendTarget(t, member, now, member == echo ? member.Sample.Seq : 0);
            Project(t, true);
        }

        private void SendTarget(Timeline t, Member m, long now, long echo = 0) =>
            Queue(m, "Target", t.Snapshot(m, now, echo));

        private void Project(Timeline t, bool active)
        {
            var runtime = _rooms.GetRuntime(t.Room.Id);
            if (runtime == null) return;
            runtime.RealtimeSyncActive = active;
            runtime.State = active ? RoomState.Watching : RoomState.Waiting;
            runtime.SyncItemId = active ? t.Item : null;
            if (active) runtime.LastSyncExit = null;
        }

        private void End(Timeline t, string reason, Member stopped = null)
        {
            if (!_active.Remove(t.Room.Id)) return;
            Project(t, false);
            var runtime = _rooms.GetRuntime(t.Room.Id);
            if (runtime != null) runtime.LastSyncExit = reason;
            foreach (var m in t.Members)
            {
                bool survivor = reason == "playback_stopped" && stopped != m;
                Queue(m, "Revoke", new SyncOutput
                {
                    RoomId = t.Room.Id, InviteId = m.Invite, Epoch = t.Epoch,
                    Reason = reason, Pause = survivor && _pauseOnStop
                });
                m.RoomId = m.Invite = null;
                m.BindUntil = 0;
                m.Sample = null;
                m.Clock = null;
            }
            if (reason == "playback_stopped" && _notifyStop)
                Notice(t, "对方已停止播放", stopped, closing: true);
        }

        private void Disconnect(Member m)
        {
            lock (_gate)
            {
                if (!_connections.Remove(m.Socket.Id)) return;
                m.Socket.Closed -= m.Closed;
                if (m.RoomId != null && _active.TryGetValue(m.RoomId, out var t) && t.Members.Contains(m))
                    End(t, "disconnected");
                if (!_disposed) RefreshMembership();
            }
        }

        private bool Expire(Timeline t, long now)
        {
            string reason = now >= t.LeaseDeadline ? "lease_expired" :
                t.SwitchDeadline > 0 && now >= t.SwitchDeadline ? "load_timeout" :
                t.Deadline > 0 && now >= t.Deadline ? (t.Hold.Length == 0 ? "alignment_timeout" : t.Hold + "_timeout") : null;
            if (reason == null) return false;
            End(t, reason);
            return true;
        }

        // One one-shot timer for all active deadlines. No polling when there are no bound rooms.
        private void Schedule()
        {
            if (_disposed) return;
            long next = long.MaxValue;
            foreach (var m in _connections.Values)
                if (m.BindUntil > 0) next = Math.Min(next, m.BindUntil);
            foreach (var t in _active.Values) next = Math.Min(next, t.NextCheck);
            _expiry.Change(next == long.MaxValue ? Timeout.Infinite : (int)Math.Max(1, next - _now()), Timeout.Infinite);
        }

        internal void Sweep()
        {
            lock (_gate)
            {
                if (_disposed) return;
                var now = _now();
                foreach (var m in _connections.Values.ToArray())
                    if (m.BindUntil > 0 && now >= m.BindUntil) Invite(m, null);
                foreach (var t in _active.Values.ToArray()) Expire(t, now);
                Schedule();
            }
        }

        internal RealtimeCardSample ReadCardSample(Room room)
        {
            lock (_gate)
            {
                if (!_active.TryGetValue(room.Id, out var t) || room != t.Room || !ValidRoom(room)) return null;
                var now = _now();
                long validFor = ReportPeriodMs;
                foreach (var m in t.Members)
                {
                    if (!t.IsCurrent(m) || m.AlignedMedia != t.MediaRev || m.Sample.Phase != "ready" ||
                        !m.Sample.PositionMs.HasValue) return null;
                    validFor = Math.Min(validFor, 10000 - (now - m.SampleAt));
                }
                if (validFor <= 0) return null;
                return new RealtimeCardSample
                {
                    ItemId = t.Item, MediaSourceId = t.Source, DeviceId = t.Primary.Device,
                    SessionId = t.Primary.Session, PositionMs = t.Primary.Sample.PositionMs.Value,
                    PrimaryPaused = t.Primary.Sample.Paused, OtherPaused = t.Members[1].Sample.Paused,
                    ValidForMs = (int)validFor
                };
            }
        }

        internal RealtimeSummary Describe(string id)
        {
            lock (_gate)
            {
                if (!_active.TryGetValue(id, out var t)) return null;
                long now = _now();
                return new RealtimeSummary
                {
                    Rev = t.Rev, MediaRev = t.MediaRev, PositionMs = t.Position(now),
                    Intent = t.Paused ? "pause" : "play", Hold = t.Hold, BaseRate = t.Rate,
                    Members = t.Members.Select(m => new RealtimeObservation
                    {
                        Primary = m == t.Primary, ReceivedRev = m.Sample.ReceivedRev, AppliedRev = m.Confirmed,
                        Phase = m.Sample.Phase, Buffering = m.Sample.Buffering,
                        SampleAgeMs = Math.Max(0, now - m.SampleAt),
                        // A seek or clock calibration can move the anchor past
                        // the last observation, even when the media is unchanged.
                        DriftMs = t.IsCurrent(m) && m.Sample.ReceivedRev == t.Rev && m.SampleAt >= t.At
                            ? m.Sample.PositionMs - t.Position(m.SampleAt) : null
                    }).ToArray()
                };
            }
        }

        internal bool PrepareRoomAction(Room room, RoomRuntime runtime, string action, string actor,
            DateTimeOffset now, out Action dispatch)
        {
            dispatch = null;
            lock (_gate)
            {
                if (_disposed || !ValidRoom(room)) return true;
                if (!_active.TryGetValue(room.Id, out var t))
                {
                    if (action == "resync")
                    {
                        var pair = _connections.Values.Where(m => room.IsJoined(m.User)).ToArray();
                        if (pair.Length != 2 || Same(pair[0].User, pair[1].User)) return true;
                        foreach (var m in pair)
                            Invite(m, room, Same(actor, m.User) && !Same(m.User, room.PrimaryUserId));
                        Schedule();
                        dispatch = () => { };
                    }
                    return true;
                }
                var at = _now();
                if (!Expire(t, at) && t.Accept(action == "resume" ? "play" : action, null, null, at))
                {
                    Broadcast(t, at);
                    Schedule();
                    dispatch = () => Notice(t, action == "pause" ? "管理员已请求暂停播放" :
                        action == "resume" ? "管理员已请求继续播放" : null);
                }
                return true;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _rooms.RoomWakeRequested -= RefreshMembership;
                if (_rooms.RealtimeSync == this) _rooms.RealtimeSync = null;
                _expiry.Dispose();
                foreach (var t in _active.Values.ToArray()) End(t, "server_stopping");
                _disposed = true;
                foreach (var m in _connections.Values) m.Socket.Closed -= m.Closed;
                _connections.Clear();
            }
            _notifications.Stop();
        }
    }
}
