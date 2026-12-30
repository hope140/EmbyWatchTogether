using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Net;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugins.WatchTogether
{
    public sealed class RealtimeRoomReconcileResult
    {
        public bool IsRealtimeActive { get; set; }
        public string ItemId { get; set; }
        public long Revision { get; set; }
        internal bool AwaitingStopSnapshot { get; set; }
        public bool JustFallenBack { get; set; }
        public string FallbackReason { get; set; }
    }

    /// <summary>
    /// Coordinates optional v1 real-time WebSocket synchronization across rooms.
    /// When both joined members of a room hold active authenticated WebSocket
    /// leases bound to the same ItemId, this coordinator owns playback sync
    /// (Play/Pause/Seek + clock calibration) and legacy SyncEngine yields.
    /// Any disconnect, lease expiry, leave, item mismatch or membership change
    /// cancels in-flight real-time state, notifies the surviving peer to reset
    /// playback rate, and hands control cleanly back to legacy SyncEngine.
    /// </summary>
    public sealed partial class RealtimeSyncCoordinator : IDisposable
    {
        private const int MaxTrackedConnections = 128;
        private const int MaxRecentEventIds = 32;
        private const int NotificationTimeoutMs = 3000;
        private const string NotificationHeader = "一起观看";
        private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan PendingSwitchItemTtl = TimeSpan.FromSeconds(60);

        private readonly RoomManager _rooms;
        private readonly ISessionManager _sessionManager;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly Func<string> _serverIdProvider;
        private readonly Func<DateTimeOffset> _clock;
        private readonly ILogger _logger;
        private readonly TimeSpan _leaseTimeout;
        private readonly Action _wakeEngine;
        private readonly IMessageIssuer _messageIssuer;
        private readonly Func<string, string> _notificationLanguage;
        private readonly SyncNotificationDispatcher _notifications = new SyncNotificationDispatcher();
        private bool _notifyOnSyncActions;

        private readonly object _lock = new object();
        private readonly Dictionary<Guid, ClientLease> _leasesByConnId =
            new Dictionary<Guid, ClientLease>();
        private readonly Dictionary<string, Guid> _activeConnByUserId =
            new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, RealtimeRoomState> _realtimeRooms =
            new Dictionary<string, RealtimeRoomState>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string ItemId, DateTimeOffset AtUtc)> _pendingSwitchItemByRoom =
            new Dictionary<string, (string, DateTimeOffset)>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (RealtimeRoomState Active, string UserId, DateTimeOffset At, bool Explicit)> _pendingStops =
            new Dictionary<string, (RealtimeRoomState, string, DateTimeOffset, bool)>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, long> _notificationGenByKey =
            new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private bool _disposed;

        private sealed class PendingRealtimeNotice
        {
            public Room Room { get; set; }
            public string UserId { get; set; }
            public string DeviceId { get; set; }
            public string SessionId { get; set; }
            public string ItemId { get; set; }
            public string Text { get; set; }
            public Guid ConnectionId { get; set; }
            public string EventId { get; set; }
            public bool Coalesce { get; set; }
            public string CoalesceKey { get; set; }
            public long Generation { get; set; }
        }

        private sealed class ClientLease
        {
            public Guid ConnectionId { get; set; }
            public IWebSocketConnection Connection { get; set; }
            public string UserId { get; set; }
            public string DeviceId { get; set; }
            public string SessionId { get; set; }
            public string ClientTag { get; set; }
            public string ItemId { get; set; }
            public string MediaSourceId { get; set; }
            public string PlaySessionId { get; set; }
            public long PositionMs { get; set; }
            public bool IsPaused { get; set; }
            public double PlaybackRate { get; set; } = 1.0;
            public HashSet<string> Capabilities { get; } =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public bool ControlFailed { get; set; }
            public bool StartupPending { get; set; }
            public DateTimeOffset ConnectedAtUtc { get; set; }
            public DateTimeOffset LastSeenAtUtc { get; set; }
            public EventHandler<EventArgs> ClosedHandler { get; set; }
        }

        private sealed class RealtimeRoomState
        {
            public string RoomId { get; set; }
            public string ItemId { get; set; }
            public string PrimaryUserId { get; set; }
            public Dictionary<string, Guid> MemberConnectionIds { get; } =
                new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            public long Revision { get; set; }
            public string LastEventId { get; set; }
            public string LastAction { get; set; }
            public string LastActorUserId { get; set; }
            public long PositionMs { get; set; }
            public bool IsPaused { get; set; }
            public double PlaybackRate { get; set; } = 1.0;
            public long AuthoritativeServerUtcMs { get; set; }
            public Dictionary<Guid, PendingDelivery> Pending { get; } = new Dictionary<Guid, PendingDelivery>();
            public string AlignmentNotice { get; set; }
            public IReadOnlyDictionary<string, SessionSnapshot> BoundPair { get; set; }
            public DateTimeOffset PairObservedAt { get; set; }
            public HashSet<string> BufferingUserIds { get; } =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public bool WaitingForBuffer { get; set; }
            public bool ResumeAfterBuffer { get; set; }
            public DateTimeOffset? BufferStartedAtUtc { get; set; }
            public Queue<string> RecentEventIdOrder { get; } = new Queue<string>();
            public HashSet<string> RecentEventIds { get; } =
                new HashSet<string>(StringComparer.Ordinal);
        }

        public RealtimeSyncCoordinator(
            RoomManager rooms,
            ISessionManager sessionManager,
            IJsonSerializer jsonSerializer,
            Func<string> serverIdProvider,
            ILogManager logManager = null,
            Func<DateTimeOffset> clock = null,
            TimeSpan? leaseTimeout = null,
            Action wakeEngine = null,
            IMessageIssuer messageIssuer = null,
            bool notifyOnSyncActions = true,
            Func<string, string> notificationLanguage = null)
        {
            _rooms = rooms ?? throw new ArgumentNullException(nameof(rooms));
            _sessionManager = sessionManager ?? throw new ArgumentNullException(nameof(sessionManager));
            _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
            _serverIdProvider = serverIdProvider ?? (() => null);
            _logger = logManager?.GetLogger("WatchTogether.RealtimeSync");
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _leaseTimeout = leaseTimeout ?? TimeSpan.FromMilliseconds(RealtimeSyncProtocol.DefaultLeaseTimeoutMs);
            _wakeEngine = wakeEngine;
            _messageIssuer = messageIssuer;
            _notifyOnSyncActions = notifyOnSyncActions;
            _notificationLanguage = notificationLanguage;
            _rooms.RealtimeSync = this;
        }

        internal Task NotificationsIdle => _notifications.WhenIdle;

        public void UpdateOptions(SyncEngineOptions options)
        {
            if (options == null)
            {
                return;
            }

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _notifyOnSyncActions = options.NotifyOnSyncActions;
            }
        }

        public int ActiveConnectionCount
        {
            get { lock (_lock) return _leasesByConnId.Count; }
        }

        public int ActiveRealtimeRoomCount
        {
            get { lock (_lock) return _realtimeRooms.Count; }
        }

        public bool IsRoomRealtimeActive(string roomId)
        {
            if (string.IsNullOrWhiteSpace(roomId))
            {
                return false;
            }

            lock (_lock)
            {
                return _realtimeRooms.ContainsKey(roomId);
            }
        }

        public async Task ProcessMessageAsync(WebSocketMessageInfo message)
        {
            if (_disposed || message == null || string.IsNullOrWhiteSpace(message.MessageType))
            {
                return;
            }

            string messageType = message.MessageType;
            bool isHello = string.Equals(messageType, RealtimeSyncProtocol.HelloMessageType, StringComparison.OrdinalIgnoreCase);
            bool isPing = !isHello && string.Equals(messageType, RealtimeSyncProtocol.PingMessageType, StringComparison.OrdinalIgnoreCase);
            bool isEvent = !isHello && !isPing && string.Equals(messageType, RealtimeSyncProtocol.EventMessageType, StringComparison.OrdinalIgnoreCase);
            bool isBuffer = !isHello && !isPing && !isEvent && string.Equals(messageType, RealtimeSyncProtocol.BufferMessageType, StringComparison.OrdinalIgnoreCase);
            bool isSwitchItem = !isHello && !isPing && !isEvent && !isBuffer && string.Equals(messageType, RealtimeSyncProtocol.SwitchItemMessageType, StringComparison.OrdinalIgnoreCase);
            bool isAck = !isHello && !isPing && !isEvent && !isBuffer && !isSwitchItem && string.Equals(messageType, RealtimeSyncProtocol.AckMessageType, StringComparison.OrdinalIgnoreCase);
            bool isLeave = !isHello && !isPing && !isEvent && !isBuffer && !isSwitchItem && !isAck && string.Equals(messageType, RealtimeSyncProtocol.LeaveMessageType, StringComparison.OrdinalIgnoreCase);

            if (!isHello && !isPing && !isEvent && !isBuffer && !isSwitchItem && !isAck && !isLeave)
            {
                return;
            }

            var connection = message.Connection;
            if (connection == null || connection.User == null || connection.User.Id == Guid.Empty)
            {
                return;
            }

            string rawData = message.Data ?? string.Empty;
            if (rawData.Length > RealtimeSyncProtocol.MaxPayloadChars)
            {
                _logger?.Warn(
                    "WatchTogether realtime WS rejected oversized payload: type={0}, len={1}, conn={2}.",
                    messageType,
                    rawData.Length,
                    ShortHash(connection.Id.ToString("N")));
                return;
            }

            var now = _clock();
            string userId = connection.User.Id.ToString("N");
            string serverId = ResolveServerId(message);

            if (isHello)
            {
                await HandleHelloAsync(connection, userId, serverId, rawData, now).ConfigureAwait(false);
            }
            else if (isPing)
            {
                await HandlePingAsync(connection, userId, serverId, rawData, now).ConfigureAwait(false);
            }
            else if (isEvent)
            {
                await HandleEventAsync(connection, userId, serverId, rawData, now).ConfigureAwait(false);
            }
            else if (isBuffer)
            {
                await HandleBufferAsync(connection, userId, serverId, rawData, now).ConfigureAwait(false);
            }
            else if (isSwitchItem)
            {
                await HandleSwitchItemAsync(connection, userId, serverId, rawData, now).ConfigureAwait(false);
            }
            else if (isAck)
            {
                await HandleClientAckAsync(connection, userId, rawData, now).ConfigureAwait(false);
            }
            else if (isLeave)
            {
                await HandleLeaveAsync(connection, userId, serverId, rawData, now).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Called by SyncEngine inside a room's gate before executing legacy
        /// polling logic. Reconciles lease liveness, room membership, and item
        /// consistency; if active, clears stale legacy commands and tells
        /// SyncEngine to yield; if just fallen back, resets legacy state to
        /// Waiting cleanly so SyncEngine resumes from current snapshots.
        /// </summary>
        public RealtimeRoomReconcileResult ReconcileRoom(
            Room room,
            RoomRuntime runtime,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            var result = new RealtimeRoomReconcileResult();
            if (room == null || runtime == null)
            {
                return result;
            }

            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks = null;
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)> activations = null;
            List<PendingRealtimeNotice> notices = null;

            RealtimeRoomState stopped = null;
            string leavingUser = null;
            lock (_lock)
            {
                if (_disposed)
                {
                    if (runtime.RealtimeSyncActive)
                    {
                        runtime.RealtimeSyncActive = false;
                        runtime.ResetToWaiting();
                        runtime.ClearPreviousSnapshots();
                        result.JustFallenBack = true;
                        result.FallbackReason = "coordinator_disposed";
                    }
                    return result;
                }

                PruneExpiredOrClosedLeasesLocked(now, out fallbacks);

                if (_realtimeRooms.TryGetValue(room.Id, out var active))
                {
                    string invalidReason = ValidateActiveRoomLocked(room, active, snapshots, now)
                        ?? CheckDeadlinesLocked(active, now, ref activations);
                    if (invalidReason != null)
                    {
                        var fb = DeactivateRoomLocked(room.Id, invalidReason, now);
                        if (fb != null)
                        {
                            fallbacks = fallbacks ?? new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)>();
                            fallbacks.AddRange(fb);
                        }
                        result.JustFallenBack = true;
                        result.FallbackReason = invalidReason;
                    }
                    else
                    {
                        // Release stale buffer hold if a ready packet was dropped for > MaxBufferWaitSeconds.
                        if (active.WaitingForBuffer &&
                            active.BufferStartedAtUtc.HasValue &&
                            (now - active.BufferStartedAtUtc.Value).TotalSeconds >= RealtimeSyncProtocol.MaxBufferWaitSeconds)
                        {
                            var released = ReleaseBufferHoldLocked(active, now);
                            if (released != null)
                            {
                                activations = activations ?? new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncStateData>)>();
                                activations.AddRange(released);
                                CaptureRoomNoticesLocked(room, active, "对方已缓冲完成，继续播放", excludeUserId: null, coalesce: false, ref notices);
                            }
                        }

                        result.IsRealtimeActive = true;
                        result.ItemId = active.ItemId;
                        result.Revision = active.Revision;
                    }
                }
                else
                {
                    // Opportunistically activate if both joined members now hold matching valid leases.
                    if (TryActivateRoomLocked(room, now, out var created, out activations, out notices))
                    {
                        result.IsRealtimeActive = true;
                        result.ItemId = created.ItemId;
                        result.Revision = created.Revision;
                    }
                }
                if (result.IsRealtimeActive && _realtimeRooms.TryGetValue(room.Id, out var current) &&
                    snapshots?.Count == 2 && current.MemberConnectionIds.All(binding =>
                        snapshots.TryGetValue(binding.Key, out var snap) && snap != null && snap.Online &&
                        !snap.PlaybackInvalidated && string.Equals(snap.ItemId, current.ItemId, StringComparison.OrdinalIgnoreCase) &&
                        _leasesByConnId.TryGetValue(binding.Value, out var lease) &&
                        (string.IsNullOrEmpty(lease.SessionId) || string.Equals(lease.SessionId, snap.SessionId, StringComparison.OrdinalIgnoreCase))))
                {
                    current.BoundPair = snapshots.ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
                    current.PairObservedAt = now;
                }
                if (!result.IsRealtimeActive && _pendingStops.TryGetValue(room.Id, out var stop))
                {
                    // Leave can beat the HTTP Stop report. Never run a barrier against
                    // that stale pair or pause a replacement session during the gap.
                    _pendingStops.Remove(room.Id);
                    var prior = stop.Active;
                    string other = room.GetOtherJoinedUserId(stop.UserId);
                    if (runtime.RealtimeSyncActive && !runtime.SnapshotUnavailable && room.IsJoined(stop.UserId) &&
                        other != null && prior.BoundPair != null && now - prior.PairObservedAt <= _leaseTimeout &&
                        !_activeConnByUserId.ContainsKey(stop.UserId) &&
                        room.PrimaryUserId == prior.PrimaryUserId && prior.BoundPair.TryGetValue(other, out var peer) &&
                        prior.MemberConnectionIds.TryGetValue(other, out var id) &&
                        TryGetHealthyLeaseForUserLocked(other, now, out var live) && live.ConnectionId == id &&
                        snapshots != null && snapshots.TryGetValue(other, out var survivor) && survivor != null &&
                        survivor.Online && !survivor.PlaybackInvalidated && !peer.IsDifferentPlayback(survivor) &&
                        survivor.HasSameIdentity(peer.SessionId, peer.ItemId))
                    {
                        if (!snapshots.TryGetValue(stop.UserId, out var departed) || departed == null || !departed.Online)
                        {
                            stopped = prior;
                            leavingUser = stop.UserId;
                        }
                        else if (stop.Explicit && now - stop.At < TimeSpan.FromSeconds(3) &&
                            departed.HasSameIdentity(prior.BoundPair[stop.UserId].SessionId, prior.ItemId))
                        {
                            _pendingStops[room.Id] = stop;
                            result.AwaitingStopSnapshot = true;
                        }
                    }
                }
            }

            DispatchFallbackMessagesFireAndForget(fallbacks);
            DispatchStateMessagesFireAndForget(activations);
            DispatchNotices(notices, now);

            if (result.IsRealtimeActive)
            {
                bool enteredNow = !runtime.RealtimeSyncActive;
                if (enteredNow)
                {
                    runtime.ResetToWaiting();
                    runtime.RecordDiagnosticEvent(
                        "realtime_activated",
                        null,
                        null,
                        "activated",
                        null,
                        result.Revision,
                        now);
                }

                runtime.RealtimeSyncActive = true;
                runtime.State = RoomState.Watching;
                runtime.SyncItemId = result.ItemId;
                runtime.Error = null;
                runtime.MissingSessionSinceUtc = null;
                runtime.RecordPreviousSnapshots(snapshots, now);
                return result;
            }

            if (result.AwaitingStopSnapshot) return result;
            if (runtime.RealtimeSyncActive || result.JustFallenBack)
            {
                runtime.RealtimeSyncActive = false;
                runtime.ResetToWaiting();
                runtime.ClearPreviousSnapshots();
                if (stopped != null)
                {
                    runtime.State = RoomState.Watching;
                    runtime.SyncItemId = stopped.ItemId;
                    runtime.RealtimeStopUserId = leavingUser;
                    runtime.RecordPreviousSnapshots(stopped.BoundPair, stopped.PairObservedAt);
                }
                runtime.Error = null;
                runtime.RecordDiagnosticEvent(
                    "realtime_fallback",
                    null,
                    null,
                    result.FallbackReason ?? "fallback",
                    null,
                    null,
                    now);
                result.JustFallenBack = true;
            }

            return result;
        }

        /// <summary>
        /// Prunes real-time room state for rooms that were deleted or lost
        /// membership so surviving peers immediately receive Fallback.
        /// </summary>
        public void PruneOrphanedRooms(IReadOnlyCollection<Room> liveRooms, DateTimeOffset now)
        {
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks = null;
            var roomLookup = new Dictionary<string, Room>(StringComparer.OrdinalIgnoreCase);
            if (liveRooms != null)
            {
                foreach (var r in liveRooms)
                {
                    if (r != null && !string.IsNullOrEmpty(r.Id))
                    {
                        roomLookup[r.Id] = r;
                    }
                }
            }

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                PruneExpiredOrClosedLeasesLocked(now, out fallbacks);
                foreach (var roomId in _realtimeRooms.Keys.ToList())
                {
                    if (!roomLookup.TryGetValue(roomId, out var room) ||
                        room.JoinedParticipantUserIds.Count < 2)
                    {
                        var fb = DeactivateRoomLocked(roomId, room == null ? "room_deleted" : "member_left", now);
                        if (fb != null)
                        {
                            fallbacks = fallbacks ?? new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)>();
                            fallbacks.AddRange(fb);
                        }
                    }
                }

                foreach (var id in _pendingStops.Keys.ToList())
                    if (!roomLookup.ContainsKey(id) || now - _pendingStops[id].At > TimeSpan.FromSeconds(10))
                        _pendingStops.Remove(id);

                foreach (var pendingRoomId in _pendingSwitchItemByRoom.Keys.ToList())
                {
                    if (!roomLookup.ContainsKey(pendingRoomId) ||
                        now - _pendingSwitchItemByRoom[pendingRoomId].AtUtc > PendingSwitchItemTtl)
                    {
                        _pendingSwitchItemByRoom.Remove(pendingRoomId);
                    }
                }

                foreach (var genKey in _notificationGenByKey.Keys.ToList())
                {
                    int sep = genKey.IndexOf(':');
                    string genRoomId = sep > 0 ? genKey.Substring(0, sep) : genKey;
                    if (!roomLookup.ContainsKey(genRoomId))
                    {
                        _notificationGenByKey.Remove(genKey);
                    }
                }
            }

            DispatchFallbackMessagesFireAndForget(fallbacks);
        }

        private async Task HandleHelloAsync(
            IWebSocketConnection connection,
            string userId,
            string serverId,
            string rawData,
            DateTimeOffset now)
        {
            var payload = TryDeserialize<RealtimeSyncHelloPayload>(rawData);
            if (payload == null)
            {
                await SendWelcomeAsync(connection, serverId, new RealtimeSyncWelcomeData
                {
                    Accepted = false,
                    Reason = "invalid_payload",
                    Mode = RealtimeSyncProtocol.ModeFallback,
                    UserId = userId,
                    ServerUtcMs = now.ToUnixTimeMilliseconds(),
                }).ConfigureAwait(false);
                return;
            }

            if (payload.ProtocolVersion != RealtimeSyncProtocol.Version)
            {
                await SendWelcomeAsync(connection, serverId, new RealtimeSyncWelcomeData
                {
                    Accepted = false,
                    Reason = "unsupported_protocol_version",
                    Mode = RealtimeSyncProtocol.ModeFallback,
                    UserId = userId,
                    ServerUtcMs = now.ToUnixTimeMilliseconds(),
                }).ConfigureAwait(false);
                return;
            }

            string deviceId = ExtractDeviceIdFromQuery(connection) ?? SanitizeToken(payload.DeviceId, 64);
            var matchedSession = FindMatchingSession(userId, deviceId);
            string sessionId = SanitizeToken(payload.SessionId, 64) ?? matchedSession?.Id;
            string itemId = SanitizeToken(payload.ItemId, 128);
            string clientTag = SanitizeToken(payload.ClientTag, 32) ?? "unknown";
            double rate = payload.PlaybackRate.HasValue && payload.PlaybackRate.Value > 0
                ? payload.PlaybackRate.Value
                : 1.0;

            Room room = FindUserRoom(userId);
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks = null;
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)> activations = null;
            List<PendingRealtimeNotice> notices = null;
            RealtimeSyncWelcomeData welcome;
            bool shouldWake = false;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                PruneExpiredOrClosedLeasesLocked(now, out fallbacks);

                // If the user previously had another connection active in a room and
                // switched connections or items, cleanly deactivate that old realtime room first.
                if (_activeConnByUserId.TryGetValue(userId, out var prevConnId) &&
                    prevConnId != connection.Id)
                {
                    var fb = DeactivateRoomsUsingConnectionLocked(prevConnId, "peer_replaced", now);
                    if (_leasesByConnId.TryGetValue(prevConnId, out var replaced))
                    {
                        DetachLeaseLocked(replaced);
                        fb ??= new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)>();
                        fb.Add((replaced.Connection, new WebSocketMessage<RealtimeSyncFallbackData>
                        {
                            ServerId = serverId,
                            MessageId = Guid.NewGuid().ToString("N"),
                            MessageType = RealtimeSyncProtocol.FallbackMessageType,
                            Data = new RealtimeSyncFallbackData
                            {
                                RoomId = room?.Id, Reason = "connection_replaced", ResetPlaybackRate = true,
                                ServerUtcMs = now.ToUnixTimeMilliseconds(),
                            },
                        }));
                    }
                    if (fb != null)
                    {
                        fallbacks = fallbacks ?? new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)>();
                        fallbacks.AddRange(fb);
                        shouldWake = true;
                    }
                }

                var lease = UpsertLeaseLocked(connection, userId, deviceId, sessionId, clientTag, itemId,
                    SanitizeToken(payload.MediaSourceId, 128),
                    SanitizeToken(payload.PlaySessionId, 128),
                    Math.Max(0, payload.PositionMs),
                    payload.IsPaused,
                    rate,
                    payload.StartupPending,
                    payload.Capabilities,
                    now);

                if (room != null && _realtimeRooms.TryGetValue(room.Id, out var existingActive))
                {
                    bool sameItem = !string.IsNullOrEmpty(lease.ItemId) &&
                        string.Equals(existingActive.ItemId, lease.ItemId, StringComparison.OrdinalIgnoreCase);
                    bool sameConn = existingActive.MemberConnectionIds.TryGetValue(userId, out var boundId) &&
                        boundId == lease.ConnectionId;
                    if (!sameItem || !sameConn)
                    {
                        var fb = DeactivateRoomLocked(room.Id, sameItem ? "connection_changed" : "item_changed", now);
                        if (fb != null)
                        {
                            fallbacks = fallbacks ?? new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)>();
                            fallbacks.AddRange(fb);
                            shouldWake = true;
                        }
                    }
                }

                if (room != null && !_realtimeRooms.ContainsKey(room.Id))
                {
                    if (TryActivateRoomLocked(room, now, out _, out activations, out notices))
                    {
                        shouldWake = true;
                    }
                }

                welcome = BuildWelcomeLocked(room, lease, now);
            }

            if (fallbacks != null)
            {
                foreach (var item in fallbacks)
                {
                    await TrySendAsync(item.Connection, item.Message).ConfigureAwait(false);
                }
            }

            await SendWelcomeAsync(connection, serverId, welcome).ConfigureAwait(false);

            if (activations != null)
            {
                foreach (var item in activations)
                {
                    await SendCurrentStateAsync(item.Connection, item.Message).ConfigureAwait(false);
                }
            }

            DispatchNotices(notices, now);

            if (shouldWake)
            {
                SafeWakeEngine();
            }

            _logger?.Info(
                "WatchTogether realtime hello: user={0}, dev={1}, tag={2}, mode={3}, room={4}, item={5}, peer={6}.",
                ShortHash(userId),
                ShortHash(deviceId),
                clientTag,
                welcome.Mode,
                ShortHash(welcome.RoomId),
                ShortHash(itemId),
                welcome.PeerConnected);
        }

        private async Task HandlePingAsync(
            IWebSocketConnection connection,
            string userId,
            string serverId,
            string rawData,
            DateTimeOffset now)
        {
            var payload = TryDeserialize<RealtimeSyncPingPayload>(rawData);
            Room room = FindUserRoom(userId);
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks = null;
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)> activations = null;
            List<PendingRealtimeNotice> notices = null;
            RealtimeSyncPongData pong;
            bool shouldWake = false;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                PruneExpiredOrClosedLeasesLocked(now, out fallbacks);

                bool registered = TryGetHealthyLeaseForUserLocked(userId, now, out var lease) &&
                    lease.ConnectionId == connection.Id;
                if (registered)
                {
                    lease.LastSeenAtUtc = now;
                    if (payload != null)
                    {
                        if (payload.PositionMs.HasValue)
                        {
                            lease.PositionMs = Math.Max(0, payload.PositionMs.Value);
                        }
                        if (payload.IsPaused.HasValue)
                        {
                            lease.IsPaused = payload.IsPaused.Value;
                        }
                        if (payload.PlaybackRate.HasValue && payload.PlaybackRate.Value > 0)
                        {
                            lease.PlaybackRate = payload.PlaybackRate.Value;
                        }
                        if (payload.StartupPending.HasValue)
                        {
                            lease.StartupPending = payload.StartupPending.Value;
                            if (!lease.StartupPending)
                            {
                                TightenPendingAckDeadlineLocked(room, lease.ConnectionId, now);
                            }
                        }
                        if (payload.ItemId != null)
                        {
                            string newItem = SanitizeToken(payload.ItemId, 128);
                            if (!string.Equals(lease.ItemId, newItem, StringComparison.OrdinalIgnoreCase))
                            {
                                lease.ItemId = newItem;
                                var fb = DeactivateRoomsUsingConnectionLocked(connection.Id, "item_changed", now);
                                if (fb != null)
                                {
                                    fallbacks = fallbacks ?? new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)>();
                                    fallbacks.AddRange(fb);
                                    shouldWake = true;
                                }
                            }
                        }
                    }

                    if (room != null && !_realtimeRooms.ContainsKey(room.Id))
                    {
                        if (TryActivateRoomLocked(room, now, out _, out activations, out notices))
                        {
                            shouldWake = true;
                        }
                    }
                }

                pong = BuildPongLocked(registered ? room : null, userId, payload, now);
                pong.RequiresHello = !registered && !_activeConnByUserId.ContainsKey(userId);
                if (!registered) pong.Mode = RealtimeSyncProtocol.ModeFallback;
            }

            if (fallbacks != null)
            {
                foreach (var item in fallbacks)
                {
                    await TrySendAsync(item.Connection, item.Message).ConfigureAwait(false);
                }
            }

            pong.ServerSentUtcMs = _clock().ToUnixTimeMilliseconds();
            await TrySendAsync(connection, new WebSocketMessage<RealtimeSyncPongData>
            {
                MessageType = RealtimeSyncProtocol.PongMessageType,
                MessageId = Guid.NewGuid().ToString("N"),
                ServerId = serverId,
                Data = pong,
            }).ConfigureAwait(false);

            if (activations != null)
            {
                foreach (var item in activations)
                {
                    await SendCurrentStateAsync(item.Connection, item.Message).ConfigureAwait(false);
                }
            }

            DispatchNotices(notices, now);

            if (shouldWake)
            {
                SafeWakeEngine();
            }
        }

        private async Task HandleEventAsync(
            IWebSocketConnection connection,
            string userId,
            string serverId,
            string rawData,
            DateTimeOffset now)
        {
            var payload = TryDeserialize<RealtimeSyncEventPayload>(rawData);
            if (payload == null || payload.ProtocolVersion != RealtimeSyncProtocol.Version)
            {
                await SendServerAckAsync(connection, serverId, payload?.EventId, false, "invalid_payload", 0, now)
                    .ConfigureAwait(false);
                return;
            }

            string action = NormalizeAction(payload.Action);
            if (action == null)
            {
                await SendServerAckAsync(connection, serverId, payload.EventId, false, "unsupported_action", 0, now)
                    .ConfigureAwait(false);
                return;
            }

            string eventId = SanitizeToken(payload.EventId, 64) ?? Guid.NewGuid().ToString("N");
            string itemId = SanitizeToken(payload.ItemId, 128);
            long positionMs = Math.Max(0, payload.PositionMs);
            bool isPaused = action == "pause" ? true : (action == "play" ? false : payload.IsPaused);
            double rate = payload.PlaybackRate.HasValue && payload.PlaybackRate.Value > 0
                ? payload.PlaybackRate.Value
                : 1.0;

            Room room = FindUserRoom(userId);
            IWebSocketConnection peerConnection = null;
            RealtimeSyncStateData broadcastState = null;
            List<PendingRealtimeNotice> notices = null;
            bool accepted = false;
            string reason = "realtime_inactive";
            long revision = 0;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                if (!_leasesByConnId.TryGetValue(connection.Id, out var senderLease))
                {
                    reason = "lease_not_registered";
                }
                else if (room == null || !_realtimeRooms.TryGetValue(room.Id, out var active))
                {
                    reason = "realtime_inactive";
                }
                else if (!active.MemberConnectionIds.TryGetValue(userId, out var boundConnId) ||
                         boundConnId != connection.Id)
                {
                    reason = "connection_not_bound";
                }
                else if (!string.IsNullOrEmpty(itemId) &&
                         !string.Equals(active.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
                {
                    reason = "item_mismatch";
                    revision = active.Revision;
                }
                else if (active.RecentEventIds.Contains(eventId))
                {
                    accepted = true;
                    reason = "duplicate";
                    revision = active.Revision;
                }
                else
                {
                    senderLease.LastSeenAtUtc = now;
                    senderLease.StartupPending = false;
                    senderLease.PositionMs = positionMs;
                    senderLease.IsPaused = isPaused;
                    senderLease.PlaybackRate = rate;

                    active.Revision++;
                    active.LastEventId = eventId;
                    active.LastAction = action;
                    active.LastActorUserId = userId;
                    active.PositionMs = positionMs;
                    active.IsPaused = isPaused;
                    active.PlaybackRate = rate;
                    active.AuthoritativeServerUtcMs = now.ToUnixTimeMilliseconds();
                    if (action == "pause")
                    {
                        active.ResumeAfterBuffer = false;
                    }
                    else if (action == "play")
                    {
                        active.BufferingUserIds.Clear();
                        active.WaitingForBuffer = false;
                        active.ResumeAfterBuffer = false;
                        active.BufferStartedAtUtc = null;
                    }
                    RecordRecentEventIdLocked(active, eventId);

                    accepted = true;
                    reason = "ok";
                    revision = active.Revision;
                    ExpectAcks(active, active.MemberConnectionIds.Values.Where(id => id != connection.Id), now);
                    broadcastState = SnapshotStateLocked(active);

                    string peerUserId = room.GetOtherJoinedUserId(userId);
                    if (!string.IsNullOrEmpty(peerUserId) &&
                        active.MemberConnectionIds.TryGetValue(peerUserId, out var peerConnId) &&
                        _leasesByConnId.TryGetValue(peerConnId, out var peerLease) &&
                        peerLease.Connection.State == WebSocketState.Open)
                    {
                        peerConnection = peerLease.Connection;
                        string noticeText = ActionToNoticeText(action);
                        if (!string.IsNullOrEmpty(noticeText))
                        {
                            CaptureNoticeLocked(room, peerLease, noticeText, coalesce: true, ref notices);
                        }
                    }
                }
            }

            await SendServerAckAsync(connection, serverId, eventId, accepted, reason, revision, now)
                .ConfigureAwait(false);

            if (accepted && broadcastState != null && peerConnection != null)
            {
                bool delivered = await SendCurrentStateAsync(peerConnection, new WebSocketMessage<RealtimeSyncStateData>
                {
                    MessageType = RealtimeSyncProtocol.StateMessageType,
                    MessageId = Guid.NewGuid().ToString("N"),
                    ServerId = serverId,
                    Data = broadcastState,
                }).ConfigureAwait(false);

                if (delivered)
                {
                    DispatchNotices(notices, now);
                }

                _logger?.Info(
                    "WatchTogether realtime event: room={0}, rev={1}, action={2}, actor={3}, posMs={4}, paused={5}, peerDelivered={6}.",
                    ShortHash(broadcastState.RoomId),
                    revision,
                    action,
                    ShortHash(userId),
                    positionMs,
                    isPaused,
                    delivered);
            }
        }

        private async Task HandleBufferAsync(
            IWebSocketConnection connection,
            string userId,
            string serverId,
            string rawData,
            DateTimeOffset now)
        {
            var payload = TryDeserialize<RealtimeSyncBufferPayload>(rawData);
            if (payload == null || payload.ProtocolVersion != RealtimeSyncProtocol.Version)
            {
                return;
            }

            string state = payload.State?.Trim().ToLowerInvariant();
            if (state != "buffering" && state != "ready")
            {
                return;
            }

            string itemId = SanitizeToken(payload.ItemId, 128);
            long posMs = Math.Max(0, payload.PositionMs);
            Room room = FindUserRoom(userId);
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)> broadcasts = null;
            List<PendingRealtimeNotice> notices = null;

            lock (_lock)
            {
                if (_disposed || room == null ||
                    !_realtimeRooms.TryGetValue(room.Id, out var active) ||
                    !_leasesByConnId.TryGetValue(connection.Id, out var lease) ||
                    !active.MemberConnectionIds.TryGetValue(userId, out var boundId) ||
                    boundId != connection.Id)
                {
                    return;
                }

                if (!string.IsNullOrEmpty(itemId) &&
                    !string.Equals(active.ItemId, itemId, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                lease.LastSeenAtUtc = now;
                lease.PositionMs = posMs;

                if (state == "buffering")
                {
                    active.BufferingUserIds.Add(userId);
                    if (!active.WaitingForBuffer)
                    {
                        active.ResumeAfterBuffer = !active.IsPaused;
                        active.WaitingForBuffer = true;
                        active.BufferStartedAtUtc = now;
                        active.PositionMs = posMs;
                        active.IsPaused = true;
                        active.Revision++;
                        active.LastEventId = "buf-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                        active.LastAction = "buffer_pause";
                        active.LastActorUserId = userId;
                        active.AuthoritativeServerUtcMs = now.ToUnixTimeMilliseconds();
                        broadcasts = BuildRoomStateBroadcastsLocked(active, serverId, excludeConnectionId: connection.Id);
                        CaptureRoomNoticesLocked(room, active, "正在等待另一端载入，准备好后会自动继续", excludeUserId: userId, coalesce: false, ref notices);
                    }
                }
                else
                {
                    lease.StartupPending = false;
                    TightenPendingAckDeadlineLocked(room, lease.ConnectionId, now);
                    active.BufferingUserIds.Remove(userId);
                    if (active.WaitingForBuffer && active.BufferingUserIds.Count == 0)
                    {
                        broadcasts = ReleaseBufferHoldLocked(active, now, serverIdOverride: serverId);
                        if (broadcasts != null)
                        {
                            CaptureRoomNoticesLocked(room, active, "对方已缓冲完成，继续播放", excludeUserId: userId, coalesce: false, ref notices);
                        }
                    }
                }
            }

            if (broadcasts != null)
            {
                foreach (var item in broadcasts)
                {
                    await SendCurrentStateAsync(item.Connection, item.Message).ConfigureAwait(false);
                }
            }

            DispatchNotices(notices, now);

            _logger?.Info(
                "WatchTogether realtime buffer: room={0}, user={1}, state={2}, posMs={3}, broadcasts={4}.",
                ShortHash(room?.Id),
                ShortHash(userId),
                state,
                posMs,
                broadcasts?.Count ?? 0);
        }

        private async Task HandleSwitchItemAsync(
            IWebSocketConnection connection,
            string userId,
            string serverId,
            string rawData,
            DateTimeOffset now)
        {
            var payload = TryDeserialize<RealtimeSyncSwitchItemPayload>(rawData);
            if (payload == null || payload.ProtocolVersion != RealtimeSyncProtocol.Version)
            {
                await SendServerAckAsync(connection, serverId, payload?.EventId, false, "invalid_payload", 0, now)
                    .ConfigureAwait(false);
                return;
            }

            string eventId = SanitizeToken(payload.EventId, 64) ?? Guid.NewGuid().ToString("N");
            string targetItemId = SanitizeToken(payload.ItemId, 128);
            string targetMediaSourceId = SanitizeToken(payload.MediaSourceId, 128);
            if (string.IsNullOrEmpty(targetItemId))
            {
                await SendServerAckAsync(connection, serverId, eventId, false, "missing_item_id", 0, now)
                    .ConfigureAwait(false);
                return;
            }

            Room room = FindUserRoom(userId);
            if (room == null)
            {
                await SendServerAckAsync(connection, serverId, eventId, false, "no_room", 0, now)
                    .ConfigureAwait(false);
                return;
            }

            if (!string.Equals(room.PrimaryUserId, userId, StringComparison.OrdinalIgnoreCase))
            {
                await SendServerAckAsync(connection, serverId, eventId, false, "primary_only", 0, now)
                    .ConfigureAwait(false);
                return;
            }

            IWebSocketConnection peerConn = null;
            WebSocketMessage<RealtimeSyncSwitchItemEventData> switchMsg = null;
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks = null;
            List<PendingRealtimeNotice> notices = null;
            bool accepted = false;
            string reason = "peer_unavailable";
            long revision = 0;

            lock (_lock)
            {
                if (_disposed || !TryGetHealthyLeaseForUserLocked(userId, now, out var primaryLease) ||
                    primaryLease.ConnectionId != connection.Id ||
                    !_realtimeRooms.TryGetValue(room.Id, out var boundRoom) ||
                    !boundRoom.MemberConnectionIds.TryGetValue(userId, out var boundConnection) ||
                    boundConnection != connection.Id || ValidateActiveRoomLocked(room, boundRoom, null, now) != null)
                {
                    reason = "connection_not_bound";
                }
                else
                {
                    primaryLease.LastSeenAtUtc = now;
                    primaryLease.ItemId = targetItemId;
                    primaryLease.MediaSourceId = targetMediaSourceId;
                    primaryLease.PositionMs = Math.Max(0, payload.StartPositionMs);
                    primaryLease.IsPaused = payload.IsPaused;

                    string peerUserId = room.GetOtherJoinedUserId(userId);
                    bool peerHasSwitch = !string.IsNullOrEmpty(peerUserId) &&
                        TryGetHealthyLeaseForUserLocked(peerUserId, now, out var peerLease) &&
                        peerLease.Capabilities.Contains("switch_item");

                    if (_realtimeRooms.TryGetValue(room.Id, out var oldActive))
                    {
                        revision = oldActive.Revision + 1;
                        if (peerHasSwitch)
                        {
                            // Peer will switch items natively and re-Hello; cleanly exit old room without Fallback.
                            _realtimeRooms.Remove(room.Id);
                        }
                        else
                        {
                            fallbacks = DeactivateRoomLocked(room.Id, "item_switched_legacy_handoff", now);
                        }
                    }

                    if (peerHasSwitch && TryGetHealthyLeaseForUserLocked(peerUserId, now, out var targetPeer))
                    {
                        peerConn = targetPeer.Connection;
                        switchMsg = new WebSocketMessage<RealtimeSyncSwitchItemEventData>
                        {
                            MessageType = RealtimeSyncProtocol.SwitchItemMessageType,
                            MessageId = Guid.NewGuid().ToString("N"),
                            ServerId = serverId,
                            Data = new RealtimeSyncSwitchItemEventData
                            {
                                RoomId = room.Id,
                                EventId = eventId,
                                ActorUserId = userId,
                                ItemId = targetItemId,
                                MediaSourceId = targetMediaSourceId,
                                StartPositionMs = Math.Max(0, payload.StartPositionMs),
                                IsPaused = payload.IsPaused,
                                ServerUtcMs = now.ToUnixTimeMilliseconds(),
                            },
                        };
                        _pendingSwitchItemByRoom[room.Id] = (targetItemId, now);
                        CaptureNoticeLocked(room, primaryLease, "正在等待另一端载入，准备好后会自动继续", coalesce: false, ref notices);
                        accepted = true;
                        reason = "dispatched_to_peer";
                    }
                    else
                    {
                        reason = "peer_switch_unsupported";
                    }
                }
            }

            if (fallbacks != null)
            {
                foreach (var item in fallbacks)
                {
                    await TrySendAsync(item.Connection, item.Message).ConfigureAwait(false);
                }
                SafeWakeEngine();
            }

            if (peerConn != null && switchMsg != null)
            {
                bool delivered = await TrySendAsync(peerConn, switchMsg).ConfigureAwait(false);
                if (!delivered)
                {
                    accepted = false;
                    reason = "peer_send_failed";
                    lock (_lock)
                    {
                        _pendingSwitchItemByRoom.Remove(room.Id);
                    }
                    notices = null;
                }
            }

            await SendServerAckAsync(connection, serverId, eventId, accepted, reason, revision, now)
                .ConfigureAwait(false);

            if (accepted)
            {
                DispatchNotices(notices, now);
            }

            _logger?.Info(
                "WatchTogether realtime switch_item: room={0}, actor={1}, item={2}, accepted={3}, reason={4}.",
                ShortHash(room.Id),
                ShortHash(userId),
                ShortHash(targetItemId),
                accepted,
                reason);
        }

        private List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)>
            ReleaseBufferHoldLocked(RealtimeRoomState active, DateTimeOffset now, string serverIdOverride = null)
        {
            bool shouldResume = active.ResumeAfterBuffer;
            active.BufferingUserIds.Clear();
            active.WaitingForBuffer = false;
            active.ResumeAfterBuffer = false;
            active.BufferStartedAtUtc = null;

            if (!shouldResume)
            {
                return null;
            }

            active.IsPaused = false;
            active.Revision++;
            active.LastEventId = "bufres-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            active.LastAction = "buffer_resume";
            active.AuthoritativeServerUtcMs = now.ToUnixTimeMilliseconds();
            return BuildRoomStateBroadcastsLocked(active, serverIdOverride ?? SafeResolveServerId());
        }

        private List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)>
            BuildRoomStateBroadcastsLocked(RealtimeRoomState active, string serverId, Guid? excludeConnectionId = null)
        {
            ExpectAcks(active, active.MemberConnectionIds.Values.Where(id => id != excludeConnectionId),
                DateTimeOffset.FromUnixTimeMilliseconds(active.AuthoritativeServerUtcMs));
            var dto = SnapshotStateLocked(active);
            var list = new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncStateData>)>();
            foreach (var connId in active.MemberConnectionIds.Values.Distinct())
            {
                if (excludeConnectionId.HasValue && connId == excludeConnectionId.Value)
                {
                    continue;
                }

                if (_leasesByConnId.TryGetValue(connId, out var lease) &&
                    lease.Connection.State == WebSocketState.Open)
                {
                    list.Add((lease.Connection, new WebSocketMessage<RealtimeSyncStateData>
                    {
                        MessageType = RealtimeSyncProtocol.StateMessageType,
                        MessageId = Guid.NewGuid().ToString("N"),
                        ServerId = serverId,
                        Data = dto,
                    }));
                }
            }
            return list;
        }

        private async Task HandleLeaveAsync(
            IWebSocketConnection connection,
            string userId,
            string serverId,
            string rawData,
            DateTimeOffset now)
        {
            var payload = TryDeserialize<RealtimeSyncLeavePayload>(rawData);
            string reason = SanitizeToken(payload?.Reason, 48) ?? "client_leave";
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                fallbacks = DeactivateRoomsUsingConnectionLocked(connection.Id, reason, now);
                if (_leasesByConnId.TryGetValue(connection.Id, out var lease))
                {
                    DetachLeaseLocked(lease);
                }
            }

            if (fallbacks != null)
            {
                foreach (var item in fallbacks)
                {
                    await TrySendAsync(item.Connection, item.Message).ConfigureAwait(false);
                }
                SafeWakeEngine();
            }

            _logger?.Info(
                "WatchTogether realtime leave: user={0}, conn={1}, reason={2}.",
                ShortHash(userId),
                ShortHash(connection.Id.ToString("N")),
                reason);
        }

        private void OnConnectionClosed(Guid connectionId)
        {
            var now = _clock();
            ClientLease removed = null;
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks = null;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                fallbacks = DeactivateRoomsUsingConnectionLocked(connectionId, "peer_disconnected", now);
                if (_leasesByConnId.TryGetValue(connectionId, out removed))
                {
                    DetachLeaseLocked(removed);
                }
            }

            DispatchFallbackMessagesFireAndForget(fallbacks);
            if (fallbacks != null && fallbacks.Count > 0)
            {
                SafeWakeEngine();
            }

            if (removed != null)
            {
                var durationMs = Math.Max(0L, (long)(now - removed.ConnectedAtUtc).TotalMilliseconds);
                _logger?.Info(
                    "WatchTogether realtime connection closed: conn={0}, user={1}, dev={2}, durationMs={3}.",
                    ShortHash(connectionId.ToString("N")),
                    ShortHash(removed.UserId),
                    ShortHash(removed.DeviceId),
                    durationMs);
            }
        }

        private ClientLease UpsertLeaseLocked(
            IWebSocketConnection connection,
            string userId,
            string deviceId,
            string sessionId,
            string clientTag,
            string itemId,
            string mediaSourceId,
            string playSessionId,
            long positionMs,
            bool isPaused,
            double playbackRate,
            bool startupPending,
            string[] capabilities,
            DateTimeOffset now)
        {
            if (!_leasesByConnId.TryGetValue(connection.Id, out var lease))
            {
                if (_leasesByConnId.Count >= MaxTrackedConnections)
                {
                    var oldest = _leasesByConnId.Values.OrderBy(c => c.LastSeenAtUtc).FirstOrDefault();
                    if (oldest != null)
                    {
                        DetachLeaseLocked(oldest);
                    }
                }

                lease = new ClientLease
                {
                    ConnectionId = connection.Id,
                    Connection = connection,
                    UserId = userId,
                    ConnectedAtUtc = now,
                };
                lease.ClosedHandler = (s, e) => OnConnectionClosed(lease.ConnectionId);
                try
                {
                    connection.Closed += lease.ClosedHandler;
                }
                catch
                {
                    // Ignore subscribe failures on closing sockets or test doubles.
                }
                _leasesByConnId[connection.Id] = lease;
            }

            lease.ControlFailed = false;
            lease.StartupPending = startupPending;
            lease.DeviceId = deviceId;
            lease.SessionId = sessionId;
            lease.ClientTag = clientTag;
            lease.ItemId = itemId;
            lease.MediaSourceId = mediaSourceId;
            lease.PlaySessionId = playSessionId;
            lease.PositionMs = positionMs;
            lease.IsPaused = isPaused;
            lease.PlaybackRate = playbackRate;
            lease.LastSeenAtUtc = now;
            lease.Capabilities.Clear();
            if (capabilities != null)
            {
                foreach (var cap in capabilities)
                {
                    var cleaned = SanitizeToken(cap, 32);
                    if (cleaned != null)
                    {
                        lease.Capabilities.Add(cleaned);
                    }
                }
            }

            _activeConnByUserId[userId] = connection.Id;
            return lease;
        }

        private bool TryActivateRoomLocked(
            Room room,
            DateTimeOffset now,
            out RealtimeRoomState created,
            out List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)> broadcasts,
            out List<PendingRealtimeNotice> notices)
        {
            created = null;
            broadcasts = null;
            notices = null;

            if (room == null || room.JoinedParticipantUserIds.Count != 2)
            {
                return false;
            }

            string currentServerId = SafeResolveServerId();
            if (!string.IsNullOrWhiteSpace(room.ServerId) &&
                !string.IsNullOrWhiteSpace(currentServerId) &&
                !string.Equals(room.ServerId, currentServerId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string userA = room.JoinedParticipantUserIds[0];
            string userB = room.JoinedParticipantUserIds[1];
            if (!TryGetHealthyLeaseForUserLocked(userA, now, out var leaseA) ||
                !TryGetHealthyLeaseForUserLocked(userB, now, out var leaseB))
            {
                return false;
            }

            if (leaseA.ControlFailed || leaseB.ControlFailed ||
                string.IsNullOrEmpty(leaseA.ItemId) ||
                string.IsNullOrEmpty(leaseB.ItemId) ||
                !string.Equals(leaseA.ItemId, leaseB.ItemId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var anchorLease = string.Equals(room.PrimaryUserId, leaseB.UserId, StringComparison.OrdinalIgnoreCase)
                ? leaseB
                : leaseA;

            bool fromSwitch = false;
            if (_pendingSwitchItemByRoom.TryGetValue(room.Id, out var pendingSwitch))
            {
                _pendingSwitchItemByRoom.Remove(room.Id);
                if (string.Equals(pendingSwitch.ItemId, anchorLease.ItemId, StringComparison.OrdinalIgnoreCase) &&
                    now - pendingSwitch.AtUtc <= PendingSwitchItemTtl)
                {
                    fromSwitch = true;
                }
            }

            created = new RealtimeRoomState
            {
                RoomId = room.Id,
                ItemId = anchorLease.ItemId,
                PrimaryUserId = room.PrimaryUserId,
                Revision = 1,
                LastEventId = "activate-" + Guid.NewGuid().ToString("N").Substring(0, 8),
                LastAction = "activate",
                LastActorUserId = anchorLease.UserId,
                PositionMs = anchorLease.PositionMs,
                IsPaused = anchorLease.IsPaused,
                PlaybackRate = 1.0,
                AuthoritativeServerUtcMs = now.ToUnixTimeMilliseconds(),
            };
            created.MemberConnectionIds[leaseA.UserId] = leaseA.ConnectionId;
            created.MemberConnectionIds[leaseB.UserId] = leaseB.ConnectionId;
            _pendingStops.Remove(room.Id);
            _realtimeRooms[room.Id] = created;

            var stateDto = SnapshotStateLocked(created);
            broadcasts = new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncStateData>)>
            {
                (leaseA.Connection, new WebSocketMessage<RealtimeSyncStateData>
                {
                    MessageType = RealtimeSyncProtocol.StateMessageType,
                    MessageId = Guid.NewGuid().ToString("N"),
                    ServerId = currentServerId,
                    Data = stateDto,
                }),
                (leaseB.Connection, new WebSocketMessage<RealtimeSyncStateData>
                {
                    MessageType = RealtimeSyncProtocol.StateMessageType,
                    MessageId = Guid.NewGuid().ToString("N"),
                    ServerId = currentServerId,
                    Data = stateDto,
                }),
            };

            ExpectAcks(created, created.MemberConnectionIds.Values, now);
            created.AlignmentNotice = fromSwitch ? "已跟随切换，同步完成" : "播放进度已对齐";

            _logger?.Info(
                "WatchTogether realtime room activated: room={0}, item={1}, anchor={2}, posMs={3}, paused={4}.",
                ShortHash(room.Id),
                ShortHash(created.ItemId),
                ShortHash(anchorLease.UserId),
                created.PositionMs,
                created.IsPaused);
            return true;
        }

        private string ValidateActiveRoomLocked(
            Room room,
            RealtimeRoomState active,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            if (room.JoinedParticipantUserIds.Count != 2)
            {
                return "member_left";
            }

            foreach (var userId in room.JoinedParticipantUserIds)
            {
                if (!active.MemberConnectionIds.TryGetValue(userId, out var connId) ||
                    !_leasesByConnId.TryGetValue(connId, out var lease))
                {
                    return "lease_missing";
                }

                if (lease.Connection.State != WebSocketState.Open)
                {
                    return "peer_disconnected";
                }

                if (now - lease.LastSeenAtUtc > _leaseTimeout)
                {
                    return "lease_expired";
                }

                if (string.IsNullOrEmpty(lease.ItemId) ||
                    !string.Equals(lease.ItemId, active.ItemId, StringComparison.OrdinalIgnoreCase))
                {
                    return "item_changed";
                }

                // If Emby session snapshot reports the exact bound session switched to a
                // different playing item, fall back safely so SyncEngine handles handoff/waiting.
                if (snapshots != null &&
                    snapshots.TryGetValue(userId, out var snap) &&
                    snap != null &&
                    !string.IsNullOrEmpty(lease.SessionId) &&
                    string.Equals(snap.SessionId, lease.SessionId, StringComparison.OrdinalIgnoreCase) &&
                    !snap.Stopped &&
                    !string.IsNullOrEmpty(snap.ItemId) &&
                    !string.Equals(snap.ItemId, active.ItemId, StringComparison.OrdinalIgnoreCase))
                {
                    return "session_item_changed";
                }
            }

            return null;
        }

        private List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)>
            DeactivateRoomsUsingConnectionLocked(Guid connectionId, string reason, DateTimeOffset now)
        {
            List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)> all = null;
            foreach (var pair in _realtimeRooms.ToList())
            {
                if (pair.Value.MemberConnectionIds.Values.Contains(connectionId))
                {
                    if ((reason == "playback_stopped" || reason == "peer_disconnected") &&
                        _leasesByConnId.TryGetValue(connectionId, out var leaving))
                    {
                        _pendingStops[pair.Key] = (pair.Value, leaving.UserId, now, reason == "playback_stopped");
                    }
                    var list = DeactivateRoomLocked(pair.Key, reason, now, excludeConnectionId: connectionId);
                    if (list != null && list.Count > 0)
                    {
                        all = all ?? new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)>();
                        all.AddRange(list);
                    }
                }
            }
            return all;
        }

        private List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)>
            DeactivateRoomLocked(string roomId, string reason, DateTimeOffset now, Guid? excludeConnectionId = null)
        {
            if (!_realtimeRooms.TryGetValue(roomId, out var active))
            {
                return null;
            }

            _realtimeRooms.Remove(roomId);
            if (reason == "command_failed" || reason == "ack_timeout")
            {
                foreach (var id in active.MemberConnectionIds.Values)
                    if (_leasesByConnId.TryGetValue(id, out var member)) member.ControlFailed = true;
            }
            long fallbackRevision = active.Revision + 1;
            string serverId = SafeResolveServerId();
            var messages = new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)>();

            foreach (var connId in active.MemberConnectionIds.Values.Distinct())
            {
                if (excludeConnectionId.HasValue && connId == excludeConnectionId.Value)
                {
                    continue;
                }

                if (_leasesByConnId.TryGetValue(connId, out var lease) &&
                    lease.Connection.State == WebSocketState.Open)
                {
                    messages.Add((lease.Connection, new WebSocketMessage<RealtimeSyncFallbackData>
                    {
                        MessageType = RealtimeSyncProtocol.FallbackMessageType,
                        MessageId = Guid.NewGuid().ToString("N"),
                        ServerId = serverId,
                        Data = new RealtimeSyncFallbackData
                        {
                            RoomId = roomId,
                            Revision = fallbackRevision,
                            Reason = reason,
                            ResetPlaybackRate = true,
                            ServerUtcMs = now.ToUnixTimeMilliseconds(),
                        },
                    }));
                }
            }

            _logger?.Info(
                "WatchTogether realtime room fallback: room={0}, rev={1}, reason={2}, notified={3}.",
                ShortHash(roomId),
                fallbackRevision,
                reason,
                messages.Count);
            return messages;
        }

        private void PruneExpiredOrClosedLeasesLocked(
            DateTimeOffset now,
            out List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks)
        {
            fallbacks = null;
            var stale = _leasesByConnId.Values
                .Where(l => l.Connection.State != WebSocketState.Open || now - l.LastSeenAtUtc > _leaseTimeout)
                .ToList();

            foreach (var lease in stale)
            {
                string reason = lease.Connection.State != WebSocketState.Open ? "peer_disconnected" : "lease_expired";
                var fb = DeactivateRoomsUsingConnectionLocked(lease.ConnectionId, reason, now);
                if (fb != null && fb.Count > 0)
                {
                    fallbacks = fallbacks ?? new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)>();
                    fallbacks.AddRange(fb);
                }
                DetachLeaseLocked(lease);
            }
        }

        private bool TryGetHealthyLeaseForUserLocked(string userId, DateTimeOffset now, out ClientLease lease)
        {
            lease = null;
            if (!_activeConnByUserId.TryGetValue(userId, out var connId) ||
                !_leasesByConnId.TryGetValue(connId, out var candidate))
            {
                return false;
            }

            if (candidate.Connection.State != WebSocketState.Open ||
                now - candidate.LastSeenAtUtc > _leaseTimeout)
            {
                return false;
            }

            lease = candidate;
            return true;
        }

        private RealtimeSyncWelcomeData BuildWelcomeLocked(Room room, ClientLease lease, DateTimeOffset now)
        {
            string mode = RealtimeSyncProtocol.ModeWaiting;
            string reason = room == null ? "no_room" : "waiting_for_peer";
            bool peerConnected = false;
            string peerItemId = null;
            RealtimeSyncStateData state = null;

            if (room != null)
            {
                string peerId = room.GetOtherJoinedUserId(lease.UserId);
                if (!string.IsNullOrEmpty(peerId) &&
                    TryGetHealthyLeaseForUserLocked(peerId, now, out var peerLease))
                {
                    peerConnected = true;
                    peerItemId = peerLease.ItemId;
                }

                if (_realtimeRooms.TryGetValue(room.Id, out var active))
                {
                    mode = RealtimeSyncProtocol.ModeRealtime;
                    reason = "realtime_active";
                    state = SnapshotStateLocked(active, now);
                }
                else if (peerConnected &&
                         !string.IsNullOrEmpty(lease.ItemId) &&
                         !string.IsNullOrEmpty(peerItemId) &&
                         !string.Equals(lease.ItemId, peerItemId, StringComparison.OrdinalIgnoreCase))
                {
                    reason = "different_item";
                }
            }

            return new RealtimeSyncWelcomeData
            {
                Accepted = true,
                Reason = reason,
                Mode = mode,
                RoomId = room?.Id,
                UserId = lease.UserId,
                DeviceId = lease.DeviceId,
                MatchedSessionId = lease.SessionId,
                IsPrimary = room != null && string.Equals(room.PrimaryUserId, lease.UserId, StringComparison.OrdinalIgnoreCase),
                PeerConnected = peerConnected,
                PeerItemId = peerItemId,
                HeartbeatIntervalMs = RealtimeSyncProtocol.DefaultHeartbeatIntervalMs,
                LeaseTimeoutMs = (int)_leaseTimeout.TotalMilliseconds,
                State = state,
                ServerUtcMs = now.ToUnixTimeMilliseconds(),
            };
        }

        private RealtimeSyncPongData BuildPongLocked(
            Room room,
            string userId,
            RealtimeSyncPingPayload payload,
            DateTimeOffset now)
        {
            string mode = RealtimeSyncProtocol.ModeWaiting;
            bool peerConnected = false;
            string peerItemId = null;
            RealtimeSyncStateData state = null;

            if (room != null)
            {
                string peerId = room.GetOtherJoinedUserId(userId);
                if (!string.IsNullOrEmpty(peerId) &&
                    TryGetHealthyLeaseForUserLocked(peerId, now, out var peerLease))
                {
                    peerConnected = true;
                    peerItemId = peerLease.ItemId;
                }

                if (_realtimeRooms.TryGetValue(room.Id, out var active) &&
                    active.MemberConnectionIds.TryGetValue(userId, out var bound) &&
                    _activeConnByUserId.TryGetValue(userId, out var current) && current == bound &&
                    ValidateActiveRoomLocked(room, active, null, now) == null)
                {
                    mode = RealtimeSyncProtocol.ModeRealtime;
                    state = SnapshotStateLocked(active, now);
                }
            }

            return new RealtimeSyncPongData
            {
                IsPrimary = room != null && string.Equals(room.PrimaryUserId, userId, StringComparison.OrdinalIgnoreCase),
                Seq = payload?.Seq ?? 0,
                ClientSentUtcMs = payload?.ClientSentUtcMs ?? 0,
                ServerReceivedUtcMs = now.ToUnixTimeMilliseconds(),
                ServerSentUtcMs = now.ToUnixTimeMilliseconds(),
                Mode = mode,
                RoomId = room?.Id,
                PeerConnected = peerConnected,
                PeerItemId = peerItemId,
                State = state,
            };
        }

        // Keep the event anchor immutable. Project position and timestamp together so
        // clients only need to extrapolate transport latency, never the whole movie.
        private static long PositionAt(RealtimeRoomState active, long utcMs)
        {
            if (active.IsPaused || active.WaitingForBuffer) return active.PositionMs;
            var delta = Math.Max(0, utcMs - active.AuthoritativeServerUtcMs) * active.PlaybackRate;
            return delta >= long.MaxValue - active.PositionMs
                ? long.MaxValue : active.PositionMs + (long)Math.Round(delta);
        }

        private static RealtimeSyncStateData SnapshotStateLocked(RealtimeRoomState active, DateTimeOffset? at = null)
        {
            long utcMs = Math.Max(active.AuthoritativeServerUtcMs, at?.ToUnixTimeMilliseconds() ?? 0);
            return new RealtimeSyncStateData
            {
                RoomId = active.RoomId,
                Mode = RealtimeSyncProtocol.ModeRealtime,
                Revision = active.Revision,
                EventId = active.LastEventId,
                Action = active.LastAction,
                ActorUserId = active.LastActorUserId,
                ItemId = active.ItemId,
                PositionMs = PositionAt(active, utcMs),
                IsPaused = active.IsPaused,
                PlaybackRate = active.PlaybackRate,
                WaitingForBuffer = active.WaitingForBuffer,
                BufferingUserIds = active.BufferingUserIds.Count > 0 ? active.BufferingUserIds.ToArray() : Array.Empty<string>(),
                ServerUtcMs = utcMs,
            };
        }

        private static void RecordRecentEventIdLocked(RealtimeRoomState active, string eventId)
        {
            if (active.RecentEventIds.Add(eventId))
            {
                active.RecentEventIdOrder.Enqueue(eventId);
                while (active.RecentEventIdOrder.Count > MaxRecentEventIds)
                {
                    var old = active.RecentEventIdOrder.Dequeue();
                    active.RecentEventIds.Remove(old);
                }
            }
        }

        private void DetachLeaseLocked(ClientLease lease)
        {
            _leasesByConnId.Remove(lease.ConnectionId);
            if (_activeConnByUserId.TryGetValue(lease.UserId, out var current) &&
                current == lease.ConnectionId)
            {
                _activeConnByUserId.Remove(lease.UserId);
            }

            if (lease.ClosedHandler != null)
            {
                try
                {
                    lease.Connection.Closed -= lease.ClosedHandler;
                }
                catch
                {
                    // Ignore detach errors on disposed connections.
                }
            }
        }

        private Room FindUserRoom(string userId)
        {
            try
            {
                return _rooms.ListRooms().FirstOrDefault(r => r != null && r.IsJoined(userId));
            }
            catch
            {
                return null;
            }
        }

        private SessionInfo FindMatchingSession(string userId, string deviceId)
        {
            try
            {
                var sessions = _sessionManager.Sessions ?? Enumerable.Empty<SessionInfo>();
                foreach (var session in sessions)
                {
                    if (session == null || !string.Equals(session.UserId, userId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(deviceId) &&
                        string.Equals(session.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        return session;
                    }
                }
            }
            catch
            {
                // Best-effort session correlation.
            }
            return null;
        }

        private Task SendWelcomeAsync(IWebSocketConnection connection, string serverId, RealtimeSyncWelcomeData data)
        {
            return TrySendAsync(connection, new WebSocketMessage<RealtimeSyncWelcomeData>
            {
                MessageType = RealtimeSyncProtocol.WelcomeMessageType,
                MessageId = Guid.NewGuid().ToString("N"),
                ServerId = serverId,
                Data = data,
            });
        }

        private Task SendServerAckAsync(
            IWebSocketConnection connection,
            string serverId,
            string eventId,
            bool accepted,
            string reason,
            long revision,
            DateTimeOffset now)
        {
            return TrySendAsync(connection, new WebSocketMessage<RealtimeSyncServerAckData>
            {
                MessageType = RealtimeSyncProtocol.AckMessageType,
                MessageId = Guid.NewGuid().ToString("N"),
                ServerId = serverId,
                Data = new RealtimeSyncServerAckData
                {
                    EventId = eventId,
                    Accepted = accepted,
                    Reason = reason,
                    Revision = revision,
                    ServerUtcMs = now.ToUnixTimeMilliseconds(),
                },
            });
        }

        private void DispatchFallbackMessagesFireAndForget(
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks)
        {
            if (fallbacks == null || fallbacks.Count == 0)
            {
                return;
            }

            foreach (var item in fallbacks)
            {
                var conn = item.Connection;
                var msg = item.Message;
                _ = Task.Run(() => TrySendAsync(conn, msg));
            }
        }

        private void DispatchStateMessagesFireAndForget(
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncStateData> Message)> messages)
        {
            if (messages == null || messages.Count == 0)
            {
                return;
            }

            foreach (var item in messages)
            {
                var conn = item.Connection;
                var msg = item.Message;
                _ = Task.Run(() => SendCurrentStateAsync(conn, msg));
            }
        }

        private async Task<bool> TrySendAsync<T>(IWebSocketConnection connection, WebSocketMessage<T> outbound)
        {
            if (connection == null || connection.State != WebSocketState.Open)
            {
                return false;
            }

            using (var cts = new CancellationTokenSource(SendTimeout))
            {
                try
                {
                    await connection.SendAsync(outbound, cts.Token).ConfigureAwait(false);
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        private T TryDeserialize<T>(string rawData) where T : class
        {
            if (string.IsNullOrWhiteSpace(rawData))
            {
                return null;
            }

            string trimmed = rawData.Trim();
            if (!trimmed.StartsWith("{", StringComparison.Ordinal))
            {
                return null;
            }

            try
            {
                return _jsonSerializer.DeserializeFromString<T>(trimmed);
            }
            catch
            {
                return null;
            }
        }

        private string ResolveServerId(WebSocketMessageInfo message)
        {
            if (!string.IsNullOrWhiteSpace(message?.ServerId))
            {
                return message.ServerId;
            }

            return SafeResolveServerId();
        }

        private string SafeResolveServerId()
        {
            try { return _serverIdProvider?.Invoke(); }
            catch { return null; }
        }

        private void SafeWakeEngine()
        {
            try { _wakeEngine?.Invoke(); }
            catch { }
        }

        private static string NormalizeAction(string action)
        {
            if (string.IsNullOrWhiteSpace(action))
            {
                return null;
            }

            switch (action.Trim().ToLowerInvariant())
            {
                case "play": return "play";
                case "pause": return "pause";
                case "seek": return "seek";
                default: return null;
            }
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

        private static string ShortHash(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "none";
            }

            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(value));
                var sb = new StringBuilder(8);
                for (int i = 0; i < 4; i++)
                {
                    sb.Append(bytes[i].ToString("x2"));
                }
                return sb.ToString();
            }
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

        private void CaptureRoomNoticesLocked(
            Room room,
            RealtimeRoomState active,
            string text,
            string excludeUserId,
            bool coalesce,
            ref List<PendingRealtimeNotice> notices)
        {
            if (room == null || active == null || string.IsNullOrEmpty(text))
            {
                return;
            }

            foreach (var pair in active.MemberConnectionIds)
            {
                if (!string.IsNullOrEmpty(excludeUserId) &&
                    string.Equals(pair.Key, excludeUserId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (_leasesByConnId.TryGetValue(pair.Value, out var lease))
                {
                    CaptureNoticeLocked(room, lease, text, coalesce, ref notices);
                }
            }
        }

        private void CaptureNoticeLocked(
            Room room,
            ClientLease targetLease,
            string text,
            bool coalesce,
            ref List<PendingRealtimeNotice> notices)
        {
            if (_messageIssuer == null || !_notifyOnSyncActions || _disposed ||
                room == null || targetLease == null || string.IsNullOrEmpty(text))
            {
                return;
            }

            string coalesceKey = null;
            long generation = 0;
            if (coalesce)
            {
                coalesceKey = room.Id + ":" + targetLease.UserId;
                _notificationGenByKey.TryGetValue(coalesceKey, out generation);
                generation++;
                _notificationGenByKey[coalesceKey] = generation;
            }

            notices = notices ?? new List<PendingRealtimeNotice>(2);
            notices.Add(new PendingRealtimeNotice
            {
                Room = room,
                UserId = targetLease.UserId,
                ConnectionId = targetLease.ConnectionId,
                EventId = _realtimeRooms.TryGetValue(room.Id, out var current) ? current.LastEventId : null,
                DeviceId = targetLease.DeviceId,
                SessionId = targetLease.SessionId,
                ItemId = targetLease.ItemId,
                Text = text,
                Coalesce = coalesce,
                CoalesceKey = coalesceKey,
                Generation = generation,
            });
        }

        private void DispatchNotices(List<PendingRealtimeNotice> notices, DateTimeOffset now)
        {
            if (notices == null || notices.Count == 0 || _messageIssuer == null)
            {
                return;
            }

            foreach (var notice in notices)
            {
                var captured = notice;
                _notifications.TryEnqueueFresh((token, isFresh) =>
                {
                    if (!isFresh() || token.IsCancellationRequested)
                    {
                        return;
                    }

                    string roomId = captured.Room.Id;
                    string userId = captured.UserId;
                    string adminUserId = captured.Room.AdminUserId;
                    string deviceId = captured.DeviceId;
                    string sessionId = captured.SessionId;
                    string itemId = captured.ItemId;

                    lock (_lock)
                    {
                        if (_disposed || !_notifyOnSyncActions)
                        {
                            return;
                        }

                        if (!_activeConnByUserId.TryGetValue(userId, out var connectionId) ||
                            connectionId != captured.ConnectionId ||
                            (captured.EventId != null && (!_realtimeRooms.TryGetValue(roomId, out var active) ||
                                active.LastEventId != captured.EventId)))
                            return;

                        if (captured.Coalesce &&
                            (!_notificationGenByKey.TryGetValue(captured.CoalesceKey, out var latestGen) ||
                             latestGen != captured.Generation))
                        {
                            return;
                        }
                    }

                    var liveRoom = _rooms.GetRoom(roomId);
                    if (liveRoom == null ||
                        !liveRoom.JoinedParticipantUserIds.Contains(userId, StringComparer.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    string currentServerId = SafeResolveServerId();
                    if (!string.IsNullOrWhiteSpace(liveRoom.ServerId) &&
                        !string.IsNullOrWhiteSpace(currentServerId) &&
                        !string.Equals(liveRoom.ServerId, currentServerId, StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    var session = FindSessionForNotification(userId, deviceId, sessionId);
                    if (session == null || string.IsNullOrWhiteSpace(session.Id))
                    {
                        return;
                    }

                    var capabilities = CapabilityProbe.Probe(session);
                    if (!capabilities.CanDisplayMessage)
                    {
                        return;
                    }

                    if (!string.IsNullOrEmpty(session.NowPlayingItem?.Id) && !string.IsNullOrEmpty(itemId) &&
                        !string.Equals(session.NowPlayingItem.Id, itemId, StringComparison.OrdinalIgnoreCase))
                        return;
                    string resolvedItemId = !string.IsNullOrEmpty(session.NowPlayingItem?.Id)
                        ? session.NowPlayingItem.Id
                        : (itemId ?? string.Empty);
                    var snapshot = new SessionSnapshot(
                        session.Id,
                        userId,
                        resolvedItemId,
                        session.PlayState?.MediaSourceId ?? string.Empty,
                        session.PlayState?.PositionTicks ?? 0,
                        session.NowPlayingItem?.RunTimeTicks ?? 0,
                        session.PlayState?.IsPaused ?? false,
                        session.PlayState?.PlaybackRate ?? 1.0,
                        stopped: false,
                        supportsRemoteControl: session.SupportsRemoteControl,
                        capabilities: capabilities,
                        lastActivityDateUtc: session.LastActivityDate);

                    if (!isFresh() || token.IsCancellationRequested)
                    {
                        return;
                    }

                    var language = NotificationText.LanguageFor(userId, _notificationLanguage);
                    string header = NotificationText.Translate(NotificationHeader, userId, _ => language);
                    string text = NotificationText.Translate(captured.Text, userId, _ => language);
                    var sendNow = _clock();

                    try
                    {
                        if (_messageIssuer is ICancellableMessageIssuer cancellable)
                        {
                            cancellable.TryIssueMessage(
                                roomId, adminUserId, userId, snapshot, header, text,
                                NotificationTimeoutMs, sendNow, token, out _);
                        }
                        else
                        {
                            _messageIssuer.TryIssueMessage(
                                roomId, adminUserId, userId, snapshot, header, text,
                                NotificationTimeoutMs, sendNow, out _);
                        }
                    }
                    catch
                    {
                        // Advisory Toast notifications must never affect realtime sync.
                    }
                });
            }
        }

        private SessionInfo FindSessionForNotification(string userId, string deviceId, string sessionId)
        {
            try
            {
                var sessions = _sessionManager.Sessions ?? Enumerable.Empty<SessionInfo>();
                SessionInfo deviceMatch = null;
                foreach (var session in sessions)
                {
                    if (session == null || !string.Equals(session.UserId, userId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(sessionId) &&
                        string.Equals(session.Id, sessionId, StringComparison.OrdinalIgnoreCase))
                    {
                        return session;
                    }

                    if (deviceMatch == null &&
                        !string.IsNullOrWhiteSpace(deviceId) &&
                        string.Equals(session.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        deviceMatch = session;
                    }
                }

                return deviceMatch;
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            if (ReferenceEquals(_rooms.RealtimeSync, this)) _rooms.RealtimeSync = null;
            _notifications.Stop();
            List<(IWebSocketConnection Connection, WebSocketMessage<RealtimeSyncFallbackData> Message)> fallbacks = null;
            var now = _clock();
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _pendingStops.Clear();
                _pendingSwitchItemByRoom.Clear();
                _notificationGenByKey.Clear();
                foreach (var roomId in _realtimeRooms.Keys.ToList())
                {
                    var fb = DeactivateRoomLocked(roomId, "server_stopping", now);
                    if (fb != null)
                    {
                        fallbacks = fallbacks ?? new List<(IWebSocketConnection, WebSocketMessage<RealtimeSyncFallbackData>)>();
                        fallbacks.AddRange(fb);
                    }
                }

                foreach (var lease in _leasesByConnId.Values.ToList())
                {
                    DetachLeaseLocked(lease);
                }
            }

            DispatchFallbackMessagesFireAndForget(fallbacks);
        }
    }
}
