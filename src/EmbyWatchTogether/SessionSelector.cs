using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.Plugins.WatchTogether
{
    /// <summary>
    /// Selects one current session snapshot per room participant. Ported from the
    /// Python _select_sessions: prefers active, remotely-controllable and fresh
    /// records, isolates stale unknown records, prefers the single common item,
    /// and skips ambiguous ties.
    /// </summary>
    public static class SessionSelector
    {
        public const double StaleSessionTimeoutSeconds = 60;
        public const double PerUserActivityGapSeconds = 15;

        public static Dictionary<string, SessionSnapshot> Select(
            IEnumerable<SessionSnapshot> candidates,
            IReadOnlyList<string> userIds,
            DateTimeOffset? now = null,
            double staleTimeoutSeconds = StaleSessionTimeoutSeconds)
        {
            return SelectCore(
                candidates,
                userIds,
                now,
                TimeSpan.FromSeconds(staleTimeoutSeconds),
                null,
                null,
                false);
        }

        public static Dictionary<string, SessionSnapshot> Select(
            IEnumerable<SessionSnapshot> candidates,
            IReadOnlyList<string> userIds,
            DateTimeOffset? now,
            TimeSpan staleTimeout)
        {
            return SelectCore(
                candidates,
                userIds,
                now,
                staleTimeout,
                null,
                null,
                false);
        }

        internal static Dictionary<string, SessionSnapshot> SelectWithPrevious(
            IEnumerable<SessionSnapshot> candidates,
            IReadOnlyList<string> userIds,
            DateTimeOffset now,
            IReadOnlyDictionary<string, SessionSnapshot> previous)
        {
            return SelectCore(
                candidates,
                userIds,
                now,
                TimeSpan.FromSeconds(StaleSessionTimeoutSeconds),
                null,
                previous,
                false);
        }

        internal static SessionSelectionDiagnostics SelectWithDiagnostics(
            IEnumerable<SessionSnapshot> candidates,
            IReadOnlyList<string> userIds,
            DateTimeOffset? now = null,
            double staleTimeoutSeconds = StaleSessionTimeoutSeconds)
        {
            return SelectWithPreviousDiagnostics(
                candidates,
                userIds,
                now,
                staleTimeoutSeconds,
                null);
        }

        internal static SessionSelectionDiagnostics SelectWithPreviousDiagnostics(
            IEnumerable<SessionSnapshot> candidates,
            IReadOnlyList<string> userIds,
            DateTimeOffset? now,
            double staleTimeoutSeconds,
            IReadOnlyDictionary<string, SessionSnapshot> previous,
            bool preservePreviousRecovery = false)
        {
            var diagnostics = new SessionSelectionDiagnostics();
            var selected = SelectCore(
                candidates,
                userIds,
                now,
                TimeSpan.FromSeconds(staleTimeoutSeconds),
                diagnostics,
                previous,
                preservePreviousRecovery);
            diagnostics.Selected = selected;
            return diagnostics;
        }

        private static Dictionary<string, SessionSnapshot> SelectCore(
            IEnumerable<SessionSnapshot> candidates,
            IReadOnlyList<string> userIds,
            DateTimeOffset? now,
            TimeSpan staleTimeout,
            SessionSelectionDiagnostics diagnostics,
            IReadOnlyDictionary<string, SessionSnapshot> previous,
            bool preservePreviousRecovery)
        {
            var byUser = new Dictionary<string, List<SelectionCandidate>>(StringComparer.OrdinalIgnoreCase);
            var allCandidates = diagnostics == null
                ? null
                : new List<SelectionCandidate>();
            foreach (var userId in userIds ?? Array.Empty<string>())
            {
                byUser[userId] = new List<SelectionCandidate>();
            }

            foreach (var snapshot in candidates ?? Enumerable.Empty<SessionSnapshot>())
            {
                if (snapshot == null || snapshot.Online == false || !byUser.ContainsKey(snapshot.UserId))
                {
                    continue;
                }

                var candidate = new SelectionCandidate(snapshot);
                byUser[snapshot.UserId].Add(candidate);
                allCandidates?.Add(candidate);
            }

            if (diagnostics != null)
            {
                diagnostics.HasMultipleCandidates = byUser.Values.Any(values =>
                    values.Select(value => value.Snapshot.SessionId)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Count() > 1);
            }

            if (now.HasValue)
            {
                RemoveExpired(byUser, now.Value, staleTimeout);
            }

            RemoveSessionsLaggingBehindUserLatest(byUser);
            PreferCommonItem(byUser, previous);

            var selected = new Dictionary<string, SessionSnapshot>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in byUser)
            {
                var values = DeduplicateBySessionId(pair.Value);
                if (values.Count == 0)
                {
                    continue;
                }

                // Keep an established identity through the narrow capability
                // recovery window. The caller still validates the Watching
                // state and recovery signature; this only prevents a newer
                // raw-false snapshot from displacing that bound session before
                // the recovery check can run.
                var recoveryMatch = FindPreviousRecoveryCandidate(
                    preservePreviousRecovery ? values : null,
                    pair.Key,
                    preservePreviousRecovery ? previous : null);
                var maxKey = values.Select(value => SelectionKey(value.Snapshot)).Max();
                var boundMatch = recoveryMatch == null
                    ? FindBoundActiveCandidate(values, pair.Key, previous, maxKey)
                    : null;
                if (boundMatch != null)
                {
                    boundMatch.Disposition = "selected";
                    foreach (var value in values)
                    {
                        if (!ReferenceEquals(value, boundMatch))
                        {
                            value.Disposition = "previous-selection-filtered";
                        }
                    }

                    selected[pair.Key] = boundMatch.Snapshot;
                    continue;
                }

                var latest = recoveryMatch != null
                    ? new List<SelectionCandidate> { recoveryMatch }
                    : values
                        .Where(v => SelectionKey(v.Snapshot) == maxKey)
                        .ToList();
                if (latest.Count != 1)
                {
                    SelectionCandidate previousMatch = null;
                    if (previous != null &&
                        previous.TryGetValue(pair.Key, out var previousSnapshot) &&
                        previousSnapshot != null)
                    {
                        var matches = latest
                            .Where(value => HasSameIdentity(value.Snapshot, previousSnapshot))
                            .ToList();
                        if (matches.Count == 1)
                        {
                            previousMatch = matches[0];
                        }
                    }

                    if (previousMatch != null)
                    {
                        previousMatch.Disposition = "selected";
                        foreach (var value in latest)
                        {
                            if (!ReferenceEquals(value, previousMatch))
                            {
                                value.Disposition = "previous-selection-filtered";
                            }
                        }

                        selected[pair.Key] = previousMatch.Snapshot;
                        continue;
                    }

                    // Ambiguous: multiple equally-fresh records; never guess.
                    foreach (var value in latest)
                    {
                        value.Disposition = "ambiguous";
                    }
                    continue;
                }

                latest[0].Disposition = "selected";
                selected[pair.Key] = latest[0].Snapshot;
            }

            if (diagnostics != null)
            {
                diagnostics.Candidates = allCandidates
                    .Select(candidate => new SessionSelectionCandidateDiagnostic
                    {
                        UserId = candidate.Snapshot.UserId,
                        Snapshot = candidate.Snapshot,
                        Disposition = candidate.Disposition ?? "lower-ranked",
                    })
                    .ToList();
            }

            return selected;
        }

        private static void RemoveExpired(
            Dictionary<string, List<SelectionCandidate>> byUser,
            DateTimeOffset now,
            TimeSpan staleTimeout)
        {
            DateTimeOffset cutoff = now - staleTimeout;
            foreach (var key in byUser.Keys.ToList())
            {
                byUser[key] = byUser[key]
                    .Where(s =>
                    {
                        if (s.Snapshot.LastActivityDateUtc == default || s.Snapshot.LastActivityDateUtc >= cutoff)
                        {
                            return true;
                        }

                        s.Disposition = "expired";
                        return false;
                    })
                    .ToList();
            }
        }

        private static void RemoveSessionsLaggingBehindUserLatest(
            Dictionary<string, List<SelectionCandidate>> byUser)
        {
            foreach (var key in byUser.Keys.ToList())
            {
                var values = byUser[key];
                if (values.Count == 0)
                {
                    continue;
                }

                DateTimeOffset latest = values.Max(s => s.Snapshot.LastActivityDateUtc);
                byUser[key] = values
                    .Where(s => s.Snapshot.LastActivityDateUtc == default ||
                                latest == default ||
                                (latest - s.Snapshot.LastActivityDateUtc).TotalSeconds <= PerUserActivityGapSeconds ||
                                MarkDisposition(s, "lagging"))
                    .ToList();
            }
        }

        private static void PreferCommonItem(
            Dictionary<string, List<SelectionCandidate>> byUser,
            IReadOnlyDictionary<string, SessionSnapshot> previous)
        {
            var itemSets = byUser
                .Where(p => p.Value.Count > 0)
                .Select(p => new HashSet<string>(
                    p.Value.Select(s => s.Snapshot.ItemId).Where(id => !string.IsNullOrEmpty(id)),
                    StringComparer.OrdinalIgnoreCase))
                .ToList();

            if (itemSets.Count != byUser.Count || itemSets.Count == 0)
            {
                return;
            }

            HashSet<string> common = new HashSet<string>(itemSets[0], StringComparer.OrdinalIgnoreCase);
            foreach (var set in itemSets.Skip(1))
            {
                common.IntersectWith(set);
            }

            if (common.Count == 0)
            {
                return;
            }

            string commonItem = null;
            if (common.Count == 1)
            {
                // Preserve the original single-common-item behavior.
                commonItem = common.First();
            }
            else
            {
                var scored = common
                    .Select(item => new CommonItemScore
                    {
                        ItemId = item,
                        Keys = byUser.Values
                            .Select(values => values
                                .Where(value => string.Equals(value.Snapshot.ItemId, item, StringComparison.OrdinalIgnoreCase))
                                .Select(value => SelectionKey(value.Snapshot))
                                .Max())
                            .OrderBy(key => key)
                            .ToList(),
                    })
                    .ToList();

                var winner = scored[0];
                foreach (var candidate in scored.Skip(1))
                {
                    if (CompareScores(candidate.Keys, winner.Keys) > 0)
                    {
                        winner = candidate;
                    }
                }

                var tied = scored
                    .Where(candidate => CompareScores(candidate.Keys, winner.Keys) == 0)
                    .ToList();
                if (tied.Count != 1 &&
                    !TryApplyPreviousCommonItemTieBreak(tied, byUser, previous, out commonItem))
                {
                    var ambiguousItems = new HashSet<string>(
                        tied.Select(candidate => candidate.ItemId),
                        StringComparer.OrdinalIgnoreCase);
                    foreach (var key in byUser.Keys.ToList())
                    {
                        foreach (var candidate in byUser[key])
                        {
                            candidate.Disposition = ambiguousItems.Contains(candidate.Snapshot.ItemId)
                                ? "ambiguous"
                                : "lower-ranked";
                        }

                        // A global item tie must fail closed; do not allow independent
                        // per-user selection of a non-common item in this round.
                        byUser[key] = new List<SelectionCandidate>();
                    }

                    return;
                }

                if (tied.Count == 1)
                {
                    commonItem = winner.ItemId;
                }
            }

            foreach (var key in byUser.Keys.ToList())
            {
                byUser[key] = byUser[key]
                    .Where(s =>
                    {
                        if (string.Equals(s.Snapshot.ItemId, commonItem, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        s.Disposition = "common-item-filtered";
                        return false;
                    })
                    .ToList();
            }
        }

        private static bool TryApplyPreviousCommonItemTieBreak(
            IReadOnlyList<CommonItemScore> tied,
            Dictionary<string, List<SelectionCandidate>> byUser,
            IReadOnlyDictionary<string, SessionSnapshot> previous,
            out string commonItem)
        {
            commonItem = null;
            if (tied == null || previous == null)
            {
                return false;
            }

            var viable = new List<(string itemId, Dictionary<string, SelectionCandidate> matches)>();
            foreach (var score in tied)
            {
                var matches = new Dictionary<string, SelectionCandidate>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in byUser)
                {
                    if (!previous.TryGetValue(pair.Key, out var previousSnapshot) ||
                        previousSnapshot == null)
                    {
                        matches.Clear();
                        break;
                    }

                    var userMatches = pair.Value
                        .Where(candidate =>
                            string.Equals(candidate.Snapshot.ItemId, score.ItemId, StringComparison.OrdinalIgnoreCase) &&
                            HasSameIdentity(candidate.Snapshot, previousSnapshot))
                        .ToList();
                    if (userMatches.Count != 1)
                    {
                        matches.Clear();
                        break;
                    }

                    matches[pair.Key] = userMatches[0];
                }

                if (matches.Count == byUser.Count)
                {
                    viable.Add((score.ItemId, matches));
                }
            }

            if (viable.Count != 1)
            {
                return false;
            }

            commonItem = viable[0].itemId;
            foreach (var pair in byUser)
            {
                var selected = viable[0].matches[pair.Key];
                foreach (var candidate in pair.Value)
                {
                    if (!ReferenceEquals(candidate, selected))
                    {
                        candidate.Disposition = string.Equals(
                            candidate.Snapshot.ItemId,
                            commonItem,
                            StringComparison.OrdinalIgnoreCase)
                            ? "previous-selection-filtered"
                            : "common-item-filtered";
                    }
                }

                byUser[pair.Key] = new List<SelectionCandidate> { selected };
            }

            return true;
        }

        private static int CompareScores(
            IReadOnlyList<(int active, int rawCapabilityRank, int effectiveCapabilityRank, long activityTicks)> left,
            IReadOnlyList<(int active, int rawCapabilityRank, int effectiveCapabilityRank, long activityTicks)> right)
        {
            int count = Math.Min(left.Count, right.Count);
            for (int index = 0; index < count; index++)
            {
                int comparison = left[index].CompareTo(right[index]);
                if (comparison != 0)
                {
                    return comparison;
                }
            }

            return left.Count.CompareTo(right.Count);
        }

        private sealed class CommonItemScore
        {
            public string ItemId { get; set; }

            public List<(int active, int rawCapabilityRank, int effectiveCapabilityRank, long activityTicks)> Keys { get; set; }
        }

        private static List<SelectionCandidate> DeduplicateBySessionId(List<SelectionCandidate> values)
        {
            var bySession = new Dictionary<string, SelectionCandidate>(StringComparer.OrdinalIgnoreCase);
            foreach (var value in values)
            {
                if (!bySession.TryGetValue(value.Snapshot.SessionId, out var previous))
                {
                    bySession[value.Snapshot.SessionId] = value;
                }
                else if (SelectionKey(value.Snapshot).CompareTo(SelectionKey(previous.Snapshot)) > 0)
                {
                    previous.Disposition = "lower-ranked";
                    bySession[value.Snapshot.SessionId] = value;
                }
                else
                {
                    value.Disposition = "lower-ranked";
                }
            }

            return bySession.Values.ToList();
        }

        private static bool MarkDisposition(SelectionCandidate candidate, string disposition)
        {
            candidate.Disposition = disposition;
            return false;
        }

        private static bool HasSameIdentity(
            SessionSnapshot left,
            SessionSnapshot right)
        {
            return left != null &&
                right != null &&
                string.Equals(left.SessionId, right.SessionId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(left.ItemId, right.ItemId, StringComparison.OrdinalIgnoreCase);
        }

        private static SelectionCandidate FindBoundActiveCandidate(
            IReadOnlyList<SelectionCandidate> values,
            string userId,
            IReadOnlyDictionary<string, SessionSnapshot> previous,
            (int active, int rawCapabilityRank, int effectiveCapabilityRank, long activityTicks) maxKey)
        {
            if (values == null || previous == null ||
                !previous.TryGetValue(userId, out var previousSnapshot) ||
                previousSnapshot == null ||
                !previousSnapshot.SupportsRemoteControl)
            {
                return null;
            }

            var matches = values
                .Where(value =>
                    HasSameIdentity(value.Snapshot, previousSnapshot) &&
                    value.Snapshot.SupportsRemoteControl &&
                    SelectionKey(value.Snapshot).active >= maxKey.active &&
                    SelectionKey(value.Snapshot).rawCapabilityRank >= maxKey.rawCapabilityRank)
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        private static SelectionCandidate FindPreviousRecoveryCandidate(
            IReadOnlyList<SelectionCandidate> values,
            string userId,
            IReadOnlyDictionary<string, SessionSnapshot> previous)
        {
            if (values == null || previous == null ||
                !previous.TryGetValue(userId, out var previousSnapshot) ||
                previousSnapshot == null || !previousSnapshot.SupportsRemoteControl)
            {
                return null;
            }

            var matches = values
                .Where(value =>
                    HasSameIdentity(value.Snapshot, previousSnapshot) &&
                    !value.Snapshot.SupportsRemoteControl &&
                    value.Snapshot.Capabilities?.SupportsRemoteControl == true)
                .ToList();
            return matches.Count == 1 ? matches[0] : null;
        }

        private static (int active, int rawCapabilityRank, int effectiveCapabilityRank, long activityTicks) SelectionKey(SessionSnapshot snapshot)
        {
            int active = snapshot.Online ? 1 : 0;
            // RoomEligibility requires the raw session flag. Effective
            // capability evidence remains a secondary preference for records
            // that have the same raw eligibility state.
            int rawCapabilityRank = snapshot.SupportsRemoteControl ? 1 : 0;
            int effectiveCapabilityRank = snapshot.Capabilities != null && snapshot.Capabilities.SupportsRemoteControl
                ? 2
                : (snapshot.Capabilities != null && snapshot.Capabilities.SupportedCommands.Count > 0 ? 1 : 0);
            long activity = snapshot.LastActivityDateUtc.Ticks;
            return (active, rawCapabilityRank, effectiveCapabilityRank, activity);
        }

        private sealed class SelectionCandidate
        {
            public SelectionCandidate(SessionSnapshot snapshot)
            {
                Snapshot = snapshot;
            }

            public SessionSnapshot Snapshot { get; }

            public string Disposition { get; set; }
        }
    }
}
