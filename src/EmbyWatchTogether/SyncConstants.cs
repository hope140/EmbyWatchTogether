namespace Emby.Plugins.WatchTogether
{
    /// <summary>
    /// Ported sync thresholds from the Python reference implementation.
    /// </summary>
    public static class SyncConstants
    {
        public const long TicksPerSecond = 10_000_000L;

        public const long MaxRuntimeDifferenceTicks = 3 * TicksPerSecond;

        public const long SeekToleranceTicks = 2 * TicksPerSecond;

        public const long DriftThresholdTicks = 5 * TicksPerSecond;

        // External players often report a small position rewind (a few seconds)
        // shortly after a seek lands while re-basing their clock. A backward
        // jump smaller than this is ignored only while the user is inside the
        // seek calibration window (see SeekCalibrationWindowSeconds); outside
        // that window any backward jump is a real user seek.
        public const long ManualSeekBackwardToleranceTicks = 15 * TicksPerSecond;

        public const double SeekCalibrationWindowSeconds = 15.0;

        // Manual seek detection (both directions): the position must differ
        // from the expected playback projection by at least this much to count
        // as a user seek. 4s makes the common +/-5s player buttons symmetric
        // (a 5s forward jump exceeds the projection by only 4s because playback
        // itself advances during the poll interval).
        // The floor is raised for a user whose command acknowledgement latency
        // (rolling EMA, see RoomRuntime.AckLatencySeconds) is higher, so that a
        // stale snapshot for a slow client is not mistaken for a manual seek.
        public const double SeekDetectionFloorSeconds = 4.0;

        // An intermediate progress report may be followed by the rest of the
        // same delayed update. Do not carry this allowance into ordinary playback.
        internal const double ProgressCatchUpWindowSeconds = 1.0;

        // Upper bound for the measured per-user command acknowledgement latency
        // used to raise the seek detection threshold.
        public const double AckLatencyMaxSeconds = 10.0;

        // Pause propagation alignment: if the follower has not been aligned to
        // the paused anchor within this window, give up seeking it.
        public const double PauseAlignTimeoutSeconds = 10.0;

        public const double PlaybackRateTolerance = 0.010000001;

        public const double PendingTimeoutSeconds = 3.0;

        // Emby can acknowledge a command in the player before the next
        // SessionInfo snapshot exposes the new state. Keep this grace bounded
        // and apply it only after the one allowed retry in the initial barrier.
        public const double PendingRetryGraceSeconds = 1.0;

        public const int MaxPendingRetries = 1;

        public const double SuppressSeconds = 3.0;

        public const double BarrierTimeoutSeconds = 3.0;

        // Separate, longer readiness window while waiting for newly opened
        // clients to report their first valid playback position before Pause
        // can even be issued, so slow loaders (>6s) still align while stalled
        // sessions cannot hang in BarrierStage.Pause forever.
        public const double BarrierPositionReadyTimeoutSeconds = 15.0;

        // If startup fails after both clients are available, retry the barrier
        // automatically after a short cooldown instead of requiring a manual
        // resync action.
        public const double AutomaticBarrierRetryDelaySeconds = 3.0;

        // A Barrier Seek may be retried after a delivery failure or an
        // unconfirmed snapshot, but all attempts share one absolute budget.
        // This preserves the frozen Barrier target without allowing a seek
        // failure to loop forever.
        public const double BarrierSeekRetryBudgetSeconds = 15.0;

        // Waiting-state Pause attempts are retried at a bounded cadence. The
        // count includes the initial issue and later re-pauses after a client
        // resumes, so one identity/ability condition receives at most three
        // Pause calls.
        public const double WaitingPauseRetryDelaySeconds = 3.0;

        public const int MaxWaitingPauseAttempts = 3;

        // A Watching room may tolerate a brief raw remote-control capability
        // flap when effective capability evidence remains present. This does
        // not assert that a live WebSocket is usable.
        public const double RemoteControlRecoveryGraceSeconds = 8.0;

        // A Watching room may tolerate a short disappearance of an already
        // bound session. The expected SessionId and ItemId remain fixed for
        // this in-memory window; a replacement session never inherits it.
        public const double TransientRecoveryTimeoutSeconds = 10.0;

        public const double DriftObserveThresholdSeconds = 1.5;

        public const double DriftRepairThresholdSeconds = 3.0;

        public const double DriftRepairHoldSeconds = 5.0;

        // Limit the age of corroborating reports independently of the 5s hold.
        internal const double DriftEvidenceTimeoutSeconds = 30.0;

        // Allow one default server poll of timing jitter over a slow report interval.
        internal const double DriftProgressToleranceSeconds = SyncEngineOptions.DefaultPollIntervalSeconds;

        public const double DriftRepairCooldownSeconds = 120.0;

        // Participant initiated resync requests are coalesced for a short
        // interval so a double click cannot repeatedly rebuild the barrier.
        public const double ParticipantResyncCooldownSeconds = 3.0;

        // A primary stop followed by a new item inside the existing stop
        // debounce is a media transition, not a confirmed stop.
        public const double PrimaryItemTransitionGraceSeconds = 2.0;

        // A replacement primary session can arrive after the normal stop
        // debounce. Keep the original watching identities in memory long
        // enough to recover the media transition without delaying a real stop.
        public const double PrimaryItemTransitionRecoveryGraceSeconds = 10.0;

        // A PlayItem handoff must always leave a bounded state behind for the
        // next explicit resync to recover.
        public const double MediaHandoffTimeoutSeconds = 10.0;

        // Observe coherent new-item playback before pausing a loading player.
        // This is a server-side startup heuristic, not proof of a rendered frame.
        public const double MediaHandoffStartupObservationSeconds = 1.0;

        // When the primary is already paused and a follower joins in playing
        // state, wait briefly for actual position progress before pausing so
        // the client can finish buffering and render a frame instead of
        // spinning indefinitely.
        public const double StartupFollowerMinObservationSeconds = 1.0;

        public const double StartupFollowerReadyTimeoutSeconds = 5.0;

        public const long StartupFollowerProgressTicks = TicksPerSecond / 10;

    }
}
