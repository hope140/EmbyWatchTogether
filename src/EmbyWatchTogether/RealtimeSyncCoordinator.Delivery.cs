using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Net;

namespace Emby.Plugins.WatchTogether
{
    public sealed partial class RealtimeSyncCoordinator
    {
        private static readonly TimeSpan AckWindow = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan StartupAckWindow =
            TimeSpan.FromSeconds(RealtimeSyncProtocol.StartupAckWindowSeconds);

        private sealed class PendingDelivery
        {
            public DateTimeOffset Deadline;
            public bool Retried;
        }

        private TimeSpan AckWindowForLocked(Guid connectionId) =>
            _leasesByConnId.TryGetValue(connectionId, out var lease) && lease.StartupPending
                ? StartupAckWindow
                : AckWindow;

        private void TightenPendingAckDeadlineLocked(Room room, Guid connectionId, DateTimeOffset now)
        {
            if (room == null || !_realtimeRooms.TryGetValue(room.Id, out var active) ||
                !active.Pending.TryGetValue(connectionId, out var pending))
            {
                return;
            }

            var standardDeadline = now + AckWindow;
            if (pending.Deadline > standardDeadline)
            {
                pending.Deadline = standardDeadline;
            }
        }

        // Only the newest authoritative state can still be applied. A new event
        // cancels retries and any completion notice belonging to the old state.
        private void ExpectAcks(RealtimeRoomState active, IEnumerable<Guid> targets, DateTimeOffset now)
        {
            active.Pending.Clear();
            active.AlignmentNotice = null;
            foreach (var id in targets)
                active.Pending[id] = new PendingDelivery { Deadline = now + AckWindowForLocked(id) };
        }

        private static WebSocketMessage<RealtimeSyncStateData> StateMessage(
            RealtimeRoomState active, string serverId, DateTimeOffset now) =>
            new WebSocketMessage<RealtimeSyncStateData>
            {
                MessageType = RealtimeSyncProtocol.StateMessageType,
                MessageId = Guid.NewGuid().ToString("N"),
                ServerId = serverId,
                Data = SnapshotStateLocked(active, now),
            };

        private static bool IsCurrentDelivery(RealtimeRoomState active, Guid id, long revision, string eventId) =>
            active.Revision == revision &&
            string.Equals(active.LastEventId, eventId, StringComparison.Ordinal) &&
            active.Pending.ContainsKey(id);

        private void RetryLocked(RealtimeRoomState active, Guid id, DateTimeOffset now,
            ref List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)> sends)
        {
            var pending = active.Pending[id];
            pending.Retried = true;
            pending.Deadline = now + AckWindow;
            sends ??= new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncStateData>)>();
            sends.Add((_leasesByConnId[id].Connection, StateMessage(active, SafeResolveServerId(), now)));
        }

        // Called after lease validation. A failed lease may continue sending
        // heartbeats but must explicitly re-register before taking over again.
        private string CheckDeadlinesLocked(RealtimeRoomState active, DateTimeOffset now,
            ref List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)> sends)
        {
            foreach (var pair in active.Pending)
            {
                if (now < pair.Value.Deadline) continue;
                if (pair.Value.Retried)
                {
                    sends = null;
                    return "ack_timeout";
                }
                RetryLocked(active, pair.Key, now, ref sends);
            }
            return null;
        }

        private async Task HandleClientAckAsync(IWebSocketConnection connection, string userId,
            string rawData, DateTimeOffset now)
        {
            var ack = TryDeserialize<RealtimeSyncAckPayload>(rawData);
            if (ack == null || ack.ProtocolVersion != RealtimeSyncProtocol.Version) return;
            var room = FindUserRoom(userId);
            if (room == null) return;
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks = null;
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)> retries = null;
            List<PendingRealtimeNotice> notices = null;
            lock (_lock)
            {
                if (_disposed || !_realtimeRooms.TryGetValue(room.Id, out var active) ||
                    !active.MemberConnectionIds.TryGetValue(userId, out var bound) || bound != connection.Id ||
                    !IsCurrentDelivery(active, bound, ack.Revision, ack.EventId) ||
                    ValidateActiveRoomLocked(room, active, null, now) != null) return;

                var lease = _leasesByConnId[bound];
                lease.LastSeenAtUtc = now;
                lease.StartupPending = false;
                var expected = PositionAt(active, now.ToUnixTimeMilliseconds());
                var applied = ack.Applied && ack.ActualPaused == active.IsPaused &&
                    ack.ActualPositionMs >= 0 && Math.Abs(ack.ActualPositionMs - expected) <= 2000;
                if (applied)
                {
                    lease.PositionMs = ack.ActualPositionMs;
                    lease.IsPaused = ack.ActualPaused;
                    active.Pending.Remove(bound);
                    if (active.Pending.Count == 0 && active.AlignmentNotice != null)
                    {
                        CaptureRoomNoticesLocked(room, active, active.AlignmentNotice, null, false, ref notices);
                        active.AlignmentNotice = null;
                    }
                }
                else if (!active.Pending[bound].Retried)
                {
                    RetryLocked(active, bound, now, ref retries);
                }
                else
                {
                    fallbacks = DeactivateRoomLocked(room.Id, "command_failed", now);
                }
            }

            if (retries != null)
                foreach (var retry in retries)
                    await SendCurrentStateAsync(retry.Connection, retry.Message).ConfigureAwait(false);
            if (fallbacks != null)
            {
                foreach (var fb in fallbacks)
                    await TrySendAsync(fb.Connection, fb.Message).ConfigureAwait(false);
                SafeWakeEngine();
            }
            DispatchNotices(notices, now);
        }

        private Task<bool> SendCurrentStateAsync(IWebSocketConnection connection, WebSocketMessage<RealtimeSyncStateData> message)
        {
            var data = message.Data;
            var room = _rooms.GetRoom(data.RoomId);
            lock (_lock)
            {
                if (_disposed || room == null || !_realtimeRooms.TryGetValue(data.RoomId, out var active) ||
                    !IsCurrentDelivery(active, connection.Id, data.Revision, data.EventId) ||
                    ValidateActiveRoomLocked(room, active, null, _clock()) != null)
                    return Task.FromResult(false);
            }
            return TrySendAsync(connection, message);
        }

        // Prepare while the caller owns the room gate. Network work starts only
        // after the gate is released. Handled with no dispatch means "busy".
        internal bool PrepareRoomAction(Room room, RoomRuntime runtime, string action, string actor,
            DateTimeOffset now, out Action dispatch)
        {
            dispatch = null;
            lock (_lock)
            {
                if (_disposed) return false;
                if (!_realtimeRooms.TryGetValue(room.Id, out var active))
                    return runtime.RealtimeSyncActive;
                if (runtime.SnapshotUnavailable || ValidateActiveRoomLocked(room, active, null, now) != null ||
                    (active.WaitingForBuffer && action == "resume")) return true;

                long utcMs = now.ToUnixTimeMilliseconds();
                active.PositionMs = PositionAt(active, utcMs);
                active.AuthoritativeServerUtcMs = utcMs;
                active.Revision++;
                active.LastEventId = Guid.NewGuid().ToString("N");
                active.LastActorUserId = actor;
                active.LastAction = action == "resume" ? "play" : action;
                if (action == "pause" || action == "resume")
                {
                    active.IsPaused = action == "pause";
                    active.ResumeAfterBuffer = false;
                }
                var messages = BuildRoomStateBroadcastsLocked(active, room.ServerId);
                List<PendingRealtimeNotice> notices = null;
                if (action == "pause" || action == "resume")
                    CaptureRoomNoticesLocked(room, active,
                        action == "pause" ? "管理员已请求暂停播放" : "管理员已请求继续播放", null, true, ref notices);
                dispatch = () =>
                {
                    DispatchStateMessagesFireAndForget(messages);
                    DispatchNotices(notices, now);
                };
                return true;
            }
        }
    }
}
