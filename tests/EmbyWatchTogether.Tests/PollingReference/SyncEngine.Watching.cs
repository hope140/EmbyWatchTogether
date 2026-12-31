using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.Plugins.WatchTogether
{
    public sealed partial class SyncEngine
    {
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
                var position = runtime.PreviousPosition(user);
                var manualOrigin = pending?.IsManual == true ? pending.PlaybackSources?.FirstOrDefault() : null;
                if (manualOrigin != null && old.ObservedAtUtc <= manualOrigin.ObservedAtUtc &&
                    current.ObservedAtUtc >= manualOrigin.ObservedAtUtc)
                {
                    // The admin already saw this playback before issuing the command.
                    // Compare only changes observed after that sample.
                    old = manualOrigin;
                    previousAt = now - (current.ObservedAtUtc - manualOrigin.ObservedAtUtc);
                    position = new PositionObservation(previousAt);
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

                runtime.LastSeekAtUtc.TryGetValue(user, out var lastSeekAtUtc);
                long seekThresholdTicks = GetSeekDetectionThresholdTicks(runtime, user);
                var peer = snapshots[string.Equals(user, members[0], StringComparison.OrdinalIgnoreCase)
                    ? members[1] : members[0]];
                if (position.IsManualSeek(old, current, peer, previousAt, now, lastSeekAtUtc, seekThresholdTicks))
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
                runtime.ClearDriftHold();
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
                    runtime.ClearDriftHold();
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
                runtime.ClearDriftHold();
                runtime.CurrentDriftSeconds = null;
                return false;
            }

            double previousAbsoluteDrift = Math.Abs(runtime.CurrentDriftSeconds.GetValueOrDefault());
            long driftTicks = participant.PositionTicks - primary.PositionTicks;
            double driftSeconds = driftTicks / (double)SessionSnapshot.TicksPerSecond;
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

            if (runtime.LastAutoRepairAtUtc.HasValue &&
                (now - runtime.LastAutoRepairAtUtc.Value).TotalSeconds < SyncConstants.DriftRepairCooldownSeconds)
            {
                runtime.ClearDriftHold();
                return false;
            }

            // Expire before evaluating this poll, even if both positions are
            // cached. A deliberately long polling interval still needs two polls.
            if (runtime.DriftAboveRepairThresholdSinceUtc.HasValue)
            {
                var age = now - runtime.LastDriftPair.AtUtc;
                if (age < TimeSpan.Zero || (age.TotalSeconds >= SyncConstants.DriftEvidenceTimeoutSeconds &&
                    age.TotalMilliseconds >= 2.0 * GetPollTimeoutMilliseconds()))
                    runtime.ClearDriftHold();
            }

            if (!runtime.DriftAboveRepairThresholdSinceUtc.HasValue &&
                absoluteDriftSeconds < SyncConstants.DriftRepairThresholdSeconds) return false;

            var primaryProgress = runtime.ObservePosition(primaryUserId, primary, now);
            var participantProgress = runtime.ObservePosition(participantUserId, participant, now);
            bool primaryNewer = primaryProgress.ObservedAtUtc > participantProgress.ObservedAtUtc;
            var newer = primaryNewer ? primaryProgress : participantProgress;
            var older = primaryNewer ? participantProgress : primaryProgress;
            if (newer.ObservedAtUtc != now) return false;

            // Keep the correction in media ticks so a fractional report skew
            // cannot move an exact three-second gap below the threshold.
            var skew = now - older.ObservedAtUtc;
            double advanceTicks;
            if (skew.TotalSeconds <= SyncConstants.DriftRepairHoldSeconds)
                advanceTicks = skew.Ticks * (primaryNewer ? participant.PlaybackRate : primary.PlaybackRate);
            else if (!newer.TryInterpolateSince(older, out advanceTicks))
                return false;

            double alignedTicks = driftTicks + (primaryNewer ? advanceTicks : -advanceTicks);
            if (older.ObservedAtUtc <= runtime.LastDriftPair.AtUtc)
            {
                // A delayed player may finish a burst before its peer reports
                // again. It can cancel the hold, never confirm or reverse it.
                var lagging = runtime.LastDriftPair.Direction > 0 ? primaryProgress : participantProgress;
                if (lagging.ObservedAtUtc == now &&
                    Math.Abs(driftTicks) <= SyncConstants.SeekToleranceTicks &&
                    Math.Abs(alignedTicks) <= SyncConstants.SeekToleranceTicks)
                    runtime.ClearDriftHold();
                return false;
            }

            if (Math.Abs(alignedTicks) < SyncConstants.DriftRepairThresholdSeconds * SessionSnapshot.TicksPerSecond)
            {
                runtime.ClearDriftHold();
                return false;
            }

            int direction = Math.Sign(alignedTicks);
            if (runtime.DriftAboveRepairThresholdSinceUtc.HasValue && runtime.LastDriftPair.Direction != direction)
                runtime.ClearDriftHold();

            // A report just before its peer's next tick can understate the gap.
            // Projection alone cannot authorize a repair or consume this pair.
            if (absoluteDriftSeconds < SyncConstants.DriftRepairThresholdSeconds ||
                Math.Sign(driftSeconds) != direction) return false;

            runtime.DriftAboveRepairThresholdSinceUtc ??= now;
            runtime.LastDriftPair = (now, direction);

            if ((now - runtime.DriftAboveRepairThresholdSinceUtc.Value).TotalSeconds < SyncConstants.DriftRepairHoldSeconds)
            {
                return false;
            }

            runtime.ClearDriftHold();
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
    }
}
