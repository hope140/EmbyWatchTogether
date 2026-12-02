using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;

namespace Emby.Plugins.WatchTogether
{
    // Captured commands retain this token even if the playback later becomes current again.
    internal sealed class PlaybackActivation
    {
        private int _superseded;
        internal bool IsSuperseded => Volatile.Read(ref _superseded) != 0;
        internal void Supersede() => Interlocked.Exchange(ref _superseded, 1);
    }

    // Values are weakly owned by the actual server SessionInfo/PlayerStateInfo.
    // A Stop is evidence about one playback, never about every item on a device.
    internal sealed class PlaybackTermination
    {
        private PlaybackActivation _activation;
        private int _stopped;
        // 0: no explicit Start; negative: reused stopped ID; positive: fresh Start.
        private long _startSequence;
        internal long StartSequence => Interlocked.Read(ref _startSequence);
        internal bool IsSuperseded => Volatile.Read(ref _activation)?.IsSuperseded == true;
        internal void BindActivation(PlaybackActivation activation) =>
            Interlocked.CompareExchange(ref _activation, activation, null);
        internal bool HasStarted => StartSequence != 0;
        internal void Start(long sequence) => Interlocked.CompareExchange(ref _startSequence, sequence, 0);
        internal bool IsStopped => Volatile.Read(ref _stopped) != 0;
        internal void Stop() => Interlocked.Exchange(ref _stopped, 1);
    }

    internal sealed class StoppedPlaybackFilter
    {
        private static long _startSequence;
        internal static long LatestStartSequence => Interlocked.Read(ref _startSequence);
        private sealed class PlaybackSamples
        {
            internal readonly HashSet<PlaybackTermination> Markers = new HashSet<PlaybackTermination>();
            internal PlaybackActivation Activation = new PlaybackActivation();
            internal bool Stopped;
            internal long StartSequence;
            internal void Stop()
            {
                Stopped = true;
                foreach (var marker in Markers) marker.Stop();
            }
        }

        private sealed class SessionStops
        {
            internal readonly object Gate = new object();
            internal PlaybackSamples ActivePlayback;
            internal readonly HashSet<string> Ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, WeakReference<PlaySessionInfo>> Observed =
                new Dictionary<string, WeakReference<PlaySessionInfo>>(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, WeakReference<PlaySessionInfo>> Starts =
                new Dictionary<string, WeakReference<PlaySessionInfo>>(StringComparer.OrdinalIgnoreCase);
            internal readonly ConditionalWeakTable<PlaySessionInfo, PlaybackSamples> Playbacks =
                new ConditionalWeakTable<PlaySessionInfo, PlaybackSamples>();
            internal readonly ConditionalWeakTable<PlayerStateInfo, PlaybackTermination> Samples =
                new ConditionalWeakTable<PlayerStateInfo, PlaybackTermination>();
        }

        private readonly ConditionalWeakTable<SessionInfo, SessionStops> _sessions =
            new ConditionalWeakTable<SessionInfo, SessionStops>();

        private static string EventId(PlaybackProgressEventArgs e)
        {
            if (e?.Session == null || string.IsNullOrEmpty(e.Session.Id)) return null;
            var id = e.PlaySessionId;
            if (string.IsNullOrEmpty(id)) id = e.PlaySession?.Id;
            if (string.IsNullOrEmpty(id) || (e.PlaySession != null &&
                !string.Equals(id, e.PlaySession.Id, StringComparison.OrdinalIgnoreCase))) return null;
            return id;
        }

        internal void Stopped(PlaybackStopEventArgs e)
        {
            var id = EventId(e);
            if (id == null) return; // No speculative item/session-wide tombstone.
            var state = _sessions.GetValue(e.Session, _ => new SessionStops());
            lock (state.Gate)
            {
                var playback = e.PlaySession ?? e.Session.GetPlaySessionInfo(id);
                if (playback == null && state.Observed.TryGetValue(id, out var observed)) observed.TryGetTarget(out playback);
                if (playback != null)
                {
                    // Emby clears/replaces PlayState before raising Stop. Revoke
                    // every captured state belonging to this playback, not just
                    // the empty replacement exposed by the Stop event.
                    Observe(state, playback);
                    var samples = state.Playbacks.GetValue(playback, _ => new PlaybackSamples());
                    samples.Stop();
                    if (ReferenceEquals(state.ActivePlayback, samples)) state.ActivePlayback = null;
                }
                // A distinguishable delayed Stop must not poison a newer explicit Start,
                // even when that client reuses its PlaySessionId.
                if (playback != null && state.Starts.TryGetValue(id, out var started) &&
                    started.TryGetTarget(out var current) && !ReferenceEquals(current, playback) &&
                    ReferenceEquals(e.Session.GetPlaySessionInfo(id), current)) return;
                state.Ids.Add(id);
                state.Observed.Remove(id);
            }
        }

        // Called only under Gate. Adopt an existing sample marker as well: a poll
        // can capture it before the first Start/Progress callback gives us its ID.
        private static void Observe(SessionStops state, PlaySessionInfo playback, SessionInfo session = null)
        {
            var sample = playback?.PlayState;
            if (sample == null) return;
            var samples = state.Playbacks.GetValue(playback, _ => new PlaybackSamples());
            BindSample(state, samples, sample, ReferenceEquals(sample, session?.PlayState));
        }

        private static PlaybackTermination BindSample(
            SessionStops state, PlaybackSamples samples, PlayerStateInfo sample, bool isCurrent)
        {
            if (isCurrent && !samples.Stopped && samples.StartSequence != 0)
            {
                if (!ReferenceEquals(state.ActivePlayback, samples))
                {
                    state.ActivePlayback?.Activation.Supersede();
                    state.ActivePlayback = samples;
                    if (samples.Activation.IsSuperseded) samples.Activation = new PlaybackActivation();
                }

                // An SDK-selected playback can return after another one ends.
                // Only a newly captured marker can describe this activation.
                if (state.Samples.TryGetValue(sample, out var current) && current.IsSuperseded)
                    state.Samples.Remove(sample);
            }

            var marker = state.Samples.GetValue(sample, _ => new PlaybackTermination());
            samples.Markers.Add(marker);
            if (samples.StartSequence != 0)
            {
                marker.Start(samples.StartSequence);
                marker.BindActivation(samples.Activation);
            }
            if (samples.Stopped) marker.Stop();
            return marker;
        }

        internal void Started(PlaybackProgressEventArgs e)
        {
            var id = EventId(e);
            if (id == null) return;
            var playback = e.PlaySession ?? e.Session.GetPlaySessionInfo(id);
            var state = _sessions.GetValue(e.Session, _ => new SessionStops());
            lock (state.Gate)
            {
                if (playback?.PlayState == null || !ReferenceEquals(e.Session.GetPlaySessionInfo(id), playback)) return;
                // An explicit server Start is the only way to reuse a terminated ID.
                // Keep previously captured markers terminal; only new snapshots rebind.
                var reusedStoppedId = state.Ids.Remove(id);
                if (state.Playbacks.TryGetValue(playback, out var samples) && samples.Stopped)
                {
                    reusedStoppedId = true;
                    state.Playbacks.Remove(playback);
                }
                if (state.Samples.TryGetValue(playback.PlayState, out var marker) && marker.IsStopped)
                    state.Samples.Remove(playback.PlayState);
                samples = state.Playbacks.GetValue(playback, _ => new PlaybackSamples());
                // Reuse still works normally, but does not prove a new round
                // for an automatic large seek after Stop.
                if (samples.StartSequence == 0)
                {
                    long sequence = Interlocked.Increment(ref _startSequence);
                    samples.StartSequence = reusedStoppedId ? -sequence : sequence;
                }
                Observe(state, playback, e.Session);
                state.Starts[id] = new WeakReference<PlaySessionInfo>(playback);
                state.Observed[id] = new WeakReference<PlaySessionInfo>(playback);
            }
        }

        internal void Progress(PlaybackProgressEventArgs e)
        {
            var id = EventId(e);
            if (id == null) return;
            var playback = e.PlaySession ?? e.Session.GetPlaySessionInfo(id);
            if (playback?.PlayState == null) return;
            var state = _sessions.GetValue(e.Session, _ => new SessionStops());
            lock (state.Gate)
            {
                if (!ReferenceEquals(e.Session.GetPlaySessionInfo(id), playback)) return;
                Observe(state, playback, e.Session);
                if (!state.Ids.Contains(id)) state.Observed[id] = new WeakReference<PlaySessionInfo>(playback);
            }
        }

        internal PlaybackTermination Bind(SessionInfo session, PlayerStateInfo sample)
        {
            if (sample == null) return null;
            var state = _sessions.GetValue(session, _ => new SessionStops());
            lock (state.Gate)
            {
                var marker = state.Samples.GetValue(sample, _ => new PlaybackTermination());
                foreach (var pair in state.Observed)
                {
                    // Resolve the current owner; a queued event can still retain
                    // a removed object with the same ID as a new playback.
                    var playback = session.GetPlaySessionInfo(pair.Key);
                    if (ReferenceEquals(playback?.PlayState, sample))
                    {
                        var samples = state.Playbacks.GetValue(playback, _ => new PlaybackSamples());
                        marker = BindSample(state, samples, sample, ReferenceEquals(sample, session.PlayState));
                        break;
                    }
                }
                // Emby may recreate PlaySessionInfo for late progress after removing it
                // on Stop. Object identity alone would miss that new object with old ID.
                foreach (var id in state.Ids)
                {
                    if (ReferenceEquals(session.GetPlaySessionInfo(id)?.PlayState, sample))
                    {
                        marker.Stop();
                        break;
                    }
                }
                return marker;
            }
        }
    }
}
