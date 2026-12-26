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

    // All samples of a PlaySessionInfo share a stop signal. The signal deliberately
    // has no references back to the playback, snapshots or individual markers.
    internal sealed class PlaybackLifetime
    {
        private int _stopped;
        internal bool IsStopped => Volatile.Read(ref _stopped) != 0;
        internal void Stop() => Interlocked.Exchange(ref _stopped, 1);
    }

    // Values are weakly owned by the actual server SessionInfo/PlayerStateInfo.
    // A Stop is evidence about one playback, never about every item on a device.
    internal sealed class PlaybackTermination
    {
        private PlaybackActivation _activation;
        private PlaybackLifetime _lifetime;
        private int _stopped;
        // 0: no explicit Start; negative: reused stopped ID; positive: fresh Start.
        private long _startSequence;
        internal long StartSequence => Interlocked.Read(ref _startSequence);
        internal bool IsSuperseded => Volatile.Read(ref _activation)?.IsSuperseded == true;
        internal void BindActivation(PlaybackActivation activation) =>
            Interlocked.CompareExchange(ref _activation, activation, null);
        internal bool HasStarted => StartSequence != 0;
        internal void Start(long sequence) => Interlocked.CompareExchange(ref _startSequence, sequence, 0);
        internal bool IsStopped => Volatile.Read(ref _stopped) != 0 ||
            Volatile.Read(ref _lifetime)?.IsStopped == true;
        internal bool TryBindLifetime(PlaybackLifetime lifetime)
        {
            var previous = Interlocked.CompareExchange(ref _lifetime, lifetime, null);
            return previous == null || ReferenceEquals(previous, lifetime);
        }
        internal void Stop() => Interlocked.Exchange(ref _stopped, 1);
    }

    internal sealed class StoppedPlaybackFilter
    {
        internal const int MaxStoppedPlaySessionIds = 128;

        private static long _startSequence;
        internal static long LatestStartSequence => Interlocked.Read(ref _startSequence);
        private sealed class PlaybackSamples
        {
            internal readonly PlaybackLifetime Lifetime = new PlaybackLifetime();
            internal PlaybackActivation Activation = new PlaybackActivation();
            internal bool Stopped => Lifetime.IsStopped;
            internal long StartSequence;
        }

        private sealed class SessionStops
        {
            internal readonly object Gate = new object();
            internal PlaybackSamples ActivePlayback;
            internal readonly Dictionary<string, LinkedListNode<string>> Ids =
                new Dictionary<string, LinkedListNode<string>>(StringComparer.OrdinalIgnoreCase);
            internal readonly LinkedList<string> IdOrder = new LinkedList<string>();
            internal readonly Dictionary<string, WeakReference<PlaySessionInfo>> Observed =
                new Dictionary<string, WeakReference<PlaySessionInfo>>(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, LinkedListNode<string>> ObservedNodes =
                new Dictionary<string, LinkedListNode<string>>(StringComparer.OrdinalIgnoreCase);
            internal readonly LinkedList<string> ObservedOrder = new LinkedList<string>();
            internal readonly Dictionary<string, WeakReference<PlaySessionInfo>> Starts =
                new Dictionary<string, WeakReference<PlaySessionInfo>>(StringComparer.OrdinalIgnoreCase);
            internal readonly Dictionary<string, LinkedListNode<string>> StartsNodes =
                new Dictionary<string, LinkedListNode<string>>(StringComparer.OrdinalIgnoreCase);
            internal readonly LinkedList<string> StartsOrder = new LinkedList<string>();
            internal readonly ConditionalWeakTable<PlaySessionInfo, PlaybackSamples> Playbacks =
                new ConditionalWeakTable<PlaySessionInfo, PlaybackSamples>();
            internal readonly ConditionalWeakTable<PlayerStateInfo, PlaybackTermination> Samples =
                new ConditionalWeakTable<PlayerStateInfo, PlaybackTermination>();

            internal bool ContainsStoppedId(string id) => Ids.ContainsKey(id);

            internal bool RemoveStoppedId(string id)
            {
                if (!Ids.TryGetValue(id, out var node)) return false;
                Ids.Remove(id);
                IdOrder.Remove(node);
                return true;
            }

            internal void AddStoppedId(string id, SessionInfo session)
            {
                if (Ids.TryGetValue(id, out var existing))
                {
                    IdOrder.Remove(existing);
                    IdOrder.AddLast(existing);
                    return;
                }

                var added = IdOrder.AddLast(id);
                Ids[id] = added;
                while (Ids.Count > MaxStoppedPlaySessionIds)
                {
                    LinkedListNode<string> victim = null;
                    if (session != null)
                    {
                        for (var node = IdOrder.First; node != null && node != added; node = node.Next)
                        {
                            if (session.GetPlaySessionInfo(node.Value) == null)
                            {
                                victim = node;
                                break;
                            }
                        }
                    }

                    if (victim == null) victim = IdOrder.First;
                    IdOrder.Remove(victim);
                    Ids.Remove(victim.Value);
                }
            }

            internal void SetObserved(string id, PlaySessionInfo playback, SessionInfo session)
            {
                Observed[id] = new WeakReference<PlaySessionInfo>(playback);
                LinkedListNode<string> currentNode;
                if (ObservedNodes.TryGetValue(id, out var existing))
                {
                    ObservedOrder.Remove(existing);
                    ObservedOrder.AddLast(existing);
                    currentNode = existing;
                }
                else
                {
                    currentNode = ObservedOrder.AddLast(id);
                    ObservedNodes[id] = currentNode;
                }

                while (Observed.Count > MaxStoppedPlaySessionIds)
                {
                    LinkedListNode<string> victim = null;
                    for (var node = ObservedOrder.First; node != null && node != currentNode; node = node.Next)
                    {
                        if (session?.GetPlaySessionInfo(node.Value) == null)
                        {
                            victim = node;
                            break;
                        }
                    }

                    if (victim == null) break;
                    RemoveObservedNode(victim);
                }
            }

            internal void RemoveObserved(string id)
            {
                if (ObservedNodes.TryGetValue(id, out var node))
                {
                    RemoveObservedNode(node);
                }
                else
                {
                    Observed.Remove(id);
                }
            }

            internal void RemoveObservedNode(LinkedListNode<string> node)
            {
                ObservedOrder.Remove(node);
                ObservedNodes.Remove(node.Value);
                Observed.Remove(node.Value);
            }

            internal void SetStart(string id, PlaySessionInfo playback, SessionInfo session)
            {
                Starts[id] = new WeakReference<PlaySessionInfo>(playback);
                LinkedListNode<string> currentNode;
                if (StartsNodes.TryGetValue(id, out var existing))
                {
                    StartsOrder.Remove(existing);
                    StartsOrder.AddLast(existing);
                    currentNode = existing;
                }
                else
                {
                    currentNode = StartsOrder.AddLast(id);
                    StartsNodes[id] = currentNode;
                }

                while (Starts.Count > MaxStoppedPlaySessionIds)
                {
                    LinkedListNode<string> victim = null;
                    for (var node = StartsOrder.First; node != null && node != currentNode; node = node.Next)
                    {
                        if (!Starts.TryGetValue(node.Value, out var weak) ||
                            !weak.TryGetTarget(out var target) ||
                            !ReferenceEquals(session?.GetPlaySessionInfo(node.Value), target))
                        {
                            victim = node;
                            break;
                        }
                    }

                    if (victim == null) break;
                    RemoveStartNode(victim);
                }
            }

            internal void RemoveStart(string id)
            {
                if (StartsNodes.TryGetValue(id, out var node))
                {
                    RemoveStartNode(node);
                }
                else
                {
                    Starts.Remove(id);
                }
            }

            internal void RemoveStartNode(LinkedListNode<string> node)
            {
                StartsOrder.Remove(node);
                StartsNodes.Remove(node.Value);
                Starts.Remove(node.Value);
            }

            internal void PruneDeadReferences(SessionInfo session)
            {
                for (var node = StartsOrder.First; node != null;)
                {
                    var next = node.Next;
                    if (!Starts.TryGetValue(node.Value, out var weak) || !weak.TryGetTarget(out _))
                    {
                        RemoveStartNode(node);
                    }
                    node = next;
                }

                for (var node = ObservedOrder.First; node != null;)
                {
                    var next = node.Next;
                    if (session?.GetPlaySessionInfo(node.Value) == null &&
                        (!Observed.TryGetValue(node.Value, out var weak) || !weak.TryGetTarget(out _)))
                    {
                        RemoveObservedNode(node);
                    }
                    node = next;
                }
            }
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
                    samples.Lifetime.Stop();
                    if (ReferenceEquals(state.ActivePlayback, samples)) state.ActivePlayback = null;
                }

                state.PruneDeadReferences(e.Session);

                // A distinguishable delayed Stop must not poison a newer explicit Start,
                // even when that client reuses its PlaySessionId.
                if (state.Starts.TryGetValue(id, out var started))
                {
                    if (started.TryGetTarget(out var current) && playback != null &&
                        !ReferenceEquals(current, playback) &&
                        ReferenceEquals(e.Session.GetPlaySessionInfo(id), current))
                    {
                        return;
                    }

                    state.RemoveStart(id);
                }

                state.AddStoppedId(id, e.Session);
                state.RemoveObserved(id);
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
            if (!marker.TryBindLifetime(samples.Lifetime))
            {
                // A late event must not claim another playback's PlayerStateInfo.
                // Only an explicit current Start can establish a new owner.
                if (!isCurrent || samples.Stopped || samples.StartSequence == 0) return marker;
                state.Samples.Remove(sample);
                marker = state.Samples.GetValue(sample, _ => new PlaybackTermination());
                marker.TryBindLifetime(samples.Lifetime);
            }
            if (samples.StartSequence != 0)
            {
                marker.Start(samples.StartSequence);
                marker.BindActivation(samples.Activation);
            }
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
                state.PruneDeadReferences(e.Session);
                if (playback?.PlayState == null || !ReferenceEquals(e.Session.GetPlaySessionInfo(id), playback)) return;
                // An explicit server Start is the only way to reuse a terminated ID.
                // Keep previously captured markers terminal; only new snapshots rebind.
                var reusedStoppedId = state.RemoveStoppedId(id);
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
                state.SetStart(id, playback, e.Session);
                state.SetObserved(id, playback, e.Session);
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
                state.PruneDeadReferences(e.Session);
                if (!ReferenceEquals(e.Session.GetPlaySessionInfo(id), playback)) return;
                Observe(state, playback, e.Session);
                if (!state.ContainsStoppedId(id)) state.SetObserved(id, playback, e.Session);
            }
        }

        internal PlaybackTermination Bind(SessionInfo session, PlayerStateInfo sample)
        {
            if (sample == null) return null;
            var state = _sessions.GetValue(session, _ => new SessionStops());
            lock (state.Gate)
            {
                for (var node = state.StartsOrder.First; node != null;)
                {
                    var next = node.Next;
                    if (!state.Starts.TryGetValue(node.Value, out var weak) || !weak.TryGetTarget(out _))
                    {
                        state.RemoveStartNode(node);
                    }
                    node = next;
                }

                var marker = state.Samples.GetValue(sample, _ => new PlaybackTermination());
                bool matchedObserved = false;
                for (var node = state.ObservedOrder.First; node != null;)
                {
                    var next = node.Next;
                    // Resolve the current owner; a queued event can still retain
                    // a removed object with the same ID as a new playback.
                    var playback = session.GetPlaySessionInfo(node.Value);
                    if (playback == null)
                    {
                        if (!state.Observed.TryGetValue(node.Value, out var weak) || !weak.TryGetTarget(out _))
                        {
                            state.RemoveObservedNode(node);
                        }
                        node = next;
                        continue;
                    }

                    if (!matchedObserved && ReferenceEquals(playback.PlayState, sample))
                    {
                        var samples = state.Playbacks.GetValue(playback, _ => new PlaybackSamples());
                        marker = BindSample(state, samples, sample, ReferenceEquals(sample, session.PlayState));
                        matchedObserved = true;
                    }
                    node = next;
                }

                // Emby may recreate PlaySessionInfo for late progress after removing it
                // on Stop. Object identity alone would miss that new object with old ID.
                if (!matchedObserved && !marker.IsStopped)
                {
                    for (var node = state.IdOrder.Last; node != null; node = node.Previous)
                    {
                        if (ReferenceEquals(session.GetPlaySessionInfo(node.Value)?.PlayState, sample))
                        {
                            marker.Stop();
                            break;
                        }
                    }
                }
                return marker;
            }
        }
    }
}
