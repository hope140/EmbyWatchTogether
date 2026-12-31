using System;
using System.Linq;

namespace Emby.Plugins.WatchTogether
{
    public sealed partial class RealtimeSyncCoordinator
    {
        private const long LeaseMs = 15000;
        private const long LoadMs = 25000;
        private const long SeekMs = 15000;
        private const long BufferMs = 20000;
        private const long SwitchMs = 60000;
        private const int ConfirmationMs = 2000;
        private const int ReportPeriodMs = 2500;
        private const int DriftDeadbandMs = 200;

        private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        private static bool ValidRate(double rate) => rate >= 0.25 && rate <= 4;
        private static string NewId() => Guid.NewGuid().ToString("N");

        // A report acknowledging a revision was sent between the first send
        // of that revision and the arrival of the report. Intersect these
        // bounds per device, without assuming a shared monotonic time origin.
        private sealed class ReportClock
        {
            private long _rev, _firstSend;
            private long _lower = long.MinValue, _upper = long.MaxValue;
            private long? _window;

            public bool CanCalibrate => _window.HasValue;

            // Inside the deadband, a small separation can be network asymmetry.
            // Require both observations to resolve it before changing the target.
            public bool Supports(long drift, double rate) => _window.HasValue &&
                Math.Abs(drift) * 2d >= _window.Value * rate;

            public void Sent(long rev, long now)
            {
                if (_rev == rev) return; // Heartbeat echoes are not new targets.
                _rev = rev;
                _firstSend = now;
            }

            public long SampleTime(SyncInput report, long now)
            {
                long observed = now - report.SampleAgeMs;
                _window = null;
                if (_rev == 0 || report.ReceivedRev != _rev || !report.ClientSendMs.HasValue) return observed;
                long client = report.ClientSendMs.Value;
                if (client < 0 || client > 9_007_199_254_740_991L) return observed;
                long from = _firstSend - client, to = now - client;
                if (from > _upper || to < _lower)
                {
                    _lower = from;
                    _upper = to;
                }
                else
                {
                    _lower = Math.Max(_lower, from);
                    _upper = Math.Min(_upper, to);
                }
                // A wide interval may explain a late acknowledgement, but it
                // cannot authorize a new anchor. Beyond one report period we
                // cannot separate application startup from network transit.
                long width = _upper - _lower;
                if (width > ReportPeriodMs) return observed;
                if (width <= 1000) _window = width;
                long transit = to - (_lower + width / 2);
                return Math.Max(now - LeaseMs, observed - transit);
            }
        }

        // One timeline per binding. The media revision changes only on selection.
        // A seek during loading replaces the position, not the loading deadline.
        private sealed class Timeline
        {
            public readonly Room Room;
            public readonly Member[] Members;
            public readonly string Epoch = NewId();
            public long Rev = 1, MediaRev = 1;
            public long Anchor, At;
            public double Rate;
            public bool Paused;
            public string Item, Source;
            public string Hold = "";
            public SyncOrigin Origin = new SyncOrigin { Member = "primary" };
            public long Deadline, SwitchDeadline;
            private long _previousDrift, _previousSample;
            private string _openingPlayback;
            private long _selectedFrom;
            public string Completion = "播放进度已对齐";
            public Member Primary => Members[0];
            public long LeaseDeadline => Math.Min(Primary.LastSeen, Members[1].LastSeen) + LeaseMs;
            public long NextCheck
            {
                get
                {
                    long due = LeaseDeadline;
                    if (Deadline > 0) due = Math.Min(due, Deadline);
                    if (SwitchDeadline > 0) due = Math.Min(due, SwitchDeadline);
                    return due;
                }
            }

            public Timeline(Room room, Member primary, Member peer, long now)
            {
                Room = room;
                Members = new[] { primary, peer };
                var sample = primary.Sample;
                Item = sample.ItemId;
                Source = sample.MediaSourceId;
                Rate = sample.BaseRate;
                Paused = sample.Paused;
                At = now;
                Anchor = sample.PositionMs.Value;
                if (!Paused)
                    Anchor += (long)Math.Round((now - primary.SampleAt) * Rate);
                Deadline = now + LoadMs;
            }

            public bool IsCurrent(Member m) => m.Sample != null && m.Sample.MediaRev == MediaRev &&
                Same(m.Sample.ItemId, Item) && (string.IsNullOrEmpty(Source) || Same(m.Sample.MediaSourceId, Source));
            public bool Frozen => Paused || Hold.Length > 0;
            public long Position(long now) =>
                Frozen ? Anchor : Anchor + (long)Math.Round(Math.Max(0, now - At) * Rate);

            private void FreezeAnchor(long now)
            {
                Anchor = Position(now);
                At = now;
            }

            public bool MatchesStop(Member sender, SyncInput input)
            {
                if (sender == Primary && !string.IsNullOrEmpty(_openingPlayback))
                {
                    // Stop can overtake the selection's first report. Until that
                    // report, only the newest selected playback may end the pair.
                    return input.PlaybackId == _openingPlayback &&
                        (input.MediaRev == MediaRev || (_selectedFrom > 0 && input.MediaRev == _selectedFrom));
                }
                return input.MediaRev == MediaRev &&
                    (string.IsNullOrEmpty(input.PlaybackId) || input.PlaybackId == sender.Sample.PlaybackId);
            }

            public bool Accept(string action, Member sender, SyncInput input, long now)
            {
                bool admin = sender == null;
                if (!admin && action != "select" && input.MediaRev != MediaRev) return false;
                switch (action)
                {
                    case "select":
                        if (sender != Primary || string.IsNullOrWhiteSpace(input.ItemId) || !input.PositionMs.HasValue) return false;
                        _openingPlayback = input.PlaybackId;
                        _selectedFrom = input.MediaRev <= MediaRev && input.PlaybackId != sender.Sample.PlaybackId
                            ? input.MediaRev : 0;
                        Item = input.ItemId;
                        Source = input.MediaSourceId;
                        Paused = input.Paused;
                        Anchor = input.PositionMs.Value;
                        At = now;
                        MediaRev = Rev + 1;
                        Hold = "loading";
                        if (SwitchDeadline == 0) SwitchDeadline = now + SwitchMs;
                        Deadline = now + LoadMs;
                        Completion = "已跟随切换，同步完成";
                        foreach (var m in Members) m.AlignedMedia = 0;
                        break;
                    case "pause":
                    case "play":
                        // Receive still acknowledges the user's sequence. Repeating a
                        // settled intent must not move the clock or extend alignment.
                        if (!admin && Hold.Length == 0 && Paused == (action == "pause")) return false;
                        FreezeAnchor(now);
                        Paused = action == "pause";
                        break;
                    case "seek":
                        if (!input.PositionMs.HasValue) return false;
                        Anchor = input.PositionMs.Value;
                        At = now;
                        break;
                    case "setRate":
                        if (sender != Primary || input.BaseRate == Rate || !ValidRate(input.BaseRate) ||
                            Members.Any(m => !m.Sample.CanSetRate)) return false;
                        FreezeAnchor(now);
                        Rate = input.BaseRate;
                        break;
                    case "resync":
                        FreezeAnchor(now);
                        Completion = "播放进度已对齐";
                        break;
                    default: return false;
                }
                Origin = new SyncOrigin { Member = admin ? "admin" : sender == Primary ? "primary" : "peer", Seq = input?.Seq ?? 0 };
                Rev++;
                _previousDrift = 0;
                if (Hold.Length == 0) Deadline = now + SeekMs;
                return true;
            }

            private bool Playing(Member m) => IsCurrent(m) && m.Sample.AppliedRev == Rev &&
                m.Sample.Phase == "ready" && m.Sample.PositionMs.HasValue && !m.Sample.Buffering && !m.Sample.Paused;

            private bool OppositeErrors(long primaryDrift)
            {
                // Each player can be inside the 200 ms deadband while their
                // actual separation is noticeable. Compare at the sample times.
                var peer = Members[1];
                if (!Playing(peer) || !Primary.Clock.Supports(primaryDrift, Rate) ||
                    Math.Abs(Primary.SampleAt - peer.SampleAt) > 2 * ReportPeriodMs) return false;
                long other = peer.Sample.PositionMs.Value - Position(peer.SampleAt);
                return Math.Abs(other) <= DriftDeadbandMs && peer.Clock.Supports(other, Rate) &&
                    Math.Abs(primaryDrift - other) > 250;
            }

            // Reported position is evidence only. A loading player can legitimately report zero.
            public bool Observe(Member who, long now)
            {
                var s = who.Sample;
                if (who == Primary && IsCurrent(who)) _openingPlayback = null;
                // Only two independent, continuous observations can calibrate the stable host clock.
                // A large discontinuity requires an explicit seek, never an inferred change of authority.
                if (who == Primary && Deadline == 0 && !Frozen && Playing(who))
                {
                    long drift = s.PositionMs.Value - Position(who.SampleAt);
                    bool usable = Math.Abs(drift) <= ConfirmationMs &&
                        (!s.ClientSendMs.HasValue || who.Clock.CanCalibrate) &&
                        (Math.Abs(drift) > DriftDeadbandMs || OppositeErrors(drift));
                    if (usable && _previousDrift * drift > 0 && who.SampleAt - _previousSample >= 1000 &&
                        Math.Abs(_previousDrift - drift) <= 350)
                    {
                        Anchor = s.PositionMs.Value;
                        At = who.SampleAt;
                        _previousDrift = 0;
                        Rev++;
                        Deadline = now + SeekMs;
                        return true;
                    }
                    _previousDrift = usable ? drift : 0;
                    _previousSample = who.SampleAt;
                }
                else if (who == Primary) _previousDrift = 0;
                if (IsCurrent(who) && s.AppliedRev == Rev && s.Phase == "ready" && s.PositionMs.HasValue &&
                    s.Paused == Frozen && Math.Abs(s.PositionMs.Value - Position(who.SampleAt)) <= ConfirmationMs)
                {
                    who.AlignedMedia = MediaRev;
                    who.Confirmed = Rev;
                }

                bool both = Members.All(m => m.Confirmed == Rev);
                bool blocked = Members.Any(m => IsCurrent(m) && m.AlignedMedia == MediaRev && m.Sample.Buffering);
                if (Hold == "loading" || Hold == "resync")
                {
                    if (!both) return false;
                    SwitchDeadline = 0;
                }
                string next = blocked ? "buffering" : "";
                if (Hold == next)
                {
                    if (both && !blocked) Deadline = 0;
                    return false;
                }
                FreezeAnchor(now);
                Hold = next;
                _previousDrift = 0;
                Rev++;
                Deadline = now + (blocked ? BufferMs : SeekMs);
                return true;
            }

            public SyncOutput Snapshot(Member m, long now, long echo)
            {
                return new SyncOutput
                {
                    RoomId = Room.Id, Epoch = Epoch, InviteId = m.Invite, IsPrimary = m == Primary,
                    ItemId = Item, MediaSourceId = Source, MediaRev = MediaRev, Rev = Rev,
                    AnchorMs = Anchor, AnchorServerMs = At, Intent = Paused ? "pause" : "play",
                    BaseRate = Rate, Hold = Hold, Origin = Origin, AcceptedSeq = m.Accepted,
                    EchoReportSeq = echo, ServerReceiveMs = now
                };
            }
        }
    }
}
