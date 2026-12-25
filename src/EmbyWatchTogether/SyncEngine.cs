using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using MediaBrowser.Model.Logging;

namespace Emby.Plugins.WatchTogether
{
    public sealed class RoomPollResult
    {
        public string RoomId { get; set; }

        public RoomState State { get; set; }

        public bool Eligible { get; set; }

        public string Error { get; set; }
    }

    /// <summary>
    /// Background coordinator. Polls sessions every interval and drives each
    /// room through the waiting/barrier/watching state machine, ported from the
    /// Python reference coordinator's poll_once / barrier / watching logic.
    /// </summary>
    public sealed class SyncEngine : IDisposable
    {
        private const string StoppedPlaybackError = "播放已停止，等待双方重新打开同一视频";
        private const string StoppedPositionConfirmationError = "停止后播放位置相差较大，请使用重新同步确认恢复";
        private const string HandoffHoldRequiresResyncError = "media handoff hold requires explicit resync";
        private const string StoppedPlaybackMessageHeader = "一起观看";
        private const string StoppedPlaybackMessageText = "对方已停止播放，同步已暂停";
        private const string AutomaticResyncMessageHeader = "一起观看";
        private const string AutomaticResyncMessageText = "正在自动重新同步，请稍候";
        private const string BarrierSeekRetryBudgetError = "barrier seek retry budget exhausted";
        private const string WaitingPauseRetryLimitError = "waiting pause retry limit reached";
        private const string MediaHandoffIssuerUnavailableError = "media handoff play item issuer unavailable";
        private const string MediaHandoffPlayItemFailedError = "media handoff play item failed";
        private const string MediaHandoffTimedOutError = "media handoff timed out";
        private const string MediaHandoffInvalidError = "media handoff identity invalid";
        private const string MediaHandoffParticipantChangedError = "media handoff participant changed item";
        private const string ParticipantResyncTimedOutError = "participant resync timed out";
        private const string ParticipantResyncUnavailableError = "participant resync unavailable";
        private const int NotificationTimeoutMs = 3000;
        private const double RoomPollErrorLogIntervalSeconds = 30.0;
        private static readonly TimeSpan ExternalCallTimeout = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);
        private const double AckLatencyEmaAlpha = 0.3;
        private const double MissingSessionDebounceSeconds = 2;
        private const double SnapshotProviderDebounceSeconds = 2;
        private const int MaxConcurrentRoomPolls = 4;

        private readonly RoomManager _roomManager;
        private readonly ISessionSnapshotProvider _snapshotProvider;
        private readonly ICommandIssuer _issuer;
        private readonly IMessageIssuer _messageIssuer;
        private readonly SyncNotificationDispatcher _notifications = new SyncNotificationDispatcher();

        internal System.Threading.Tasks.Task NotificationsIdle => _notifications.WhenIdle;
        private readonly ILogger _logger;
        private readonly Func<string> _serverIdProvider;
        private readonly Func<DateTimeOffset> _clock;
        private double _pollIntervalSeconds;
        private bool _pauseOtherOnPlaybackStop;
        private bool _notifyOtherOnPlaybackStop;
        private bool _notifyOnSyncActions;
        private readonly object _observationOwner = new object();
        private readonly object _snapshotPollLock = new object();
        private readonly object _roomDispatchLock = new object();
        private readonly HashSet<string> _activeRoomPolls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<string> _pendingRoomPolls = new Queue<string>();
        private readonly HashSet<string> _queuedRoomPolls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int _nextRoomIndex;
        private RoomObservation _latestRoomObservation;
        private int _snapshotFailureGeneration;
        private int _snapshotProtectionGeneration;
        private readonly object _lock = new object();
        private readonly object _roomPollLogLock = new object();
        private readonly Dictionary<string, DateTimeOffset> _lastRoomPollErrorAtUtc =
            new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        private DateTimeOffset? _snapshotProviderFailureSinceUtc;
        private DateTimeOffset? _snapshotProviderRecoverySinceUtc;
        private DateTimeOffset? _lastSnapshotProviderErrorAtUtc;
        private bool _snapshotProviderProtectionActive;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly CancellationToken _stopToken;
        private readonly AutoResetEvent _wakeEvent = new AutoResetEvent(false);
        private Thread _thread;
        private volatile bool _stopRequested;
        private bool _disposed;
        private bool _resourcesDisposed;
        private bool _threadExited;
        private bool _cancellationCompleted;
        private bool _cancellationSourceDisposed;
        private readonly List<CancellationTokenSource> _deferredCommandTimeoutDisposals =
            new List<CancellationTokenSource>();

        private readonly Func<string, string> _notificationLanguage;

        public SyncEngine(
            RoomManager roomManager,
            ISessionSnapshotProvider snapshotProvider,
            ICommandIssuer issuer,
            Func<string> serverIdProvider,
            Func<DateTimeOffset> clock = null,
            double pollIntervalSeconds = 1.0,
            bool pauseOtherOnPlaybackStop = true,
            bool notifyOtherOnPlaybackStop = true,
            IMessageIssuer messageIssuer = null,
            ILogManager logManager = null,
            bool notifyOnSyncActions = true,
            Func<string, string> notificationLanguage = null)
        {
            _stopToken = _cts.Token;
            _roomManager = roomManager ?? throw new ArgumentNullException(nameof(roomManager));
            _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
            _issuer = issuer;
            _messageIssuer = messageIssuer;
            _notificationLanguage = notificationLanguage;
            try
            {
                _logger = logManager?.GetLogger("WatchTogether.SyncEngine");
            }
            catch
            {
                _logger = null;
            }

            _serverIdProvider = serverIdProvider ?? (() => string.Empty);
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            var options = new SyncEngineOptions(
                pollIntervalSeconds,
                pauseOtherOnPlaybackStop,
                notifyOtherOnPlaybackStop,
                notifyOnSyncActions);
            _pollIntervalSeconds = options.PollIntervalSeconds;
            _pauseOtherOnPlaybackStop = options.PauseOtherOnPlaybackStop;
            _notifyOtherOnPlaybackStop = options.NotifyOtherOnPlaybackStop;
            _notifyOnSyncActions = options.NotifyOnSyncActions;
            _roomManager.RoomWakeRequested += OnRoomWakeRequested;
        }

        private void OnRoomWakeRequested() => RequestImmediatePoll();

        public void Start()
        {
            lock (_lock)
            {
                if (_disposed || _stopRequested || _thread != null)
                {
                    return;
                }

                _thread = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "watch-together-sync-engine",
                };
                _thread.Start();
                _logger?.Info(
                    $"WatchTogether sync engine started: pollInterval={_pollIntervalSeconds:0.##}s, " +
                    $"pauseOtherOnPlaybackStop={_pauseOtherOnPlaybackStop}, " +
                    $"notifyOtherOnPlaybackStop={_notifyOtherOnPlaybackStop}, " +
                    $"notifyOnSyncActions={_notifyOnSyncActions}");
            }
        }

        /// <summary>
        /// Applies the live synchronization settings and wakes a sleeping loop
        /// so the next poll observes them without waiting for the old interval.
        /// </summary>
        public void UpdateOptions(SyncEngineOptions options)
        {
            if (options == null)
            {
                throw new ArgumentNullException(nameof(options));
            }

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _pollIntervalSeconds = SyncEngineOptions.NormalizePollIntervalSeconds(
                    options.PollIntervalSeconds);
                _pauseOtherOnPlaybackStop = options.PauseOtherOnPlaybackStop;
                _notifyOtherOnPlaybackStop = options.NotifyOtherOnPlaybackStop;
                _notifyOnSyncActions = options.NotifyOnSyncActions;
                SignalWakeLocked();
            }
        }

        public void Stop()
        {
            _roomManager.RoomWakeRequested -= OnRoomWakeRequested;
            _notifications.Stop();
            Thread thread;
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                CancelLocked();
                thread = _thread;
            }

            if (!JoinThread(thread))
            {
                _logger?.Warn("WatchTogether sync engine stop timed out after 10s");
            }
        }

        /// <summary>
        /// Requests one immediate poll. AutoResetEvent coalesces concurrent
        /// requests so a burst of session events cannot create a poll storm.
        /// </summary>
        public void RequestImmediatePoll()
        {
            lock (_lock)
            {
                if (_disposed || _stopRequested)
                {
                    return;
                }

                SignalWakeLocked();
            }
        }

        public IReadOnlyList<RoomPollResult> PollOnce(DateTimeOffset now)
        {
            var results = new List<RoomPollResult>();
            if (_stopRequested) return results;
            var rooms = _roomManager.ListRooms();
            if (rooms.Count == 0) return results;
            var observation = ObserveRooms(rooms, now, _clock());
            foreach (var room in rooms.OrderBy(room => string.Equals(
                room.ServerId, observation.ServerId, StringComparison.OrdinalIgnoreCase)))
            {
                if (_stopRequested) break;
                var result = PollRoom(room.Id, observation, waitForRoom: true);
                if (result != null) results.Add(result);
            }
            return results;
        }

        private void ScheduleRoomPolls()
        {
            if (_roomManager.RoomCount == 0)
            {
                Volatile.Write(ref _latestRoomObservation, null);
                lock (_roomDispatchLock)
                {
                    _pendingRoomPolls.Clear();
                    _queuedRoomPolls.Clear();
                }
                return;
            }

            var rooms = _roomManager.ListRooms();
            if (rooms.Count == 0)
            {
                Volatile.Write(ref _latestRoomObservation, null);
                lock (_roomDispatchLock)
                {
                    _pendingRoomPolls.Clear();
                    _queuedRoomPolls.Clear();
                }
                return;
            }

            var now = _clock();
            Volatile.Write(ref _latestRoomObservation, ObserveRooms(rooms, now, now));
            lock (_roomDispatchLock)
            {
                if (_stopRequested)
                {
                    _pendingRoomPolls.Clear();
                    _queuedRoomPolls.Clear();
                    return;
                }

                int startIndex = _nextRoomIndex % rooms.Count;
                _nextRoomIndex = (startIndex + 1) % rooms.Count;
                for (int i = 0; i < rooms.Count; i++)
                {
                    var roomId = rooms[(startIndex + i) % rooms.Count].Id;
                    if (_activeRoomPolls.Contains(roomId))
                    {
                        continue;
                    }

                    if (_queuedRoomPolls.Add(roomId))
                    {
                        _pendingRoomPolls.Enqueue(roomId);
                    }
                }

                while (!_stopRequested &&
                       _activeRoomPolls.Count < MaxConcurrentRoomPolls &&
                       TryDequeueNextPendingRoomLocked(out var roomId))
                {
                    _activeRoomPolls.Add(roomId);
                    bool queued = false;
                    try
                    {
                        queued = ThreadPool.QueueUserWorkItem(_ => RunScheduledRoom(roomId));
                    }
                    catch
                    {
                        queued = false;
                    }

                    if (!queued)
                    {
                        _activeRoomPolls.Remove(roomId);
                        break;
                    }
                }
            }
        }

        private bool TryDequeueNextPendingRoomLocked(out string roomId)
        {
            while (_pendingRoomPolls.Count > 0)
            {
                var candidate = _pendingRoomPolls.Dequeue();
                _queuedRoomPolls.Remove(candidate);
                if (!_activeRoomPolls.Contains(candidate))
                {
                    roomId = candidate;
                    return true;
                }
            }

            roomId = null;
            return false;
        }

        private void RunScheduledRoom(string roomId)
        {
            string currentRoomId = roomId;
            while (currentRoomId != null)
            {
                bool faulted = true;
                try
                {
                    if (!_stopRequested)
                    {
                        // Workers that are admitted but have not started can pick up a
                        // fresher observation without queuing a second run for the room.
                        var observation = Volatile.Read(ref _latestRoomObservation);
                        if (observation != null) PollRoom(currentRoomId, observation, waitForRoom: false);
                    }

                    faulted = false;
                }
                finally
                {
                    string nextRoomId = null;
                    lock (_roomDispatchLock)
                    {
                        _activeRoomPolls.Remove(currentRoomId);
                        if (_stopRequested)
                        {
                            _pendingRoomPolls.Clear();
                            _queuedRoomPolls.Clear();
                        }
                        else if (!faulted &&
                                 _activeRoomPolls.Count < MaxConcurrentRoomPolls &&
                                 TryDequeueNextPendingRoomLocked(out var candidate))
                        {
                            _activeRoomPolls.Add(candidate);
                            nextRoomId = candidate;
                        }

                        Monitor.PulseAll(_roomDispatchLock);
                    }

                    currentRoomId = nextRoomId;
                }
            }
        }

        private RoomPollResult PollRoom(string roomId, RoomObservation observation, bool waitForRoom)
        {
            var now = observation.ObservedAt;
            try
            {
                if (_stopRequested) return null;
                using (var access = waitForRoom
                    ? _roomManager.TryEnterRoom(roomId)
                    : _roomManager.TryEnterRoomWithoutWaiting(roomId))
                {
                    if (_stopRequested || access == null) return null;
                    var room = access.Room;
                    var runtime = access.Runtime;
                    runtime.UseObservationOwner(_observationOwner);
                    if (runtime.LastObservationSequence >= observation.Sequence ||
                        observation.FailureGeneration != Volatile.Read(ref _snapshotFailureGeneration))
                    {
                        return null;
                    }

                    runtime.LastObservationSequence = observation.Sequence;
                    if (!string.Equals(room.ServerId, observation.ServerId, StringComparison.OrdinalIgnoreCase))
                    {
                        if (runtime.State != RoomState.Unavailable)
                            _logger?.Info($"Room {room.Id}: marked unavailable (server mismatch)");
                        runtime.MarkUnavailable("room server is unavailable");
                        return Result(room, runtime, eligible: false);
                    }

                    if (runtime.LastSnapshotFailureGeneration != observation.FailureGeneration)
                    {
                        // A gap in observations invalidates an active hold even if
                        // the room was busy for the entire provider outage.
                        runtime.LastSnapshotFailureGeneration = observation.FailureGeneration;
                        if (runtime.Handoff?.PrimaryHold != null)
                            FailMediaHandoff(runtime, room, HandoffHoldRequiresResyncError, now);
                    }

                    if (runtime.LastSnapshotProtectionGeneration != observation.ProtectionGeneration ||
                        (observation.ProtectionActive && (observation.Candidates == null || !runtime.SnapshotUnavailable)))
                    {
                        runtime.LastSnapshotProtectionGeneration = observation.ProtectionGeneration;
                        bool wasUnavailable = runtime.SnapshotUnavailable;
                        runtime.EnterSnapshotUnavailableProtection();
                        if (!wasUnavailable)
                            runtime.RecordDiagnosticEvent("snapshot_protection_entered", null, null, "entered", null, null, now);
                    }
                    if (observation.Candidates == null || observation.ProtectionActive)
                        return Result(room, runtime, eligible: false);

                    if (runtime.SnapshotUnavailable)
                    {
                        runtime.RecordDiagnosticEvent("snapshot_protection_recovered", null, null, "recovered", null, null, now);
                        runtime.ExitSnapshotUnavailableProtection();
                    }
                    runtime.ConsumeSnapshotRecoveryError();
                    if (runtime.State == RoomState.Unavailable)
                    {
                        runtime.State = RoomState.Waiting;
                        runtime.Error = null;
                    }

                    // The provider may have collected this batch before an
                    // administrator acted, even though this room gets it later.
                    if (observation.Sequence <= runtime.ManualCommandObservationFloor)
                        return Result(room, runtime, eligible: false);

                    runtime.PollClockStartedAtUtc = observation.ClockStartedAt;
                    try
                    {
                        return ProcessRoom(room, runtime, observation);
                    }
                    finally
                    {
                        runtime.PollClockStartedAtUtc = null;
                    }
                }
            }
            catch (RoomObservationExpiredException)
            {
                return null;
            }
            catch (OperationCanceledException) when (_stopRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                LogRoomPollException(roomId, now, ex);
                return null;
            }
        }

        private RoomPollResult ProcessRoom(Room room, RoomRuntime runtime, RoomObservation observation)
        {
            var candidates = observation.Candidates;
            var options = observation.Options;
            var now = observation.ObservedAt;
            var selection = SessionSelector.SelectWithPreviousDiagnostics(
                candidates,
                room.JoinedParticipantUserIds,
                now,
                SessionSelector.StaleSessionTimeoutSeconds,
                runtime.Previous,
                runtime.State == RoomState.Watching ||
                runtime.State == RoomState.Handoff);
            var snapshots = selection.Selected;
            if (snapshots.Values.Any(snapshot => snapshot?.PlaybackSuperseded == true))
            {
                // Pair decisions need both current playbacks. Manual commands
                // still use a current observation of their own target.
                ObservePending(runtime, room, snapshots, sameItem: false, now, out _, manualOnly: true);
                return Result(room, runtime, eligible: false);
            }

            var eligibility = RoomEligibility.Evaluate(snapshots);
            bool eligible = eligibility.IsEligible;
            // LastActivity is not a playback sequence. Reject only
            // provably older snapshots for the exact bound identity;
            // equal/newer timestamps must retain real user controls.
            if (runtime.State == RoomState.Watching && runtime.Pending.Count == 0 &&
                snapshots.Count == room.JoinedParticipantUserIds.Count &&
                eligible &&
                snapshots.All(pair => pair.Value != null && pair.Value.Online &&
                    runtime.Previous.TryGetValue(pair.Key, out var bound) && bound != null &&
                    HasSameIdentity(bound.SessionId, bound.ItemId, pair.Value)) &&
                snapshots.Any(pair => pair.Value != null &&
                runtime.Previous.TryGetValue(pair.Key, out var prior) && prior != null &&
                HasSameIdentity(prior.SessionId, prior.ItemId, pair.Value) &&
                prior.LastActivityDateUtc != default && pair.Value.LastActivityDateUtc != default &&
                pair.Value.LastActivityDateUtc < prior.LastActivityDateUtc))
            {
                runtime.RecordDiagnosticEvent("snapshot_ignored", null, null,
                    "older_activity", null, null, now);
                return Result(room, runtime, eligible);
            }
            runtime.CommandSnapshots = snapshots;
            runtime.RecordDiagnosticSnapshots(snapshots, now);
            LogMultipleSessionDiagnostics(runtime, room, selection, eligibility, now);
            LogEligibilityFailureIfChanged(
                runtime,
                room,
                snapshots,
                eligibility,
                now);
            bool sameItem = snapshots.Count == 2 &&
                snapshots.Values.All(s => s != null) &&
                snapshots.Values.Select(s => s.ItemId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;

            if (runtime.State == RoomState.Waiting &&
                !string.IsNullOrEmpty(runtime.ParticipantResyncRequestedUserId) &&
                TryProcessParticipantResync(
                    runtime,
                    room,
                    snapshots,
                    eligibility,
                    sameItem,
                    now))
            {
                return Result(room, runtime, eligible);
            }

            ReleaseTransientRecoveryForPrimaryIdentityChange(
                runtime,
                room,
                snapshots,
                now);

            if (runtime.HandoffRequiresResync)
            {
                runtime.Error = HandoffHoldRequiresResyncError;
                return Result(room, runtime, eligible);
            }

            // Once a stop has been observed, only the identity-bound
            // candidate may authorize its late (or early) replacement.
            // Process it before the ordinary Watching handoff path.
            if (TryProcessLatePrimaryItemTransition(
                    runtime,
                    room,
                    snapshots,
                    eligibility,
                    now))
            {
                return Result(room, runtime, eligible);
            }

            bool primaryItemTransition = !runtime.MissingSessionSinceUtc.HasValue &&
                IsPrimaryItemTransition(runtime, room, snapshots, now);
            if ((runtime.State == RoomState.Watching && primaryItemTransition) ||
                runtime.State == RoomState.Handoff)
            {
                if (TryProcessMediaHandoff(
                    runtime,
                    room,
                    snapshots,
                    eligibility,
                    primaryItemTransition,
                    now))
                {
                    return Result(room, runtime, eligible);
                }
            }

            if (TryProcessTransientSessionRecovery(
                runtime,
                room,
                candidates,
                snapshots,
                eligibility,
                now))
            {
                return Result(room, runtime, eligible);
            }

            if (TryGetStoppedUsers(runtime, room, snapshots, now, out var stoppedUsers))
            {
                // SessionSelector omits stopped/offline sessions, so the
                // same stop condition can be observed on every poll until
                // the participant starts again. Apply stop side effects
                // only on the transition into the stopped state.
                bool stopAlreadyHandled = IsStoppedPlaybackWaitingError(runtime.Error);
                if (!stopAlreadyHandled)
                {
                    runtime.StopNotificationOperation = new object();
                    // Confirmed Stop terminates the old playback sequence.
                    // Its pending Unpause/Seek must not suppress the peer Pause.
                    runtime.Pending.Clear();
                    if (options.PauseOtherOnPlaybackStop)
                    {
                        PauseOtherAfterPlaybackStopped(runtime, room, snapshots, stoppedUsers, now);
                    }

                    if (options.NotifyOtherOnPlaybackStop)
                    {
                        NotifyOtherAfterPlaybackStopped(runtime, room, snapshots, stoppedUsers, now);
                    }

                    _logger?.Info(
                        $"Room {room.Id}: playback stopped by {string.Join(",", stoppedUsers)}; " +
                        $"pausedOther={options.PauseOtherOnPlaybackStop}, notifiedOther={options.NotifyOtherOnPlaybackStop}");
                }

                runtime.ResetToWaitingPreservingPrimaryItemTransitionCandidate();
                runtime.ClearPreviousSnapshots();
                runtime.MissingSessionSinceUtc = null;
                runtime.Error = StoppedPlaybackError;
                runtime.StopStartSequence = StoppedPlaybackFilter.LatestStartSequence;
                runtime.RecordDiagnosticEvent(
                    "stop_confirmed", null, RemoteCommands.Stop, "stopped", null, null, now);
                return Result(room, runtime, eligible);
            }

            if (runtime.State == RoomState.Watching &&
                runtime.MissingSessionSinceUtc.HasValue)
            {
                return Result(room, runtime, eligible);
            }

            // Do not immediately restart a stale old-item snapshot after the
            // stop transition. Once both sides are back near the same position,
            // the next poll is allowed to start a fresh barrier.
            if (runtime.State == RoomState.Waiting &&
                (runtime.StopStartSequence.HasValue || IsStoppedPlaybackWaitingError(runtime.Error)))
            {
                if (!eligible)
                    runtime.Error = StoppedPlaybackError;
                if (sameItem && snapshots.Values.Any(s => !s.HasPosition))
                {
                    return Result(room, runtime, eligible);
                }
                bool bothStartedAfterStop = runtime.StopStartSequence.HasValue &&
                    snapshots.Values.All(s => s.PlaybackStartSequence > runtime.StopStartSequence.Value);
                if (sameItem && eligible && (!HasLargePositionGap(snapshots) || bothStartedAfterStop))
                {
                    runtime.Error = null;
                    runtime.StopStartSequence = null;
                }
                else if (sameItem)
                {
                    if (eligible && runtime.Error != StoppedPositionConfirmationError)
                    {
                        runtime.Error = StoppedPositionConfirmationError;
                        var positions = snapshots.Values.Select(s => s.PositionTicks).ToArray();
                        runtime.RecordDriftDiagnosticEvent("stop_resume_confirmation_required",
                            "pending", Math.Abs((double)positions[0] - positions[1]) / SessionSnapshot.TicksPerSecond, now);
                    }
                    return Result(room, runtime, eligible);
                }
            }

            if (sameItem && IsMediaHandoffError(runtime.Error))
            {
                runtime.Error = null;
            }

            // Stop and Start can both arrive between polls on the same device and item.
            // Drop the old comparison and alignment before it can consume an ACK or retry.
            if (sameItem && (runtime.State == RoomState.Watching || runtime.State == RoomState.Barrier) &&
                snapshots.Any(pair => runtime.Previous.TryGetValue(pair.Key, out var previous) &&
                    HasSameIdentity(previous?.SessionId, previous?.ItemId, pair.Value) &&
                    previous.IsDifferentPlayback(pair.Value) && pair.Value.Online))
            {
                // An administrator can already have targeted the new playback
                // between the reopen and this poll. Keep only those live commands.
                var currentManual = runtime.Pending.Where(pair => pair.Value?.IsManual == true &&
                    snapshots.TryGetValue(pair.Key, out var current) && current?.Online == true &&
                    IsCurrentTarget(pair.Key, pair.Value.SessionId, pair.Value.ItemId, current) &&
                    !pair.Value.IsSuperseded(snapshots)).ToArray();
                RecordAutomaticDriftRepairFailure(runtime, now);
                runtime.ResetToWaiting();
                foreach (var pending in currentManual)
                    runtime.Pending[pending.Key] = pending.Value;
                return Result(room, runtime, eligible);
            }

            PruneWaitingPauseRetries(runtime, snapshots);
            bool staleDeferredCommand = DiscardStaleDeferredCommands(
                runtime,
                snapshots,
                sameItem);
            bool pendingFailed = ObservePending(
                runtime,
                room,
                snapshots,
                sameItem,
                now,
                out var stalePendingCommand);
            // Waiting commands are pruned per target; resetting here
            // would renew an unchanged peer's exhausted Pause budget.
            if ((staleDeferredCommand || stalePendingCommand) &&
                runtime.State != RoomState.Waiting)
            {
                // A command captured for a different session or item
                // must never be acknowledged or retried against the
                // current snapshot. Rebuild the barrier from the
                // current identities instead.
                runtime.ResetToWaiting();
            }
            if (!sameItem && runtime.State != RoomState.Waiting &&
                !runtime.MissingSessionSinceUtc.HasValue)
            {
                runtime.ResetToWaiting();
            }

            bool differentVideo = !sameItem && snapshots.Count == 2 &&
                snapshots.Values.All(s => s != null) &&
                snapshots.Values.All(s => !string.IsNullOrEmpty(s.ItemId)) &&
                snapshots.Values.Select(s => s.ItemId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            if (differentVideo && options.NotifyOnSyncActions && !runtime.DifferentVideoNoticeSent)
            {
                runtime.DifferentVideoNoticeSent = true;
                NotifyParticipants(
                    room,
                    snapshots,
                    "双方打开了不同视频，已暂停同步；请打开同一视频",
                    now,
                    includeAll: true,
                    operation: runtime.NotificationOperation,
                    expectedState: RoomState.Waiting,
                    isCurrent: (current, selected) => NotificationPairMatches(snapshots, selected) &&
                        selected.Values.Select(value => value.ItemId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2);
            }
            else if (sameItem)
            {
                runtime.DifferentVideoNoticeSent = false;
            }

            if (differentVideo &&
                !runtime.WaitingPauseRetries.Values.Any(state => state.Exhausted))
            {
                runtime.Error = "两位参与者打开了不同视频，暂不发送同步指令";
            }
            else if (sameItem && runtime.Error == "两位参与者打开了不同视频，暂不发送同步指令")
            {
                runtime.Error = null;
            }

            if (!pendingFailed && runtime.State == RoomState.Waiting &&
                runtime.Pending.Values.Any(pending => pending?.IsManual == true))
            {
                // Even an eligible pair must let current manual commands finish.
                return Result(room, runtime, eligible);
            }

            if (eligible &&
                string.Equals(runtime.Error, WaitingPauseRetryLimitError, StringComparison.Ordinal))
            {
                // Same-item snapshots do not prove that the failure
                // which caused Waiting has recovered (remote control
                // may still be unavailable). Renew the budget only
                // when the complete pair is eligible for a Barrier.
                runtime.ResetToWaiting();
            }

            if (pendingFailed &&
                !(runtime.State == RoomState.Barrier &&
                  runtime.Barrier?.Stage == BarrierStage.Seek) &&
                !string.Equals(runtime.Error, BarrierSeekRetryBudgetError, StringComparison.Ordinal))
            {
                ScheduleBarrierRetry(runtime, room.Id, "playback command was not acknowledged", now);
                _logger?.Warn($"Room {room.Id}: pending playback command not acknowledged; waiting for retry");
                return Result(room, runtime, eligible);
            }

            if (runtime.State == RoomState.Watching)
            {
                if (eligible)
                {
                    runtime.ClearRemoteControlRecovery();
                    WatchingTick(runtime, room, snapshots, now);
                }
                else if (TryHoldRemoteControlRecovery(
                    runtime,
                    room,
                    snapshots,
                    eligibility,
                    now))
                {
                    // Keep the established Watching state and all
                    // previous/pending state intact while a known
                    // short-lived remote-control flap recovers.
                    return Result(room, runtime, eligible);
                }
                else
                {
                    if (runtime.MissingSessionSinceUtc.HasValue)
                    {
                        return Result(room, runtime, eligible);
                    }

                    // A participant may have switched to the next episode or
                    // another item. Do not seek across item boundaries; pause
                    // any active peer(s) once the pair is no longer eligible.
                    // PauseOtherWhenWaiting keeps the solo-player guard.
                    WaitForEligiblePlayback(runtime, room, snapshots, now);
                }
            }
            else if (eligible)
            {
                bool automaticRetry = false;
                if (runtime.State == RoomState.Waiting && runtime.Error != null)
                {
                    bool retryReady = runtime.BarrierRetryAtUtc.HasValue &&
                        now >= runtime.BarrierRetryAtUtc.Value;
                    if (retryReady && sameItem)
                    {
                        runtime.Error = null;
                        runtime.BarrierRetryAtUtc = null;
                        automaticRetry = true;
                    }
                    else
                    {
                        return Result(room, runtime, eligible);
                    }
                }

                if (runtime.State != RoomState.Barrier)
                {
                    StartBarrier(runtime, room, snapshots, now);
                    // When the primary is already paused and the follower joins
                    // in playing state, let the follower seek (if needed) and
                    // advance playback briefly before issuing the initial Pause,
                    // avoiding clients getting stuck on a loading spinner.
                    var primary = snapshots[room.PrimaryUserId];
                    string followerUserId = room.GetOtherJoinedUserId(room.PrimaryUserId);
                    SessionSnapshot follower = null;
                    if (!string.IsNullOrEmpty(followerUserId))
                    {
                        snapshots.TryGetValue(followerUserId, out follower);
                    }
                    if (!automaticRetry && primary.IsPaused && follower != null && !follower.IsPaused)
                    {
                        runtime.Barrier.StartupFollowerPlayingHold = true;
                        if (follower.HasPosition && primary.HasPosition &&
                            Math.Abs(follower.PositionTicks - primary.PositionTicks) <= SyncConstants.SeekToleranceTicks)
                        {
                            runtime.Barrier.StartupObservationStartedAtUtc = now;
                            runtime.Barrier.StartupInitialPositionTicks = follower.PositionTicks;
                        }
                        _logger?.Info($"Room {room.Id}: waiting for initial follower playback progress before pause");
                    }
                }

                if (automaticRetry)
                {
                    NotifyAutomaticBarrierRetry(runtime, room, snapshots, now);
                }

                BarrierTick(runtime, room, snapshots, now);
            }
            else
            {
                // Waiting is also the safe state for a different-item pair:
                // pause active sessions instead of trying to seek one item to
                // the other. The helper avoids interrupting a solo player.
                WaitForEligiblePlayback(runtime, room, snapshots, now);
            }

            return Result(room, runtime, eligible);
        }

        public void Dispose()
        {
            _roomManager.RoomWakeRequested -= OnRoomWakeRequested;
            _notifications.Stop();
            Thread thread;
            lock (_lock)
            {
                if (_resourcesDisposed)
                {
                    return;
                }

                _disposed = true;
                CancelLocked();
                thread = _thread;
            }

            if (!JoinThread(thread))
            {
                _logger?.Warn("WatchTogether sync engine dispose timed out after 10s");
                return;
            }

            DisposeResources();
        }

        private void Loop()
        {
            var token = _stopToken;
            var waitHandles = new WaitHandle[] { token.WaitHandle, _wakeEvent };
            try
            {
                while (!_stopRequested)
                {
                    try
                    {
                        ScheduleRoomPolls();
                    }
                    catch
                    {
                        // Polling must never kill the background thread. Room
                        // failures are isolated and logged by PollOnce; this
                        // guard remains for failures outside a room context.
                    }

                    try
                    {
                        int timeoutMs = _roomManager.RoomCount == 0
                            ? Timeout.Infinite
                            : GetPollTimeoutMilliseconds();
                        WaitHandle.WaitAny(waitHandles, timeoutMs);
                    }
                    catch
                    {
                        return;
                    }
                }
            }
            finally
            {
                lock (_roomDispatchLock)
                {
                    _pendingRoomPolls.Clear();
                    _queuedRoomPolls.Clear();
                    while (_activeRoomPolls.Count > 0) Monitor.Wait(_roomDispatchLock);
                }
                bool disposeResources;
                lock (_lock)
                {
                    _threadExited = true;
                    disposeResources = _disposed && !_resourcesDisposed;
                    if (disposeResources)
                    {
                        _resourcesDisposed = true;
                    }
                }

                if (disposeResources)
                {
                    DisposeWaitHandles();
                }
            }
        }

        private int GetPollTimeoutMilliseconds()
        {
            double pollIntervalSeconds;
            lock (_lock)
            {
                pollIntervalSeconds = _pollIntervalSeconds;
            }

            var milliseconds = pollIntervalSeconds * 1000.0;
            if (milliseconds >= int.MaxValue)
            {
                return int.MaxValue;
            }

            return Math.Max(1, (int)Math.Ceiling(milliseconds));
        }

        private bool JoinThread(Thread thread)
        {
            if (thread == null)
            {
                return true;
            }

            if (thread == Thread.CurrentThread)
            {
                return false;
            }

            try
            {
                return thread.Join(StopTimeout);
            }
            catch
            {
                // A stopping/disposal path must not surface thread races.
                return false;
            }
        }

        private void CancelLocked()
        {
            if (!_stopRequested)
            {
                _stopRequested = true;
                lock (_roomDispatchLock)
                {
                    _pendingRoomPolls.Clear();
                    _queuedRoomPolls.Clear();
                    Monitor.PulseAll(_roomDispatchLock);
                }
                // Transport callbacks can block or throw. Publish shutdown
                // immediately, but never run those callbacks on this caller
                // or under the engine lock. Repeated shutdown queues no work.
                System.Threading.Tasks.Task.Run(() =>
                {
                    try { _cts.Cancel(); }
                    catch { /* Shutdown cancellation is best effort. */ }
                    finally
                    {
                        lock (_lock)
                        {
                            _cancellationCompleted = true;
                            foreach (var timeout in _deferredCommandTimeoutDisposals)
                            {
                                timeout.Dispose();
                            }
                            _deferredCommandTimeoutDisposals.Clear();
                            DisposeCancellationSourceLocked();
                        }
                    }
                });
            }

            SignalWakeLocked();
        }

        private void SignalWakeLocked()
        {
            try
            {
                _wakeEvent.Set();
            }
            catch (ObjectDisposedException)
            {
                // A completed disposal must not escape into an event callback.
            }
        }

        private SyncEngineOptions GetOptionsSnapshot()
        {
            lock (_lock)
            {
                return new SyncEngineOptions(
                    _pollIntervalSeconds,
                    _pauseOtherOnPlaybackStop,
                    _notifyOtherOnPlaybackStop,
                    _notifyOnSyncActions);
            }
        }

        private void DisposeResources()
        {
            lock (_lock)
            {
                if (_resourcesDisposed || (_thread != null && !_threadExited))
                {
                    return;
                }

                _resourcesDisposed = true;
            }

            DisposeWaitHandles();
        }

        private void DisposeWaitHandles()
        {
            try
            {
                _wakeEvent.Dispose();
            }
            catch
            {
                // Dispose is best effort after the thread has exited.
            }

            lock (_lock)
            {
                DisposeCancellationSourceLocked();
            }
        }

        private void DisposeCancellationSourceLocked()
        {
            if (_resourcesDisposed && _cancellationCompleted && !_cancellationSourceDisposed)
            {
                _cancellationSourceDisposed = true;
                _cts.Dispose();
            }
        }

        private void ThrowIfStopping()
        {
            if (_stopRequested) throw new OperationCanceledException(_stopToken);
        }

        private void DisposeCommandTimeout(CancellationTokenSource timeout)
        {
            lock (_lock)
            {
                // Disposing a linked registration can wait for a cancellation
                // callback that needs the room gate currently held by this poll.
                // Serialize ordinary cleanup against cancellation startup; once
                // stopping, the one cancellation worker owns unfinished cleanup.
                if (_stopRequested && !_cancellationCompleted)
                {
                    _deferredCommandTimeoutDisposals.Add(timeout);
                    return;
                }

                timeout.Dispose();
            }
        }

        private void LogRoomPollException(string roomId, DateTimeOffset now, Exception exception)
        {
            string key = roomId ?? "<unknown>";
            bool shouldLog;
            lock (_roomPollLogLock)
            {
                if (!_lastRoomPollErrorAtUtc.TryGetValue(key, out var lastLoggedAt) ||
                    (now - lastLoggedAt).TotalSeconds >= RoomPollErrorLogIntervalSeconds)
                {
                    _lastRoomPollErrorAtUtc[key] = now;
                    shouldLog = true;
                }
                else
                {
                    shouldLog = false;
                }
            }

            if (shouldLog)
            {
                _logger?.Warn(
                    $"Room {key}: poll failed; exceptionType={exception?.GetType().Name ?? "unknown"}, " +
                    $"failureDetailPresent={HasFailureDetail(exception?.Message)}");
            }
        }

        private RoomObservation ObserveRooms(IReadOnlyList<Room> rooms, DateTimeOffset now, DateTimeOffset clockStartedAt)
        {
            lock (_snapshotPollLock)
            {
                long sequence = _roomManager.BeginObservation();
                var options = GetOptionsSnapshot();
                string serverId = _serverIdProvider();
                IReadOnlyList<SessionSnapshot> candidates = null;
                if (!_stopRequested && rooms.Any(room =>
                    string.Equals(room.ServerId, serverId, StringComparison.OrdinalIgnoreCase)))
                {
                    try
                    {
                        IReadOnlyList<SessionSnapshot> rawSnapshots;
                        if (!_snapshotProviderProtectionActive &&
                            _snapshotProvider is SessionBridgeSnapshotProvider bridgeProvider)
                        {
                            rawSnapshots = bridgeProvider.GetSessionSnapshots(CollectJoinedUserIds(rooms, serverId));
                        }
                        else
                        {
                            rawSnapshots = _snapshotProvider.GetSessionSnapshots();
                        }

                        candidates = rawSnapshots == null
                            ? Array.Empty<SessionSnapshot>()
                            : rawSnapshots as SessionSnapshot[] ?? rawSnapshots.ToArray();
                        HandleSnapshotProviderSuccess(now);
                    }
                    catch (Exception ex)
                    {
                        candidates = null;
                        if (!_stopRequested) HandleSnapshotProviderFailure(now, ex);
                    }
                }
                return new RoomObservation(sequence, now, clockStartedAt, options, serverId,
                    candidates, _snapshotFailureGeneration, _snapshotProtectionGeneration, _snapshotProviderProtectionActive);
            }
        }

        private static HashSet<string> CollectJoinedUserIds(IReadOnlyList<Room> rooms, string serverId)
        {
            var userIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rooms.Count; i++)
            {
                var room = rooms[i];
                if (room == null || !string.Equals(room.ServerId, serverId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var joined = room.JoinedParticipantUserIds;
                if (joined == null)
                {
                    continue;
                }

                for (int j = 0; j < joined.Count; j++)
                {
                    var userId = joined[j];
                    if (!string.IsNullOrWhiteSpace(userId))
                    {
                        userIds.Add(userId);
                    }
                }
            }

            return userIds;
        }

        private void HandleSnapshotProviderFailure(DateTimeOffset now, Exception exception)
        {
            if (!_snapshotProviderFailureSinceUtc.HasValue)
            {
                _snapshotProviderFailureSinceUtc = now;
                _snapshotProviderRecoverySinceUtc = null;
                Interlocked.Increment(ref _snapshotFailureGeneration);
            }

            if (!_lastSnapshotProviderErrorAtUtc.HasValue ||
                (now - _lastSnapshotProviderErrorAtUtc.Value).TotalSeconds >= RoomPollErrorLogIntervalSeconds)
            {
                _lastSnapshotProviderErrorAtUtc = now;
                _logger?.Warn(
                    $"Session snapshot provider failed; exceptionType={exception?.GetType().Name ?? "unknown"}, " +
                    $"failureDetailPresent={HasFailureDetail(exception?.Message)}");
            }

            if (!_snapshotProviderProtectionActive &&
                (now - _snapshotProviderFailureSinceUtc.Value).TotalSeconds >= SnapshotProviderDebounceSeconds)
            {
                _snapshotProviderProtectionActive = true;
                _snapshotProtectionGeneration++;
                _logger?.Warn("Session snapshot provider protection entered");
            }
        }

        private void HandleSnapshotProviderSuccess(DateTimeOffset now)
        {
            _snapshotProviderFailureSinceUtc = null;
            if (!_snapshotProviderProtectionActive) return;

            if (!_snapshotProviderRecoverySinceUtc.HasValue)
                _snapshotProviderRecoverySinceUtc = now;
            if ((now - _snapshotProviderRecoverySinceUtc.Value).TotalSeconds < SnapshotProviderDebounceSeconds)
                return;

            _snapshotProviderProtectionActive = false;
            _snapshotProviderRecoverySinceUtc = null;
            _logger?.Info("Session snapshot provider protection cleared");
        }

        private sealed class RoomObservationExpiredException : OperationCanceledException
        {
        }

        private sealed class RoomObservation
        {
            internal RoomObservation(long sequence, DateTimeOffset observedAt, DateTimeOffset clockStartedAt,
                SyncEngineOptions options, string serverId, IReadOnlyList<SessionSnapshot> candidates,
                int failureGeneration, int protectionGeneration, bool protectionActive)
            {
                Sequence = sequence;
                ObservedAt = observedAt;
                ClockStartedAt = clockStartedAt;
                Options = options;
                ServerId = serverId;
                Candidates = candidates;
                FailureGeneration = failureGeneration;
                ProtectionGeneration = protectionGeneration;
                ProtectionActive = protectionActive;
            }

            internal long Sequence { get; }
            internal DateTimeOffset ObservedAt { get; }
            internal DateTimeOffset ClockStartedAt { get; }
            internal SyncEngineOptions Options { get; }
            internal string ServerId { get; }
            internal IReadOnlyList<SessionSnapshot> Candidates { get; }
            internal int FailureGeneration { get; }
            internal int ProtectionGeneration { get; }
            internal bool ProtectionActive { get; }
        }

        private static bool IsPrimaryItemTransition(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            if (runtime == null || room == null || snapshots == null ||
                (runtime.State != RoomState.Watching && runtime.State != RoomState.Recovering) ||
                room.JoinedParticipantUserIds == null || room.JoinedParticipantUserIds.Count != 2 ||
                (runtime.MissingSessionSinceUtc.HasValue &&
                 (now - runtime.MissingSessionSinceUtc.Value).TotalSeconds >
                     SyncConstants.PrimaryItemTransitionGraceSeconds) ||
                !snapshots.TryGetValue(room.PrimaryUserId, out var current) ||
                current == null || !current.Online || !current.SupportsRemoteControl ||
                string.IsNullOrEmpty(current.ItemId) ||
                !runtime.Previous.TryGetValue(room.PrimaryUserId, out var previous) ||
                previous == null || !previous.WasOnlineWhenObserved || string.IsNullOrEmpty(previous.ItemId) ||
                (previous.PlaybackTerminated && !current.HasExplicitPlaybackStart))
            {
                return false;
            }

            if (previous.PlaybackTerminated)
            {
                // A Stop/Start can finish between polls. The historical primary
                // observation is evidence, but the follower must still be the
                // original live playback, just as in the delayed candidate path.
                string participantId = room.GetOtherJoinedUserId(room.PrimaryUserId);
                if (string.IsNullOrEmpty(participantId) ||
                    !runtime.Previous.TryGetValue(participantId, out var previousParticipant) ||
                    previousParticipant == null || !previousParticipant.Online ||
                    !snapshots.TryGetValue(participantId, out var participant) ||
                    !string.Equals(previousParticipant.ItemId, previous.ItemId, StringComparison.OrdinalIgnoreCase) ||
                    !CanRetainPrimaryTransitionParticipant(participant, participantId,
                        previousParticipant.SessionId, previousParticipant.ItemId, previousParticipant.RunTimeTicks))
                    return false;
            }

            return string.Equals(current.UserId, room.PrimaryUserId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(previous.UserId, room.PrimaryUserId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(previous.ItemId, current.ItemId, StringComparison.OrdinalIgnoreCase);
        }

        private static void ReleaseTransientRecoveryForPrimaryIdentityChange(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            if (runtime?.State != RoomState.Recovering ||
                runtime.Recovery == null ||
                room?.JoinedParticipantUserIds == null ||
                !runtime.Recovery.Participants.TryGetValue(room.PrimaryUserId, out var expected))
            {
                return;
            }

            SessionSnapshot current = null;
            bool primaryIdentityValid =
                snapshots != null &&
                snapshots.TryGetValue(room.PrimaryUserId, out current) &&
                current != null &&
                current.Online &&
                !current.Stopped &&
                string.Equals(current.UserId, room.PrimaryUserId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(current.SessionId, expected.ExpectedSessionId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(current.ItemId, expected.ExpectedItemId, StringComparison.OrdinalIgnoreCase);
            if (primaryIdentityValid &&
                !runtime.Recovery.MissingUserIds.Contains(
                    room.PrimaryUserId,
                    StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            string eventType = "recovery_session_changed";
            if (current != null &&
                current.Online &&
                !current.Stopped &&
                string.Equals(current.UserId, room.PrimaryUserId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(current.SessionId, expected.ExpectedSessionId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(current.ItemId, expected.ExpectedItemId, StringComparison.OrdinalIgnoreCase))
            {
                eventType = "recovery_item_changed";
            }

            runtime.RecordDiagnosticEvent(
                eventType,
                room.PrimaryUserId,
                null,
                "changed",
                null,
                null,
                now);
            runtime.ClearTransientSessionRecovery();
            runtime.State = RoomState.Watching;
            runtime.MissingSessionSinceUtc = null;
        }

        private bool TryProcessLatePrimaryItemTransition(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            RoomEligibilityEvaluation eligibility,
            DateTimeOffset now)
        {
            var candidate = runtime?.PrimaryItemTransitionCandidate;
            if (candidate == null)
            {
                return false;
            }

            if (room == null || room.JoinedParticipantUserIds == null ||
                room.JoinedParticipantUserIds.Count != 2 ||
                runtime.State != RoomState.Watching &&
                !(runtime.State == RoomState.Waiting &&
                  IsStoppedPlaybackWaitingError(runtime.Error)))
            {
                runtime.RecordDiagnosticEvent("primary_transition_invalidated", null, null, "changed", null, null, now);
                runtime.ClearPrimaryItemTransitionCandidate();
                return false;
            }

            if (now < candidate.StartedAtUtc ||
                (now - candidate.StartedAtUtc).TotalSeconds >=
                SyncConstants.PrimaryItemTransitionRecoveryGraceSeconds)
            {
                runtime.RecordDiagnosticEvent("primary_transition_expired", null, null, "expired", null, null, now);
                runtime.ClearPrimaryItemTransitionCandidate();
                return false;
            }

            string participantUserId = room.GetOtherJoinedUserId(room.PrimaryUserId);
            if (!string.Equals(candidate.PrimaryUserId, room.PrimaryUserId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(candidate.ParticipantUserId, participantUserId, StringComparison.OrdinalIgnoreCase))
            {
                runtime.RecordDiagnosticEvent("primary_transition_invalidated", null, null, "changed", null, null, now);
                runtime.ClearPrimaryItemTransitionCandidate();
                return false;
            }

            if (candidate.ParticipantTermination?.IsStopped == true ||
                candidate.ParticipantTermination?.IsSuperseded == true ||
                !snapshots.TryGetValue(candidate.ParticipantUserId, out var participant) ||
                !CanRetainPrimaryTransitionParticipant(participant, candidate.ParticipantUserId,
                    candidate.ParticipantSessionId, candidate.SourceItemId, candidate.ParticipantRunTimeTicks))
            {
                // Retention requires a current bound playback observation.
                // Cached capabilities permit waiting, never sending while raw=false.
                runtime.RecordDiagnosticEvent("primary_transition_invalidated", null, null, "changed", null, null, now);
                runtime.ClearPrimaryItemTransitionCandidate();
                return false;
            }

            bool stoppedWaiting = runtime.State == RoomState.Waiting &&
                IsStoppedPlaybackWaitingError(runtime.Error);
            if (!snapshots.TryGetValue(room.PrimaryUserId, out var primary) ||
                primary == null || !primary.Online || primary.Stopped ||
                !string.Equals(primary.UserId, candidate.PrimaryUserId, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(primary.SessionId) ||
                string.IsNullOrEmpty(primary.ItemId) || !primary.HasExplicitPlaybackStart)
            {
                // Watching must still pass through the two-second stop debounce.
                // After confirmation, avoid generic Waiting resets/error changes.
                if (!participant.SupportsRemoteControl) RecordPrimaryTransitionControlWait(runtime, candidate, now);
                return stoppedWaiting;
            }

            if (string.IsNullOrEmpty(candidate.SourceItemId) ||
                string.Equals(primary.ItemId, candidate.SourceItemId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(participant.ItemId, primary.ItemId, StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(primary.ItemId, candidate.SourceItemId, StringComparison.OrdinalIgnoreCase))
                {
                    runtime.RecordDiagnosticEvent("primary_transition_invalidated", null, null, "source_resumed", null, null, now);
                    runtime.ClearPrimaryItemTransitionCandidate();
                }
                return false;
            }

            if (!HasEffectivePlaybackControl(primary))
            {
                runtime.RecordDiagnosticEvent("primary_transition_invalidated", null, null, "changed", null, null, now);
                runtime.ClearPrimaryItemTransitionCandidate();
                return false;
            }
            if (!primary.SupportsRemoteControl || !participant.SupportsRemoteControl)
            {
                RecordPrimaryTransitionControlWait(runtime, candidate, now);
                return stoppedWaiting;
            }

            runtime.RecordDiagnosticEvent(
                "primary_item_changed", room.PrimaryUserId, RemoteCommands.PlayItem,
                "recovered", null, null, now);
            StartMediaHandoff(
                runtime,
                room,
                primary,
                participant,
                now,
                candidate.SourceItemId,
                isParticipantResync: false);
            return TryProcessMediaHandoff(
                runtime,
                room,
                snapshots,
                eligibility,
                primaryItemTransition: false,
                now);
        }

        private static void RecordPrimaryTransitionControlWait(RoomRuntime runtime, PrimaryItemTransitionCandidate candidate, DateTimeOffset now)
        {
            if (candidate.ControlWaitReported) return;
            candidate.ControlWaitReported = true;
            runtime.RecordDiagnosticEvent("primary_transition_waiting", null, null, "pending", null, null, now);
        }

        private static bool HasCompatiblePlaybackCommands(SessionCapabilityReport capabilities)
        {
            // Theater advertises GeneralCommands, not Pause/Unpause/Seek. Use the
            // dispatcher's playback support rule, retaining the effective-control
            // evidence gate. Callers still enforce raw control before any send.
            return capabilities?.SupportsRemoteControl == true &&
                SessionBridgeCommandIssuer.IsCommandSupported(capabilities, RemoteCommands.Pause) &&
                SessionBridgeCommandIssuer.IsCommandSupported(capabilities, RemoteCommands.Unpause) &&
                SessionBridgeCommandIssuer.IsCommandSupported(capabilities, RemoteCommands.Seek);
        }

        private static bool HasEffectivePlaybackControl(SessionSnapshot snapshot)
        {
            return snapshot != null && snapshot.Online && !snapshot.Stopped &&
                HasCompatiblePlaybackCommands(snapshot.Capabilities) &&
                snapshot.RunTimeTicks > 0 &&
                snapshot.HasNormalPlaybackRate;
        }

        private static bool CanRetainPrimaryTransitionParticipant(
            SessionSnapshot snapshot, string userId, string sessionId, string sourceItemId, long runtimeTicks)
        {
            return HasEffectivePlaybackControl(snapshot) &&
                string.Equals(snapshot.UserId, userId, StringComparison.OrdinalIgnoreCase) &&
                HasSameIdentity(sessionId, sourceItemId, snapshot) &&
                snapshot.HasCompatibleRuntimeWith(runtimeTicks);
        }

        private bool TryProcessTransientSessionRecovery(
            RoomRuntime runtime,
            Room room,
            IReadOnlyList<SessionSnapshot> candidates,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            RoomEligibilityEvaluation eligibility,
            DateTimeOffset now)
        {
            if (runtime == null || room == null || snapshots == null)
            {
                return false;
            }

            if (runtime.State == RoomState.Recovering)
            {
                return ContinueTransientSessionRecovery(
                    runtime, room, candidates, snapshots, eligibility, now);
            }

            if (runtime.State != RoomState.Watching ||
                runtime.Recovery != null ||
                runtime.Barrier != null ||
                runtime.Handoff != null ||
                runtime.Pending.Count != 0 ||
                room.JoinedParticipantUserIds == null ||
                room.JoinedParticipantUserIds.Count != 2 ||
                runtime.Previous.Count != room.JoinedParticipantUserIds.Count ||
                string.IsNullOrEmpty(runtime.SyncItemId))
            {
                return false;
            }

            var missingUserIds = room.JoinedParticipantUserIds
                .Where(userId => !snapshots.ContainsKey(userId))
                .ToList();
            if (missingUserIds.Count == 0)
            {
                return false;
            }

            // Primary disappearance remains owned by the beta stop debounce
            // and late-primary handoff candidate. Recovery is only for a
            // temporarily missing non-primary participant.
            if (missingUserIds.Contains(room.PrimaryUserId, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            // SessionSelector intentionally omits stopped and offline records.
            // A missing selected session is a transient disappearance only when
            // the raw provider result contains no record for that user at all.
            // This preserves the existing explicit-Stop debounce and avoids
            // treating selector ambiguity or an offline record as recovery.
            if (missingUserIds.Any(userId => HasRawCandidateForUser(candidates, userId)))
            {
                return false;
            }

            foreach (var userId in room.JoinedParticipantUserIds)
            {
                if (missingUserIds.Contains(userId, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!snapshots.TryGetValue(userId, out var current) ||
                    current == null ||
                    !runtime.Previous.TryGetValue(userId, out var previous) ||
                    previous == null ||
                    !HasSameIdentity(previous.SessionId, previous.ItemId, current) ||
                    !string.Equals(current.ItemId, runtime.SyncItemId, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            runtime.BeginTransientSessionRecovery(now, missingUserIds, runtime.Previous);
            if (runtime.Recovery == null ||
                runtime.Recovery.MissingUserIds.Count != missingUserIds.Count ||
                runtime.Recovery.Participants.Count != runtime.Previous.Count)
            {
                runtime.ClearTransientSessionRecovery();
                return false;
            }

            runtime.State = RoomState.Recovering;
            runtime.Error = null;
            runtime.MissingSessionSinceUtc = null;
            runtime.RecordDiagnosticEvent(
                "recovery_started",
                runtime.Recovery.MissingUserId,
                null,
                "entered",
                runtime.Recovery.LastKnownPositionTicks,
                null,
                now);
            _logger?.Info(
                $"Room {room.Id}: transient session recovery started; " +
                $"missing={string.Join(",", missingUserIds)}");
            return true;
        }

        private bool ContinueTransientSessionRecovery(
            RoomRuntime runtime,
            Room room,
            IReadOnlyList<SessionSnapshot> candidates,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            RoomEligibilityEvaluation eligibility,
            DateTimeOffset now)
        {
            var recovery = runtime.Recovery;
            if (recovery == null || recovery.Participants.Count == 0)
            {
                runtime.ResetToWaiting();
                return true;
            }

            if ((now - recovery.StartedAtUtc).TotalSeconds >=
                SyncConstants.TransientRecoveryTimeoutSeconds)
            {
                return FailTransientSessionRecovery(
                    runtime,
                    room,
                    snapshots,
                    "recovery_timed_out",
                    null,
                    now);
            }

            foreach (var expected in recovery.Participants.Values)
            {
                var userCandidates = CandidatesForUser(candidates, expected.UserId);
                if (userCandidates.Any(candidate =>
                    candidate.Stopped &&
                    string.Equals(candidate.SessionId, expected.ExpectedSessionId, StringComparison.OrdinalIgnoreCase)))
                {
                    // Let the established Stop debounce handle an explicit
                    // stopped snapshot. Recovery must not turn Stop into a
                    // successful reconnect.
                    runtime.ClearTransientSessionRecovery();
                    runtime.State = RoomState.Watching;
                    runtime.MissingSessionSinceUtc = null;
                    return false;
                }

                if (userCandidates.Any(candidate =>
                    candidate.Online &&
                    !string.Equals(candidate.SessionId, expected.ExpectedSessionId, StringComparison.OrdinalIgnoreCase)))
                {
                    return FailTransientSessionRecovery(
                        runtime,
                        room,
                        snapshots,
                        "recovery_session_changed",
                        expected.UserId,
                        now);
                }

                if (userCandidates.Any(candidate =>
                    candidate.Online &&
                    string.Equals(candidate.SessionId, expected.ExpectedSessionId, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(candidate.ItemId, expected.ExpectedItemId, StringComparison.OrdinalIgnoreCase)))
                {
                    return FailTransientSessionRecovery(
                        runtime,
                        room,
                        snapshots,
                        "recovery_item_changed",
                        expected.UserId,
                        now);
                }
            }

            foreach (var expected in recovery.Participants.Values)
            {
                if (!snapshots.TryGetValue(expected.UserId, out var current) || current == null)
                {
                    return true;
                }

                if (!string.Equals(current.UserId, expected.UserId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(current.SessionId, expected.ExpectedSessionId, StringComparison.OrdinalIgnoreCase))
                {
                    return FailTransientSessionRecovery(
                        runtime,
                        room,
                        snapshots,
                        "recovery_session_changed",
                        expected.UserId,
                        now);
                }

                if (!string.Equals(current.ItemId, expected.ExpectedItemId, StringComparison.OrdinalIgnoreCase))
                {
                    return FailTransientSessionRecovery(
                        runtime,
                        room,
                        snapshots,
                        "recovery_item_changed",
                        expected.UserId,
                        now);
                }
            }

            if (!IsTransientRecoveryPlaybackIdentityValid(recovery, snapshots) ||
                eligibility == null ||
                !eligibility.IsEligible)
            {
                return true;
            }

            runtime.RecordDiagnosticEvent(
                "recovery_confirmed",
                recovery.MissingUserId,
                null,
                "confirmed",
                recovery.LastKnownPositionTicks,
                null,
                now);
            runtime.ClearTransientSessionRecovery();
            runtime.MissingSessionSinceUtc = null;
            runtime.Error = null;
            runtime.State = RoomState.Barrier;
            StartBarrier(runtime, room, snapshots, now);
            BarrierTick(runtime, room, snapshots, now);
            return true;
        }

        private bool FailTransientSessionRecovery(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            string eventType,
            string userId,
            DateTimeOffset now)
        {
            runtime.RecordDiagnosticEvent(eventType, userId, null, "changed", null, null, now);
            runtime.ClearTransientSessionRecovery();
            runtime.MissingSessionSinceUtc = null;
            runtime.ResetToWaiting();
            PauseOtherWhenWaiting(runtime, room, snapshots, now);
            return true;
        }

        private static bool IsTransientRecoveryPlaybackIdentityValid(
            TransientSessionRecoveryState recovery,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots)
        {
            foreach (var expected in recovery.Participants.Values)
            {
                if (!snapshots.TryGetValue(expected.UserId, out var current) ||
                    current == null ||
                    !current.Online ||
                    current.Stopped ||
                    current.RunTimeTicks <= 0 ||
                    !current.HasNormalPlaybackRate)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool HasRawCandidateForUser(
            IReadOnlyList<SessionSnapshot> candidates,
            string userId)
        {
            return CandidatesForUser(candidates, userId).Count != 0;
        }

        private static List<SessionSnapshot> CandidatesForUser(
            IReadOnlyList<SessionSnapshot> candidates,
            string userId)
        {
            return (candidates ?? Array.Empty<SessionSnapshot>())
                .Where(candidate => candidate != null &&
                    string.Equals(candidate.UserId, userId, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        private bool TryProcessParticipantResync(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            RoomEligibilityEvaluation eligibility,
            bool sameItem,
            DateTimeOffset now)
        {
            if (runtime == null || room == null || snapshots == null ||
                string.IsNullOrEmpty(runtime.ParticipantResyncRequestedUserId))
            {
                return false;
            }

            if (!runtime.ParticipantResyncRequestedAtUtc.HasValue ||
                (now - runtime.ParticipantResyncRequestedAtUtc.Value).TotalSeconds >=
                    SyncConstants.MediaHandoffTimeoutSeconds)
            {
                FailParticipantResync(runtime, room, ParticipantResyncTimedOutError, now);
                return true;
            }

            string participantUserId = room.GetOtherJoinedUserId(room.PrimaryUserId);
            if (string.IsNullOrEmpty(participantUserId))
            {
                FailParticipantResync(runtime, room, ParticipantResyncUnavailableError, now);
                return true;
            }

            if (!snapshots.TryGetValue(room.PrimaryUserId, out var primary) ||
                primary == null || !primary.Online ||
                !string.Equals(primary.UserId, room.PrimaryUserId, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(primary.ItemId))
            {
                return true;
            }

            if (!snapshots.TryGetValue(participantUserId, out var participant) ||
                participant == null || !participant.Online ||
                !string.Equals(participant.UserId, participantUserId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(participant.ItemId, primary.ItemId, StringComparison.OrdinalIgnoreCase))
            {
                if (!sameItem || eligibility == null || !eligibility.IsEligible)
                {
                    return true;
                }

                runtime.ParticipantResyncRequestedUserId = null;
                runtime.RecordDiagnosticEvent(
                    "resync_barrier_started", participantUserId, RemoteCommands.PlayItem,
                    "started", null, null, now);
                StartBarrier(runtime, room, snapshots, now);
                BarrierTick(runtime, room, snapshots, now);
                return true;
            }

            runtime.ParticipantResyncRequestedUserId = null;
            StartMediaHandoff(
                runtime,
                room,
                primary,
                participant,
                now,
                participant.ItemId,
                isParticipantResync: true);
            return TryProcessMediaHandoff(
                runtime,
                room,
                snapshots,
                eligibility,
                primaryItemTransition: false,
                now);
        }

        private bool TryProcessMediaHandoff(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            RoomEligibilityEvaluation eligibility,
            bool primaryItemTransition,
            DateTimeOffset now)
        {
            if (runtime.State == RoomState.Watching)
            {
                if (!primaryItemTransition ||
                    !snapshots.TryGetValue(room.PrimaryUserId, out var primary) ||
                    primary == null || string.IsNullOrEmpty(primary.ItemId))
                {
                    return false;
                }

                string participantUserId = room.GetOtherJoinedUserId(room.PrimaryUserId);
                if (string.IsNullOrEmpty(participantUserId))
                {
                    FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                    return true;
                }

                snapshots.TryGetValue(participantUserId, out var participant);
                if (participant != null && !participant.SupportsRemoteControl &&
                    (!runtime.Previous.TryGetValue(participantUserId, out var boundParticipant) ||
                     boundParticipant == null || !boundParticipant.SupportsRemoteControl ||
                     !CanRetainPrimaryTransitionParticipant(participant, participantUserId,
                         boundParticipant.SessionId, boundParticipant.ItemId, boundParticipant.RunTimeTicks)))
                {
                    FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                    return true;
                }
                string sourceItemId = participant?.ItemId;
                if (string.IsNullOrEmpty(sourceItemId) &&
                    runtime.Previous.TryGetValue(participantUserId, out var previousParticipant) &&
                    previousParticipant != null)
                {
                    sourceItemId = previousParticipant.ItemId;
                }
                runtime.RecordDiagnosticEvent(
                    "primary_item_changed", room.PrimaryUserId, RemoteCommands.PlayItem,
                    "observed", null, null, now);
                StartMediaHandoff(
                    runtime,
                    room,
                    primary,
                    participant,
                    now,
                    sourceItemId,
                    isParticipantResync: false);
            }

            var handoff = runtime.Handoff;
            if (handoff == null)
            {
                runtime.ResetToWaiting();
                return true;
            }

            // A target/ACK arriving at the deadline cannot reopen this operation.
            if (FailMediaHandoffIfExpired(runtime, room, now)) return true;

            // A raw-control flap cannot consume retries, rebind identities or
            // renew the handoff deadline. Revalidate fresh snapshots on recovery.
            snapshots.TryGetValue(handoff.PrimaryUserId, out var heldPrimary);
            snapshots.TryGetValue(handoff.ParticipantUserId, out var heldParticipant);
            var heldIdentity = runtime.HandoffControlRecoveryParticipant;
            if ((handoff.PrimaryHold?.ResumeObserved == true ||
                 handoff.PrimaryHold?.Acknowledged == true && heldPrimary?.IsPaused == false) &&
                (!HasEffectivePlaybackControl(heldPrimary) || !HasEffectivePlaybackControl(heldParticipant) ||
                 !heldPrimary.SupportsRemoteControl || !heldParticipant.SupportsRemoteControl))
            {
                FailMediaHandoff(runtime, room, HandoffHoldRequiresResyncError, now);
                return true;
            }
            if (heldIdentity != null ||
                heldPrimary != null && !heldPrimary.SupportsRemoteControl ||
                heldParticipant != null && !heldParticipant.SupportsRemoteControl)
            {
                if (FailMediaHandoffIfExpired(runtime, room, now)) return true;
                if (!HasEffectivePlaybackControl(heldPrimary) || !HasEffectivePlaybackControl(heldParticipant) ||
                    !string.Equals(heldPrimary.UserId, handoff.PrimaryUserId, StringComparison.OrdinalIgnoreCase) ||
                    !HasSameIdentity(handoff.PrimarySessionId, handoff.TargetItemId, heldPrimary) ||
                    !string.Equals(heldParticipant.UserId, handoff.ParticipantUserId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(heldParticipant.SessionId, handoff.ParticipantSessionId, StringComparison.OrdinalIgnoreCase) ||
                    (!string.Equals(heldParticipant.ItemId, handoff.SourceItemId, StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(heldParticipant.ItemId, handoff.TargetItemId, StringComparison.OrdinalIgnoreCase)) ||
                    (heldIdentity != null &&
                     string.Equals(heldIdentity.ItemId, heldParticipant.ItemId, StringComparison.OrdinalIgnoreCase) &&
                     Math.Abs(heldIdentity.RunTimeTicks - heldParticipant.RunTimeTicks) > SyncConstants.MaxRuntimeDifferenceTicks))
                {
                    FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                    return true;
                }
                if (!heldPrimary.SupportsRemoteControl || !heldParticipant.SupportsRemoteControl)
                {
                    runtime.HandoffControlRecoveryParticipant = heldIdentity ?? heldParticipant;
                    return true;
                }
                runtime.HandoffControlRecoveryParticipant = null;
            }

            if (!snapshots.TryGetValue(room.PrimaryUserId, out var currentPrimary) ||
                currentPrimary == null || !currentPrimary.Online ||
                !string.Equals(currentPrimary.UserId, handoff.PrimaryUserId, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(currentPrimary.ItemId))
            {
                if (handoff.PrimaryHold != null)
                {
                    FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                    return true;
                }
                FailMediaHandoffIfExpired(runtime, room, now);
                return true;
            }

            if (handoff.PrimaryHold != null &&
                !string.Equals(currentPrimary.SessionId, handoff.PrimarySessionId, StringComparison.OrdinalIgnoreCase))
            {
                FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                return true;
            }

            if (!string.Equals(currentPrimary.ItemId, handoff.TargetItemId, StringComparison.OrdinalIgnoreCase))
            {
                if (handoff.SupersededTargetItemIds.Contains(currentPrimary.ItemId))
                {
                    FailMediaHandoffIfExpired(runtime, room, now);
                    return true;
                }

                snapshots.TryGetValue(handoff.ParticipantUserId, out var currentParticipant);
                HandoffTrace.TargetSuperseded(
                    _logger, room.Id, handoff, handoff.TargetItemId, now);
                runtime.RecordDiagnosticEvent(
                    "handoff_superseded", null, RemoteCommands.PlayItem, "superseded", null, null, now);
                StartMediaHandoff(
                    runtime,
                    room,
                    currentPrimary,
                    currentParticipant,
                    now,
                    currentParticipant?.ItemId,
                    handoff.IsParticipantResync);
                handoff = runtime.Handoff;
            }
            else if (!string.Equals(currentPrimary.SessionId, handoff.PrimarySessionId, StringComparison.OrdinalIgnoreCase))
            {
                // SessionSelector has already selected this identity using the
                // normal current-candidate rules. A same-user rebind gets a new
                // generation and cannot inherit the old PlayItem pending.
                var oldPrimarySessionId = handoff.PrimarySessionId;
                handoff.PrimarySessionId = currentPrimary.SessionId;
                handoff.Generation++;
                ResetHandoffPlayItemRetry(handoff);
                HandoffTrace.SessionRebind(
                    _logger, room, room.Id, handoff, "primary", handoff.PrimaryUserId,
                    oldPrimarySessionId, handoff.PrimarySessionId, now);
                runtime.RecordDiagnosticEvent(
                    "handoff_superseded", null, RemoteCommands.PlayItem, "superseded", null, null, now);
            }

            if (!snapshots.TryGetValue(handoff.ParticipantUserId, out var participantSnapshot) ||
                participantSnapshot == null || !participantSnapshot.Online)
            {
                MaintainHandoffPrimaryHold(runtime, room, handoff, currentPrimary, now);
                FailMediaHandoffIfExpired(runtime, room, now);
                return true;
            }

            if (!string.Equals(participantSnapshot.UserId, handoff.ParticipantUserId, StringComparison.OrdinalIgnoreCase))
            {
                FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                return true;
            }

            if (handoff.PrimaryHold != null &&
                (!HasCompatiblePlaybackCommands(participantSnapshot.Capabilities) ||
                 !participantSnapshot.HasNormalPlaybackRate))
            {
                FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                return true;
            }

            if (!string.Equals(participantSnapshot.ItemId, handoff.TargetItemId, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrEmpty(participantSnapshot.ItemId) &&
                !string.Equals(participantSnapshot.ItemId, handoff.SourceItemId, StringComparison.OrdinalIgnoreCase))
            {
                if (handoff.SupersededTargetItemIds.Contains(participantSnapshot.ItemId))
                {
                    // A delayed acknowledgement of an invalidated target is
                    // still a source snapshot for the current operation; it
                    // must never turn that old target into a confirmation.
                    handoff.SourceItemId = participantSnapshot.ItemId;
                }
                else
                {
                    // A participant leaving the source/target pair is a local
                    // opt-out from this automatic handoff. Do not keep retrying
                    // PlayItem and do not control the primary in response.
                    FailMediaHandoff(runtime, room, MediaHandoffParticipantChangedError, now);
                    return true;
                }
            }

            if (!string.Equals(participantSnapshot.SessionId, handoff.ParticipantSessionId, StringComparison.OrdinalIgnoreCase))
            {
                if (handoff.PrimaryHold != null && !string.IsNullOrEmpty(handoff.ParticipantSessionId))
                {
                    FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                    return true;
                }
                var oldParticipantSessionId = handoff.ParticipantSessionId;
                handoff.ParticipantSessionId = participantSnapshot.SessionId;
                handoff.Generation++;
                ResetHandoffPlayItemRetry(handoff);
                HandoffTrace.SessionRebind(
                    _logger, room, room.Id, handoff, "participant", handoff.ParticipantUserId,
                    oldParticipantSessionId, handoff.ParticipantSessionId, now);
                runtime.RecordDiagnosticEvent(
                    "handoff_superseded", null, RemoteCommands.PlayItem, "superseded", null, null, now);
            }

            if (string.Equals(participantSnapshot.ItemId, handoff.TargetItemId, StringComparison.OrdinalIgnoreCase))
            {
                bool primaryReady = MaintainHandoffPrimaryHold(runtime, room, handoff, currentPrimary, now);
                if (runtime.Handoff != handoff) return true;
                bool participantReady = IsHandoffParticipantStarted(handoff, participantSnapshot, now);
                if (handoff.PrimaryHold?.ResumeObserved == true)
                {
                    ObserveResumedHandoff(runtime, room, handoff, snapshots, currentPrimary,
                        participantSnapshot, participantReady, eligibility.IsEligible, now);
                    return true;
                }
                if (!primaryReady || !participantReady) return true;
                if (!eligibility.IsEligible)
                {
                    FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                    return true;
                }

                HandoffTrace.TargetConfirmed(
                    _logger, room, room.Id, handoff, participantSnapshot, now);
                runtime.RecordDiagnosticEvent(
                    "handoff_target_confirmed", null, RemoteCommands.PlayItem, "confirmed", null, null, now);
                bool? pausedIntent = handoff.PrimaryHold?.PrimaryPaused;
                runtime.ClearMediaHandoff();
                StartBarrier(runtime, room, snapshots, now, primaryPausedOverride: pausedIntent, fromMediaHandoff: true);
                BarrierTick(runtime, room, snapshots, now);
                return true;
            }

            MaintainHandoffPrimaryHold(runtime, room, handoff, currentPrimary, now);
            if (runtime.Handoff != handoff) return true;
            // After primary playback resumes, the original PlayItem may still
            // load, but no old request or playback control may be retried.
            if (handoff.PrimaryHold?.ResumeObserved == true)
            {
                if (handoff.PrimaryHold.ParticipantPlayback != null)
                    FailMediaHandoff(runtime, room, HandoffHoldRequiresResyncError, now);
                return true;
            }

            if (FailMediaHandoffIfExpired(runtime, room, now))
            {
                return true;
            }

            if (!(_issuer is IPlayItemIssuer))
            {
                FailMediaHandoff(runtime, room, MediaHandoffIssuerUnavailableError, now);
                return true;
            }

            if (handoff.PlayItemPending)
            {
                if (!handoff.PlayItemIssuedAtUtc.HasValue ||
                    (now - handoff.PlayItemIssuedAtUtc.Value).TotalSeconds < SyncConstants.PendingTimeoutSeconds)
                {
                    return true;
                }

                HandoffTrace.ConfirmationTimeout(_logger, room.Id, handoff, now);
                handoff.PlayItemPending = false;
                handoff.PlayItemIssuedAtUtc = null;
                handoff.LastError = "play item acknowledgement timed out";
            }

            if (handoff.NextRetryAtUtc.HasValue && now < handoff.NextRetryAtUtc.Value)
            {
                return true;
            }

            if (handoff.RetryCount >= SyncConstants.MaxPendingRetries + 1)
            {
                FailMediaHandoff(runtime, room, MediaHandoffPlayItemFailedError, now);
                return true;
            }

            handoff.NextRetryAtUtc = null;
            handoff.RetryCount++;
            HandoffTrace.Attempt(_logger, room.Id, handoff, participantSnapshot, now);
            EnsureCommandObservationCurrent(room, runtime);
            var issuedAt = GetCommandTime(runtime.PollClockStartedAtUtc, now);
            var timing = CreateCommandTiming(room, runtime, now);
            var accepted = TryIssuePlayItem(runtime, room, participantSnapshot, handoff.TargetItemId,
                issuedAt, out var failure, timing);
            EnsureCommandObservationCurrent(room, runtime);
            if (accepted) issuedAt = timing?.StartedAtUtc ?? issuedAt;
            HandoffTrace.IssueResult(
                _logger, room.Id, handoff, participantSnapshot, accepted, failure, issuedAt);
            if (accepted)
            {
                handoff.PlayItemPending = true;
                handoff.PlayItemIssuedAtUtc = issuedAt;
                handoff.LastError = null;
                runtime.RecordDiagnosticEvent(
                    "handoff_play_requested", null, RemoteCommands.PlayItem, "pending", null, null, now);
                return true;
            }

            handoff.LastError = failure ?? MediaHandoffPlayItemFailedError;
            runtime.RecordDiagnosticEvent(
                "handoff_play_requested", null, RemoteCommands.PlayItem, "failed", null, null, now);
            if (handoff.RetryCount < SyncConstants.MaxPendingRetries + 1)
            {
                handoff.NextRetryAtUtc = issuedAt.AddSeconds(SyncConstants.PendingRetryGraceSeconds);
                return true;
            }

            FailMediaHandoff(runtime, room, MediaHandoffPlayItemFailedError, now);
            return true;
        }

        private static void ResetHandoffPlayItemRetry(MediaHandoffState handoff)
        {
            handoff.PlayItemPending = false;
            handoff.PlayItemIssuedAtUtc = null;
            handoff.RetryCount = 0;
            handoff.NextRetryAtUtc = null;
            handoff.LastError = null;
        }

        private bool MaintainHandoffPrimaryHold(
            RoomRuntime runtime, Room room, MediaHandoffState handoff, SessionSnapshot primary, DateTimeOffset now)
        {
            var hold = handoff.PrimaryHold;
            if (hold == null) return true;
            if (hold.PrimaryPlayback?.IsDifferentPlayback(primary) == true ||
                !string.Equals(hold.PrimaryMediaSourceId, primary.MediaSourceId, StringComparison.OrdinalIgnoreCase) ||
                (hold.PrimaryRunTimeTicks > 0 && primary.RunTimeTicks > 0 &&
                 Math.Abs(hold.PrimaryRunTimeTicks - primary.RunTimeTicks) > SyncConstants.MaxRuntimeDifferenceTicks))
            {
                FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                return false;
            }
            if (!HasCompatiblePlaybackCommands(primary.Capabilities) ||
                !primary.SupportsRemoteControl || !primary.Online || primary.Stopped ||
                !primary.HasNormalPlaybackRate)
            {
                FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                return false;
            }
            if (primary.RunTimeTicks <= 0)
            {
                if (hold.Acknowledged || hold.PauseAttempts > 0)
                {
                    FailMediaHandoff(runtime, room, MediaHandoffInvalidError, now);
                    return false;
                }
                hold.PrimaryRunTimeTicks = 0;
                hold.ObservedAtUtc = now;
                hold.InitialPositionTicks = primary.PositionTicks;
                return false;
            }
            if (hold.Acknowledged)
            {
                bool interrupted = hold.ResumeObserved
                    ? primary.IsPaused || !IsContinuousHandoffProgress(hold.LastPrimary, primary, hold.LastPrimaryAtUtc, now)
                    : primary.IsPaused
                        ? primary.HasPosition && Math.Abs(primary.PositionTicks - hold.PausedPositionTicks) > SyncConstants.SeekToleranceTicks
                        : !IsContinuousHandoffProgress(hold.LastPrimary, primary, hold.LastPrimaryAtUtc, now);
                if (interrupted)
                {
                    runtime.RecordDiagnosticEvent("handoff_primary_hold_interrupted", null, null, "changed", null, null, now);
                    FailMediaHandoff(runtime, room, HandoffHoldRequiresResyncError, now);
                    return false;
                }
                if (!primary.IsPaused && !hold.ResumeObserved)
                {
                    // The SDK does not identify who resumed. Retire the old
                    // restore intent and observe, without issuing controls.
                    hold.ResumeObserved = true;
                    runtime.RecordDiagnosticEvent("handoff_primary_resumed", null, null, "observing", null, null, now);
                }
                if (primary.HasPosition)
                {
                    hold.LastPrimary = primary;
                    hold.LastPrimaryAtUtc = now;
                }
                return primary.HasPosition && !hold.ResumeObserved;
            }

            if (!primary.HasPosition) return false;
            if (primary.IsPaused)
            {
                // A pause observed before our request is user/player intent,
                // so it must never inherit an automatic playing restore.
                if (hold.PauseAttempts == 0) hold.PrimaryPaused = true;
                if (hold.PauseIssuedAtUtc.HasValue && now <= hold.PauseIssuedAtUtc.Value) return false;
                hold.Acknowledged = true;
                hold.PausedPositionTicks = primary.PositionTicks;
                hold.LastPrimary = primary;
                hold.LastPrimaryAtUtc = now;
                if (hold.PauseAttempts > 0 && !hold.PrimaryPaused)
                    QueueHandoffHoldNotice(runtime, room, handoff, primary);
                runtime.RecordDiagnosticEvent("handoff_primary_paused", room.PrimaryUserId, RemoteCommands.Pause,
                    "acknowledged", primary.PositionTicks,
                    hold.PauseIssuedAtUtc.HasValue ? (double?)(now - hold.PauseIssuedAtUtc.Value).TotalSeconds : null, now);
                return true;
            }
            if (hold.PrimaryRunTimeTicks <= 0)
            {
                hold.PrimaryRunTimeTicks = primary.RunTimeTicks;
                hold.ObservedAtUtc = now;
                hold.InitialPositionTicks = primary.PositionTicks;
                return false;
            }
            if (hold.PauseAttempts == 0)
            {
                if ((now - hold.ObservedAtUtc).TotalSeconds < SyncConstants.MediaHandoffStartupObservationSeconds ||
                    primary.PositionTicks <= hold.InitialPositionTicks) return false;
            }
            else
            {
                double timeout = SyncConstants.PendingTimeoutSeconds +
                    (hold.PauseAttempts > SyncConstants.MaxPendingRetries ? SyncConstants.PendingRetryGraceSeconds : 0);
                if ((now - hold.PauseIssuedAtUtc.Value).TotalSeconds < timeout) return false;
                if (hold.PauseAttempts >= SyncConstants.MaxPendingRetries + 1)
                {
                    FailMediaHandoff(runtime, room, MediaHandoffTimedOutError, now);
                    return false;
                }
            }
            EnsureCommandObservationCurrent(room, runtime);
            hold.PauseAttempts++;
            var issuedAt = GetCommandTime(runtime.PollClockStartedAtUtc, now);
            var timing = CreateCommandTiming(room, runtime, now);
            bool accepted = TryIssueCommand(room.Id, room.AdminUserId, primary.UserId, primary,
                RemoteCommands.Pause, null, issuedAt, out _,
                runtime.CommandSnapshots?.Values.ToArray(), timing);
            EnsureCommandObservationCurrent(room, runtime);
            hold.PauseIssuedAtUtc = accepted ? timing?.StartedAtUtc ?? issuedAt : issuedAt;
            runtime.RecordDiagnosticEvent("handoff_primary_pause_requested", room.PrimaryUserId, RemoteCommands.Pause,
                accepted ? "pending" : "failed", null, null, now);
            if (!accepted) FailMediaHandoff(runtime, room, MediaHandoffPlayItemFailedError, now);
            return false;
        }

        private void QueueHandoffHoldNotice(RoomRuntime runtime, Room room, MediaHandoffState handoff, SessionSnapshot primary)
        {
            if (!GetOptionsSnapshot().NotifyOnSyncActions || _messageIssuer == null) return;
            var hold = handoff.PrimaryHold;
            QueueNotificationCore(room, primary.UserId, primary, "一起观看",
                "正在等待另一端载入，准备好后会自动继续", false,
                runtime.NotificationOperation, RoomState.Handoff,
                isCurrent: (current, selected) => ReferenceEquals(current.Handoff, handoff) &&
                    hold.Acknowledged && !hold.ResumeObserved && !hold.PrimaryPaused &&
                    selected.TryGetValue(handoff.PrimaryUserId, out var value) && value.IsPaused &&
                    HasEffectivePlaybackControl(value) && value.SupportsRemoteControl &&
                    hold.PrimaryPlayback?.IsDifferentPlayback(value) != true &&
                    Math.Abs(value.RunTimeTicks - hold.PrimaryRunTimeTicks) <= SyncConstants.MaxRuntimeDifferenceTicks &&
                    string.Equals(value.MediaSourceId, hold.PrimaryMediaSourceId, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(value.PositionTicks - hold.PausedPositionTicks) <= SyncConstants.SeekToleranceTicks &&
                    selected.TryGetValue(handoff.ParticipantUserId, out var peer) &&
                    HasEffectivePlaybackControl(peer) && peer.SupportsRemoteControl &&
                    string.Equals(peer.UserId, handoff.ParticipantUserId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(peer.SessionId, handoff.ParticipantSessionId, StringComparison.OrdinalIgnoreCase) &&
                    (string.Equals(peer.ItemId, handoff.SourceItemId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(peer.ItemId, handoff.TargetItemId, StringComparison.OrdinalIgnoreCase)) &&
                    (hold.ParticipantPlayback == null || hold.ParticipantPlayback.Online &&
                        string.Equals(peer.ItemId, handoff.TargetItemId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(peer.MediaSourceId, hold.ParticipantPlayback.MediaSourceId, StringComparison.OrdinalIgnoreCase)));
        }

        private static bool IsContinuousHandoffProgress(SessionSnapshot previous, SessionSnapshot current,
            DateTimeOffset observedAt, DateTimeOffset now)
        {
            if (previous == null || previous.IsDifferentPlayback(current) || current.Stopped || now < observedAt ||
                (previous.LastActivityDateUtc != default && current.LastActivityDateUtc != default &&
                 current.LastActivityDateUtc < previous.LastActivityDateUtc)) return false;

            // An omitted position is inconclusive. Only a valid sample updates
            // the continuity baseline; the handoff still uses its original deadline.
            if (!current.HasPosition) return true;

            double delta = (double)current.PositionTicks - previous.PositionTicks;
            double elapsed = (now - observedAt).TotalSeconds * SessionSnapshot.TicksPerSecond;
            // A resumed snapshot may have played for any fraction of the poll.
            // Timestamps do not establish the source of a resume or small seek.
            return delta >= -SyncConstants.SeekToleranceTicks &&
                delta <= elapsed + SyncConstants.SeekToleranceTicks;
        }

        private void ObserveResumedHandoff(RoomRuntime runtime, Room room, MediaHandoffState handoff,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots, SessionSnapshot primary,
            SessionSnapshot participant, bool participantReady, bool eligible, DateTimeOffset now)
        {
            var hold = handoff.PrimaryHold;
            if (!eligible || primary.IsPaused || participant.IsPaused ||
                hold.ParticipantPlayback?.IsDifferentPlayback(participant) == true ||
                (hold.ParticipantPlayback != null &&
                 (!string.Equals(hold.ParticipantPlayback.MediaSourceId, participant.MediaSourceId, StringComparison.OrdinalIgnoreCase) ||
                  Math.Abs(hold.ParticipantPlayback.RunTimeTicks - participant.RunTimeTicks) > SyncConstants.MaxRuntimeDifferenceTicks)) ||
                (hold.LastParticipant != null &&
                 !IsContinuousHandoffProgress(hold.LastParticipant, participant, hold.LastParticipantAtUtc, now)))
            {
                FailMediaHandoff(runtime, room, HandoffHoldRequiresResyncError, now);
                return;
            }
            if (hold.ParticipantPlayback == null) hold.ParticipantPlayback = participant;
            if (participant.HasPosition)
            {
                hold.LastParticipant = participant;
                hold.LastParticipantAtUtc = now;
            }
            if (!participantReady || !primary.HasPosition || !participant.HasPosition) return;
            if (Math.Abs((double)primary.PositionTicks - participant.PositionTicks) > SyncConstants.SeekToleranceTicks)
            {
                FailMediaHandoff(runtime, room, HandoffHoldRequiresResyncError, now);
                return;
            }
            if (!hold.ResumePairObservedAtUtc.HasValue)
            {
                hold.ResumePairObservedAtUtc = now;
                hold.ResumePrimary = primary;
                hold.ResumeParticipant = participant;
                return;
            }
            if ((now - hold.ResumePairObservedAtUtc.Value).TotalSeconds < SyncConstants.MediaHandoffStartupObservationSeconds ||
                primary.PositionTicks <= hold.ResumePrimary.PositionTicks || participant.PositionTicks <= hold.ResumeParticipant.PositionTicks)
                return;
            runtime.RecordDiagnosticEvent("handoff_resumed_aligned", null, null, "confirmed", null, null, now);
            runtime.ClearMediaHandoff();
            EnterWatching(runtime, room, new BarrierState
            {
                ItemId = handoff.TargetItemId, PrimaryPositionTicks = primary.PositionTicks,
                PrimaryPaused = false, FromMediaHandoff = true,
            }, snapshots, now, requirePlayingAlignment: true);
        }

        private static bool IsHandoffParticipantStarted(MediaHandoffState handoff, SessionSnapshot participant, DateTimeOffset now)
        {
            var hold = handoff.PrimaryHold;
            if (hold == null) return true;
            if (participant.RunTimeTicks <= 0) return false;
            if (hold.ParticipantPlayback == null) hold.ParticipantPlayback = participant;
            if (!participant.HasPosition) return false;
            if (!string.Equals(hold.ParticipantSessionId, participant.SessionId, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(hold.ParticipantMediaSourceId, participant.MediaSourceId, StringComparison.OrdinalIgnoreCase) ||
                Math.Abs(hold.ParticipantRunTimeTicks - participant.RunTimeTicks) > SyncConstants.MaxRuntimeDifferenceTicks)
            {
                hold.ParticipantSessionId = participant.SessionId;
                hold.ParticipantMediaSourceId = participant.MediaSourceId;
                hold.ParticipantRunTimeTicks = participant.RunTimeTicks;
                hold.ParticipantObservedAtUtc = now;
                hold.ParticipantInitialPositionTicks = participant.PositionTicks;
                return false;
            }
            return hold.ParticipantObservedAtUtc.HasValue &&
                (now - hold.ParticipantObservedAtUtc.Value).TotalSeconds >= SyncConstants.MediaHandoffStartupObservationSeconds &&
                (participant.IsPaused || participant.PositionTicks > hold.ParticipantInitialPositionTicks);
        }

        private bool FailMediaHandoffIfExpired(
            RoomRuntime runtime,
            Room room,
            DateTimeOffset now)
        {
            if (runtime.Handoff == null ||
                (now - runtime.Handoff.StartedAtUtc).TotalSeconds < SyncConstants.MediaHandoffTimeoutSeconds)
            {
                return false;
            }

            FailMediaHandoff(runtime, room, MediaHandoffTimedOutError, now);
            return true;
        }

        private static bool IsMediaHandoffError(string error)
        {
            return string.Equals(error, MediaHandoffIssuerUnavailableError, StringComparison.Ordinal) ||
                string.Equals(error, MediaHandoffPlayItemFailedError, StringComparison.Ordinal) ||
                string.Equals(error, MediaHandoffTimedOutError, StringComparison.Ordinal) ||
                string.Equals(error, MediaHandoffInvalidError, StringComparison.Ordinal);
        }

        private void StartMediaHandoff(
            RoomRuntime runtime,
            Room room,
            SessionSnapshot primary,
            SessionSnapshot participant,
            DateTimeOffset now,
            string sourceItemId,
            bool isParticipantResync = false)
        {
            var handoff = runtime.BeginMediaHandoff(
                primary.ItemId,
                sourceItemId,
                now,
                room.PrimaryUserId,
                primary.SessionId,
                room.GetOtherJoinedUserId(room.PrimaryUserId),
                participant?.SessionId);
            handoff.IsParticipantResync = isParticipantResync;
            if (!isParticipantResync &&
                !string.Equals(participant?.ItemId, primary.ItemId, StringComparison.OrdinalIgnoreCase))
            {
                handoff.PrimaryHold = new HandoffPrimaryHoldState
                {
                    PrimaryPaused = primary.IsPaused,
                    ObservedAtUtc = now,
                    InitialPositionTicks = primary.PositionTicks,
                    PrimaryMediaSourceId = primary.MediaSourceId,
                    PrimaryRunTimeTicks = primary.RunTimeTicks,
                    PrimaryPlayback = primary,
                };
            }
            runtime.State = RoomState.Handoff;
            runtime.NotificationOperation = new object();
            runtime.StopNotificationOperation = null;
            runtime.Error = null;
            runtime.Barrier = null;
            runtime.Pending.Clear();
            runtime.WaitingPauseRetries.Clear();
            runtime.Suppressed.Clear();
            runtime.PauseAlign.Clear();
            runtime.SyncItemId = null;
            runtime.MissingSessionSinceUtc = null;
            runtime.ClearTransientSessionRecovery();
            runtime.ClearRemoteControlRecovery();
            runtime.ClearPrimaryItemTransitionCandidate();
            HandoffTrace.Started(_logger, room, room.Id, handoff, now);
            runtime.RecordDiagnosticEvent(
                "handoff_started", null, RemoteCommands.PlayItem, "started", null, null, now);
            _logger?.Info(
                $"Room {room.Id}: media handoff started for primary item {ShortIdentity(handoff.TargetItemId)}");
        }

        private void FailMediaHandoff(
            RoomRuntime runtime,
            Room room,
            string error,
            DateTimeOffset now)
        {
            bool heldPrimary = runtime?.Handoff?.PrimaryHold != null;
            var failedSnapshots = runtime.CommandSnapshots;
            HandoffTrace.Failed(_logger, room?.Id, runtime?.Handoff, error, now);
            runtime.RecordDiagnosticEvent(
                "handoff_failed", null, RemoteCommands.PlayItem, "failed", null, null, now);
            runtime.ResetToWaiting();
            runtime.ClearPreviousSnapshots();
            runtime.MissingSessionSinceUtc = null;
            runtime.SyncItemId = null;
            runtime.BarrierRetryAtUtc = null;
            runtime.Error = error;
            if (heldPrimary)
            {
                runtime.HandoffRequiresResync = true;
                NotifyParticipants(room, failedSnapshots, "本次跟随未完成，请在房间中手动重新同步", now,
                    includeAll: true, operation: runtime.NotificationOperation, expectedState: RoomState.Waiting,
                    isCurrent: (current, selected) => current.HandoffRequiresResync);
            }
        }

        private static void FailParticipantResync(
            RoomRuntime runtime,
            Room room,
            string error,
            DateTimeOffset now)
        {
            runtime.RecordDiagnosticEvent(
                "resync", null, RemoteCommands.PlayItem, "failed", null, null, now);
            runtime.ParticipantResyncRequestedUserId = null;
            runtime.MissingSessionSinceUtc = null;
            runtime.ResetToWaiting();
            runtime.Error = error;
        }

        private static bool TryGetStoppedUsers(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now,
            out HashSet<string> stoppedUsers)
        {
            stoppedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (runtime == null || room == null || snapshots == null ||
                (runtime.State != RoomState.Watching && !runtime.MissingSessionSinceUtc.HasValue) ||
                room.JoinedParticipantUserIds.Count != 2)
            {
                // A barrier is only the pause/seek/restore handshake. A
                // participant can close the video before playback ever starts;
                // that must reset the handshake, not create a persistent
                // "playback stopped" error.
                return false;
            }

            var members = room.JoinedParticipantUserIds;
            bool stopObserved = false;
            foreach (var userId in members)
            {
                if (!snapshots.TryGetValue(userId, out var current) || current == null || !current.Online)
                {
                    stoppedUsers.Add(userId);
                    stopObserved = true;
                }
                else if (current.Stopped)
                {
                    stoppedUsers.Add(userId);
                    stopObserved = true;
                }
                else if (runtime.MissingSessionSinceUtc.HasValue &&
                    (!runtime.Previous.TryGetValue(userId, out var previous) ||
                     previous == null ||
                     !HasSameIdentity(previous.SessionId, previous.ItemId, current)))
                {
                    // Once a stop observation has started, an online snapshot
                    // is a recovery only when it proves continuity with the
                    // previously bound session. A raw-control failure alone
                    // is not a second stopped user. A replacement session, even
                    // when controllable, must not clear the debounce window.
                    stoppedUsers.Add(userId);
                    stopObserved = true;
                }
            }

            if (!stopObserved)
            {
                runtime.MissingSessionSinceUtc = null;
                return false;
            }

            if (!runtime.MissingSessionSinceUtc.HasValue)
            {
                runtime.MissingSessionSinceUtc = now;
                if (stoppedUsers.Contains(room.PrimaryUserId))
                {
                    BeginPrimaryItemTransitionCandidate(runtime, room, snapshots, stoppedUsers, now);
                }
                return false;
            }

            return (now - runtime.MissingSessionSinceUtc.Value).TotalSeconds >= MissingSessionDebounceSeconds;
        }

        private static void BeginPrimaryItemTransitionCandidate(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            ISet<string> stoppedUsers,
            DateTimeOffset now)
        {
            if (runtime == null || room == null || room.JoinedParticipantUserIds == null ||
                room.JoinedParticipantUserIds.Count != 2 ||
                stoppedUsers == null || !stoppedUsers.Contains(room.PrimaryUserId) ||
                snapshots == null ||
                !runtime.Previous.TryGetValue(room.PrimaryUserId, out var previousPrimary) ||
                previousPrimary == null || !previousPrimary.WasOnlineWhenObserved ||
                string.IsNullOrEmpty(previousPrimary.SessionId) ||
                string.IsNullOrEmpty(previousPrimary.ItemId))
            {
                return;
            }

            string participantUserId = room.GetOtherJoinedUserId(room.PrimaryUserId);
            if (string.IsNullOrEmpty(participantUserId) ||
                !snapshots.TryGetValue(participantUserId, out var currentParticipant) ||
                !runtime.Previous.TryGetValue(participantUserId, out var previousParticipant) ||
                previousParticipant == null || !previousParticipant.Online ||
                string.IsNullOrEmpty(previousParticipant.SessionId) ||
                string.IsNullOrEmpty(previousParticipant.ItemId) ||
                !previousParticipant.SupportsRemoteControl ||
                !string.Equals(previousParticipant.ItemId, previousPrimary.ItemId, StringComparison.OrdinalIgnoreCase) ||
                !CanRetainPrimaryTransitionParticipant(currentParticipant, participantUserId,
                    previousParticipant.SessionId, previousParticipant.ItemId, previousParticipant.RunTimeTicks))
            {
                return;
            }

            runtime.BeginPrimaryItemTransitionCandidate(
                now,
                room.PrimaryUserId,
                previousPrimary.ItemId,
                participantUserId,
                previousParticipant.SessionId,
                previousParticipant.RunTimeTicks);
            // The candidate belongs to this participant playback, not a later
            // Stop/Start that happens to reuse the same public IDs.
            runtime.PrimaryItemTransitionCandidate.ParticipantTermination = currentParticipant.Termination;
            runtime.RecordDiagnosticEvent("primary_transition_candidate", null, null, "entered", null, null, now);
            if (!currentParticipant.SupportsRemoteControl)
                RecordPrimaryTransitionControlWait(runtime, runtime.PrimaryItemTransitionCandidate, now);
        }

        private void PauseOtherAfterPlaybackStopped(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            ISet<string> stoppedUsers,
            DateTimeOffset now)
        {
            foreach (var pair in snapshots)
            {
                var snapshot = pair.Value;
                if (snapshot == null || !snapshot.Online || snapshot.Stopped || !snapshot.SupportsRemoteControl ||
                    (stoppedUsers != null && stoppedUsers.Contains(pair.Key)))
                {
                    continue;
                }

                Issue(runtime, room, pair.Key, snapshot, RemoteCommands.Pause, null, now, out _, targetOnly: true);
            }
        }

        private void NotifyOtherAfterPlaybackStopped(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            ISet<string> stoppedUsers,
            DateTimeOffset now)
        {
            if (_messageIssuer == null || room == null || snapshots == null)
            {
                return;
            }

            var stopOperation = runtime.StopNotificationOperation;
            var missingUsers = stoppedUsers?.ToArray() ?? Array.Empty<string>();
            foreach (var pair in snapshots)
            {
                var snapshot = pair.Value;
                if (snapshot == null || !snapshot.Online || snapshot.Stopped ||
                    (stoppedUsers != null && stoppedUsers.Contains(pair.Key)))
                {
                    continue;
                }

                try
                {
                    // Display messages are advisory: a client that rejects the
                    // capability or fails to receive the message must not alter
                    // the stop transition or its existing pause behavior.
                    QueueNotificationCore(room, pair.Key, snapshot,
                        StoppedPlaybackMessageHeader, StoppedPlaybackMessageText,
                        true, null, null, delaySeconds: .5,
                        isCurrent: (current, selected) =>
                            ReferenceEquals(current.StopNotificationOperation, stopOperation) &&
                            current.State == RoomState.Waiting && IsStoppedPlaybackWaitingError(current.Error) &&
                            missingUsers.Length > 0 && missingUsers.All(user =>
                                room.JoinedParticipantUserIds.Contains(user, StringComparer.OrdinalIgnoreCase) &&
                                !selected.ContainsKey(user)));
                }
                catch
                {
                    // Message delivery is best effort and must never block the
                    // playback state machine.
                }
            }
        }

        private void NotifyAutomaticBarrierRetry(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            if (!GetOptionsSnapshot().NotifyOnSyncActions || _messageIssuer == null || room == null || snapshots == null)
            {
                return;
            }

            if (runtime.RetryNotificationSent) return;
            runtime.RetryNotificationSent = true;

            foreach (var userId in room.JoinedParticipantUserIds)
            {
                if (!snapshots.TryGetValue(userId, out var snapshot) || snapshot == null)
                {
                    continue;
                }

                try
                {
                    // Automatic retry notices are advisory. Delivery failures
                    // must not prevent the new barrier from being started.
                    QueueNotificationCore(room, userId, snapshot, AutomaticResyncMessageHeader,
                        AutomaticResyncMessageText, false, runtime.NotificationOperation, RoomState.Barrier, runtime.Barrier?.Stage);
                }
                catch
                {
                    // Message delivery is best effort and must not block sync.
                }
            }
        }

        private void NotifyParticipants(
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            string text,
            DateTimeOffset now,
            bool includeAll,
            string excludeUserId = null,
            object operation = null,
            RoomState? expectedState = null,
            Func<RoomRuntime, IReadOnlyDictionary<string, SessionSnapshot>, bool> isCurrent = null)
        {
            if (!GetOptionsSnapshot().NotifyOnSyncActions || _messageIssuer == null || room == null || snapshots == null)
            {
                return;
            }

            foreach (var userId in room.JoinedParticipantUserIds)
            {
                if (!includeAll && string.Equals(userId, excludeUserId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!snapshots.TryGetValue(userId, out var snapshot) ||
                    snapshot == null || !snapshot.Online)
                {
                    continue;
                }

                try
                {
                    QueueNotificationCore(room, userId, snapshot, "一起观看", text,
                        false, operation, expectedState, isCurrent: isCurrent);
                }
                catch
                {
                    // Advisory notification failures must not affect state.
                }
            }
        }

        private static bool NotificationPairMatches(
            IReadOnlyDictionary<string, SessionSnapshot> expected,
            IReadOnlyDictionary<string, SessionSnapshot> current)
        {
            return expected.Count == 2 && current.Count == 2 && expected.All(pair =>
                pair.Value != null && pair.Value.Online && !pair.Value.Stopped &&
                current.TryGetValue(pair.Key, out var value) &&
                value != null && value.Online && !value.Stopped &&
                string.Equals(value.UserId, pair.Key, StringComparison.OrdinalIgnoreCase) &&
                HasSameIdentity(pair.Value.SessionId, pair.Value.ItemId, value));
        }

        private static void UpdateAckLatency(RoomRuntime runtime, string userId, double latencySeconds)
        {
            double clamped = Math.Min(Math.Max(0, latencySeconds), SyncConstants.AckLatencyMaxSeconds);
            if (!runtime.AckLatencySeconds.TryGetValue(userId, out var current))
            {
                runtime.AckLatencySeconds[userId] = clamped;
                return;
            }

            runtime.AckLatencySeconds[userId] =
                Math.Min(SyncConstants.AckLatencyMaxSeconds, current * (1 - AckLatencyEmaAlpha) + clamped * AckLatencyEmaAlpha);
        }

        private static long GetSeekDetectionThresholdTicks(RoomRuntime runtime, string userId)
        {
            double latencySeconds = 0;
            if (runtime != null &&
                runtime.AckLatencySeconds.TryGetValue(userId, out var measured))
            {
                latencySeconds = Math.Max(0, measured);
            }

            double thresholdSeconds = Math.Max(SyncConstants.SeekDetectionFloorSeconds, latencySeconds);
            return (long)(thresholdSeconds * SessionSnapshot.TicksPerSecond);
        }

        private static bool IsManualSeek(
            SessionSnapshot previous,
            SessionSnapshot current,
            DateTimeOffset previousAtUtc,
            DateTimeOffset positionObservedAtUtc,
            DateTimeOffset now,
            DateTimeOffset? lastSeekAtUtc,
            long seekDetectionThresholdTicks)
        {
            if (previous?.HasPosition != true || current?.HasPosition != true)
            {
                return false;
            }

            // A playback-rate change is a separate control action. Keep the
            // projection conservative for that case, but do not discard a
            // position jump just because the same poll also observed a
            // play/pause transition: a user can seek and pause/resume in one
            // client update.
            if (Math.Abs(previous.PlaybackRate - current.PlaybackRate) > SyncConstants.PlaybackRateTolerance)
            {
                return false;
            }

            // External players often report a small position rewind (a few
            // seconds) shortly after a remote seek lands while re-basing their
            // clock. Ignore such small rewinds only inside the seek calibration
            // window; outside it a backward jump is a real user seek.
            if (current.PositionTicks < previous.PositionTicks &&
                previous.PositionTicks - current.PositionTicks < SyncConstants.ManualSeekBackwardToleranceTicks &&
                lastSeekAtUtc.HasValue &&
                (now - lastSeekAtUtc.Value).TotalSeconds < SyncConstants.SeekCalibrationWindowSeconds)
            {
                return false;
            }

            double pollElapsedSeconds = Math.Max(0, (now - previousAtUtc).TotalSeconds);
            double observedElapsedSeconds = Math.Max(
                pollElapsedSeconds,
                (now - positionObservedAtUtc).TotalSeconds);
            if (previous.IsPaused != current.IsPaused)
            {
                // The exact pause/resume moment is unknown between snapshots.
                // Treat every position between the stopped and fully elapsed
                // natural projections as explainable by that transition.
                // If playback progress went stale before pausing, allow
                // natural advancement across the stale observation window;
                // never project playback across a paused interval.
                double transitionElapsedSeconds = previous.IsPaused
                    ? pollElapsedSeconds
                    : observedElapsedSeconds;
                double naturalMin = previous.PositionTicks;
                double naturalMax = naturalMin +
                    transitionElapsedSeconds * Math.Max(0, previous.PlaybackRate) *
                    SessionSnapshot.TicksPerSecond;
                if (current.PositionTicks >= naturalMin &&
                    current.PositionTicks <= naturalMax)
                {
                    return false;
                }

                double distanceToNaturalInterval = current.PositionTicks < naturalMin
                    ? naturalMin - current.PositionTicks
                    : current.PositionTicks - naturalMax;
                return distanceToNaturalInterval >= seekDetectionThresholdTicks;
            }

            if (previous.IsPaused)
            {
                double difference = Math.Abs(current.PositionTicks - previous.PositionTicks);
                return difference >= seekDetectionThresholdTicks;
            }

            // While playing, an unchanged PositionTicks across polls means the
            // client either kept advancing without reporting progress yet (up
            // to observedElapsedSeconds) or stalled/buffered before resuming
            // (pollElapsedSeconds). Only jumps outside that natural interval
            // by at least the threshold count as a manual seek.
            double playingMin = previous.ProjectPositionTicks(pollElapsedSeconds);
            double playingMax = previous.ProjectPositionTicks(observedElapsedSeconds);
            if (current.PositionTicks >= playingMin &&
                current.PositionTicks <= playingMax)
            {
                return false;
            }

            double distanceToPlayingInterval = current.PositionTicks < playingMin
                ? playingMin - current.PositionTicks
                : current.PositionTicks - playingMax;
            return distanceToPlayingInterval >= seekDetectionThresholdTicks;
        }

        private static bool IsStoppedPlaybackWaitingError(string error) =>
            string.Equals(error, StoppedPlaybackError, StringComparison.Ordinal) ||
            string.Equals(error, StoppedPositionConfirmationError, StringComparison.Ordinal);

        private static bool HasLargePositionGap(IReadOnlyDictionary<string, SessionSnapshot> snapshots)
        {
            if (snapshots == null || snapshots.Count != 2 || snapshots.Values.Any(s => s == null))
            {
                return false;
            }

            var positions = snapshots.Values.Select(s => s.PositionTicks).ToList();
            return Math.Abs(positions[0] - positions[1]) > SyncConstants.DriftThresholdTicks;
        }
        private static RoomPollResult Result(Room room, RoomRuntime runtime, bool eligible)
        {
            return new RoomPollResult
            {
                RoomId = room.Id,
                State = runtime.State,
                Eligible = eligible,
                Error = runtime.Error,
            };
        }

        private void LogEligibilityFailureIfChanged(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            RoomEligibilityEvaluation eligibility,
            DateTimeOffset now)
        {
            if (eligibility.IsEligible)
            {
                if (runtime.LastEligibilityFailureReason.HasValue)
                {
                    runtime.RecordDiagnosticEvent(
                        "eligibility_changed", null, null, "recovered", null, null, now);
                }
                runtime.LastEligibilityFailureReason = null;
                return;
            }

            if (runtime.LastEligibilityFailureReason == eligibility.FailureReason)
            {
                return;
            }

            runtime.LastEligibilityFailureReason = eligibility.FailureReason;
            runtime.RecordDiagnosticEvent(
                "eligibility_changed", null, null, eligibility.FailureReason.ToString(), null, null, now);
            _logger?.Warn(
                $"Room {room.Id}: eligibility failure reason={eligibility.FailureReason}; " +
                FormatEligibilitySnapshotSummary(room, snapshots));
        }

        private void LogMultipleSessionDiagnostics(
            RoomRuntime runtime,
            Room room,
            SessionSelectionDiagnostics selection,
            RoomEligibilityEvaluation eligibility,
            DateTimeOffset now)
        {
            if (selection == null || !selection.HasMultipleCandidates)
            {
                runtime.LastMultipleSessionDiagnosticSignature = null;
                return;
            }

            var candidates = (selection.Candidates ?? Array.Empty<SessionSelectionCandidateDiagnostic>())
                .OrderBy(candidate => candidate.UserId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.Snapshot?.SessionId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.Snapshot?.ItemId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(candidate => candidate.Disposition, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var selectedByUser = (room.JoinedParticipantUserIds ?? Array.Empty<string>())
                .Select(userId =>
                {
                    SessionSnapshot snapshot = null;
                    selection.Selected?.TryGetValue(userId, out snapshot);
                    return userId + "=" + (snapshot == null
                        ? "-"
                        : snapshot.SessionId + "/" + snapshot.ItemId);
                });
            string signature = string.Join(
                "|",
                candidates.Select(candidate =>
                    candidate.UserId + ":" + candidate.Snapshot?.SessionId + "/" +
                    candidate.Snapshot?.ItemId + ":" + candidate.Disposition + ":" +
                    FormatCapabilitySignature(candidate.Snapshot))
                    .Concat(selectedByUser)
                    .Concat(new[] { eligibility?.FailureReason.ToString() ?? "unknown" }));
            if (string.Equals(runtime.LastMultipleSessionDiagnosticSignature, signature, StringComparison.Ordinal))
            {
                return;
            }

            runtime.LastMultipleSessionDiagnosticSignature = signature;
            var details = candidates.Select(candidate =>
            {
                var snapshot = candidate.Snapshot;
                if (snapshot == null)
                {
                    return $"user={candidate.UserId},session=-,item=-,position=-,paused=-,age=unknown," +
                        "reportedSupportsRemoteControl=-,effectiveSupportsRemoteControl=-," +
                        $"supportedCommandCount=-,disposition={candidate.Disposition}";
                }

                string age = snapshot.LastActivityDateUtc == default
                    ? "unknown"
                    : Math.Max(0, (now - snapshot.LastActivityDateUtc).TotalSeconds).ToString("0.0") + "s";
                return $"user={candidate.UserId},session={ShortMultipleSessionIdentity(snapshot.SessionId)}," +
                    $"item={ShortMultipleSessionIdentity(snapshot.ItemId)},position={snapshot.PositionSeconds:0.0}s," +
                    $"paused={snapshot.IsPaused},age={age},{FormatCapabilitySummary(snapshot)}," +
                    $"disposition={candidate.Disposition}";
            });
            string selectedSummary = string.Join(
                ",",
                (room.JoinedParticipantUserIds ?? Array.Empty<string>()).Select(userId =>
                {
                    SessionSnapshot snapshot = null;
                    selection.Selected?.TryGetValue(userId, out snapshot);
                    return $"{userId}={(snapshot == null ? "-" :
                        ShortMultipleSessionIdentity(snapshot.SessionId) + "/" +
                        ShortMultipleSessionIdentity(snapshot.ItemId))}";
                }));
            _logger?.Warn(
                $"Room {room.Id}: multiple-session selection; candidates=[{string.Join("; ", details)}]; " +
                $"selected=[{selectedSummary}]; eligibilityReason={eligibility?.FailureReason.ToString() ?? "unknown"}");
        }

        private static string FormatCapabilitySignature(SessionSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return "-";
            }

            return string.Concat(
                snapshot.SupportsRemoteControl ? "reported=1" : "reported=0",
                ",effective=",
                snapshot.Capabilities?.SupportsRemoteControl == true ? "1" : "0",
                ",commands=",
                snapshot.Capabilities?.SupportedCommands?.Count ?? 0);
        }

        private static string FormatCapabilitySummary(SessionSnapshot snapshot)
        {
            return string.Concat(
                "reportedSupportsRemoteControl=",
                snapshot.SupportsRemoteControl,
                ",effectiveSupportsRemoteControl=",
                snapshot.Capabilities?.SupportsRemoteControl == true,
                ",supportedCommandCount=",
                snapshot.Capabilities?.SupportedCommands?.Count ?? 0);
        }

        private static string ShortMultipleSessionIdentity(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "-";
            }

            const int edgeLength = 6;
            const int maxLength = edgeLength * 2 + 3;
            return value.Length <= maxLength
                ? value
                : value.Substring(0, edgeLength) + "..." + value.Substring(value.Length - edgeLength);
        }

        private static string FormatEligibilitySnapshotSummary(
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots)
        {
            var participants = room.JoinedParticipantUserIds ?? Array.Empty<string>();
            var parts = new List<string>();
            foreach (var userId in participants)
            {
                snapshots.TryGetValue(userId, out var snapshot);
                string role = string.Equals(userId, room.PrimaryUserId, StringComparison.OrdinalIgnoreCase)
                    ? "primary"
                    : "secondary";
                parts.Add($"{role}/user={userId}:{FormatSnapshotSummary(snapshot)}");
            }

            long? runtimeDelta = null;
            var runtimeValues = snapshots.Values.Where(s => s != null).Select(s => s.RunTimeTicks).ToList();
            if (runtimeValues.Count == 2)
            {
                runtimeDelta = Math.Abs(runtimeValues[0] - runtimeValues[1]);
            }

            return $"snapshotCount={snapshots.Count}, missing={string.Join(",", participants.Where(u => !snapshots.ContainsKey(u)))}, " +
                $"runTimeDiff={FormatRuntime(runtimeDelta)}; {string.Join("; ", parts)}";
        }

        private static string FormatSnapshotSummary(SessionSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return "snapshot=null";
            }

            return $"session={ShortIdentity(snapshot.SessionId)}, item={ShortIdentity(snapshot.ItemId)}, " +
                $"online={snapshot.Online}, stopped={snapshot.Stopped}, " +
                $"{FormatCapabilitySummary(snapshot)}, paused={snapshot.IsPaused}, " +
                $"playbackRate={snapshot.PlaybackRate:0.###}, runTimeTicks={FormatRuntime(snapshot.RunTimeTicks)}";
        }

        private static string FormatRuntime(long? runtimeTicks)
        {
            return runtimeTicks.HasValue
                ? $"{runtimeTicks.Value}ticks"
                : "-";
        }

        private static string ShortIdentity(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "-";
            }

            return value.Length <= 8 ? value : value.Substring(0, 8);
        }

        private static bool HasFailureDetail(string error)
        {
            return !string.IsNullOrEmpty(error);
        }

        private void LogPendingUnacknowledged(
            Room room,
            PendingCommand pending,
            SessionSnapshot snapshot,
            string detail)
        {
            _logger?.Warn(
                $"Room {room.Id}: accepted-but-unacknowledged command={pending?.Command}, " +
                $"targetUser={pending?.UserId}, session={ShortIdentity(pending?.SessionId)}, " +
                $"item={ShortIdentity(pending?.ItemId)}, detail={detail}; " +
                (snapshot == null
                    ? "currentSnapshot=missing"
                    : $"currentSnapshot=session={ShortIdentity(snapshot.SessionId)}, " +
                      $"item={ShortIdentity(snapshot.ItemId)}, paused={snapshot.IsPaused}, " +
                      $"position={FormatPosition(snapshot.PositionTicks)}s"));
        }

        private static bool HasSameIdentity(
            string sessionId,
            string itemId,
            SessionSnapshot snapshot)
        {
            return snapshot != null && snapshot.HasSameIdentity(sessionId, itemId);
        }

        private static bool IsCurrentCommandIdentity(
            RoomRuntime runtime,
            bool sameItem,
            string userId,
            string sessionId,
            string itemId,
            SessionSnapshot snapshot)
        {
            if (!sameItem || snapshot == null ||
                !string.Equals(snapshot.UserId, userId, StringComparison.OrdinalIgnoreCase) ||
                !HasSameIdentity(sessionId, itemId, snapshot))
            {
                return false;
            }

            string expectedItem = runtime?.Barrier?.ItemId ?? runtime?.SyncItemId;
            return string.IsNullOrEmpty(expectedItem) ||
                string.Equals(expectedItem, snapshot.ItemId, StringComparison.OrdinalIgnoreCase);
        }

        private static bool DiscardStaleDeferredCommands(
            RoomRuntime runtime,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            bool sameItem)
        {
            bool discarded = false;

            foreach (var pair in runtime.Suppressed.ToList())
            {
                snapshots.TryGetValue(pair.Key, out var snapshot);
                if (IsCurrentCommandIdentity(
                    runtime,
                    sameItem,
                    pair.Key,
                    pair.Value?.SessionId,
                    pair.Value?.ItemId,
                    snapshot))
                {
                    continue;
                }

                runtime.Suppressed.Remove(pair.Key);
                discarded = true;
            }

            foreach (var pair in runtime.PauseAlign.ToList())
            {
                string userId = pair.Key;
                var align = pair.Value;
                snapshots.TryGetValue(userId, out var follower);
                SessionSnapshot anchor = null;
                if (!string.IsNullOrEmpty(align?.AnchorUserId))
                {
                    snapshots.TryGetValue(align.AnchorUserId, out anchor);
                }

                bool targetCurrent = align != null && IsCurrentCommandIdentity(
                    runtime,
                    sameItem,
                    userId,
                    align.SessionId,
                    align.ItemId,
                    follower);
                bool anchorCurrent = align != null && IsCurrentCommandIdentity(
                    runtime,
                    sameItem,
                    align.AnchorUserId,
                    align.AnchorSessionId,
                    align.AnchorItemId,
                    anchor);
                if (targetCurrent && anchorCurrent)
                {
                    continue;
                }

                runtime.PauseAlign.Remove(userId);
                discarded = true;
            }

            return discarded;
        }

        private static string GetPauseCapabilityKey(SessionSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return string.Empty;
            }

            var capabilities = snapshot.Capabilities;
            string commands = capabilities?.SupportedCommands == null
                ? string.Empty
                : string.Join(",", capabilities.SupportedCommands.OrderBy(
                    command => command,
                    StringComparer.OrdinalIgnoreCase));
            return string.Concat(
                snapshot.SupportsRemoteControl ? "1" : "0",
                "|",
                capabilities?.SupportsRemoteControl == true ? "1" : "0",
                "|",
                capabilities?.CanPause == true ? "1" : "0",
                "|",
                commands);
        }

        private static bool IsCurrentWaitingPauseRetry(
            WaitingPauseRetryState retry,
            SessionSnapshot snapshot)
        {
            return retry != null && snapshot != null && snapshot.Online &&
                string.Equals(retry.SessionId, snapshot.SessionId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(retry.ItemId, snapshot.ItemId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(retry.CapabilityKey, GetPauseCapabilityKey(snapshot), StringComparison.Ordinal);
        }

        private static bool IsCurrentTarget(
            string userId,
            string sessionId,
            string itemId,
            SessionSnapshot snapshot)
        {
            return snapshot != null &&
                string.Equals(snapshot.UserId, userId, StringComparison.OrdinalIgnoreCase) &&
                HasSameIdentity(sessionId, itemId, snapshot);
        }

        private static void PruneWaitingPauseRetries(
            RoomRuntime runtime,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots)
        {
            bool clearedCondition = false;
            foreach (var pair in runtime.WaitingPauseRetries.ToList())
            {
                snapshots.TryGetValue(pair.Key, out var snapshot);
                if (IsCurrentWaitingPauseRetry(pair.Value, snapshot))
                {
                    continue;
                }

                runtime.WaitingPauseRetries.Remove(pair.Key);
                clearedCondition = true;
            }

            if (clearedCondition &&
                !runtime.WaitingPauseRetries.Values.Any(state => state.Exhausted) &&
                string.Equals(runtime.Error, WaitingPauseRetryLimitError, StringComparison.Ordinal))
            {
                runtime.Error = null;
            }
        }

        private static bool IsOlderPauseObservation(BarrierState barrier, string userId, SessionSnapshot snapshot) =>
            snapshot != null && snapshot.LastActivityDateUtc != default &&
            barrier.PauseActivityFloor.TryGetValue(userId, out var floor) && snapshot.LastActivityDateUtc < floor;

        private bool ObservePending(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            bool sameItem,
            DateTimeOffset now,
            out bool stalePendingCommand,
            bool manualOnly = false)
        {
            bool failed = false;
            bool seekFailed = false;
            bool nonSeekFailed = false;
            stalePendingCommand = false;
            foreach (var pair in runtime.Pending.ToList())
            {
                string userId = pair.Key;
                var pending = pair.Value;
                snapshots.TryGetValue(userId, out var snapshot);

                bool manual = pending?.IsManual == true;
                if (manualOnly && (!manual || snapshot?.PlaybackInvalidated != false)) continue;
                bool waitingPause = runtime.State == RoomState.Waiting && !manual &&
                    pending?.Command == RemoteCommands.Pause;
                bool currentIdentity = manualOnly || (runtime.State == RoomState.Waiting && (manual || waitingPause))
                    ? IsCurrentTarget(
                        userId,
                        pending?.SessionId,
                        pending?.ItemId,
                        snapshot)
                    : IsCurrentCommandIdentity(
                        runtime,
                        sameItem,
                        userId,
                        pending?.SessionId,
                        pending?.ItemId,
                        snapshot);

                if (!currentIdentity || pending?.IsSuperseded(snapshots) == true)
                {
                    runtime.Pending.Remove(userId);
                    stalePendingCommand = true;
                    continue;
                }

                var pauseBarrier = runtime.State == RoomState.Barrier &&
                    runtime.Barrier?.Stage == BarrierStage.Pause && pending.Command == RemoteCommands.Pause
                    ? runtime.Barrier : null;
                if ((pauseBarrier == null || !IsOlderPauseObservation(pauseBarrier, userId, snapshot)) &&
                    PendingMatcher.Matches(pending, snapshot))
                {
                    double latencySeconds = Math.Max(0, (now - pending.IssuedAtUtc).TotalSeconds);
                    UpdateAckLatency(runtime, userId, latencySeconds);
                    if (pauseBarrier != null && snapshot.LastActivityDateUtc != default)
                    {
                        pauseBarrier.PauseActivityFloor[userId] = snapshot.LastActivityDateUtc;
                    }
                    runtime.Pending.Remove(userId);
                    runtime.RecordDiagnosticEvent(
                        "command_acknowledged", userId, pending.Command, "acknowledged",
                        pending.PositionTicks, latencySeconds, now);
                    if (!(runtime.State == RoomState.Waiting &&
                          string.Equals(pending.Command, RemoteCommands.Pause, StringComparison.Ordinal)))
                    {
                        runtime.Suppressed[userId] = new SuppressedCommand
                        {
                            SessionId = pending.SessionId,
                            ItemId = pending.ItemId,
                            Command = pending.Command,
                            PositionTicks = pending.PositionTicks,
                            UntilUtc = now + TimeSpan.FromSeconds(SyncConstants.SuppressSeconds),
                        };
                    }
                    _logger?.Info(
                        $"Room {room.Id}: pending {pending.Command} acknowledged by {userId} " +
                        $"(position {FormatPosition(pending.PositionTicks)}s, latency {latencySeconds:0.0}s), " +
                        $"suppressing {SyncConstants.SuppressSeconds:0}s");
                    continue;
                }

                bool seekBudgetExpired = pending.Command == RemoteCommands.Seek &&
                    runtime.State == RoomState.Barrier &&
                    runtime.Barrier?.Stage == BarrierStage.Seek &&
                    IsSeekRetryBudgetExpired(runtime.Barrier, now);
                if (seekBudgetExpired)
                {
                    runtime.Pending.Remove(userId);
                    failed = true;
                    seekFailed = true;
                    LogPendingUnacknowledged(room, pending, snapshot, "barrier retry deadline");
                    continue;
                }

                if (pending.Command == RemoteCommands.Seek &&
                    runtime.State == RoomState.Barrier &&
                    snapshots.Values.Any(s => s?.HasPosition != true))
                {
                    // Wait for fresh positions within the existing seek deadline.
                    continue;
                }

                double timeoutSeconds = SyncConstants.PendingTimeoutSeconds;
                if (runtime.State == RoomState.Barrier &&
                    pending.Retries >= SyncConstants.MaxPendingRetries)
                {
                    timeoutSeconds += SyncConstants.PendingRetryGraceSeconds;
                }

                if ((now - pending.IssuedAtUtc).TotalSeconds < timeoutSeconds)
                {
                    continue;
                }

                if (waitingPause)
                {
                    runtime.Pending.Remove(userId);
                    if (runtime.WaitingPauseRetries.TryGetValue(userId, out var waitingPauseRetry) &&
                        IsCurrentWaitingPauseRetry(waitingPauseRetry, snapshot) &&
                        waitingPauseRetry.Exhausted)
                    {
                        runtime.Error = WaitingPauseRetryLimitError;
                    }

                    // Waiting Pause has its own bounded lifecycle. Let the
                    // Waiting path apply its cooldown and attempt limit rather
                    // than routing this command through generic Pending retry.
                    continue;
                }

                // A Waiting manual command uses its own limit. Its failure
                // must not reset another current manual command in this room.
                bool failureRequiresRealignment = !manualOnly && (!manual || runtime.State != RoomState.Waiting);
                if (pending.Retries < SyncConstants.MaxPendingRetries && snapshot != null &&
                    (pending.Command != RemoteCommands.Seek || snapshot.HasPosition))
                {
                    long? positionTicks = pending.PositionTicks;
                    runtime.Pending.Remove(userId);
                    _logger?.Info(
                        $"Room {room.Id}: pending {pending.Command} for {userId} timed out; " +
                        $"retry {pending.Retries + 1}/{SyncConstants.MaxPendingRetries}");
                    if (Issue(runtime, room, userId, snapshot, pending.Command, positionTicks, now, out _,
                        pending.PlaybackSources, isManual: manual))
                    {
                        runtime.RecordDiagnosticEvent(
                            "retry_scheduled", userId, pending.Command, "retry_scheduled",
                            pending.PositionTicks, null, now);
                        if (runtime.Pending.TryGetValue(userId, out var retry))
                        {
                            retry.Retries = pending.Retries + 1;
                            if (runtime.State == RoomState.Barrier && runtime.Barrier != null)
                            {
                                runtime.Barrier.StartedAtUtc = now;
                            }
                        }
                    }
                    else
                    {
                        failed |= failureRequiresRealignment;
                        seekFailed |= pending.Command == RemoteCommands.Seek;
                        nonSeekFailed |= pending.Command != RemoteCommands.Seek;
                    }
                }
                else
                {
                    runtime.Pending.Remove(userId);
                    failed |= failureRequiresRealignment;
                    seekFailed |= pending.Command == RemoteCommands.Seek;
                    nonSeekFailed |= pending.Command != RemoteCommands.Seek;
                    LogPendingUnacknowledged(
                        room,
                        pending,
                        snapshot,
                        $"after {SyncConstants.MaxPendingRetries + 1} attempts");
                    runtime.RecordDiagnosticEvent(
                        "command_failed", userId, pending.Command, "failed",
                        pending.PositionTicks, null, now);
                }
            }

            if (failed)
            {
                if (seekFailed &&
                    !nonSeekFailed &&
                    runtime.State == RoomState.Barrier &&
                    runtime.Barrier?.Stage == BarrierStage.Seek)
                {
                    if (IsSeekRetryBudgetExpired(runtime.Barrier, now))
                    {
                        FailSeekBarrier(runtime, room.Id, now);
                    }
                    else
                    {
                        ScheduleSeekBarrierRetry(
                            runtime,
                            room.Id,
                            "playback command was not acknowledged",
                            now);
                    }
                }
                else
                {
                    runtime.State = RoomState.Waiting;
                    runtime.Error = "playback command was not acknowledged";
                }
            }

            return failed;
        }

        private void ScheduleBarrierRetry(
            RoomRuntime runtime,
            string roomId,
            string error,
            DateTimeOffset now)
        {
            RecordAutomaticDriftRepairFailure(runtime, now);
            runtime.ResetToWaiting();
            runtime.Error = error;
            runtime.BarrierRetryAtUtc = now.AddSeconds(SyncConstants.AutomaticBarrierRetryDelaySeconds);
            runtime.RecordDiagnosticEvent(
                "retry_scheduled", null, null, "retry_scheduled", null, null, now);
            _logger?.Info(
                $"Room {roomId}: barrier retry scheduled; failureDetailPresent={HasFailureDetail(error)}");
        }

        private void ScheduleSeekBarrierRetry(
            RoomRuntime runtime,
            string roomId,
            string error,
            DateTimeOffset now)
        {
            var barrier = runtime.Barrier;
            if (runtime.State != RoomState.Barrier || barrier?.Stage != BarrierStage.Seek)
            {
                ScheduleBarrierRetry(runtime, roomId, error, now);
                return;
            }

            runtime.Error = error;
            barrier.SeekSent = false;
            EnsureSeekRetryDeadline(barrier, now);
            if (IsSeekRetryBudgetExpired(barrier, now))
            {
                FailSeekBarrier(runtime, roomId, now);
                return;
            }

            DateTimeOffset retryAt = now.AddSeconds(SyncConstants.AutomaticBarrierRetryDelaySeconds);
            if (barrier.SeekRetryDeadlineAtUtc.HasValue &&
                retryAt > barrier.SeekRetryDeadlineAtUtc.Value)
            {
                retryAt = barrier.SeekRetryDeadlineAtUtc.Value;
            }

            barrier.SeekRetryAtUtc = retryAt;
            _logger?.Info(
                $"Room {roomId}: seek retry scheduled; failureDetailPresent={HasFailureDetail(error)}");
        }

        private static void EnsureSeekRetryDeadline(BarrierState barrier, DateTimeOffset now)
        {
            if (barrier != null && !barrier.SeekRetryDeadlineAtUtc.HasValue)
            {
                barrier.SeekRetryDeadlineAtUtc = now.AddSeconds(
                    SyncConstants.BarrierSeekRetryBudgetSeconds);
            }
        }

        private static bool IsSeekRetryBudgetExpired(BarrierState barrier, DateTimeOffset now)
        {
            return barrier?.SeekRetryDeadlineAtUtc.HasValue == true &&
                now >= barrier.SeekRetryDeadlineAtUtc.Value;
        }

        private void FailSeekBarrier(
            RoomRuntime runtime,
            string roomId,
            DateTimeOffset now)
        {
            RecordAutomaticDriftRepairFailure(runtime, now);
            runtime.ResetToWaiting();
            runtime.Error = BarrierSeekRetryBudgetError;
            runtime.BarrierRetryAtUtc = null;
            _logger?.Warn($"Room {roomId}: {BarrierSeekRetryBudgetError}");
        }

        private static void RecordAutomaticDriftRepairFailure(
            RoomRuntime runtime,
            DateTimeOffset now)
        {
            if (runtime?.Barrier?.FromAutomaticDriftRepair != true)
            {
                return;
            }

            runtime.RecordDriftDiagnosticEvent(
                "drift_auto_repair_failed",
                "failed",
                runtime.Barrier.AutomaticDriftSeconds.GetValueOrDefault(),
                now);
        }

        private bool TryIssuePlayItem(
            RoomRuntime runtime,
            Room room,
            SessionSnapshot snapshot,
            string itemId,
            DateTimeOffset now,
            out string error,
            PlaybackCommandTiming timing)
        {
            ThrowIfStopping();
            error = null;
            if (HasInvalidatedCommandSource(runtime))
            {
                error = "playback_terminated";
                return false;
            }
            if (room == null || snapshot == null || !snapshot.Online ||
                string.IsNullOrEmpty(itemId) ||
                !string.Equals(snapshot.UserId, room.GetOtherJoinedUserId(room.PrimaryUserId),
                    StringComparison.OrdinalIgnoreCase))
            {
                error = "invalid_argument";
                return false;
            }

            if (!snapshot.SupportsRemoteControl)
            {
                error = "remote_control_unsupported";
                return false;
            }

            var issuer = _issuer as IPlayItemIssuer;
            if (issuer == null)
            {
                error = MediaHandoffIssuerUnavailableError;
                return false;
            }

            var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopToken);
            try
            {
                timeout.CancelAfter(ExternalCallTimeout);
                try
                {
                    ThrowIfStopping();
                    // Capture under the room gate; retain this playback generation's markers.
                    var commandSources = runtime.CommandSnapshots?.Values.ToArray();
                    bool accepted = issuer is ISourceBoundPlayItemIssuer sourceBound
                        ? sourceBound.TryIssuePlayItem(room.Id, room.AdminUserId, snapshot.UserId,
                            snapshot, itemId, now, timeout.Token, commandSources, out error, timing)
                        : issuer.TryIssuePlayItem(
                        room.Id,
                        room.AdminUserId,
                        snapshot.UserId,
                        snapshot,
                        itemId,
                        now,
                        timeout.Token,
                        out error);
                    ThrowIfStopping();
                    if (!accepted && string.IsNullOrEmpty(error))
                    {
                        error = MediaHandoffPlayItemFailedError;
                    }

                    return accepted;
                }
                catch (OperationCanceledException)
                {
                    ThrowIfStopping();
                    error = "command_timeout";
                    return false;
                }
                catch
                {
                    ThrowIfStopping();
                    error = "command_failed";
                    return false;
                }
            }
            finally { DisposeCommandTimeout(timeout); }
        }

        private bool TryIssueCommand(
            string roomId,
            string controllingUserId,
            string userId,
            SessionSnapshot snapshot,
            string command,
            long? positionTicks,
            DateTimeOffset now,
            out string error,
            SessionSnapshot[] commandSources = null,
            PlaybackCommandTiming timing = null)
        {
            ThrowIfStopping();
            if (snapshot == null || !snapshot.Online || !snapshot.SupportsRemoteControl)
            {
                error = "remote_control_unsupported";
                return false;
            }
            if (_issuer == null)
            {
                error = "no command issuer configured";
                return false;
            }

            var cancellable = _issuer as ICancellableCommandIssuer;
            if (cancellable == null)
            {
                // Keep legacy test doubles and third-party implementations
                // source-compatible while the built-in issuer uses the
                // cancellation-aware path below.
                bool accepted = _issuer.TryIssue(
                    roomId,
                    controllingUserId,
                    userId,
                    snapshot,
                    command,
                    positionTicks,
                    now,
                    out error);
                ThrowIfStopping();
                return accepted;
            }

            var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stopToken);
            try
            {
                timeout.CancelAfter(ExternalCallTimeout);
                ThrowIfStopping();
                bool accepted = cancellable.TryIssue(
                    roomId,
                    controllingUserId,
                    userId,
                    snapshot,
                    command,
                    positionTicks,
                    now,
                    timeout.Token,
                    commandSources,
                    out error,
                    timing);
                ThrowIfStopping();
                return accepted;
            }
            finally { DisposeCommandTimeout(timeout); }
        }

        private void QueueNotification(
            Room room,
            string userId,
            SessionSnapshot original,
            string header,
            string text,
            bool stopNotice = false)
        {
            QueueNotificationCore(room, userId, original, header, text, stopNotice, null, null);
        }

        private void QueueNotificationCore(Room room, string userId, SessionSnapshot original,
            string header, string text, bool stopNotice, object operation, RoomState? expectedState,
            BarrierStage? expectedStage = null, double delaySeconds = 0,
            Func<RoomRuntime, IReadOnlyDictionary<string, SessionSnapshot>, bool> isCurrent = null)
        {
            // All captured identities are immutable; selection is repeated for
            // each message, after queueing, rather than reusing poll authority.
            string sessionId = original.SessionId;
            string itemId = original.ItemId;
            string adminUserId = room.AdminUserId;
            _notifications.TryEnqueueFresh((token, isFresh) =>
            {
                if (!isFresh() || token.IsCancellationRequested || _stopRequested) return;
                DateTimeOffset now;
                SessionSnapshot target;
                using (var access = _roomManager.TryEnterRoom(room.Id))
                {
                    if (access == null || !ReferenceEquals(access.Room, room) ||
                        access.Runtime.SnapshotUnavailable || token.IsCancellationRequested ||
                        !isFresh() || _stopRequested ||
                        !string.Equals(room.ServerId, _serverIdProvider(), StringComparison.OrdinalIgnoreCase) ||
                        !room.JoinedParticipantUserIds.Contains(userId, StringComparer.OrdinalIgnoreCase)) return;

                    var options = GetOptionsSnapshot();
                    if (stopNotice ? !options.NotifyOtherOnPlaybackStop : !options.NotifyOnSyncActions) return;
                    var runtime = access.Runtime;
                    if (operation != null && (!ReferenceEquals(runtime.NotificationOperation, operation) ||
                        runtime.State != expectedState ||
                        (expectedStage.HasValue && runtime.Barrier?.Stage != expectedStage.Value))) return;
                    // Gate contention can outlive a session/item or capability
                    // change. Sample only after obtaining current room authority.
                    var candidates = _snapshotProvider is SessionBridgeSnapshotProvider notificationBridgeProvider
                        ? notificationBridgeProvider.GetSessionSnapshots(room.JoinedParticipantUserIds)
                        : _snapshotProvider.GetSessionSnapshots();
                    if (!isFresh() || token.IsCancellationRequested || _stopRequested) return;
                    now = _clock();
                    var selected = SessionSelector.SelectWithPreviousDiagnostics(
                        candidates, room.JoinedParticipantUserIds, now,
                        SessionSelector.StaleSessionTimeoutSeconds, runtime.Previous,
                        runtime.State == RoomState.Watching || runtime.State == RoomState.Handoff).Selected;
                    if (isCurrent != null && !isCurrent(runtime, selected)) return;
                    if (!selected.TryGetValue(userId, out target) || target == null || !target.Online ||
                        !string.Equals(target.UserId, userId, StringComparison.OrdinalIgnoreCase) ||
                        !HasSameIdentity(sessionId, itemId, target) ||
                        target.Capabilities?.CanDisplayMessage != true || !isFresh() ||
                        token.IsCancellationRequested || _stopRequested) return;
                }

                if (!isFresh() || token.IsCancellationRequested || _stopRequested) return;
                var language = NotificationText.LanguageFor(userId, _notificationLanguage);
                TryIssueMessage(room.Id, adminUserId, userId, target,
                    NotificationText.Translate(header, userId, _ => language),
                    NotificationText.Translate(text, userId, _ => language),
                    NotificationTimeoutMs, now, token, out _);
            }, delaySeconds);
        }

        private bool TryIssueMessage(
            string roomId,
            string controllingUserId,
            string userId,
            SessionSnapshot snapshot,
            string header,
            string text,
            int? timeoutMs,
            DateTimeOffset now,
            CancellationToken stopToken,
            out string error)
        {
            if (_messageIssuer == null)
            {
                error = "no message issuer configured";
                return false;
            }

            var cancellable = _messageIssuer as ICancellableMessageIssuer;
            if (cancellable == null)
            {
                // Keep legacy test doubles and third-party implementations
                // source-compatible while the built-in issuer uses the
                // cancellation-aware path below.
                return _messageIssuer.TryIssueMessage(
                    roomId,
                    controllingUserId,
                    userId,
                    snapshot,
                    header,
                    text,
                    timeoutMs,
                    now,
                    out error);
            }

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopToken))
            {
                timeout.CancelAfter(ExternalCallTimeout);
                return cancellable.TryIssueMessage(
                    roomId,
                    controllingUserId,
                    userId,
                    snapshot,
                    header,
                    text,
                    timeoutMs,
                    now,
                    timeout.Token,
                    out error);
            }
        }

        private static bool HasInvalidatedCommandSource(RoomRuntime runtime) =>
            runtime.CommandSnapshots?.Values.Any(snapshot => snapshot?.PlaybackInvalidated == true) == true;

        private void EnsureCommandObservationCurrent(Room room, RoomRuntime runtime)
        {
            ThrowIfStopping();
            if (runtime.PollClockStartedAtUtc.HasValue)
                EnsureObservationCurrent(room, runtime.LastSnapshotFailureGeneration);
        }

        private void EnsureObservationCurrent(Room room, int failureGeneration)
        {
            ThrowIfStopping();
            if (failureGeneration != Volatile.Read(ref _snapshotFailureGeneration) ||
                !string.Equals(room.ServerId, _serverIdProvider(), StringComparison.OrdinalIgnoreCase))
            {
                throw new RoomObservationExpiredException();
            }
        }

        private PlaybackCommandTiming CreateCommandTiming(Room room, RoomRuntime runtime, DateTimeOffset observedAt)
        {
            if (!(_issuer is ICancellableCommandIssuer) || !runtime.PollClockStartedAtUtc.HasValue)
                return null;

            var clockStartedAt = runtime.PollClockStartedAtUtc;
            var failureGeneration = runtime.LastSnapshotFailureGeneration;
            return new PlaybackCommandTiming(() =>
            {
                // The transport may have been queued since this room last
                // checked the provider and current server.
                EnsureObservationCurrent(room, failureGeneration);
                return GetCommandTime(clockStartedAt, observedAt);
            });
        }

        private DateTimeOffset GetCommandTime(DateTimeOffset? clockStartedAt, DateTimeOffset observedAt)
        {
            // PollOnce accepts an explicit observation time. Measure elapsed time
            // on the engine clock so both the live loop and callers stay on the
            // observation's timeline, even if another command delayed this send.
            if (!clockStartedAt.HasValue) return observedAt;
            var elapsed = _clock() - clockStartedAt.Value;
            return elapsed > TimeSpan.Zero ? observedAt + elapsed : observedAt;
        }

        private bool Issue(
            RoomRuntime runtime,
            Room room,
            string userId,
            SessionSnapshot snapshot,
            string command,
            long? positionTicks,
            DateTimeOffset now)
        {
            return Issue(runtime, room, userId, snapshot, command, positionTicks, now, out _);
        }

        private bool Issue(
            RoomRuntime runtime,
            Room room,
            string userId,
            SessionSnapshot snapshot,
            string command,
            long? positionTicks,
            DateTimeOffset now,
            out string failure,
            SessionSnapshot[] originalPlaybackSources = null,
            bool isManual = false,
            bool targetOnly = false)
        {
            ThrowIfStopping();
            failure = null;
            var currentSources = isManual || targetOnly ? null : runtime.CommandSnapshots?.Values.ToArray();
            var commandSources = originalPlaybackSources ?? currentSources ?? new[] { snapshot };
            bool requireLiveSources = command != RemoteCommands.Pause;
            if (!SessionSnapshot.CanDispatch(snapshot, commandSources, requireLiveSources) ||
                (originalPlaybackSources != null &&
                 !SessionSnapshot.CanDispatch(snapshot, currentSources, requireLiveSources)))
            {
                failure = "playback_terminated";
                return false;
            }
            if (runtime.Pending.TryGetValue(userId, out var existing))
            {
                if (existing.IsSuperseded(runtime.CommandSnapshots) ||
                    !HasSameIdentity(existing.SessionId, existing.ItemId, snapshot))
                {
                    // Never let a command captured for an old device/item suppress
                    // a command for the current snapshot.
                    runtime.Pending.Remove(userId);
                }
                else if (string.Equals(existing.Command, command, StringComparison.Ordinal))
                {
                    return true;
                }
                else
                {
                    // A Seek waiting for acknowledgement must not be replaced by
                    // Pause/Unpause (or vice versa) for the same session and item.
                    // Callers can rebuild a Barrier explicitly when the command
                    // sequence has to change.
                    failure =
                        $"{existing.Command} command is pending for {userId}; cannot issue {command}";
                    return false;
                }
            }

            EnsureCommandObservationCurrent(room, runtime);
            var issuedAt = GetCommandTime(runtime.PollClockStartedAtUtc, now);
            var timing = CreateCommandTiming(room, runtime, now);
            bool ok = TryIssueCommand(
                room.Id,
                room.AdminUserId,
                userId,
                snapshot,
                command,
                positionTicks,
                issuedAt,
                out var error,
                commandSources,
                timing);
            EnsureCommandObservationCurrent(room, runtime);

            if (!ok)
            {
                failure = $"{command} command failed: {error}";
                runtime.RecordDiagnosticEvent(
                    "command_failed", userId, command, "failed", positionTicks, null, now);
                _logger?.Warn(
                    $"Room {room.Id}: immediate-issue-failure command={command}, targetUser={userId}, " +
                    $"failureDetailPresent={HasFailureDetail(error)}");
                return false;
            }

            issuedAt = timing?.StartedAtUtc ?? issuedAt;
            runtime.Pending[userId] = PendingCommand.ForPlayback(
                snapshot, userId, command, positionTicks, issuedAt, commandSources, isManual);
            if (string.Equals(command, RemoteCommands.Seek, StringComparison.Ordinal))
            {
                runtime.LastSeekAtUtc[userId] = issuedAt;
            }

            _logger?.Info(
                $"Room {room.Id}: issue {command} to {userId} (position {FormatPosition(positionTicks)}s)");
            runtime.RecordDiagnosticEvent(
                "command_issued", userId, command, "pending", positionTicks, null, issuedAt);
            return true;
        }

        private static bool HasPendingSeekForCurrentIdentity(
            RoomRuntime runtime,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots)
        {
            return runtime.Pending.Any(pair =>
            {
                if (pair.Value == null ||
                    !string.Equals(pair.Value.Command, RemoteCommands.Seek, StringComparison.Ordinal) ||
                    !snapshots.TryGetValue(pair.Key, out var snapshot))
                {
                    return false;
                }

                return IsCurrentCommandIdentity(
                    runtime,
                    true,
                    pair.Key,
                    pair.Value.SessionId,
                    pair.Value.ItemId,
                    snapshot);
            });
        }

        private static bool HasCurrentRemoteSeek(
            RoomRuntime runtime,
            string userId,
            SessionSnapshot snapshot)
        {
            if (runtime == null || snapshot == null)
            {
                return false;
            }

            if (runtime.Pending.TryGetValue(userId, out var pending) &&
                string.Equals(pending?.Command, RemoteCommands.Seek, StringComparison.Ordinal) &&
                IsCurrentCommandIdentity(
                    runtime,
                    true,
                    userId,
                    pending.SessionId,
                    pending.ItemId,
                    snapshot))
            {
                return true;
            }

            return runtime.Suppressed.TryGetValue(userId, out var suppressed) &&
                string.Equals(suppressed?.Command, RemoteCommands.Seek, StringComparison.Ordinal) &&
                IsCurrentCommandIdentity(
                    runtime,
                    true,
                    userId,
                    suppressed.SessionId,
                    suppressed.ItemId,
                    snapshot);
        }

        private static bool HasCurrentSuppressedCommand(
            RoomRuntime runtime,
            string userId,
            SessionSnapshot snapshot,
            string command)
        {
            return runtime != null &&
                snapshot != null &&
                runtime.Suppressed.TryGetValue(userId, out var suppressed) &&
                string.Equals(suppressed?.Command, command, StringComparison.Ordinal) &&
                IsCurrentCommandIdentity(
                    runtime,
                    true,
                    userId,
                    suppressed.SessionId,
                    suppressed.ItemId,
                    snapshot) &&
                PendingMatcher.Matches(suppressed.Command, suppressed.PositionTicks, snapshot);
        }

        private static void ClearAnchorPositionCandidate(BarrierState barrier)
        {
            if (barrier == null)
            {
                return;
            }

            barrier.AnchorPositionCandidateTicks = null;
            barrier.AnchorPositionCandidateSessionId = null;
            barrier.AnchorPositionCandidateItemId = null;
            barrier.AnchorPositionCandidatePaused = false;
        }

        private static bool IsClearlyOutsideBarrierTarget(
            RoomRuntime runtime,
            BarrierState barrier,
            long positionTicks)
        {
            return Math.Abs(positionTicks - barrier.PrimaryPositionTicks) >=
                GetSeekDetectionThresholdTicks(runtime, barrier.AnchorUserId);
        }

        private static void CaptureAnchorPositionCandidate(
            RoomRuntime runtime,
            BarrierState barrier,
            SessionSnapshot anchor,
            DateTimeOffset now)
        {
            if (runtime == null || barrier == null || anchor == null ||
                HasCurrentRemoteSeek(runtime, barrier.AnchorUserId, anchor))
            {
                return;
            }

            if (barrier.AnchorPositionCandidateTicks.HasValue)
            {
                if (IsCurrentAnchorPositionCandidate(runtime, barrier, anchor) &&
                    !anchor.IsPaused &&
                    IsClearlyOutsideBarrierTarget(runtime, barrier, anchor.PositionTicks))
                {
                    barrier.AnchorPositionCandidateTicks = anchor.PositionTicks;
                }

                return;
            }

            if (!runtime.Previous.TryGetValue(barrier.AnchorUserId, out var previous) ||
                previous?.HasPosition != true ||
                (!previous.IsPaused && !anchor.IsPaused) ||
                !IsClearlyOutsideBarrierTarget(runtime, barrier, anchor.PositionTicks))
            {
                return;
            }

            double elapsedSeconds = Math.Max(0, (now - runtime.PreviousAtUtc.GetValueOrDefault()).TotalSeconds);
            double expectedPosition = previous.ProjectPositionTicks(elapsedSeconds);

            if (Math.Abs(anchor.PositionTicks - expectedPosition) <
                GetSeekDetectionThresholdTicks(runtime, barrier.AnchorUserId))
            {
                return;
            }

            barrier.AnchorPositionCandidateTicks = anchor.PositionTicks;
            barrier.AnchorPositionCandidateSessionId = anchor.SessionId;
            barrier.AnchorPositionCandidateItemId = anchor.ItemId;
            barrier.AnchorPositionCandidatePaused = anchor.IsPaused;
        }

        private static bool IsCurrentAnchorPositionCandidate(
            RoomRuntime runtime,
            BarrierState barrier,
            SessionSnapshot anchor)
        {
            return barrier?.AnchorPositionCandidateTicks.HasValue == true &&
                anchor != null &&
                string.Equals(
                    barrier.AnchorPositionCandidateSessionId,
                    anchor.SessionId,
                    StringComparison.OrdinalIgnoreCase) &&
                string.Equals(
                    barrier.AnchorPositionCandidateItemId,
                    anchor.ItemId,
                    StringComparison.OrdinalIgnoreCase) &&
                IsCurrentCommandIdentity(
                    runtime,
                    true,
                    barrier.AnchorUserId,
                    barrier.AnchorPositionCandidateSessionId,
                    barrier.AnchorPositionCandidateItemId,
                    anchor);
        }

        private static bool IsReadyToPromoteAnchorPositionCandidate(
            RoomRuntime runtime,
            BarrierState barrier,
            SessionSnapshot anchor)
        {
            if (!IsAnchorPositionCandidateAtCurrentPosition(runtime, barrier, anchor) ||
                !anchor.IsPaused ||
                !HasCurrentSuppressedCommand(runtime, barrier.AnchorUserId, anchor, RemoteCommands.Pause))
            {
                return false;
            }

            return true;
        }

        private static bool IsAnchorPositionCandidateAtCurrentPosition(
            RoomRuntime runtime,
            BarrierState barrier,
            SessionSnapshot anchor)
        {
            return IsCurrentAnchorPositionCandidate(runtime, barrier, anchor) &&
                !HasCurrentRemoteSeek(runtime, barrier.AnchorUserId, anchor) &&
                Math.Abs(anchor.PositionTicks - barrier.AnchorPositionCandidateTicks.Value) <=
                    SyncConstants.SeekToleranceTicks &&
                IsClearlyOutsideBarrierTarget(runtime, barrier, anchor.PositionTicks);
        }

        private static bool IsExplicitBarrierAnchorSeek(
            RoomRuntime runtime,
            BarrierState barrier,
            SessionSnapshot anchor,
            DateTimeOffset now)
        {
            if (runtime == null || barrier == null || anchor == null ||
                HasCurrentRemoteSeek(runtime, barrier.AnchorUserId, anchor))
            {
                return false;
            }

            if (IsReadyToPromoteAnchorPositionCandidate(runtime, barrier, anchor))
            {
                return true;
            }

            if (!runtime.Previous.TryGetValue(barrier.AnchorUserId, out var previous) ||
                previous?.HasPosition != true ||
                previous.IsPaused != anchor.IsPaused)
            {
                // A pause transition can include normal position movement while
                // the client applies the hold request; keep that movement as
                // the new observation baseline instead of re-anchoring.
                return false;
            }

            if (!IsClearlyOutsideBarrierTarget(runtime, barrier, anchor.PositionTicks))
            {
                // Returning to the locked target is convergence, not a new
                // anchor operation, even if the preceding snapshot was far
                // away because of normal pause latency.
                return false;
            }

            long threshold = GetSeekDetectionThresholdTicks(runtime, barrier.AnchorUserId);
            double elapsedSeconds = Math.Max(0, (now - runtime.PreviousAtUtc.GetValueOrDefault()).TotalSeconds);
            double expectedPosition = previous.ProjectPositionTicks(elapsedSeconds);

            return Math.Abs(anchor.PositionTicks - expectedPosition) >= threshold;
        }

        private static void RememberBarrierSnapshots(
            RoomRuntime runtime,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            runtime.RecordPreviousSnapshots(snapshots, now);
        }

        private void StartBarrier(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now,
            string anchorUserId = null,
            bool? primaryPausedOverride = null,
            bool fromMediaHandoff = false,
            bool fromAutomaticDriftRepair = false,
            double? automaticDriftSeconds = null)
        {
            string anchorUser = anchorUserId ?? room.PrimaryUserId;
            var anchor = snapshots[anchorUser];
            runtime.ClearMediaHandoff();
            runtime.ClearDriftTelemetry(clearAutoRepairHistory: false);
            runtime.State = RoomState.Barrier;
            runtime.Error = null;
            runtime.NotificationOperation = new object();
            runtime.StopNotificationOperation = null;
            runtime.RetryNotificationSent = false;
            runtime.Barrier = new BarrierState
            {
                Stage = BarrierStage.Pause,
                StartedAtUtc = now,
                AnchorUserId = anchorUser,
                PrimaryPositionTicks = anchor.PositionTicks,
                PrimaryPaused = primaryPausedOverride ?? anchor.IsPaused,
                RefreshPauseIntentBeforeFirstPause = !primaryPausedOverride.HasValue && snapshots.Values.Any(s => !s.HasPosition),
                ItemId = anchor.ItemId,
                PauseSent = false,
                SeekSent = false,
                SeekRetryDeadlineAtUtc = null,
                RestoreSent = false,
                FromMediaHandoff = fromMediaHandoff,
                FromAutomaticDriftRepair = fromAutomaticDriftRepair,
                AutomaticDriftSeconds = automaticDriftSeconds,
            };
            runtime.SyncItemId = anchor.ItemId;
            runtime.RecordDiagnosticEvent(
                "barrier_started", anchorUser, null, "entered",
                anchor.HasPosition ? (long?)anchor.PositionTicks : null, null, now);
            if (fromMediaHandoff)
            {
                runtime.RecordDiagnosticEvent(
                    "handoff_barrier_started", null, RemoteCommands.PlayItem, "started", null, null, now);
            }
            foreach (var pair in snapshots)
            {
                if (pair.Value != null)
                {
                    runtime.Barrier.SessionIds[pair.Key] = pair.Value.SessionId;
                }
            }
            runtime.Pending.Clear();
            runtime.WaitingPauseRetries.Clear();
            runtime.Suppressed.Clear();
            runtime.PauseAlign.Clear();
            RememberBarrierSnapshots(runtime, snapshots, now);
            _logger?.Info(
                $"Room {room.Id}: barrier started, anchor={anchorUser}, " +
                $"target={FormatPosition(anchor.PositionTicks)}s, paused={anchor.IsPaused}");
        }

        private void BarrierTick(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            if (runtime.Barrier == null)
            {
                StartBarrier(runtime, room, snapshots, now);
            }

            var barrier = runtime.Barrier;
            var members = room.JoinedParticipantUserIds;

            if (!snapshots.Values.All(s => s != null) ||
                snapshots.Values.Any(s => !string.Equals(s.ItemId, barrier.ItemId, StringComparison.OrdinalIgnoreCase)) ||
                barrier.SessionIds.Count != members.Count ||
                members.Any(user =>
                    !snapshots.TryGetValue(user, out var snapshot) ||
                    !barrier.SessionIds.TryGetValue(user, out var sessionId) ||
                    !HasSameIdentity(sessionId, barrier.ItemId, snapshot)))
            {
                RecordAutomaticDriftRepairFailure(runtime, now);
                runtime.ResetToWaiting();
                return;
            }

            bool positionsAvailable = snapshots.Values.All(s => s.HasPosition);
            switch (barrier.Stage)
            {
                case BarrierStage.Pause:
                    if (!barrier.PauseSent)
                    {
                        if (!positionsAvailable)
                        {
                            if ((now - barrier.StartedAtUtc).TotalSeconds >= SyncConstants.BarrierPositionReadyTimeoutSeconds)
                            {
                                ScheduleBarrierRetry(runtime, room.Id, "barrier waiting for playback position timed out", now);
                            }
                            return;
                        }

                        if (barrier.StartupFollowerPlayingHold)
                        {
                            if (HoldInitialPlayingFollowerBeforePause(runtime, room, barrier, snapshots, now))
                            {
                                return;
                            }
                        }


                        // A missing position may have delayed our first command.
                        // Capture local intent now if the barrier was waiting for it.
                        if (barrier.RefreshPauseIntentBeforeFirstPause)
                            barrier.PrimaryPaused = snapshots[barrier.AnchorUserId].IsPaused;

                        bool waitingForCommand = false;
                        bool allIssued = true;
                        string issueFailure = null;
                        foreach (var user in members)
                        {
                            if (snapshots[user].LastActivityDateUtc != default)
                            {
                                barrier.PauseActivityFloor[user] = snapshots[user].LastActivityDateUtc;
                            }
                            if (snapshots[user].IsPaused && !runtime.Pending.ContainsKey(user)) continue;
                            waitingForCommand = true;
                            if (!Issue(
                                runtime,
                                room,
                                user,
                                snapshots[user],
                                RemoteCommands.Pause,
                                null,
                                now,
                                out var failure))
                            {
                                allIssued = false;
                                issueFailure ??= failure;
                            }
                        }

                        if (!allIssued)
                        {
                            ScheduleBarrierRetry(
                                runtime,
                                room.Id,
                                issueFailure ?? "barrier pause command failed",
                                now);
                            return;
                        }

                        barrier.PauseSent = true;
                        // A command sent against this snapshot still needs a new
                        // poll acknowledgement, even if the transport returned.
                        if (waitingForCommand) return;
                    }

                    if (positionsAvailable && runtime.Pending.Count == 0 &&
                        members.All(u => snapshots[u].IsPaused && !IsOlderPauseObservation(barrier, u, snapshots[u])))
                    {
                        // The primary may continue playing until Emby applies the
                        // pause command. Re-anchor after both acknowledgements so
                        // the secondary does not seek to the stale start snapshot.
                        barrier.PrimaryPositionTicks = snapshots[barrier.AnchorUserId].PositionTicks;
                        barrier.Stage = BarrierStage.Seek;
                        barrier.StartedAtUtc = now;
                        EnsureSeekRetryDeadline(barrier, now);
                        RememberBarrierSnapshots(runtime, snapshots, now);
                        runtime.RecordDiagnosticEvent(
                            "barrier_stage_changed", barrier.AnchorUserId, null, "changed",
                            barrier.PrimaryPositionTicks, null, now);
                        goto case BarrierStage.Seek;
                    }

                    if (runtime.Pending.Count == 0 &&
                        (now - barrier.StartedAtUtc).TotalSeconds >= SyncConstants.BarrierTimeoutSeconds)
                    {
                        ScheduleBarrierRetry(runtime, room.Id, "barrier pause timed out", now);
                    }

                    return;

                case BarrierStage.Seek:
                    if (!positionsAvailable)
                    {
                        RememberBarrierSnapshots(runtime, snapshots, now);
                        if (IsSeekRetryBudgetExpired(barrier, now)) FailSeekBarrier(runtime, room.Id, now);
                        return;
                    }

                    var follower = room.GetOtherJoinedUserId(barrier.AnchorUserId);
                    var anchor = snapshots[barrier.AnchorUserId];
                    long target = barrier.PrimaryPositionTicks;
                    bool anyUnpaused = snapshots.Values.Any(snapshot => !snapshot.IsPaused);
                    EnsureSeekRetryDeadline(barrier, now);
                    CaptureAnchorPositionCandidate(runtime, barrier, anchor, now);
                    bool candidateAtPosition = IsAnchorPositionCandidateAtCurrentPosition(runtime, barrier, anchor);
                    bool candidateReady = IsReadyToPromoteAnchorPositionCandidate(runtime, barrier, anchor);
                    if (candidateReady || IsExplicitBarrierAnchorSeek(runtime, barrier, anchor, now))
                    {
                        // A new, clearly out-of-band anchor seek replaces the
                        // whole sequence. This deliberately clears the old
                        // follower Seek instead of overwriting it with a
                        // different command through Issue.
                        StartBarrier(
                            runtime,
                            room,
                            snapshots,
                            now,
                            barrier.AnchorUserId,
                            candidateAtPosition ? (bool?)barrier.AnchorPositionCandidatePaused : null);
                        _logger?.Info(
                            $"Room {room.Id}: anchor moved during barrier Seek; " +
                            "rebuilding barrier from the new anchor position");
                        BarrierTick(runtime, room, snapshots, now);
                        return;
                    }

                    RememberBarrierSnapshots(runtime, snapshots, now);

                    bool anchorReached =
                        Math.Abs(anchor.PositionTicks - target) <= SyncConstants.SeekToleranceTicks;
                    bool targetReached =
                        Math.Abs(snapshots[follower].PositionTicks - target) <= SyncConstants.SeekToleranceTicks;

                    if (anchorReached && targetReached && !anyUnpaused && runtime.Pending.Count == 0)
                    {
                        ClearAnchorPositionCandidate(barrier);
                        barrier.Stage = BarrierStage.Restore;
                        barrier.StartedAtUtc = now;
                        runtime.RecordDiagnosticEvent(
                            "barrier_stage_changed", barrier.AnchorUserId, null, "changed",
                            barrier.PrimaryPositionTicks, null, now);
                        goto case BarrierStage.Restore;
                    }

                    if (IsSeekRetryBudgetExpired(barrier, now))
                    {
                        FailSeekBarrier(runtime, room.Id, now);
                        return;
                    }

                    foreach (var user in members)
                    {
                        if (!snapshots[user].IsPaused &&
                            !(runtime.Pending.TryGetValue(user, out var pending) &&
                              pending.Command == RemoteCommands.Seek))
                        {
                            if (!Issue(
                                runtime,
                                room,
                                user,
                                snapshots[user],
                                RemoteCommands.Pause,
                                null,
                                now,
                                out var pauseFailure))
                            {
                                ScheduleBarrierRetry(
                                    runtime,
                                    room.Id,
                                    pauseFailure ?? "barrier pause command failed",
                                    now);
                                return;
                            }
                        }
                    }

                    // A pause issued in this round is only a hold request; the
                    // snapshot is still unpaused until the next poll. Never
                    // clear the seek cooldown or issue/replace a seek until all
                    // members have confirmed paused.
                    if (anyUnpaused)
                    {
                        return;
                    }

                    if (barrier.SeekRetryAtUtc.HasValue)
                    {
                        if (now < barrier.SeekRetryAtUtc.Value)
                        {
                            return;
                        }

                        barrier.SeekRetryAtUtc = null;
                        barrier.StartedAtUtc = now;
                        runtime.Error = null;
                        NotifyAutomaticBarrierRetry(runtime, room, snapshots, now);
                    }

                    if (!barrier.SeekSent)
                    {
                        if (!Issue(
                            runtime,
                            room,
                            follower,
                            snapshots[follower],
                            RemoteCommands.Seek,
                            target,
                            now,
                            out var failure))
                        {
                            ScheduleSeekBarrierRetry(
                                runtime,
                                room.Id,
                                failure ?? "barrier seek command failed",
                                now);
                            return;
                        }

                        barrier.SeekSent = true;
                        return;
                    }

                    if (runtime.Pending.Count == 0 &&
                        (now - barrier.StartedAtUtc).TotalSeconds >= SyncConstants.BarrierTimeoutSeconds)
                    {
                        ScheduleSeekBarrierRetry(runtime, room.Id, "barrier seek timed out", now);
                    }

                    return;

                case BarrierStage.Restore:
                    if (!barrier.RestoreSent)
                    {
                        string command = barrier.PrimaryPaused ? RemoteCommands.Pause : RemoteCommands.Unpause;
                        bool waitingForCommand = false;
                        bool allIssued = true;
                        string issueFailure = null;
                        foreach (var user in members)
                        {
                            if (snapshots[user].IsPaused == barrier.PrimaryPaused &&
                                !runtime.Pending.ContainsKey(user)) continue;
                            waitingForCommand = true;
                            if (!Issue(
                                runtime,
                                room,
                                user,
                                snapshots[user],
                                command,
                                null,
                                now,
                                out var failure))
                            {
                                allIssued = false;
                                issueFailure ??= failure;
                            }
                        }

                        if (!allIssued)
                        {
                            ScheduleBarrierRetry(
                                runtime,
                                room.Id,
                                issueFailure ?? $"barrier {command} command failed",
                                now);
                            return;
                        }

                        barrier.RestoreSent = true;
                        if (waitingForCommand) return;
                    }

                    bool desired = barrier.PrimaryPaused;
                    if (runtime.Pending.Count == 0 && members.All(u => snapshots[u].IsPaused == desired))
                    {
                        EnterWatching(runtime, room, barrier, snapshots, now);
                    }
                    else if (runtime.Pending.Count == 0 &&
                             (now - barrier.StartedAtUtc).TotalSeconds >= SyncConstants.BarrierTimeoutSeconds)
                    {
                        ScheduleBarrierRetry(runtime, room.Id, "barrier restore timed out", now);
                    }

                    return;
            }
        }

        private static void ClearStartupFollowerHold(BarrierState barrier, bool primaryPaused, DateTimeOffset now)
        {
            barrier.StartupFollowerPlayingHold = false;
            barrier.StartupObservationStartedAtUtc = null;
            barrier.StartupInitialPositionTicks = null;
            barrier.StartupSeekIssued = false;
            barrier.PrimaryPaused = primaryPaused;
            barrier.StartedAtUtc = now;
        }

        private bool HoldInitialPlayingFollowerBeforePause(
            RoomRuntime runtime,
            Room room,
            BarrierState barrier,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            var primary = snapshots[barrier.AnchorUserId];
            string followerUserId = room.GetOtherJoinedUserId(barrier.AnchorUserId);
            if (string.IsNullOrEmpty(followerUserId) ||
                !snapshots.TryGetValue(followerUserId, out var follower) ||
                follower == null ||
                !primary.IsPaused ||
                follower.IsPaused)
            {
                ClearStartupFollowerHold(barrier, primary.IsPaused, now);
                return false;
            }

            long targetTicks = primary.PositionTicks;
            barrier.PrimaryPositionTicks = targetTicks;
            bool withinTolerance = Math.Abs(follower.PositionTicks - targetTicks) <= SyncConstants.SeekToleranceTicks;

            if (!withinTolerance)
            {
                if (!barrier.StartupSeekIssued)
                {
                    if (!Issue(runtime, room, followerUserId, follower, RemoteCommands.Seek, targetTicks, now, out _))
                    {
                        // Fall back to standard Pause -> Seek -> Restore if the playing-state Seek cannot be issued.
                        ClearStartupFollowerHold(barrier, primary.IsPaused, now);
                        return false;
                    }

                    barrier.StartupSeekIssued = true;
                    barrier.StartupObservationStartedAtUtc = now;
                    barrier.StartupInitialPositionTicks = null;
                    barrier.StartedAtUtc = now;
                    return true;
                }

                if (runtime.Pending.ContainsKey(followerUserId))
                {
                    return true;
                }

                // Seek finished or cleared without reaching tolerance; fall back to standard Pause -> Seek.
                ClearStartupFollowerHold(barrier, primary.IsPaused, now);
                return false;
            }

            if (runtime.Pending.ContainsKey(followerUserId))
            {
                return true;
            }

            if (!barrier.StartupInitialPositionTicks.HasValue)
            {
                barrier.StartupInitialPositionTicks = follower.PositionTicks;
                barrier.StartupObservationStartedAtUtc = now;
                return true;
            }

            long advanceTicks = follower.PositionTicks - barrier.StartupInitialPositionTicks.Value;
            bool advanced = advanceTicks >= SyncConstants.StartupFollowerProgressTicks;
            double observedSeconds = barrier.StartupObservationStartedAtUtc.HasValue
                ? (now - barrier.StartupObservationStartedAtUtc.Value).TotalSeconds
                : 0;
            bool nearUpperTolerance = follower.PositionTicks >= targetTicks + (SyncConstants.SeekToleranceTicks / 2);
            bool readyToPause = advanced &&
                (observedSeconds >= SyncConstants.StartupFollowerMinObservationSeconds || nearUpperTolerance);
            bool timedOut = observedSeconds >= SyncConstants.StartupFollowerReadyTimeoutSeconds;

            if (!readyToPause && !timedOut)
            {
                return true;
            }

            ClearStartupFollowerHold(barrier, primary.IsPaused, now);
            return false;
        }

        private void WaitForEligiblePlayback(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            PauseOtherWhenWaiting(runtime, room, snapshots, now);
            runtime.State = RoomState.Waiting;
            runtime.Barrier = null;
            runtime.Previous.Clear();
        }

        private void PauseOtherWhenWaiting(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            PruneWaitingPauseRetries(runtime, snapshots);
            var onlinePlaying = snapshots
                .Where(p => p.Value != null && p.Value.Online && !p.Value.IsPaused)
                .ToList();

            if (onlinePlaying.Count == 0)
            {
                return;
            }

            if (onlinePlaying.Count == 1)
            {
                // A room may wait for the second participant while the first is
                // already playing; never interrupt a solo player (solo protection).
                return;
            }

            var previous = runtime.Previous;
            var changed = new HashSet<string>(
                onlinePlaying
                    .Where(p =>
                        previous.TryGetValue(p.Key, out var old) &&
                        !string.Equals(old.ItemId, p.Value.ItemId, StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.Key),
                StringComparer.OrdinalIgnoreCase);

            bool itemMismatch = onlinePlaying.Select(p => p.Value.ItemId).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            bool ratesOk = onlinePlaying.All(p => p.Value.HasNormalPlaybackRate);
            bool runtimeOk = onlinePlaying.Count == 2 &&
                onlinePlaying[0].Value.HasCompatibleRuntimeWith(onlinePlaying[1].Value.RunTimeTicks);
            bool unambiguousItemChange = itemMismatch && ratesOk && runtimeOk;

            var counterparts = onlinePlaying.Where(p => !changed.Contains(p.Key)).ToList();
            var targets = unambiguousItemChange && changed.Count == 1 && counterparts.Count == 1
                ? counterparts
                : onlinePlaying;

            foreach (var pair in targets)
            {
                if (runtime.Pending.TryGetValue(pair.Key, out var pending) &&
                    HasSameIdentity(pending.SessionId, pending.ItemId, pair.Value) &&
                    string.Equals(pending.Command, RemoteCommands.Pause, StringComparison.Ordinal))
                {
                    // The successful issue is already waiting for acknowledgement;
                    // do not turn the normal poll interval into another attempt.
                    continue;
                }

                if (runtime.WaitingPauseRetries.TryGetValue(pair.Key, out var retry))
                {
                    if (!IsCurrentWaitingPauseRetry(retry, pair.Value))
                    {
                        runtime.WaitingPauseRetries.Remove(pair.Key);
                        retry = null;
                    }
                    else if (retry.Exhausted || now < retry.NextAttemptAtUtc)
                    {
                        continue;
                    }
                }

                var attemptAt = GetCommandTime(runtime.PollClockStartedAtUtc, now);
                if (Issue(
                    runtime,
                    room,
                    pair.Key,
                    pair.Value,
                    RemoteCommands.Pause,
                    null,
                    now,
                    out _))
                {
                    RecordWaitingPauseAttempt(runtime, pair.Key, pair.Value, runtime.Pending[pair.Key].IssuedAtUtc);
                    continue;
                }

                RecordWaitingPauseAttempt(runtime, pair.Key, pair.Value, attemptAt);
            }
        }

        private static void RecordWaitingPauseAttempt(
            RoomRuntime runtime,
            string userId,
            SessionSnapshot snapshot,
            DateTimeOffset now)
        {
            if (!runtime.WaitingPauseRetries.TryGetValue(userId, out var retry) ||
                !IsCurrentWaitingPauseRetry(retry, snapshot))
            {
                retry = new WaitingPauseRetryState
                {
                    SessionId = snapshot.SessionId,
                    ItemId = snapshot.ItemId,
                    CapabilityKey = GetPauseCapabilityKey(snapshot),
                };
                runtime.WaitingPauseRetries[userId] = retry;
            }

            retry.Attempts++;
            retry.Exhausted = retry.Attempts >= SyncConstants.MaxWaitingPauseAttempts;
            retry.NextAttemptAtUtc = now.AddSeconds(SyncConstants.WaitingPauseRetryDelaySeconds);
            if (retry.Exhausted)
            {
                runtime.Error = WaitingPauseRetryLimitError;
            }
        }

        private void EnterWatching(
            RoomRuntime runtime,
            Room room,
            BarrierState barrier,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now,
            bool requirePlayingAlignment = false)
        {
            bool completedAutomaticDriftRepair = barrier?.FromAutomaticDriftRepair == true;
            double? automaticDriftSeconds = barrier?.AutomaticDriftSeconds;
            runtime.ClearTransientSessionRecovery();
            runtime.ClearRemoteControlRecovery();
            runtime.ClearDriftTelemetry(clearAutoRepairHistory: false);
            runtime.State = RoomState.Watching;
            runtime.Error = null;
            runtime.Barrier = null;
            runtime.Pending.Clear();
            runtime.WaitingPauseRetries.Clear();
            runtime.Suppressed.Clear();
            runtime.PauseAlign.Clear();
            runtime.RecordPreviousSnapshots(snapshots, now);
            runtime.SyncItemId = barrier.ItemId;
            runtime.RecordDiagnosticEvent(
                "entered_watching", null, null, "entered", barrier.PrimaryPositionTicks, null, now);
            if (barrier.FromMediaHandoff)
            {
                runtime.RecordDiagnosticEvent(
                    "handoff_completed", null, RemoteCommands.PlayItem, "completed", null, null, now);
            }
            if (completedAutomaticDriftRepair)
            {
                runtime.RecordDriftDiagnosticEvent(
                    "drift_auto_repair_completed",
                    "completed",
                    automaticDriftSeconds.GetValueOrDefault(),
                    now);
            }
            NotifyParticipants(
                room,
                snapshots,
                barrier.FromMediaHandoff ? "已跟随切换，同步完成" : "播放进度已对齐",
                now,
                includeAll: true,
                operation: runtime.NotificationOperation,
                expectedState: RoomState.Watching,
                isCurrent: (current, selected) => NotificationPairMatches(snapshots, selected) &&
                    RoomEligibility.IsPairEligible(selected) &&
                    (!requirePlayingAlignment || selected.Values.All(value => !value.IsPaused &&
                            HasCompatiblePlaybackCommands(value.Capabilities)) &&
                        snapshots.All(pair =>
                            string.Equals(pair.Value.MediaSourceId, selected[pair.Key].MediaSourceId, StringComparison.OrdinalIgnoreCase) &&
                            Math.Abs(pair.Value.RunTimeTicks - selected[pair.Key].RunTimeTicks) <= SyncConstants.MaxRuntimeDifferenceTicks) &&
                        Math.Abs((double)selected.Values.First().PositionTicks - selected.Values.Last().PositionTicks)
                            <= SyncConstants.SeekToleranceTicks));
            _logger?.Info(
                $"Room {room.Id}: entered Watching, members={string.Join(",", snapshots.Keys)}, " +
                $"primaryPaused={barrier.PrimaryPaused}");
        }

        private static bool TryHoldRemoteControlRecovery(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            RoomEligibilityEvaluation eligibility,
            DateTimeOffset now)
        {
            if (runtime == null || room == null || snapshots == null ||
                runtime.State != RoomState.Watching ||
                eligibility == null ||
                eligibility.IsEligible ||
                eligibility.FailureReason != RoomEligibilityFailureReason.RemoteControlUnsupportedOrMismatch)
            {
                runtime?.ClearRemoteControlRecovery();
                return false;
            }

            // A command already in flight must be handled by the normal
            // acknowledgement/retry path; do not hide it behind this grace
            // period.
            if (runtime.Pending.Count != 0)
            {
                runtime.ClearRemoteControlRecovery();
                return false;
            }

            if (!TryBuildRemoteControlRecoverySignature(
                runtime, room, snapshots, out var signature, out var affectedUserIds))
            {
                runtime.ClearRemoteControlRecovery();
                return false;
            }

            if (!runtime.RemoteControlRecoveryStartedAtUtc.HasValue)
            {
                runtime.StartRemoteControlRecovery(now, signature, affectedUserIds);
                return true;
            }

            if (!string.Equals(
                runtime.RemoteControlRecoverySignature,
                signature,
                StringComparison.Ordinal))
            {
                runtime.ClearRemoteControlRecovery();
                return false;
            }

            if ((now - runtime.RemoteControlRecoveryStartedAtUtc.Value).TotalSeconds >=
                SyncConstants.RemoteControlRecoveryGraceSeconds)
            {
                runtime.ClearRemoteControlRecovery();
                return false;
            }

            return true;
        }

        private static bool TryBuildRemoteControlRecoverySignature(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            out string signature,
            out IReadOnlyList<string> affectedUserIds)
        {
            signature = null;
            affectedUserIds = Array.Empty<string>();
            var members = room.JoinedParticipantUserIds;
            if (members == null || members.Count != 2 ||
                snapshots.Count != members.Count ||
                runtime.Previous.Count != members.Count ||
                string.IsNullOrEmpty(runtime.SyncItemId))
            {
                return false;
            }

            var affectedUsers = new List<string>();
            var identityParts = new List<string>();
            var currentValues = new List<SessionSnapshot>();
            foreach (var userId in members.OrderBy(user => user, StringComparer.OrdinalIgnoreCase))
            {
                if (!snapshots.TryGetValue(userId, out var current) || current == null ||
                    !runtime.Previous.TryGetValue(userId, out var previous) || previous == null ||
                    !current.Online || current.Stopped ||
                    string.IsNullOrEmpty(current.ItemId) ||
                    !string.Equals(current.ItemId, runtime.SyncItemId, StringComparison.OrdinalIgnoreCase) ||
                    !HasSameIdentity(previous.SessionId, previous.ItemId, current) ||
                    current.Capabilities?.SupportsRemoteControl != true ||
                    !current.HasNormalPlaybackRate ||
                    current.RunTimeTicks <= 0)
                {
                    return false;
                }

                currentValues.Add(current);
                if (previous.SupportsRemoteControl && !current.SupportsRemoteControl)
                {
                    affectedUsers.Add(userId);
                }

                identityParts.Add(
                    userId + "=" + current.SessionId + ":" + current.ItemId);
            }

            if (affectedUsers.Count == 0 ||
                Math.Abs(currentValues[0].RunTimeTicks - currentValues[1].RunTimeTicks) >
                    SyncConstants.MaxRuntimeDifferenceTicks)
            {
                return false;
            }

            signature = string.Join(
                "|",
                identityParts) +
                ";affected=" + string.Join(",", affectedUsers.OrderBy(user => user, StringComparer.OrdinalIgnoreCase));
            affectedUserIds = affectedUsers;
            return true;
        }

        private void WatchingTick(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            var members = room.JoinedParticipantUserIds;
            if (runtime.SyncItemId == null ||
                snapshots.Count != members.Count ||
                snapshots.Values.Any(s => s == null || !string.Equals(s.ItemId, runtime.SyncItemId, StringComparison.OrdinalIgnoreCase)))
            {
                runtime.ResetToWaiting();
                return;
            }
            var previous = runtime.Previous;
            if (runtime.PreviousAtUtc == null || previous.Count == 0)
            {
                runtime.RecordPreviousSnapshots(snapshots, now);
                return;
            }

            foreach (var user in members)
            {
                if (!snapshots.TryGetValue(user, out var current) || current == null ||
                    !previous.TryGetValue(user, out var old) || old == null ||
                    !string.Equals(old.SessionId, current.SessionId, StringComparison.OrdinalIgnoreCase))
                {
                    // A reconnect can keep the same item and position while
                    // still representing a different device session. Do not
                    // interpret that identity change as a seek or reuse the
                    // previous Watching barrier state.
                    runtime.ResetToWaiting();
                    return;
                }
            }

            string primary = room.PrimaryUserId;
            var pauseChanges = new List<(string userId, bool paused)>();
            var seekChanges = new List<(string userId, long positionTicks)>();

            foreach (var user in members)
            {
                if (!snapshots.TryGetValue(user, out var current) || current == null ||
                    !previous.TryGetValue(user, out var old) || old == null)
                {
                    continue;
                }

                runtime.Pending.TryGetValue(user, out var pending);
                var previousAt = runtime.PreviousAtUtc.Value;
                var positionObservedAt = runtime.PreviousPositionObservedAtUtc.TryGetValue(user, out var observedAt)
                    ? observedAt
                    : previousAt;
                var manualOrigin = pending?.IsManual == true ? pending.PlaybackSources?.FirstOrDefault() : null;
                if (manualOrigin != null && old.ObservedAtUtc <= manualOrigin.ObservedAtUtc &&
                    current.ObservedAtUtc >= manualOrigin.ObservedAtUtc)
                {
                    // The admin already saw this playback before issuing the command.
                    // Compare only changes observed after that sample.
                    old = manualOrigin;
                    previousAt = now - (current.ObservedAtUtc - manualOrigin.ObservedAtUtc);
                    positionObservedAt = previousAt;
                }

                runtime.Suppressed.TryGetValue(user, out var suppressed);
                bool suppressPause = false;
                bool suppressSeek = false;

                if (suppressed != null)
                {
                    if (suppressed.UntilUtc <= now)
                    {
                        runtime.Suppressed.Remove(user);
                    }
                    else if (IsCurrentCommandIdentity(
                        runtime,
                        true,
                        user,
                        suppressed.SessionId,
                        suppressed.ItemId,
                        current) &&
                        PendingMatcher.Matches(suppressed.Command, suppressed.PositionTicks, current))
                    {
                        suppressPause = suppressed.Command == RemoteCommands.Pause ||
                                        suppressed.Command == RemoteCommands.Unpause;
                        suppressSeek = suppressed.Command == RemoteCommands.Seek ||
                                       suppressPause;
                        runtime.Suppressed.Remove(user);
                    }
                }

                bool alreadyPendingPause = pending != null &&
                    (pending.Command == RemoteCommands.Pause || pending.Command == RemoteCommands.Unpause) &&
                    IsCurrentCommandIdentity(
                        runtime,
                        true,
                        user,
                        pending.SessionId,
                        pending.ItemId,
                        current) &&
                    PendingMatcher.Matches(pending, current);
                if (alreadyPendingPause)
                {
                    // A remote pause/resume acknowledgement may expose a
                    // large position movement in the same snapshot. It is
                    // still the command landing, not a local seek.
                    suppressSeek = true;
                }

                if (current.IsPaused != old.IsPaused)
                {
                    if (!suppressPause && !alreadyPendingPause)
                    {
                        pauseChanges.Add((user, current.IsPaused));
                        runtime.RecordDiagnosticEvent(
                            "manual_action", user,
                            current.IsPaused ? RemoteCommands.Pause : RemoteCommands.Unpause,
                            "observed", current.PositionTicks, null, now);
                    }
                }

                // Compare the current position with where the old snapshot says
                // playback should have reached during this polling interval. The
                // previous implementation compared only raw deltas, so a delayed
                // snapshot or a long poll interval could look like a manual seek.
                // Normal playback drift is intentionally not corrected here; only a
                // single, clearly out-of-band position jump is propagated.
                runtime.LastSeekAtUtc.TryGetValue(user, out var lastSeekAtUtc);
                long seekThresholdTicks = GetSeekDetectionThresholdTicks(runtime, user);
                if (IsManualSeek(old, current, previousAt, positionObservedAt, now, lastSeekAtUtc, seekThresholdTicks))
                {
                    bool pendingSeek = pending != null &&
                        pending.Command == RemoteCommands.Seek;
                    if (!suppressSeek && !pendingSeek)
                    {
                        seekChanges.Add((user, current.PositionTicks));
                        runtime.RecordDiagnosticEvent(
                            "manual_action", user, RemoteCommands.Seek, "observed",
                            current.PositionTicks, null, now);
                        _logger?.Info(
                            $"Room {room.Id}: manual seek detected for {user} " +
                            $"({FormatPosition(old.PositionTicks)}s -> {FormatPosition(current.PositionTicks)}s)");
                    }
                }
            }

            if (seekChanges.Count > 0)
            {
                var winner = seekChanges.FirstOrDefault(
                    c => string.Equals(c.userId, primary, StringComparison.OrdinalIgnoreCase));
                if (winner.userId == null)
                {
                    winner = seekChanges[0];
                }

                // A manual seek is handled as a fresh alignment barrier: pause
                // both sides, seek the other side to the seeker's position, wait
                // until it is in place, then restore. This matches the observed
                // reliable flow (pause -> drag -> both in place -> play) and
                // avoids live lead/stuck decisions that caused repeated
                // pause/seeks in real sessions.
                StartBarrier(runtime, room, snapshots, now, anchorUserId: winner.userId);
                BarrierTick(runtime, room, snapshots, now);
                // A seek cycle reports its result once, instead of each stage.
                _logger?.Info(
                    $"Room {room.Id}: manual seek from {winner.userId} to " +
                    $"{FormatPosition(winner.positionTicks)}s; starting align barrier");
            }
            else if (pauseChanges.Count > 0)
            {
                var winner = pauseChanges.FirstOrDefault(
                    c => string.Equals(c.userId, primary, StringComparison.OrdinalIgnoreCase));
                if (winner.userId == null)
                {
                    winner = pauseChanges[0];
                }

                if (HasPendingSeekForCurrentIdentity(runtime, snapshots))
                {
                    // Do not let a resume overwrite a Seek whose acknowledgement
                    // has not arrived. Rebuild the explicit Pause -> Seek ->
                    // confirmation -> Restore sequence from current snapshots.
                    StartBarrier(runtime, room, snapshots, now, winner.userId);
                    BarrierTick(runtime, room, snapshots, now);
                    _logger?.Info(
                        $"Room {room.Id}: pause change while Seek is pending; rebuilding align barrier");
                    return;
                }

                CancelSupersededPausePending(runtime, snapshots, members, winner.paused);

                if (winner.paused)
                {
                    // Defer alignment of the other side to the paused anchor's
                    // position (borrowed from syncplay's pause-snap idea); the
                    // target is stable because the anchor is paused.
                    snapshots.TryGetValue(winner.userId, out var winnerSnapshot);
                    foreach (var user in members)
                    {
                        if (!string.Equals(user, winner.userId, StringComparison.OrdinalIgnoreCase) &&
                            !runtime.PauseAlign.ContainsKey(user) &&
                            snapshots.TryGetValue(user, out var followerSnapshot) &&
                            followerSnapshot != null &&
                            winnerSnapshot != null)
                        {
                            runtime.PauseAlign[user] = new PauseAlignState
                            {
                                AnchorUserId = winner.userId,
                                AnchorSessionId = winnerSnapshot.SessionId,
                                AnchorItemId = winnerSnapshot.ItemId,
                                SessionId = followerSnapshot.SessionId,
                                ItemId = followerSnapshot.ItemId,
                                TargetPositionTicks = winnerSnapshot.HasPosition ? (long?)winnerSnapshot.PositionTicks : null,
                                CreatedAtUtc = now,
                            };
                        }
                    }
                }
                else
                {
                    // A resume invalidates any pending paused-position target.
                    runtime.PauseAlign.Clear();
                }

                string command = winner.paused ? RemoteCommands.Pause : RemoteCommands.Unpause;
                bool allIssued = true;
                string issueFailure = null;
                foreach (var user in members)
                {
                    if (!string.Equals(user, winner.userId, StringComparison.OrdinalIgnoreCase) &&
                        snapshots.TryGetValue(user, out var snapshot) && snapshot != null)
                    {
                        if (!Issue(runtime, room, user, snapshot, command, null, now, out var failure))
                        {
                            allIssued = false;
                            issueFailure ??= failure;
                        }
                    }
                }

                if (!allIssued)
                {
                    ScheduleBarrierRetry(
                        runtime,
                        room.Id,
                        issueFailure ?? $"{command} command failed",
                        now);
                    return;
                }

                _logger?.Info(
                    $"Room {room.Id}: pause change from {winner.userId} ({winner.paused}) propagated");
                // Pause/resume control is unchanged; routine stage toasts are omitted.
            }

            if (seekChanges.Count > 0 || pauseChanges.Count > 0)
            {
                runtime.CurrentDriftSeconds = null;
                runtime.DriftAboveRepairThresholdSinceUtc = null;
            }
            else if (TryObserveDriftAndMaybeRepair(runtime, room, snapshots, now))
            {
                return;
            }

            AlignPausedPeers(runtime, room, snapshots, now);

            runtime.RecordPreviousSnapshots(
                snapshots,
                now,
                preserveUnchangedPositionTimestamps: runtime.State == RoomState.Watching && seekChanges.Count == 0);
        }

        private bool TryObserveDriftAndMaybeRepair(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            if (runtime == null || room == null || snapshots == null ||
                runtime.State != RoomState.Watching ||
                runtime.Barrier != null ||
                runtime.Handoff != null ||
                runtime.Pending.Count != 0 ||
                runtime.Suppressed.Count != 0 ||
                runtime.Recovery != null ||
                room.JoinedParticipantUserIds == null ||
                room.JoinedParticipantUserIds.Count != 2)
            {
                if (runtime != null)
                {
                    runtime.DriftAboveRepairThresholdSinceUtc = null;
                    runtime.CurrentDriftSeconds = null;
                }
                return false;
            }

            string primaryUserId = room.PrimaryUserId;
            string participantUserId = room.GetOtherJoinedUserId(primaryUserId);
            if (string.IsNullOrEmpty(participantUserId) ||
                !snapshots.TryGetValue(primaryUserId, out var primary) ||
                !snapshots.TryGetValue(participantUserId, out var participant) ||
                primary == null ||
                participant == null ||
                !primary.Online ||
                !participant.Online ||
                primary.Stopped ||
                participant.Stopped ||
                primary.IsPaused ||
                participant.IsPaused ||
                !primary.HasNormalPlaybackRate ||
                !participant.HasNormalPlaybackRate ||
                !string.Equals(primary.ItemId, participant.ItemId, StringComparison.OrdinalIgnoreCase) ||
                !primary.HasPosition ||
                !participant.HasPosition ||
                primary.RunTimeTicks <= 0 ||
                participant.RunTimeTicks <= 0)
            {
                runtime.DriftAboveRepairThresholdSinceUtc = null;
                runtime.CurrentDriftSeconds = null;
                return false;
            }

            double previousAbsoluteDrift = runtime.CurrentDriftSeconds.HasValue
                ? Math.Abs(runtime.CurrentDriftSeconds.Value)
                : 0;
            double driftSeconds =
                (participant.PositionTicks - primary.PositionTicks) /
                (double)SessionSnapshot.TicksPerSecond;
            double absoluteDriftSeconds = Math.Abs(driftSeconds);
            runtime.CurrentDriftSeconds = driftSeconds;
            runtime.MaxObservedAbsoluteDriftSeconds = Math.Max(
                runtime.MaxObservedAbsoluteDriftSeconds,
                absoluteDriftSeconds);

            if (previousAbsoluteDrift < SyncConstants.DriftObserveThresholdSeconds &&
                absoluteDriftSeconds >= SyncConstants.DriftObserveThresholdSeconds)
            {
                runtime.RecordDriftDiagnosticEvent(
                    "drift_threshold_entered", "entered", driftSeconds, now);
            }
            else if (previousAbsoluteDrift >= SyncConstants.DriftObserveThresholdSeconds &&
                     absoluteDriftSeconds < SyncConstants.DriftObserveThresholdSeconds)
            {
                runtime.RecordDriftDiagnosticEvent(
                    "drift_threshold_cleared", "cleared", driftSeconds, now);
            }

            if (absoluteDriftSeconds < SyncConstants.DriftRepairThresholdSeconds)
            {
                runtime.DriftAboveRepairThresholdSinceUtc = null;
                return false;
            }

            if (runtime.LastAutoRepairAtUtc.HasValue &&
                (now - runtime.LastAutoRepairAtUtc.Value).TotalSeconds <
                    SyncConstants.DriftRepairCooldownSeconds)
            {
                runtime.DriftAboveRepairThresholdSinceUtc = null;
                return false;
            }

            if (!runtime.DriftAboveRepairThresholdSinceUtc.HasValue)
            {
                runtime.DriftAboveRepairThresholdSinceUtc = now;
                return false;
            }

            if ((now - runtime.DriftAboveRepairThresholdSinceUtc.Value).TotalSeconds <
                SyncConstants.DriftRepairHoldSeconds)
            {
                return false;
            }

            runtime.DriftAboveRepairThresholdSinceUtc = null;
            runtime.RecordAutoRepairStarted(now, driftSeconds);
            runtime.RecordDriftDiagnosticEvent(
                "drift_auto_repair_started", "started", driftSeconds, now);
            StartBarrier(
                runtime,
                room,
                snapshots,
                now,
                fromAutomaticDriftRepair: true,
                automaticDriftSeconds: driftSeconds);
            BarrierTick(runtime, room, snapshots, now);
            return true;
        }

        private static void CancelSupersededPausePending(
            RoomRuntime runtime,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            IReadOnlyList<string> members,
            bool desiredPaused)
        {
            string desiredCommand = desiredPaused ? RemoteCommands.Pause : RemoteCommands.Unpause;
            foreach (var user in members)
            {
                if (!runtime.Pending.TryGetValue(user, out var pending) ||
                    !snapshots.TryGetValue(user, out var snapshot) ||
                    !HasSameIdentity(pending.SessionId, pending.ItemId, snapshot) ||
                    (pending.Command != RemoteCommands.Pause && pending.Command != RemoteCommands.Unpause) ||
                    string.Equals(pending.Command, desiredCommand, StringComparison.Ordinal))
                {
                    continue;
                }

                // This is an explicit user pause/resume transition observed in
                // WatchingTick, so a stale opposite Pause/Unpause may be
                // cancelled deliberately. Seek is never cancelled here.
                runtime.Pending.Remove(user);
            }
        }

        private void AlignPausedPeers(
            RoomRuntime runtime,
            Room room,
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now)
        {
            foreach (var pair in runtime.PauseAlign.ToList())
            {
                string userId = pair.Key;
                var align = pair.Value;

                if (align == null ||
                    string.IsNullOrEmpty(align.AnchorUserId) ||
                    !snapshots.TryGetValue(align.AnchorUserId, out var anchor) ||
                    !snapshots.TryGetValue(userId, out var follower) ||
                    !HasSameIdentity(align.AnchorSessionId, align.AnchorItemId, anchor) ||
                    !HasSameIdentity(align.SessionId, align.ItemId, follower))
                {
                    runtime.PauseAlign.Remove(userId);
                    continue;
                }

                if ((now - align.CreatedAtUtc).TotalSeconds >= SyncConstants.PauseAlignTimeoutSeconds)
                {
                    runtime.PauseAlign.Remove(userId);
                    continue;
                }

                // Only seek while the anchor is still paused; a moving target
                // would make the follower miss by the command latency.
                if (!anchor.IsPaused)
                {
                    runtime.PauseAlign.Remove(userId);
                    continue;
                }

                if (!follower.IsPaused || !follower.HasPosition || !anchor.HasPosition)
                {
                    // Wait for the propagated pause and both positions before seeking.
                    continue;
                }

                if (runtime.Pending.ContainsKey(userId))
                {
                    // Wait for the pause acknowledgement (or an earlier seek)
                    // before issuing another command.
                    continue;
                }

                long target = anchor.PositionTicks;
                if (Math.Abs(follower.PositionTicks - target) <= SyncConstants.SeekToleranceTicks)
                {
                    runtime.PauseAlign.Remove(userId);
                    continue;
                }

                if (!Issue(
                    runtime,
                    room,
                    userId,
                    follower,
                    RemoteCommands.Seek,
                    target,
                    now,
                    out var failure))
                {
                    ScheduleBarrierRetry(
                        runtime,
                        room.Id,
                        failure ?? "Seek command failed",
                        now);
                    return;
                }

                runtime.PauseAlign.Remove(userId);
                _logger?.Info(
                    $"Room {room.Id}: aligned paused follower {userId} to " +
                    $"{FormatPosition(target)}s (anchor {align.AnchorUserId})");
            }
        }

        private static string FormatPosition(long? positionTicks)
        {
            if (positionTicks == null)
            {
                return "-";
            }

            return (positionTicks.Value / (double)SessionSnapshot.TicksPerSecond).ToString("0.0");
        }
    }
}
