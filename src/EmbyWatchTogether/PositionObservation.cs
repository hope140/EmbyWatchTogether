using System;

namespace Emby.Plugins.WatchTogether
{
    /// <summary>
    /// Timing of one user's last distinct position. Re-reading the same SDK value
    /// is not a new progress report. The snapshot itself stays in RoomRuntime.Previous.
    /// </summary>
    internal readonly struct PositionObservation
    {
        internal PositionObservation(DateTimeOffset observedAtUtc)
            : this(observedAtUtc, 0, default) { }

        private PositionObservation(DateTimeOffset observedAtUtc, double catchUpTicks, DateTimeOffset catchUpUntilUtc,
            (long DurationTicks, double Rate) steadyInterval = default)
        {
            ObservedAtUtc = observedAtUtc;
            _catchUpTicks = catchUpTicks;
            _catchUpUntilUtc = catchUpUntilUtc;
            _steadyInterval = steadyInterval;
        }

        internal DateTimeOffset ObservedAtUtc { get; }
        private readonly double _catchUpTicks;
        private readonly DateTimeOffset _catchUpUntilUtc;
        private readonly (long DurationTicks, double Rate) _steadyInterval;

        // Interpolate the newer player's progress back to the older report.
        // Both players must have advanced normally, and the target time must
        // fall strictly between two distinct reports on the newer side.
        internal bool TryInterpolateSince(PositionObservation older, out double advanceTicks)
        {
            var gap = ObservedAtUtc - older.ObservedAtUtc;
            advanceTicks = 0;
            if (older._steadyInterval.DurationTicks == 0 ||
                gap.Ticks <= 0 || gap.Ticks >= _steadyInterval.DurationTicks) return false;

            advanceTicks = gap.Ticks * _steadyInterval.Rate;
            return true;
        }

        internal PositionObservation Next(SessionSnapshot previous, SessionSnapshot current, DateTimeOffset now)
        {
            if (previous?.HasPosition != true || current?.HasPosition != true ||
                previous.IsPaused || current.IsPaused ||
                !previous.HasSameIdentity(current.SessionId, current.ItemId) ||
                previous.IsDifferentPlayback(current) ||
                !string.Equals(previous.MediaSourceId, current.MediaSourceId, StringComparison.OrdinalIgnoreCase) ||
                Math.Abs(previous.PlaybackRate - current.PlaybackRate) > SyncConstants.PlaybackRateTolerance)
                return new PositionObservation(now);

            if (previous.PositionTicks == current.PositionTicks) return this;
            if (current.PositionTicks < previous.PositionTicks) return new PositionObservation(now);

            // A delayed player can report a small intermediate step before the
            // actual catch-up. Keep only the remaining natural distance and never
            // renew a burst's deadline just because another partial report arrived.
            var interval = now - ObservedAtUtc;
            double expected = previous.ProjectPositionTicks(Math.Max(0, interval.TotalSeconds));
            if (now <= _catchUpUntilUtc && _catchUpTicks > 0)
                return new PositionObservation(now, Math.Max(0, expected + _catchUpTicks - current.PositionTicks), _catchUpUntilUtc);

            double missing = expected - current.PositionTicks;
            if (interval.TotalSeconds > SyncConstants.DriftRepairHoldSeconds &&
                interval.TotalSeconds < SyncConstants.DriftEvidenceTimeoutSeconds &&
                Math.Abs(missing) <= SyncConstants.DriftProgressToleranceSeconds * SessionSnapshot.TicksPerSecond)
            {
                double measuredRate = (current.PositionTicks - previous.PositionTicks) / (double)interval.Ticks;
                return new PositionObservation(now, 0, default, (interval.Ticks, measuredRate));
            }

            return missing >= SyncConstants.SeekDetectionFloorSeconds * SessionSnapshot.TicksPerSecond
                ? new PositionObservation(now, missing, now.AddSeconds(SyncConstants.ProgressCatchUpWindowSeconds))
                : new PositionObservation(now);
        }

        internal bool IsManualSeek(SessionSnapshot previous, SessionSnapshot current, SessionSnapshot peer,
            DateTimeOffset previousPoll, DateTimeOffset now, DateTimeOffset? lastSeek, long threshold)
        {
            if (previous?.HasPosition != true || current?.HasPosition != true ||
                Math.Abs(previous.PlaybackRate - current.PlaybackRate) > SyncConstants.PlaybackRateTolerance)
                return false;

            double pollSeconds = Math.Max(0, (now - previousPoll).TotalSeconds);
            if (current.PositionTicks < previous.PositionTicks)
            {
                long rewind = previous.PositionTicks - current.PositionTicks;
                if (rewind < SyncConstants.ManualSeekBackwardToleranceTicks && lastSeek.HasValue &&
                    (now - lastSeek.Value).TotalSeconds < SyncConstants.SeekCalibrationWindowSeconds)
                    return false;

                // A normal poll also includes the playback that preceded the skip.
                // A gap long enough to trigger the threshold by itself proves no rewind.
                double advance = pollSeconds * previous.PlaybackRate * SessionSnapshot.TicksPerSecond;
                return rewind >= threshold || (!previous.IsPaused && !current.IsPaused &&
                    advance < threshold && rewind + advance >= threshold);
            }

            // A stall can consume the entire interval. Even after a long poll or
            // remote-control recovery, zero/slow forward motion is never a rewind.
            if (current.PositionTicks == previous.PositionTicks) return false;
            double elapsed = previous.IsPaused
                ? (current.IsPaused ? 0 : pollSeconds)
                : Math.Max(pollSeconds, (now - ObservedAtUtc).TotalSeconds);
            double maximum = previous.PositionTicks + elapsed * previous.PlaybackRate * SessionSnapshot.TicksPerSecond;
            double excess = current.PositionTicks - maximum;
            if (excess < threshold) return false;

            // Only ignore a second burst when the old gap explains it AND the
            // players already agree. A genuine jump away from the peer still wins.
            return !(now <= _catchUpUntilUtc && _catchUpTicks > 0 &&
                excess <= _catchUpTicks + SyncConstants.SeekToleranceTicks &&
                peer?.HasPosition == true && peer.IsPaused == current.IsPaused &&
                Math.Abs(peer.PositionTicks - current.PositionTicks) <= SyncConstants.SeekToleranceTicks);
        }
    }
}
