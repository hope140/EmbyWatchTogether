using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.Plugins.WatchTogether
{
    public sealed partial class SyncEngine
    {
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
            // Preflight both targets before issuing any Pause. During a playing
            // startup Seek the host may resume (and pause again) before the ACK.
            // ObservePending owns the original deadline and retries. No plugin
            // Pause has been sent yet, so the latest host intent is authoritative.
            if (barrier.StartupSeekIssued && followerUserId != null &&
                runtime.Pending.TryGetValue(followerUserId, out var startupSeek) &&
                startupSeek.Command == RemoteCommands.Seek)
            {
                barrier.PrimaryPaused = primary.IsPaused;
                return true;
            }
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
    }
}
