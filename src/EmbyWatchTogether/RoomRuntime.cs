using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.Plugins.WatchTogether
{
    internal sealed class PrimaryItemTransitionCandidate
    {
        public DateTimeOffset StartedAtUtc { get; set; }

        public string PrimaryUserId { get; set; }

        public string SourceItemId { get; set; }

        public string ParticipantUserId { get; set; }

        public string ParticipantSessionId { get; set; }

        public long ParticipantRunTimeTicks { get; set; }
        internal PlaybackTermination ParticipantTermination { get; set; }
        public bool ControlWaitReported { get; set; }

    }

    /// <summary>
    /// Mutable per-room runtime state held in memory (persisted room metadata is
    /// the Room entity; runtime is rebuilt on restart).
    /// </summary>
    public sealed class RoomRuntime
    {
        // Last selected inputs for dispatch-time Stop revocation, under the room gate.
        private object _observationOwner;
        internal long LastObservationSequence { get; set; }
        internal long ManualCommandObservationFloor { get; set; }
        internal long? StopStartSequence { get; set; }
        internal int LastSnapshotFailureGeneration { get; set; }
        internal int LastSnapshotProtectionGeneration { get; set; }
        internal DateTimeOffset? PollClockStartedAtUtc { get; set; }
        internal bool DifferentVideoNoticeSent { get; set; }

        internal void UseObservationOwner(object owner)
        {
            if (ReferenceEquals(_observationOwner, owner)) return;
            _observationOwner = owner;
            LastObservationSequence = 0;
            LastSnapshotFailureGeneration = 0;
            LastSnapshotProtectionGeneration = 0;
            DifferentVideoNoticeSent = false;
        }

        internal IReadOnlyDictionary<string, SessionSnapshot> CommandSnapshots { get; set; }
        public RoomState State { get; set; } = RoomState.Waiting;

        /// <summary>
        /// Set when the session snapshot provider has been unavailable long
        /// enough that the room can no longer safely use its in-memory sync
        /// state. This is deliberately separate from <see cref="Error"/> so
        /// command failures remain visible to callers.
        /// </summary>
        public bool SnapshotUnavailable { get; private set; }

        internal bool SnapshotRecoveryPending { get; private set; }

        internal string SnapshotErrorBeforeProtection { get; private set; }

        public string Error { get; set; }

        internal DateTimeOffset? ParticipantResyncRequestedAtUtc { get; set; }

        internal string ParticipantResyncRequestedUserId { get; set; }

        internal RoomEligibilityFailureReason? LastEligibilityFailureReason { get; set; }

        internal string LastMultipleSessionDiagnosticSignature { get; set; }

        public Dictionary<string, PendingCommand> Pending { get; } =
            new Dictionary<string, PendingCommand>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, WaitingPauseRetryState> WaitingPauseRetries { get; } =
            new Dictionary<string, WaitingPauseRetryState>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, SuppressedCommand> Suppressed { get; } =
            new Dictionary<string, SuppressedCommand>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Rolling exponential moving average (seconds) of the time between a
        /// remote command being issued and its acknowledgement appearing in a
        /// SessionInfo snapshot, per user. Used to raise the manual-seek
        /// detection threshold for clients whose snapshots lag. Retained across
        /// resets because it describes the client, not the room state.
        /// </summary>
        public Dictionary<string, double> AckLatencySeconds { get; } =
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Pending pause-alignment targets per user (see <see cref="PauseAlignState"/>).
        /// </summary>
        public Dictionary<string, PauseAlignState> PauseAlign { get; } =
            new Dictionary<string, PauseAlignState>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Last time a Seek command was issued to each user. Used to ignore the
        /// small position rewind some players report shortly after a remote seek
        /// lands (clock re-basing) without ignoring real user seeks.
        /// </summary>
        public Dictionary<string, DateTimeOffset> LastSeekAtUtc { get; } =
            new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, SessionSnapshot> Previous { get; } =
            new Dictionary<string, SessionSnapshot>(StringComparer.OrdinalIgnoreCase);

        public DateTimeOffset? PreviousAtUtc { get; set; }

        /// <summary>
        /// Earliest UTC timestamp at which each user's current <see cref="Previous"/>
        /// playing position was observed without changing. Kept per user so a
        /// delayed progress report from one client is not mistaken for a manual
        /// seek after intervening polls refresh <see cref="PreviousAtUtc"/>.
        /// </summary>
        internal Dictionary<string, DateTimeOffset> PreviousPositionObservedAtUtc { get; } =
            new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);

        internal void ClearPreviousSnapshots()
        {
            Previous.Clear();
            PreviousPositionObservedAtUtc.Clear();
            PreviousAtUtc = null;
        }

        internal void RecordPreviousSnapshots(
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset now,
            bool preserveUnchangedPositionTimestamps = false)
        {
            Dictionary<string, SessionSnapshot> previousSnapshots = null;
            Dictionary<string, DateTimeOffset> previousTimestamps = null;
            DateTimeOffset? previousPollAtUtc = PreviousAtUtc;
            if (preserveUnchangedPositionTimestamps)
            {
                previousSnapshots = new Dictionary<string, SessionSnapshot>(
                    Previous,
                    StringComparer.OrdinalIgnoreCase);
                previousTimestamps = new Dictionary<string, DateTimeOffset>(
                    PreviousPositionObservedAtUtc,
                    StringComparer.OrdinalIgnoreCase);
            }

            Previous.Clear();
            PreviousPositionObservedAtUtc.Clear();
            if (snapshots != null)
            {
                foreach (var pair in snapshots)
                {
                    var current = pair.Value;
                    Previous[pair.Key] = current;
                    if (current == null)
                    {
                        continue;
                    }

                    if (preserveUnchangedPositionTimestamps &&
                        previousSnapshots.TryGetValue(pair.Key, out var old) &&
                        ShouldPreservePositionObservedAt(old, current))
                    {
                        if (previousTimestamps.TryGetValue(pair.Key, out var observedAt))
                        {
                            PreviousPositionObservedAtUtc[pair.Key] = observedAt;
                        }
                        else if (previousPollAtUtc.HasValue)
                        {
                            PreviousPositionObservedAtUtc[pair.Key] = previousPollAtUtc.Value;
                        }
                        else
                        {
                            PreviousPositionObservedAtUtc[pair.Key] = now;
                        }
                    }
                    else
                    {
                        PreviousPositionObservedAtUtc[pair.Key] = now;
                    }
                }
            }

            PreviousAtUtc = now;
        }

        private static bool ShouldPreservePositionObservedAt(
            SessionSnapshot previous,
            SessionSnapshot current)
        {
            return previous != null &&
                current != null &&
                previous.HasPosition &&
                current.HasPosition &&
                !previous.IsPaused &&
                !current.IsPaused &&
                previous.HasSameIdentity(current.SessionId, current.ItemId) &&
                Math.Abs(previous.PlaybackRate - current.PlaybackRate) <= SyncConstants.PlaybackRateTolerance &&
                previous.PositionTicks == current.PositionTicks;
        }

        // Transient in-memory grace period for a Watching room whose raw
        // remote-control flag briefly drops while effective capability evidence
        // remains present. This does not assert that a live WebSocket is usable.
        // SyncEngine binds this state to session/item identities.
        internal DateTimeOffset? RemoteControlRecoveryStartedAtUtc { get; private set; }

        internal string RemoteControlRecoverySignature { get; private set; }

        private readonly HashSet<string> _remoteControlRecoveryAffectedUserIds =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal IReadOnlyList<string> RemoteControlRecoveryAffectedUserIds
        {
            get { return _remoteControlRecoveryAffectedUserIds.ToList(); }
        }

        /// <summary>
        /// Short same-session disappearance recovery. This is runtime-only and
        /// is intentionally separate from the existing remote-control flag
        /// recovery window.
        /// </summary>
        public TransientSessionRecoveryState Recovery { get; private set; }

        public DateTimeOffset? MissingSessionSinceUtc { get; set; }

        internal PrimaryItemTransitionCandidate PrimaryItemTransitionCandidate { get; private set; }

        public double? CurrentDriftSeconds { get; internal set; }

        public double MaxObservedAbsoluteDriftSeconds { get; internal set; }

        public DateTimeOffset? DriftAboveRepairThresholdSinceUtc { get; internal set; }

        public DateTimeOffset? LastAutoRepairAtUtc { get; internal set; }

        public int AutoRepairCount { get; internal set; }

        public double? LastAutoRepairDriftSeconds { get; internal set; }

        public string SyncItemId { get; set; }

        public MediaHandoffState Handoff { get; private set; }

        internal SessionSnapshot HandoffControlRecoveryParticipant { get; set; }

        // Survives generic recovery/reset. Only an explicit room resync clears it.
        internal bool HandoffRequiresResync { get; set; }

        public BarrierState Barrier { get; set; }
        internal object NotificationOperation { get; set; } = new object();
        internal bool RetryNotificationSent { get; set; }
        // A confirmed stop resets alignment; its separate notice survives that reset and later polls.
        internal object StopNotificationOperation { get; set; }

        public DateTimeOffset? BarrierRetryAtUtc { get; set; }

        private readonly object _diagnosticsLock = new object();
        private readonly Dictionary<string, SessionSnapshot> _diagnosticSnapshots =
            new Dictionary<string, SessionSnapshot>(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<SyncDiagnosticEventRecord> _diagnosticEvents =
            new LinkedList<SyncDiagnosticEventRecord>();
        private DateTimeOffset? _diagnosticSnapshotsAtUtc;
        private SyncDiagnosticActionRecord _diagnosticLastAction;

        internal void RecordDiagnosticSnapshots(
            IReadOnlyDictionary<string, SessionSnapshot> snapshots,
            DateTimeOffset observedAtUtc)
        {
            lock (_diagnosticsLock)
            {
                _diagnosticSnapshots.Clear();
                if (snapshots != null)
                {
                    foreach (var pair in snapshots)
                    {
                        if (!string.IsNullOrEmpty(pair.Key) && pair.Value != null)
                        {
                            _diagnosticSnapshots[pair.Key] = CopySnapshot(pair.Value);
                        }
                    }
                }
                _diagnosticSnapshotsAtUtc = observedAtUtc;
            }
        }

        internal void RecordDiagnosticEvent(
            string type,
            string userId,
            string command,
            string result,
            long? positionTicks,
            double? latencySeconds,
            DateTimeOffset atUtc)
        {
            RecordDiagnosticEventCore(
                type, userId, command, result, positionTicks, latencySeconds, atUtc, null);
        }

        internal void RecordDriftDiagnosticEvent(
            string type,
            string result,
            double driftSeconds,
            DateTimeOffset atUtc)
        {
            RecordDiagnosticEventCore(
                type, null, null, result, null, null, atUtc, driftSeconds);
        }

        private void RecordDiagnosticEventCore(
            string type,
            string userId,
            string command,
            string result,
            long? positionTicks,
            double? latencySeconds,
            DateTimeOffset atUtc,
            double? driftSeconds)
        {
            if (string.IsNullOrWhiteSpace(type)) return;
            var record = new SyncDiagnosticEventRecord
            {
                Type = type.Trim(), UserId = userId, Command = SyncDiagnostics.NormalizeCommand(command),
                Result = SyncDiagnostics.NormalizeResult(result), PositionTicks = positionTicks,
                LatencySeconds = latencySeconds, DriftSeconds = driftSeconds, AtUtc = atUtc,
            };
            lock (_diagnosticsLock)
            {
                var last = _diagnosticEvents.Last?.Value;
                if (last != null && string.Equals(EventSignature(last), EventSignature(record), StringComparison.Ordinal))
                {
                    return;
                }
                _diagnosticEvents.AddLast(record);
                while (_diagnosticEvents.Count > SyncDiagnostics.MaxEvents)
                {
                    _diagnosticEvents.RemoveFirst();
                }
                _diagnosticLastAction = new SyncDiagnosticActionRecord
                {
                    Type = record.Type, UserId = record.UserId, Command = record.Command,
                    Result = record.Result, PositionTicks = record.PositionTicks,
                    LatencySeconds = record.LatencySeconds, DriftSeconds = record.DriftSeconds,
                    AtUtc = record.AtUtc,
                };
            }
        }

        internal void RecordDiagnosticAction(
            string type,
            string userId,
            string command,
            string result,
            long? positionTicks,
            double? latencySeconds,
            DateTimeOffset atUtc)
        {
            RecordDiagnosticEvent(type, userId, command, result, positionTicks, latencySeconds, atUtc);
        }

        internal SyncDiagnosticsRuntimeSnapshot CaptureDiagnostics()
        {
            lock (_diagnosticsLock)
            {
                return new SyncDiagnosticsRuntimeSnapshot
                {
                    Snapshots = _diagnosticSnapshots.ToDictionary(
                        pair => pair.Key,
                        pair => CopySnapshot(pair.Value),
                        StringComparer.OrdinalIgnoreCase),
                    SnapshotsAtUtc = _diagnosticSnapshotsAtUtc,
                    Events = _diagnosticEvents.Select(CopyEvent).ToList(),
                    LastAction = CopyAction(_diagnosticLastAction),
                };
            }
        }

        private static string EventSignature(SyncDiagnosticEventRecord record)
        {
            return string.Join("|", record.Type, record.UserId, record.Command, record.Result,
                record.PositionTicks?.ToString() ?? "", record.LatencySeconds?.ToString("0.###") ?? "",
                record.DriftSeconds?.ToString("0.###") ?? "");
        }

        private static SessionSnapshot CopySnapshot(SessionSnapshot source)
        {
            if (source == null) return null;
            return new SessionSnapshot(source.SessionId, source.UserId, source.ItemId, source.MediaSourceId,
                source.PositionTicks, source.RunTimeTicks, source.IsPaused, source.PlaybackRate,
                source.Stopped, source.SupportsRemoteControl,
                source.Capabilities ?? SessionCapabilityReport.None,
                source.LastActivityDateUtc);
        }

        private static SyncDiagnosticEventRecord CopyEvent(SyncDiagnosticEventRecord source)
        {
            return new SyncDiagnosticEventRecord
            {
                Type = source.Type, UserId = source.UserId, Command = source.Command, Result = source.Result,
                PositionTicks = source.PositionTicks, LatencySeconds = source.LatencySeconds, AtUtc = source.AtUtc,
                DriftSeconds = source.DriftSeconds,
            };
        }

        private static SyncDiagnosticActionRecord CopyAction(SyncDiagnosticActionRecord source)
        {
            return source == null ? null : new SyncDiagnosticActionRecord
            {
                Type = source.Type, UserId = source.UserId, Command = source.Command, Result = source.Result,
                PositionTicks = source.PositionTicks, LatencySeconds = source.LatencySeconds, AtUtc = source.AtUtc,
                DriftSeconds = source.DriftSeconds,
            };
        }

        internal void MarkUnavailable(string error)
        {
            NotificationOperation = new object();
            StopNotificationOperation = null;
            RetryNotificationSent = false;
            State = RoomState.Unavailable;
            Error = error;
            StopStartSequence = null;
            Barrier = null;
            Pending.Clear();
            WaitingPauseRetries.Clear();
            Suppressed.Clear();
            PauseAlign.Clear();
            LastSeekAtUtc.Clear();
            ClearPreviousSnapshots();
            MissingSessionSinceUtc = null;
            SyncItemId = null;
            BarrierRetryAtUtc = null;
            ParticipantResyncRequestedUserId = null;
            ClearMediaHandoff();
            ClearPrimaryItemTransitionCandidate();
            ClearTransientSessionRecovery();
            ClearRemoteControlRecovery();
            ClearDriftTelemetry(clearAutoRepairHistory: true);
        }

        internal void EnterSnapshotUnavailableProtection()
        {
            if (!SnapshotUnavailable)
            {
                SnapshotErrorBeforeProtection = Error;
            }
            SnapshotUnavailable = true;
            SnapshotRecoveryPending = false;
            State = RoomState.Waiting;
            Barrier = null;
            Pending.Clear();
            WaitingPauseRetries.Clear();
            Suppressed.Clear();
            PauseAlign.Clear();
            LastSeekAtUtc.Clear();
            ClearPreviousSnapshots();
            MissingSessionSinceUtc = null;
            SyncItemId = null;
            BarrierRetryAtUtc = null;
            Handoff = null;
            HandoffControlRecoveryParticipant = null;
            ClearPrimaryItemTransitionCandidate();
            ParticipantResyncRequestedUserId = null;
            ClearTransientSessionRecovery();
            ClearRemoteControlRecovery();
            ClearDriftTelemetry(clearAutoRepairHistory: true);
        }

        internal void ExitSnapshotUnavailableProtection()
        {
            SnapshotUnavailable = false;
            SnapshotRecoveryPending = true;
        }

        internal bool ConsumeSnapshotRecoveryError()
        {
            if (!SnapshotRecoveryPending)
            {
                return false;
            }

            SnapshotRecoveryPending = false;
            if (!string.IsNullOrEmpty(SnapshotErrorBeforeProtection) &&
                string.Equals(Error, SnapshotErrorBeforeProtection, StringComparison.Ordinal))
            {
                Error = null;
            }

            SnapshotErrorBeforeProtection = null;
            return true;
        }

        public void ResetToWaiting()
        {
            ResetToWaitingCore(preservePrimaryItemTransitionCandidate: false);
        }

        internal void ResetToWaitingPreservingPrimaryItemTransitionCandidate()
        {
            ResetToWaitingCore(preservePrimaryItemTransitionCandidate: true);
        }

        private void ResetToWaitingCore(bool preservePrimaryItemTransitionCandidate)
        {
            NotificationOperation = new object();
            if (!preservePrimaryItemTransitionCandidate) StopNotificationOperation = null;
            RetryNotificationSent = false;
            bool preserveStopIdentity = MissingSessionSinceUtc.HasValue;
            bool preserveAutoRepairHistory = Barrier?.FromAutomaticDriftRepair == true;
            State = RoomState.Waiting;
            Error = null;
            StopStartSequence = null;
            Barrier = null;
            Pending.Clear();
            WaitingPauseRetries.Clear();
            Suppressed.Clear();
            PauseAlign.Clear();
            LastSeekAtUtc.Clear();
            if (!preserveStopIdentity)
            {
                ClearPreviousSnapshots();
                SyncItemId = null;
            }
            BarrierRetryAtUtc = null;
            Handoff = null;
            HandoffControlRecoveryParticipant = null;
            if (!preservePrimaryItemTransitionCandidate)
            {
                ClearPrimaryItemTransitionCandidate();
            }
            ParticipantResyncRequestedUserId = null;
            ClearTransientSessionRecovery();
            ClearRemoteControlRecovery();
            ClearDriftTelemetry(clearAutoRepairHistory: !preserveAutoRepairHistory);
        }

        internal MediaHandoffState BeginMediaHandoff(
            string targetItemId,
            string sourceItemId,
            DateTimeOffset startedAtUtc,
            string primaryUserId,
            string primarySessionId,
            string participantUserId,
            string participantSessionId)
        {
            var previous = Handoff;
            HandoffControlRecoveryParticipant = null;
            long generation = (previous?.Generation ?? 0) + 1;
            Handoff = new MediaHandoffState
            {
                TargetItemId = targetItemId,
                SourceItemId = sourceItemId,
                StartedAtUtc = startedAtUtc,
                PrimaryUserId = primaryUserId,
                PrimarySessionId = primarySessionId,
                ParticipantUserId = participantUserId,
                ParticipantSessionId = participantSessionId,
                Generation = generation,
            };
            if (previous != null)
            {
                foreach (var itemId in previous.SupersededTargetItemIds)
                {
                    Handoff.SupersededTargetItemIds.Add(itemId);
                }

                if (!string.IsNullOrEmpty(previous.TargetItemId))
                {
                    Handoff.SupersededTargetItemIds.Add(previous.TargetItemId);
                }
            }
            return Handoff;
        }

        internal void ClearMediaHandoff()
        {
            Handoff = null;
            HandoffControlRecoveryParticipant = null;
        }

        internal void BeginPrimaryItemTransitionCandidate(
            DateTimeOffset startedAtUtc,
            string primaryUserId,
            string sourceItemId,
            string participantUserId,
            string participantSessionId,
            long participantRunTimeTicks)
        {
            PrimaryItemTransitionCandidate = new PrimaryItemTransitionCandidate
            {
                StartedAtUtc = startedAtUtc,
                PrimaryUserId = primaryUserId,
                SourceItemId = sourceItemId,
                ParticipantUserId = participantUserId,
                ParticipantSessionId = participantSessionId,
                ParticipantRunTimeTicks = participantRunTimeTicks,
            };
        }

        internal void ClearPrimaryItemTransitionCandidate()
        {
            PrimaryItemTransitionCandidate = null;
        }

        internal void ClearDriftTelemetry(bool clearAutoRepairHistory)
        {
            CurrentDriftSeconds = null;
            MaxObservedAbsoluteDriftSeconds = 0;
            DriftAboveRepairThresholdSinceUtc = null;
            if (clearAutoRepairHistory)
            {
                LastAutoRepairAtUtc = null;
                AutoRepairCount = 0;
                LastAutoRepairDriftSeconds = null;
            }
        }

        internal void RecordAutoRepairStarted(DateTimeOffset atUtc, double driftSeconds)
        {
            LastAutoRepairAtUtc = atUtc;
            AutoRepairCount++;
            LastAutoRepairDriftSeconds = driftSeconds;
        }

        internal void BeginTransientSessionRecovery(
            DateTimeOffset startedAtUtc,
            IEnumerable<string> missingUserIds,
            IReadOnlyDictionary<string, SessionSnapshot> previous)
        {
            var state = new TransientSessionRecoveryState
            {
                StartedAtUtc = startedAtUtc,
            };
            var missing = (missingUserIds ?? Enumerable.Empty<string>())
                .Where(userId => !string.IsNullOrWhiteSpace(userId))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(userId => userId, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (previous != null)
            {
                foreach (var pair in previous.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var snapshot = pair.Value;
                    if (snapshot == null)
                    {
                        continue;
                    }

                    state.Participants[pair.Key] = new TransientSessionRecoveryParticipant
                    {
                        UserId = pair.Key,
                        ExpectedSessionId = snapshot.SessionId,
                        ExpectedItemId = snapshot.ItemId,
                        LastKnownPositionTicks = snapshot.PositionTicks,
                        LastKnownPaused = snapshot.IsPaused,
                    };
                }
            }

            foreach (var userId in missing)
            {
                if (state.Participants.ContainsKey(userId))
                {
                    state.MissingUserIds.Add(userId);
                }
            }

            var firstMissingUserId = state.MissingUserIds.Count == 1
                ? state.MissingUserIds[0]
                : null;
            if (firstMissingUserId != null &&
                state.Participants.TryGetValue(firstMissingUserId, out var first))
            {
                state.MissingUserId = first.UserId;
                state.ExpectedSessionId = first.ExpectedSessionId;
                state.ExpectedItemId = first.ExpectedItemId;
                state.LastKnownPositionTicks = first.LastKnownPositionTicks;
                state.LastKnownPaused = first.LastKnownPaused;
            }

            Recovery = state;
        }

        internal void ClearTransientSessionRecovery()
        {
            Recovery = null;
        }

        internal void StartRemoteControlRecovery(
            DateTimeOffset startedAtUtc,
            string signature,
            IEnumerable<string> affectedUserIds)
        {
            RemoteControlRecoveryStartedAtUtc = startedAtUtc;
            RemoteControlRecoverySignature = signature;
            _remoteControlRecoveryAffectedUserIds.Clear();
            if (affectedUserIds != null)
            {
                foreach (var userId in affectedUserIds.Where(id => !string.IsNullOrWhiteSpace(id)))
                {
                    _remoteControlRecoveryAffectedUserIds.Add(userId);
                }
            }
        }

        internal void ClearRemoteControlRecovery()
        {
            RemoteControlRecoveryStartedAtUtc = null;
            RemoteControlRecoverySignature = null;
            _remoteControlRecoveryAffectedUserIds.Clear();
        }
    }
}
