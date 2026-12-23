using System;
using MediaBrowser.Controller.Session;

namespace Emby.Plugins.WatchTogether
{
    /// <summary>
    /// Frozen scalar observations of one Emby session used by room coordination.
    /// A received Stop can revoke a snapshot's playback without changing its scalars.
    /// </summary>
    public sealed class SessionSnapshot
    {
        public const long TicksPerSecond = 10_000_000L;

        public SessionSnapshot(
            string sessionId,
            string userId,
            string itemId,
            string mediaSourceId,
            long positionTicks,
            long runTimeTicks,
            bool isPaused,
            double playbackRate,
            bool stopped,
            bool supportsRemoteControl,
            SessionCapabilityReport capabilities,
            DateTimeOffset lastActivityDateUtc = default)
        {
            SessionId = sessionId ?? string.Empty;
            UserId = userId ?? string.Empty;
            ItemId = itemId ?? string.Empty;
            MediaSourceId = mediaSourceId ?? string.Empty;
            PositionTicks = Math.Max(0, positionTicks);
            RunTimeTicks = Math.Max(0, runTimeTicks);
            IsPaused = isPaused;
            PlaybackRate = playbackRate > 0 ? playbackRate : 1.0;
            Stopped = stopped;
            Capabilities = capabilities ?? new SessionCapabilityReport(false, Array.Empty<string>());
            SupportsRemoteControl = supportsRemoteControl;
            LastActivityDateUtc = lastActivityDateUtc;
            WasOnlineWhenObserved = Online;
        }

        public string SessionId { get; }

        public string UserId { get; }

        public string ItemId { get; }

        public string MediaSourceId { get; }

        // Presentation metadata only. Preserve the engine's existing scalar defaults.
        internal DateTimeOffset ObservedAtUtc { get; } = DateTimeOffset.UtcNow;
        internal bool HasPlayState { get; private set; } = true;
        internal bool HasPosition { get; private set; } = true;

        public long PositionTicks { get; }

        public long RunTimeTicks { get; }

        public bool IsPaused { get; }

        public double PlaybackRate { get; }

        private bool _stopped;
        // Scalar observations remain frozen. A received Stop may revoke their use.
        internal PlaybackTermination Termination { get; set; }
        internal bool PlaybackTerminated => Termination?.IsStopped ?? false;
        internal bool PlaybackSuperseded => Termination?.IsSuperseded ?? false;
        internal bool PlaybackInvalidated => PlaybackTerminated || PlaybackSuperseded;

        internal static bool CanDispatch(SessionSnapshot target, SessionSnapshot[] sources, bool requireLiveSources)
        {
            if (target.PlaybackInvalidated) return false;
            if (sources != null)
                foreach (var source in sources)
                    if (source?.PlaybackSuperseded == true ||
                        (requireLiveSources && source?.PlaybackTerminated == true)) return false;
            return true;
        }

        internal bool IsDifferentPlayback(SessionSnapshot current) =>
            PlaybackInvalidated ||
            (PlaybackStartSequence != 0 && current.PlaybackStartSequence != 0 &&
             PlaybackStartSequence != current.PlaybackStartSequence);

        public bool Stopped { get => _stopped || PlaybackTerminated; private set => _stopped = value; }

        public bool SupportsRemoteControl { get; }

        public SessionCapabilityReport Capabilities { get; }

        public DateTimeOffset LastActivityDateUtc { get; }

        public bool Online => !string.IsNullOrEmpty(SessionId) && !Stopped;

        // Historical evidence only; never use this to authorize a command.
        // Revoking the playback must not erase a previously observed item.
        internal bool WasOnlineWhenObserved { get; private set; }
        internal long PlaybackStartSequence { get; set; }
        internal bool HasExplicitPlaybackStart => Termination == null || Termination.HasStarted;

        public double PositionSeconds => PositionTicks / (double)TicksPerSecond;

        internal bool HasNormalPlaybackRate =>
            Math.Abs(PlaybackRate - 1.0) <= SyncConstants.PlaybackRateTolerance;

        internal bool HasCompatibleRuntimeWith(long otherRunTimeTicks) =>
            RunTimeTicks > 0 && otherRunTimeTicks > 0 &&
            Math.Abs(RunTimeTicks - otherRunTimeTicks) <= SyncConstants.MaxRuntimeDifferenceTicks;

        internal bool HasSameIdentity(string sessionId, string itemId) =>
            !string.IsNullOrEmpty(sessionId) &&
            !string.IsNullOrEmpty(itemId) &&
            string.Equals(SessionId, sessionId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(ItemId, itemId, StringComparison.OrdinalIgnoreCase);

        internal double ProjectPositionTicks(double elapsedSeconds) =>
            IsPaused
                ? PositionTicks
                : PositionTicks + elapsedSeconds * PlaybackRate * TicksPerSecond;

        public static SessionSnapshot FromSessionInfo(SessionInfo session, string userId = null)
            => FromSessionInfo(session, userId, null);

        internal static SessionSnapshot FromSessionInfo(SessionInfo session, string userId, StoppedPlaybackFilter filter)
        {
            if (session == null)
            {
                return null;
            }

            var playState = session.PlayState;
            var termination = filter?.Bind(session, playState);
            var item = session.NowPlayingItem;
            if (!ReferenceEquals(playState, session.PlayState)) return null;

            string itemId = string.Empty;
            long? runTimeTicks = null;
            if (item != null)
            {
                itemId = item.Id ?? string.Empty;
                runTimeTicks = item.RunTimeTicks;
            }

            // The C# PlayerStateInfo has no IsStopped flag; a missing
            // NowPlayingItem is the server-side equivalent of stopped.
            bool stopped = string.IsNullOrEmpty(itemId);

            double rate = playState?.PlaybackRate ?? 0;
            long position = playState?.PositionTicks ?? 0;
            bool isPaused = playState?.IsPaused ?? false;
            string mediaSourceId = playState?.MediaSourceId ?? string.Empty;

            var capabilities = CapabilityProbe.Probe(session);
            if (!ReferenceEquals(playState, session.PlayState)) return null;

            var snapshot = new SessionSnapshot(
                session.Id,
                userId ?? session.UserId,
                itemId,
                mediaSourceId,
                position,
                runTimeTicks ?? 0,
                isPaused,
                rate,
                stopped,
                session.SupportsRemoteControl,
                capabilities,
                session.LastActivityDate);
            snapshot.HasPlayState = playState != null;
            snapshot.HasPosition = playState?.PositionTicks >= 0;
            snapshot.Termination = termination;
            snapshot.PlaybackStartSequence = termination?.StartSequence ?? 0;
            snapshot.WasOnlineWhenObserved = snapshot.Online;
            return snapshot;
        }
    }
}
