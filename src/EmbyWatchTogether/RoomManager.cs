using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace Emby.Plugins.WatchTogether
{
    public sealed class RoomActionResult
    {
        public string RoomId { get; set; }

        public RoomState State { get; set; }

        public string Command { get; set; }

        public IReadOnlyList<string> Users { get; set; } = Array.Empty<string>();

        public string Error { get; set; }
    }

    public sealed class ParticipantStateChangeResult
    {
        public string RoomId { get; set; }

        public string UserId { get; set; }

        public bool Joined { get; set; }

        public bool Changed { get; set; }

        public RoomState PreviousState { get; set; }

        public string ServerId { get; set; }
    }

    public sealed class ParticipantResyncResult
    {
        public string RoomId { get; set; }

        public RoomState State { get; set; }

        public string Status { get; set; }

        public string Reason { get; set; }
    }

    /// <summary>
    /// In-memory room registry and lifecycle. Runtime state is intentionally not
    /// persisted; metadata changes are committed to the store before the
    /// corresponding in-memory transition.
    /// </summary>
    public sealed class RoomManager
    {
        private const string RoomServerUnavailableError = "room server is unavailable";
        private const string RoomActionConflictError = "manual action conflicts with active synchronization";
        private const string ParticipantResyncBusyReason = "synchronization_in_progress";
        private const string ParticipantResyncCooldownReason = "resync_cooldown";
        private const string ParticipantResyncSnapshotUnavailableReason = "snapshot_unavailable";
        private const string ParticipantResyncServerUnavailableReason = "server_unavailable";

        private readonly object _lock = new object();
        private long _observationSequence;
        private readonly RoomStore _store;
        private readonly Random _roomNameRandom = new Random(Guid.NewGuid().GetHashCode());
        private readonly Dictionary<string, Room> _rooms = new Dictionary<string, Room>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, RoomRuntime> _runtimes = new Dictionary<string, RoomRuntime>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, object> _roomGates = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        internal event Action RoomWakeRequested;
        internal RealtimeSyncCoordinator RealtimeSync { get; set; }

        /// <summary>
        /// Shared registry lock used by the manager and the sync engine for
        /// short-lived room lookup/revalidation. Runtime operations use the
        /// per-room gate so external command I/O never runs under this lock.
        /// </summary>
        public object SyncRoot => _lock;

        public RoomManager(RoomStore store = null)
        {
            _store = store;
            if (_store != null)
            {
                foreach (var room in _store.ListRooms())
                {
                    _rooms[room.Id] = room;
                    _runtimes[room.Id] = new RoomRuntime();
                    _roomGates[room.Id] = new object();
                }
            }
        }

        internal long BeginObservation() => Interlocked.Increment(ref _observationSequence);

        public Room CreateRoom(
            string serverId,
            string serverUrl,
            string name,
            string adminUserId,
            IReadOnlyList<string> participantUserIds,
            string primaryUserId,
            DateTimeOffset? now = null,
            string language = null)
        {
            if (string.IsNullOrWhiteSpace(serverId))
            {
                throw new ArgumentException("serverId is required", nameof(serverId));
            }

            if (string.IsNullOrWhiteSpace(adminUserId))
            {
                throw new ArgumentException("adminUserId is required", nameof(adminUserId));
            }

            var members = (participantUserIds ?? Array.Empty<string>())
                .Select(u => (u ?? string.Empty).Trim())
                .Where(u => u.Length > 0)
                .ToList();

            if (members.Count != 2 || members.Distinct(StringComparer.OrdinalIgnoreCase).Count() != 2)
            {
                throw new ArgumentException("participantUserIds must contain exactly two distinct users", nameof(participantUserIds));
            }

            if (string.IsNullOrWhiteSpace(primaryUserId) ||
                !members.Contains(primaryUserId, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException("primaryUserId must be one of the participants", nameof(primaryUserId));
            }

            Room room;
            lock (_lock)
            {
                foreach (var member in members)
                {
                    if (_rooms.Values.Any(r => r.HasParticipant(member)))
                    {
                        throw new InvalidOperationException(
                            $"user {member} is already a member of another room");
                    }
                }

                room = new Room(
                    id: Guid.NewGuid().ToString("N"),
                    serverId: serverId,
                    serverUrl: serverUrl ?? string.Empty,
                    name: ResolveRoomName(name, language),
                    adminUserId: adminUserId,
                    primaryUserId: primaryUserId,
                    participantUserIds: members,
                    joinedParticipantUserIds: members,
                    createdAtUtc: now ?? DateTimeOffset.UtcNow,
                    creatorUserId: adminUserId,
                    isSelfService: false);

                _store?.Create(room);
                _rooms[room.Id] = room;
                _runtimes[room.Id] = new RoomRuntime();
                _roomGates[room.Id] = new object();
            }

            NotifyRoomWakeRequested();
            return room;
        }

        /// <summary>
        /// Atomically creates a two-member room for an invitation accept. The
        /// member occupancy check and persistence happen while the manager lock
        /// is held, so concurrent accepts cannot reserve the same user.
        /// </summary>
        public Room CreateSelfServiceRoom(
            string serverId,
            string serverUrl,
            string name,
            string creatorUserId,
            string accepterUserId,
            DateTimeOffset? now = null,
            string language = null)
        {
            if (string.IsNullOrWhiteSpace(serverId)) throw new ArgumentException("serverId is required", nameof(serverId));
            if (string.IsNullOrWhiteSpace(creatorUserId)) throw new ArgumentException("creatorUserId is required", nameof(creatorUserId));
            if (string.IsNullOrWhiteSpace(accepterUserId)) throw new ArgumentException("accepterUserId is required", nameof(accepterUserId));
            if (string.Equals(creatorUserId, accepterUserId, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("creator and accepter must be different users", nameof(accepterUserId));
            }

            var members = new[] { creatorUserId.Trim(), accepterUserId.Trim() };
            Room room;
            lock (_lock)
            {
                if (_rooms.Values.Any(r => members.Any(r.HasParticipant)))
                {
                    throw new InvalidOperationException("one or more users are already members of another room");
                }

                room = new Room(
                    id: Guid.NewGuid().ToString("N"),
                    serverId: serverId,
                    serverUrl: serverUrl ?? string.Empty,
                    name: ResolveRoomName(name, language),
                    adminUserId: creatorUserId,
                    primaryUserId: creatorUserId,
                    participantUserIds: members,
                    joinedParticipantUserIds: members,
                    createdAtUtc: now ?? DateTimeOffset.UtcNow,
                    creatorUserId: creatorUserId,
                    isSelfService: true);
                _store?.Create(room);
                _rooms[room.Id] = room;
                _runtimes[room.Id] = new RoomRuntime();
                _roomGates[room.Id] = new object();
            }

            NotifyRoomWakeRequested();
            return room;
        }

        // Called only while holding _lock, through persistence and registration.
        // Names are display metadata; explicit names retain their existing semantics.
        private string ResolveRoomName(string name, string language)
        {
            if (!string.IsNullOrWhiteSpace(name)) return name;

            var used = new HashSet<string>(
                _rooms.Values.Select(room => (room.Name ?? string.Empty).Trim()),
                StringComparer.OrdinalIgnoreCase);
            var available = new List<string>();
            var prefix = language switch
            {
                "en" => "Room #",
                "zh-Hant" => "房間 #",
                "ja" => "ルーム #",
                "ko" => "방 #",
                "ru" => "Комната №",
                "fr" => "Salon n° ",
                "de" => "Raum #",
                "es" => "Sala #",
                "pt" => "Sala #",
                _ => "房间 #",
            };
            for (var number = 0; number < 10000; number++)
            {
                var candidate = prefix + number.ToString("D4", CultureInfo.InvariantCulture);
                if (!used.Contains(candidate)) available.Add(candidate);
            }
            if (available.Count == 0)
                throw new InvalidOperationException("automatic room names are exhausted; provide a room name");
            // Choose uniformly from free names, without collision retry loops.
            // The registry lock also serializes access to this Random instance.
            return available[_roomNameRandom.Next(available.Count)];
        }

        public bool DeleteRoom(string roomId)
        {
            if (string.IsNullOrEmpty(roomId))
            {
                return false;
            }

            object roomGate;
            lock (_lock)
            {
                if (!_rooms.ContainsKey(roomId))
                {
                    return false;
                }

                roomGate = _roomGates[roomId];
            }

            lock (roomGate)
            {
                lock (_lock)
                {
                    if (!_rooms.ContainsKey(roomId))
                    {
                        return false;
                    }

                    if (_store != null && !_store.Delete(roomId))
                    {
                        return false;
                    }

                    _rooms.Remove(roomId);
                    _runtimes.Remove(roomId);
                    _roomGates.Remove(roomId);
                }
            }
            NotifyRoomWakeRequested();
            return true;
        }

        public Room GetRoom(string roomId)
        {
            if (string.IsNullOrEmpty(roomId))
            {
                return null;
            }

            lock (_lock)
            {
                _rooms.TryGetValue(roomId, out var room);
                return room;
            }
        }

        public int RoomCount
        {
            get
            {
                lock (_lock)
                {
                    return _rooms.Count;
                }
            }
        }

        public IReadOnlyList<Room> ListRooms()
        {
            lock (_lock)
            {
                return _rooms.Values.ToList();
            }
        }

        public bool IsUserInAnyRoom(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return false;
            lock (_lock)
            {
                return _rooms.Values.Any(room => room.HasParticipant(userId));
            }
        }

        public bool IsUserInAnyJoinedRoom(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return false;
            lock (_lock)
            {
                foreach (var room in _rooms.Values)
                {
                    if (room.IsJoined(userId))
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        public RoomRuntime GetRuntime(string roomId)
        {
            if (string.IsNullOrEmpty(roomId))
            {
                return null;
            }

            lock (_lock)
            {
                if (!_rooms.ContainsKey(roomId))
                {
                    return null;
                }

                _runtimes.TryGetValue(roomId, out var runtime);
                return runtime;
            }
        }

        internal bool IsCurrentRoom(Room room)
        {
            if (room == null)
            {
                return false;
            }

            lock (_lock)
            {
                return _rooms.TryGetValue(room.Id, out var current) &&
                    ReferenceEquals(current, room) &&
                    _runtimes.ContainsKey(room.Id);
            }
        }

        /// <summary>
        /// Enters the atomic operation scope for an existing room. The room
        /// and runtime are revalidated after acquiring the per-room gate so a
        /// stale ListRooms result cannot create or operate on a deleted room.
        /// </summary>
        internal RoomAccess TryEnterRoom(string roomId)
        {
            return EnterRoom(roomId, waitForRoom: true);
        }

        internal RoomAccess TryEnterRoomWithoutWaiting(string roomId)
        {
            return EnterRoom(roomId, waitForRoom: false);
        }

        private RoomAccess EnterRoom(string roomId, bool waitForRoom)
        {
            if (string.IsNullOrEmpty(roomId))
            {
                return null;
            }

            object roomGate;
            lock (_lock)
            {
                if (!_rooms.ContainsKey(roomId) || !_roomGates.TryGetValue(roomId, out roomGate))
                {
                    return null;
                }
            }

            if (waitForRoom)
                Monitor.Enter(roomGate);
            else if (!Monitor.TryEnter(roomGate))
                return null;

            lock (_lock)
            {
                if (!_rooms.TryGetValue(roomId, out var room) ||
                    !_runtimes.TryGetValue(roomId, out var runtime))
                {
                    Monitor.Exit(roomGate);
                    return null;
                }

                return new RoomAccess(roomGate, room, runtime);
            }
        }

        public bool SetParticipantJoined(string roomId, string userId, bool joined)
        {
            return SetParticipantJoinedResult(roomId, userId, joined).Changed;
        }

        public bool LeaveParticipant(string roomId, string userId)
        {
            return LeaveParticipantResult(roomId, userId).Changed;
        }

        public ParticipantResyncResult RequestParticipantResync(
            string roomId,
            string userId,
            Func<string> currentServerIdProvider,
            DateTimeOffset now)
        {
            ParticipantResyncResult result;
            Action dispatch = null;
            using (var access = TryEnterRoom(roomId))
            {
                if (access == null)
                {
                    throw new KeyNotFoundException("room not found");
                }

                var room = access.Room;
                if (!room.HasParticipant(userId))
                {
                    throw new UnauthorizedAccessException("not a room participant");
                }

                if (!room.IsJoined(userId))
                {
                    throw new UnauthorizedAccessException("room participant has left");
                }

                var runtime = access.Runtime;
                result = new ParticipantResyncResult
                {
                    RoomId = room.Id,
                    State = runtime.State,
                };

                if (currentServerIdProvider == null ||
                    !IsSameServer(room.ServerId, currentServerIdProvider()))
                {
                    result.Status = "unavailable";
                    result.Reason = ParticipantResyncServerUnavailableReason;
                    return result;
                }

                if (runtime.SnapshotUnavailable)
                {
                    result.Status = "unavailable";
                    result.Reason = ParticipantResyncSnapshotUnavailableReason;
                    return result;
                }

                // Check every pending command, including a command left by a
                // participant whose membership is changing. This keeps a
                // participant request from clearing an in-flight operation.
                if (runtime.State == RoomState.Recovering ||
                    runtime.Barrier != null ||
                    runtime.Handoff != null ||
                    runtime.Pending.Count > 0)
                {
                    result.Status = "busy";
                    result.Reason = ParticipantResyncBusyReason;
                    return result;
                }

                if (runtime.ParticipantResyncRequestedAtUtc.HasValue &&
                    now < runtime.ParticipantResyncRequestedAtUtc.Value.AddSeconds(
                        SyncConstants.ParticipantResyncCooldownSeconds))
                {
                    result.Status = "busy";
                    result.Reason = ParticipantResyncCooldownReason;
                    return result;
                }

                if (RealtimeSync?.PrepareRoomAction(room, runtime, "resync", userId, now, out dispatch) == true)
                {
                    if (dispatch == null)
                    {
                        result.Status = "busy";
                        result.Reason = ParticipantResyncBusyReason;
                        return result;
                    }
                }
                else
                {
                    ResetForResync(runtime);
                    runtime.ParticipantResyncRequestedUserId = userId;
                }
                runtime.ParticipantResyncRequestedAtUtc = now;
                runtime.RecordDiagnosticEvent(
                    "resync", userId, null, "accepted", null, null, now);
                result.Status = "accepted";
                result.State = runtime.State;
            }

            dispatch?.Invoke();
            if (string.Equals(result.Status, "accepted", StringComparison.Ordinal))
            {
                NotifyRoomWakeRequested();
            }

            return result;
        }

        private void ResetForResync(RoomRuntime runtime)
        {
            // Accept only a batch whose sampling starts after this request. A worker
            // can already have the old device/item pair while waiting for this gate.
            runtime.HandoffRequiresResync = false;
            runtime.MissingSessionSinceUtc = null;
            runtime.ResetToWaiting();
            runtime.ManualCommandObservationFloor = Interlocked.Read(ref _observationSequence);
        }

        public ParticipantStateChangeResult LeaveParticipantResult(string roomId, string userId)
        {
            return SetParticipantJoinedResult(roomId, userId, joined: false);
        }

        public ParticipantStateChangeResult SetParticipantJoinedResult(string roomId, string userId, bool joined)
        {
            ParticipantStateChangeResult result;
            using (var access = TryEnterRoom(roomId))
            {
                if (access == null || !access.Room.HasParticipant(userId))
                {
                    throw new KeyNotFoundException("room participant not found");
                }

                lock (_lock)
                {
                    var room = access.Room;
                    var runtime = access.Runtime;
                    result = new ParticipantStateChangeResult
                    {
                        RoomId = room.Id,
                        UserId = userId,
                        Joined = joined,
                        Changed = room.IsJoined(userId) != joined,
                        PreviousState = runtime.State,
                        ServerId = room.ServerId,
                    };

                    if (!result.Changed)
                    {
                        return result;
                    }

                    if (_store != null)
                    {
                        var joinedUsers = room.JoinedParticipantUserIds.ToList();
                        if (joined)
                        {
                            joinedUsers.Add(userId);
                        }
                        else
                        {
                            joinedUsers.RemoveAll(u => string.Equals(u, userId, StringComparison.OrdinalIgnoreCase));
                        }

                        var candidate = new Room(
                            room.Id,
                            room.ServerId,
                            room.ServerUrl,
                            room.Name,
                            room.AdminUserId,
                            room.PrimaryUserId,
                            room.ParticipantUserIds,
                            joinedUsers,
                            room.CreatedAtUtc,
                            room.CreatorUserId,
                            room.IsSelfService);
                        _store.Update(candidate);
                    }

                    if (!room.SetJoined(userId, joined))
                    {
                        throw new InvalidOperationException("room participant state changed unexpectedly");
                    }

                    runtime.ResetToWaiting();
                }
            }

            if (result.Changed)
            {
                NotifyRoomWakeRequested();
            }

            return result;
        }

        /// <summary>
        /// Manual room action: pause, resume or resync (ported from Python action()).
        /// Pause/resume issue the matching command to every online joined participant;
        /// resync resets the runtime to waiting, allowing a new barrier or
        /// an explicit media handoff to the primary item.
        /// </summary>
        public RoomActionResult Action(
            string roomId,
            string action,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            ICommandIssuer issuer,
            DateTimeOffset now)
        {
            return Action(
                roomId,
                action,
                snapshots,
                issuer,
                now,
                currentServerIdProvider: null,
                snapshotProvider: null);
        }

        /// <summary>
        /// Manual action variant used by the REST service. The initial snapshot
        /// may have been captured before the room gate was acquired; the
        /// provider is therefore called again for each target while the gate is
        /// held, and the current server identity is checked immediately before
        /// any command can be issued.
        /// </summary>
        internal RoomActionResult Action(
            string roomId,
            string action,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            ICommandIssuer issuer,
            DateTimeOffset now,
            Func<string> currentServerIdProvider,
            Func<Room, RoomRuntime, IReadOnlyDictionary<string, SessionSnapshot>> snapshotProvider,
            Func<DateTimeOffset> commandClock = null)
        {
            action = (action ?? string.Empty).ToLowerInvariant();
            if (action != "pause" && action != "resume" && action != "resync")
            {
                throw new ArgumentException($"unknown room action: {action}", nameof(action));
            }

            RoomActionResult result;
            Action dispatch = null;
            bool shouldWake = false;
            using (var access = TryEnterRoom(roomId))
            {
                if (access == null)
                {
                    throw new KeyNotFoundException("room not found");
                }

                var room = access.Room;
                var runtime = access.Runtime;
                string command = action == "pause"
                    ? RemoteCommands.Pause
                    : action == "resume" ? RemoteCommands.Unpause : null;

                if (currentServerIdProvider != null &&
                    !IsSameServer(room.ServerId, currentServerIdProvider()))
                {
                    return new RoomActionResult
                    {
                        RoomId = roomId,
                        State = runtime.State,
                        Command = command,
                        Error = RoomServerUnavailableError,
                    };
                }

                if (RealtimeSync?.PrepareRoomAction(room, runtime, action, null, now, out dispatch) == true)
                {
                    result = new RoomActionResult
                    {
                        RoomId = roomId,
                        State = runtime.State,
                        Command = command,
                        Users = dispatch == null ? Array.Empty<string>() : room.JoinedParticipantUserIds.ToArray(),
                        Error = dispatch == null ? RoomActionConflictError : null,
                    };
                    runtime.RecordDiagnosticEvent("manual_action", null, command, dispatch == null ? "busy" : "pending",
                        null, null, now);
                    shouldWake = true;
                }
                else if (action == "resync")
                {
                    lock (_lock)
                    {
                        if (runtime.State == RoomState.Recovering ||
                            runtime.Barrier != null ||
                            runtime.Handoff != null ||
                            runtime.Pending.Count > 0)
                        {
                            return new RoomActionResult
                            {
                                RoomId = roomId,
                                State = runtime.State,
                                Error = RoomActionConflictError,
                            };
                        }

                        ResetForResync(runtime);
                        runtime.RecordDiagnosticEvent(
                            "resync", null, null, "success", null, null, now);
                        result = new RoomActionResult { RoomId = roomId, State = runtime.State };
                        shouldWake = true;
                    }
                }
                else
                {
                    // A manual pause/resume must never replace an in-flight
                    // synchronization sequence. Perform the complete conflict
                    // check while the room gate is held, before any external
                    // command can be issued or Pending state can be changed.
                    if (runtime.Barrier != null ||
                        runtime.Handoff != null ||
                        HasJoinedParticipantPending(room, runtime))
                    {
                        return new RoomActionResult
                        {
                            RoomId = roomId,
                            State = runtime.State,
                            Command = command,
                            Error = RoomActionConflictError,
                        };
                    }

                    var issued = new List<string>();
                    string operationError = null;
                    var joinedUsers = room.JoinedParticipantUserIds.ToList();
                    foreach (var user in joinedUsers)
                    {
                        if (!room.IsJoined(user))
                        {
                            continue;
                        }

                        var currentSnapshots = snapshotProvider == null
                            ? snapshots
                            : snapshotProvider(room, runtime);
                        if (currentSnapshots == null ||
                            !currentSnapshots.TryGetValue(user, out var snapshot) ||
                            snapshot == null || !snapshot.Online)
                        {
                            continue;
                        }

                        if (!IsCurrentRoom(room) || !room.IsJoined(user) ||
                            (currentServerIdProvider != null &&
                             !IsSameServer(room.ServerId, currentServerIdProvider())))
                        {
                            break;
                        }

                        if (issuer == null)
                        {
                            continue;
                        }

                        var issuedAt = commandClock?.Invoke() ?? now;
                        PlaybackCommandTiming timing = null;
                        string error;
                        bool accepted;
                        if (commandClock != null && issuer is SessionBridgeCommandIssuer bridgeIssuer)
                        {
                            timing = new PlaybackCommandTiming(commandClock);
                            accepted = bridgeIssuer.TryIssue(roomId, room.AdminUserId, user, snapshot, command,
                                positionTicks: null, issuedAt, out error, timing);
                        }
                        else
                        {
                            accepted = issuer.TryIssue(roomId, room.AdminUserId, user, snapshot, command,
                                positionTicks: null, issuedAt, out error);
                        }

                        if (accepted)
                        {
                            issuedAt = timing?.StartedAtUtc ?? issuedAt;
                            lock (_lock)
                            {
                                if (IsCurrentRoom(room) && room.IsJoined(user))
                                {
                                    runtime.Pending[user] = PendingCommand.ForPlayback(
                                        snapshot, user, command, positionTicks: null, issuedAt, isManual: true);
                                    runtime.ManualCommandObservationFloor = Interlocked.Read(ref _observationSequence);
                                    runtime.RecordDiagnosticEvent(
                                        "manual_action", user, command, "pending", null, null, issuedAt);
                                }
                                issued.Add(user);
                            }
                        }
                        else
                        {
                            lock (_lock)
                            {
                                operationError = $"{command} command failed: {error}";
                                runtime.RecordDiagnosticEvent(
                                    "manual_action", user, command, "failed", null, null, now);
                            }
                        }
                    }

                    lock (_lock)
                    {
                        result = new RoomActionResult
                        {
                            RoomId = roomId,
                            State = runtime.State,
                            Command = command,
                            Users = issued,
                            Error = operationError,
                        };
                    }
                }
            }

            dispatch?.Invoke();
            if (shouldWake)
            {
                NotifyRoomWakeRequested();
            }

            return result;
        }

        private void NotifyRoomWakeRequested()
        {
            var handler = RoomWakeRequested;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler();
            }
            catch
            {
                // Wake notifications are best effort and must not fail room mutations.
            }
        }

        private static bool HasJoinedParticipantPending(Room room, RoomRuntime runtime)
        {
            foreach (var userId in room.JoinedParticipantUserIds)
            {
                if (runtime.Pending.ContainsKey(userId))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsSameServer(string roomServerId, string currentServerId)
        {
            return !string.IsNullOrWhiteSpace(roomServerId) &&
                !string.IsNullOrWhiteSpace(currentServerId) &&
                string.Equals(roomServerId, currentServerId, StringComparison.OrdinalIgnoreCase);
        }

        internal sealed class RoomAccess : IDisposable
        {
            private readonly object _gate;
            private bool _disposed;

            internal RoomAccess(object gate, Room room, RoomRuntime runtime)
            {
                _gate = gate;
                Room = room;
                Runtime = runtime;
            }

            internal Room Room { get; }

            internal RoomRuntime Runtime { get; }

            public void Dispose()
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                Monitor.Exit(_gate);
            }
        }
    }
}
