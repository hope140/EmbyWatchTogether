using System;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Net;

namespace Emby.Plugins.WatchTogether
{
    public sealed partial class RealtimeSyncCoordinator
    {
        // Only the latest target can still matter. Invites and revocations are ordered fences.
        private void Queue(Member m, string kind, SyncOutput data)
        {
            var frame = new WebSocketMessage<SyncOutput>
            {
                MessageType = RealtimeSyncProtocol.Prefix + kind, ServerId = _server(),
                MessageId = NewId(), Data = data
            };
            if (m.Outbox.Count > 0 && kind == "Target")
            {
                var last = m.Outbox.Last();
                if (last.MessageType == frame.MessageType && last.Data.Epoch == data.Epoch)
                {
                    if (data.EchoReportSeq == 0)
                    {
                        data.EchoReportSeq = last.Data.EchoReportSeq;
                        data.ServerReceiveMs = last.Data.ServerReceiveMs;
                    }
                    last.Data = data;
                    return;
                }
            }
            if (m.Outbox.Count >= 16)
            {
                m.Outbox.Clear();
                Disconnect(m);
                return;
            }
            m.Outbox.Enqueue(frame);
            if (m.Outbox.Count == 1 && !m.Draining)
            {
                m.Draining = true;
                m.Sending = Task.Run(() => Drain(m));
            }
        }

        private async Task Drain(Member m)
        {
            while (true)
            {
                WebSocketMessage<SyncOutput> frame;
                lock (_gate)
                {
                    if (m.Outbox.Count == 0) { m.Draining = false; return; }
                    frame = m.Outbox.Dequeue();
                    var data = frame.Data;
                    if (frame.MessageType != RealtimeSyncProtocol.Prefix + "Revoke" &&
                        (m.Invite != data.InviteId || !_connections.ContainsKey(m.Socket.Id))) continue;
                    if (data.Epoch != null && frame.MessageType == RealtimeSyncProtocol.Prefix + "Target" &&
                        (!_active.TryGetValue(data.RoomId, out var current) || data.Epoch != current.Epoch ||
                         !ValidRoom(current.Room) || !_rooms.IsCurrentRoom(current.Room))) continue;
                    data.ServerSendMs = _now();
                    if (data.Rev > 0) m.Clock?.Sent(data.Rev, data.ServerSendMs);
                }
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    if (m.Socket.State != WebSocketState.Open) { Disconnect(m); return; }
                    await m.Socket.SendAsync(frame, cts.Token).ConfigureAwait(false);
                }
                catch { Disconnect(m); return; }
            }
        }

        internal Task FlushAsync()
        {
            lock (_gate) return Task.WhenAll(_connections.Values.Select(m => m.Sending));
        }

        private static string ExtractDeviceIdFromQuery(IWebSocketConnection connection)
        {
            try
            {
                var query = connection?.QueryString;
                var keys = query?.Keys;
                if (keys == null)
                {
                    return null;
                }

                foreach (var key in keys)
                {
                    if (string.Equals(key, "deviceId", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(key, "device_id", StringComparison.OrdinalIgnoreCase))
                    {
                        return SanitizeToken(query[key], 64);
                    }
                }
            }
            catch
            {
                // Ignore query parsing errors.
            }

            return null;
        }

        private static string SanitizeToken(string value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var sb = new StringBuilder(Math.Min(value.Length, maxLength));
            foreach (char ch in value.Trim())
            {
                if (sb.Length >= maxLength)
                {
                    break;
                }

                if (!char.IsControl(ch))
                {
                    sb.Append(ch);
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }

        private static string ActionToNoticeText(string action)
        {
            switch (action)
            {
                case "pause": return "对方已暂停播放";
                case "play": return "对方已继续播放";
                case "seek": return "对方已调整播放进度";
                default: return null;
            }
        }

        private void Notice(Timeline t, string text, Member except = null, bool closing = false)
        {
            if (_issuer == null || string.IsNullOrEmpty(text) || (!closing && !_notifyActions)) return;
            var rev = t.Rev;
            var item = t.Item;
            foreach (var member in t.Members)
            {
                if (member == except) continue;
                _notifications.TryEnqueueFresh((token, fresh) =>
                {
                    var room = _rooms.GetRoom(t.Room.Id);
                    if (room == null || !room.IsJoined(member.User) || !Same(room.ServerId, _server())) return;
                    var session = _sessions.Sessions?.FirstOrDefault(s => s != null && Same(s.UserId, member.User) &&
                        Same(s.DeviceId, member.Device) && (string.IsNullOrEmpty(member.Session) || Same(s.Id, member.Session)));
                    if (session == null || !string.IsNullOrEmpty(session.NowPlayingItem?.Id) &&
                        !Same(session.NowPlayingItem.Id, item)) return;
                    var caps = CapabilityProbe.Probe(session);
                    if (!caps.CanDisplayMessage || !fresh() || token.IsCancellationRequested) return;
                    lock (_gate)
                    {
                        if (_disposed || !_connections.ContainsKey(member.Socket.Id)) return;
                        _active.TryGetValue(room.Id, out var live);
                        if (closing ? live != null : live != t || rev != t.Rev || !_notifyActions) return;
                    }
                    var snap = new SessionSnapshot(session.Id, member.User, item, session.PlayState?.MediaSourceId ?? "",
                        session.PlayState?.PositionTicks ?? 0, session.NowPlayingItem?.RunTimeTicks ?? 0,
                        session.PlayState?.IsPaused ?? false, session.PlayState?.PlaybackRate ?? 1.0, false,
                        session.SupportsRemoteControl, caps, session.LastActivityDate);
                    string header = NotificationText.Translate("一起观看", member.User, _language);
                    string body = NotificationText.Translate(text, member.User, _language);
                    if (_issuer is ICancellableMessageIssuer cancellable)
                        cancellable.TryIssueMessage(room.Id, room.AdminUserId, member.User, snap, header, body,
                            3000, DateTimeOffset.UtcNow, token, out _);
                    else
                        _issuer.TryIssueMessage(room.Id, room.AdminUserId, member.User, snap, header, body,
                            3000, DateTimeOffset.UtcNow, out _);
                });
            }
        }
    }
}
