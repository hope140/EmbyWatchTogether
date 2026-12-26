using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.Plugins.WatchTogether
{
    public sealed class SessionBridgeSnapshotProvider : ISessionSnapshotProvider
    {
        private readonly SessionBridge _bridge;

        public SessionBridgeSnapshotProvider(SessionBridge bridge)
        {
            _bridge = bridge;
        }

        public IReadOnlyList<SessionSnapshot> GetSessionSnapshots()
        {
            return _bridge.GetSessions()
                .Select(s => _bridge.Snapshot(s))
                .Where(s => s != null)
                .ToList();
        }

        public IReadOnlyList<SessionSnapshot> GetSessionSnapshots(IEnumerable<string> userIds)
        {
            if (userIds == null)
            {
                return Array.Empty<SessionSnapshot>();
            }

            var wanted = userIds as HashSet<string>;
            if (wanted == null || !Equals(wanted.Comparer, StringComparer.OrdinalIgnoreCase) ||
                wanted.Any(string.IsNullOrWhiteSpace))
                wanted = new HashSet<string>(userIds.Where(id => !string.IsNullOrWhiteSpace(id)),
                    StringComparer.OrdinalIgnoreCase);
            if (wanted.Count == 0)
            {
                return Array.Empty<SessionSnapshot>();
            }

            var sessions = _bridge.FindSessionsForUsers(wanted);
            if (sessions.Count == 0)
            {
                return Array.Empty<SessionSnapshot>();
            }

            var snapshots = new List<SessionSnapshot>(sessions.Count);
            foreach (var session in sessions)
            {
                var snapshot = _bridge.Snapshot(session);
                if (snapshot != null)
                {
                    snapshots.Add(snapshot);
                }
            }

            return snapshots;
        }
    }
}
