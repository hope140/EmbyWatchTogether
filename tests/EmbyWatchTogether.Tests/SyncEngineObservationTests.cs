using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Emby.Plugins.WatchTogether.Tests
{
    public partial class SyncEngineTests
    {
        private const long Second = SessionSnapshot.TicksPerSecond;

        private RoomPollResult ObservePair(SyncEngine engine, double elapsed, double primary, double participant,
            bool primaryPaused = false, bool participantPaused = false, bool participantRemote = true)
        {
            _clock.Advance(elapsed);
            SetCandidates(
                Snapshot("s1", "u1", primaryPaused, (long)(primary * Second), lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", participantPaused, (long)(participant * Second), lastActivityDateUtc: _clock.Now,
                    supportsRemoteControl: participantRemote,
                    capabilities: new SessionCapabilityReport(true, new[] { "Pause", "Seek", "Unpause" })));
            return engine.PollOnce(_clock.Now).Single();
        }

        [Fact]
        public void MultiRoomObservation_PreservesAllDevicesAndOnlyUsesTheCurrentBatch()
        {
            using var engine = CreateEngine();
            var rooms = Enumerable.Range(0, 6).Select(i => _rooms.CreateRoom("server-1", "", "room", "admin",
                new[] { "a" + i, "b" + i }, "a" + i)).ToArray();
            var batch = new List<SessionSnapshot>();
            for (int i = 0; i < rooms.Length; i++)
            {
                batch.Add(Snapshot("sa" + i, "A" + i, true, 10 * Second, "item" + i));
                batch.Add(Snapshot("sb" + i, "b" + i, true, 10 * Second, "item" + i));
            }
            batch.Add(null);
            batch.Add(Snapshot("other", "A2", true, 80 * Second, "item3", lastActivityDateUtc: _clock.Now.AddSeconds(1)));
            SetCandidates(batch.ToArray());
            Assert.All(engine.PollOnce(_clock.Now), result => Assert.Equal(RoomState.Watching, result.State));
            Assert.Equal("sa2", _rooms.GetRuntime(rooms[2].Id).Previous["a2"].SessionId);

            _clock.Advance(1);
            batch[0] = Snapshot("sa0", "a0", false, 10 * Second, "item0", lastActivityDateUtc: _clock.Now);
            batch[3] = Snapshot("sb1", "b1", true, 10 * Second, "item1", stopped: true);
            batch.RemoveAll(s => s?.UserId == "b4");
            SetCandidates(batch.ToArray());
            Assert.Equal(6, engine.PollOnce(_clock.Now).Count);
            Assert.Equal("sb0", Assert.Single(_issuer.Issued).sessionId);
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(rooms[1].Id).State);
            Assert.Equal(RoomState.Recovering, _rooms.GetRuntime(rooms[4].Id).State);
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(rooms[5].Id).State);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Resync_OnlyConsumesAnObservationStartedAfterAcceptance(bool participant)
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var batch = new[]
            {
                Snapshot("s1", "u1", false, 10 * Second, "42"),
                Snapshot("s2", "u2", false, 20 * Second, participant ? "17" : "42"),
            };
            using var provider = new BlockingSnapshotProvider(batch);
            using var engine = new SyncEngine(_rooms, provider, issuer, () => "server-1", () => _clock.Now);
            var started = _clock.Now;
            var inFlight = Task.Run(() => engine.PollOnce(started));
            try
            {
                Assert.True(provider.Entered.Wait(TimeSpan.FromSeconds(5)));
                _clock.Advance(0.1);
                if (participant)
                    Assert.Equal("accepted", _rooms.RequestParticipantResync(room.Id, "u2", () => "server-1", _clock.Now).Status);
                else
                    Assert.Null(_rooms.Action(room.Id, "resync", null, issuer, _clock.Now).Error);
            }
            finally { provider.Release.Set(); }
            await inFlight.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(issuer.PlayItems);
            Assert.Empty(issuer.Commands);
            Assert.Equal(RoomState.Waiting, _rooms.GetRuntime(room.Id).State);

            batch[0] = Snapshot("new-device", "u1", false, 10 * Second, "81");
            if (!participant) batch[1] = Snapshot("s2", "u2", false, 20 * Second, "81");
            _clock.Advance(0.1);
            var result = engine.PollOnce(_clock.Now).Single();
            if (participant)
            {
                Assert.Equal(RoomState.Handoff, result.State);
                var request = Assert.Single(issuer.PlayItems);
                Assert.Equal("u2", request.userId);
                Assert.Equal("81", request.itemId);
            }
            else
            {
                Assert.Equal(RoomState.Barrier, result.State);
                Assert.Equal("81", _rooms.GetRuntime(room.Id).Barrier.ItemId);
                Assert.Equal(2, issuer.Commands.Count);
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public void PausedHostStartup_PendingPlayingSeekDoesNotEraseLatestIntent(bool pauseAgain, bool peerPauses)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            var runtime = _rooms.GetRuntime(room.Id);
            ObservePair(engine, 0, 60, 10, true);
            Assert.Equal(RemoteCommands.Seek, Assert.Single(_issuer.Issued).command);
            ObservePair(engine, .2, 60.2, 10.2, false, peerPauses);
            Assert.Single(_issuer.Issued);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal(RemoteCommands.Seek, runtime.Pending["u2"].Command);

            if (pauseAgain) ObservePair(engine, .1, 60.3, 10.3, true);
            ObservePair(engine, .2, 60.4, 60, pauseAgain, peerPauses);
            ObservePair(engine, .2, 60.4, 60.2, true, true);
            if (!pauseAgain)
            {
                Assert.Equal(2, _issuer.Issued.Count(i => i.command == RemoteCommands.Unpause));
                ObservePair(engine, .2, 60.6, 60.4);
            }
            else
            {
                Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Unpause);
            }
            Assert.Equal(RoomState.Watching, runtime.State);
            Assert.All(runtime.Previous.Values, s => Assert.Equal(pauseAgain, s.IsPaused));
            Assert.Empty(runtime.Pending);
        }

        [Theory]
        [InlineData(4, 0)]
        [InlineData(5, .5)]
        [InlineData(6, 2)]
        public void WatchingTick_LongPollDoesNotTurnAStallIntoABackwardSeek(double elapsed, double advance)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            var result = ObservePair(engine, elapsed, 50 + elapsed, 50 + advance);
            Assert.Equal(RoomState.Watching, result.State);
            Assert.Empty(_issuer.Issued);
        }

        [Fact]
        public void WatchingTick_BufferingDuringRemoteRecoveryDoesNotRewindPrimary()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            for (int i = 1; i <= 9; i++)
                ObservePair(engine, .5, 50 + i * .5, 50, participantRemote: false);
            ObservePair(engine, .5, 55, 50.5);
            Assert.Empty(_issuer.Issued);
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            for (int i = 1; i <= 5; i++)
                ObservePair(engine, 1, 55 + i, 50.5 + i);
            var repair = _rooms.GetRuntime(room.Id).Barrier;
            Assert.NotNull(repair);
            Assert.True(repair.FromAutomaticDriftRepair);
            Assert.Equal("u1", repair.AnchorUserId);
        }

        [Theory]
        [InlineData(50.5, 55.2, false)]
        [InlineData(51, 55.2, false)]
        [InlineData(51, 62, true)]
        [InlineData(50.5, 45, true)]
        public void WatchingTick_TwoProgressReportsAfterAGap(double interim, double final, bool manual)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            for (int i = 1; i <= 10; i++) ObservePair(engine, .5, 50 + i * .5, 50);
            ObservePair(engine, .1, 55.1, interim);
            Assert.Empty(_issuer.Issued);
            var result = ObservePair(engine, .1, 55.2, final);
            if (manual)
            {
                Assert.Equal(RoomState.Barrier, result.State);
                Assert.Equal("u2", _rooms.GetRuntime(room.Id).Barrier.AnchorUserId);
            }
            else
            {
                Assert.Equal(RoomState.Watching, result.State);
                Assert.Empty(_issuer.Issued);
            }
        }

        [Theory]
        [InlineData(4, 4, false)]
        [InlineData(5, 4, false)]
        [InlineData(6, -4, false)]
        [InlineData(6, 4, false)]
        [InlineData(8, -4, false)]
        [InlineData(8, 4, true)]
        [InlineData(10, -4, true)]
        [InlineData(10, 4, false)]
        [InlineData(10, -15, false)]
        [InlineData(10, 15, true)]
        [InlineData(12, 4, false)]
        [InlineData(12, -4, true)]
        public void WatchingDrift_MixedReportIntervalsConfirmSustainedDrift(
            int slowInterval, int participantLead, bool slowPrimary)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            double a = 50, b = 50;
            // Create a real offset by stalling one player, without injecting a Seek.
            int limit = Math.Abs(participantLead) + 3 * slowInterval + 5;
            for (int tick = 1; tick <= limit * 2; tick++)
            {
                bool slowReport = tick % (slowInterval * 2) == 0;
                if (!slowPrimary || slowReport)
                    a = 50 + Math.Max(0, tick * .5 - Math.Max(0, participantLead));
                if (slowPrimary || slowReport)
                    b = 50 + Math.Max(0, tick * .5 - Math.Max(0, -participantLead));

                var result = ObservePair(engine, .5, a, b);
                if (result.State == RoomState.Barrier) break;
                Assert.Empty(_issuer.Issued);
            }

            Assert.Equal(1, runtime.AutoRepairCount);
            Assert.True(runtime.Barrier.FromAutomaticDriftRepair);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
            Assert.Equal(Math.Sign(participantLead), Math.Sign(runtime.LastAutoRepairDriftSeconds.Value));
            Assert.Equal(2, _issuer.Issued.Count);
            Assert.All(_issuer.Issued, issue => Assert.Equal(RemoteCommands.Pause, issue.command));
        }

        [Theory]
        [InlineData(false, 3.0)]
        [InlineData(true, 3.0)]
        [InlineData(false, 2.75)]
        [InlineData(true, 2.75)]
        public void WatchingDrift_OffsetReportsDoNotEraseEvidenceAtThreshold(bool swap, double lag)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            double fast = 50, slow = 50;
            for (int tick = 1; tick <= 82; tick++)
            {
                if (tick % 2 == 0) fast = 50 + tick * .25;
                if (tick == 41 || tick == 81) slow = 50 + tick * .25 - lag;
                ObservePair(engine, .25, swap ? slow : fast, swap ? fast : slow);
                // The slow report arrives 250ms before the next fast report.
                // At 20.25s the raw gap alone understates the actual lag.
                if (tick < 82) Assert.Empty(_issuer.Issued);
            }

            if (lag < SyncConstants.DriftRepairThresholdSeconds)
            {
                Assert.Empty(_issuer.Issued);
                Assert.Null(runtime.DriftAboveRepairThresholdSinceUtc);
            }
            else
            {
                Assert.Equal(1, runtime.AutoRepairCount);
                Assert.True(runtime.Barrier.FromAutomaticDriftRepair);
            }
        }

        [Theory]
        [InlineData(4)]
        [InlineData(0)]
        [InlineData(-4)]
        public void WatchingDrift_OnlyAFreshPairCanConfirmClearOrReverseTheHold(int nextLead)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            ObservePair(engine, 10, 56, 60);
            var start = _clock.Now;

            // The raw difference crosses zero and reverses as the fast player
            // passes the other player's cached value. Diagnostics still show it.
            for (int tick = 1; tick < 20; tick++)
            {
                ObservePair(engine, .5, 56 + .5 * tick, 60);
                Assert.Equal(4 - .5 * tick, runtime.CurrentDriftSeconds);
                Assert.Equal(start, runtime.DriftAboveRepairThresholdSinceUtc);
                Assert.Empty(_issuer.Issued);
            }

            ObservePair(engine, .5, 66, 66 + nextLead);
            if (nextLead == 4)
            {
                Assert.True(runtime.Barrier.FromAutomaticDriftRepair);
                return;
            }

            Assert.Empty(_issuer.Issued);
            if (nextLead == 0)
            {
                Assert.Null(runtime.DriftAboveRepairThresholdSinceUtc);
                return;
            }

            Assert.Equal(_clock.Now, runtime.DriftAboveRepairThresholdSinceUtc);
            ObservePair(engine, 4.5, 70.5, 66.5);
            Assert.Empty(_issuer.Issued);
            ObservePair(engine, .5, 71, 67);
            Assert.True(runtime.Barrier.FromAutomaticDriftRepair);
            Assert.Equal(-4d, runtime.LastAutoRepairDriftSeconds);
        }

        [Theory]
        [InlineData(true, 30)]
        [InlineData(false, 30)]
        [InlineData(false, 31)]
        public void WatchingDrift_LongGapRequiresFreshConfirmation(bool fastPrimary, int gap)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            ObservePair(engine, 10, 60, 56.75);
            Assert.Equal(_clock.Now, runtime.DriftAboveRepairThresholdSinceUtc);

            if (fastPrimary)
                for (int i = 1; i < gap; i++) ObservePair(engine, 1, 60 + i, 56.75);
            ObservePair(engine, fastPrimary ? 1 : gap, 60 + gap, 56.75 + gap);
            Assert.Empty(_issuer.Issued);
            Assert.Equal(_clock.Now, runtime.DriftAboveRepairThresholdSinceUtc);

            ObservePair(engine, 5, 65 + gap, 61.75 + gap);
            Assert.True(runtime.Barrier.FromAutomaticDriftRepair);
        }

        [Fact]
        public void WatchingDrift_HoldExpiresEvenWithoutANewReport()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            ObservePair(engine, 10, 60, 56);
            ObservePair(engine, 30, 60, 56);
            Assert.Null(_rooms.GetRuntime(room.Id).DriftAboveRepairThresholdSinceUtc);
            Assert.Empty(_issuer.Issued);
        }

        [Fact]
        public void WatchingDrift_ConfiguredLongPollingStillAllowsFreshReports()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            engine.UpdateOptions(new SyncEngineOptions(30, true, true, false));
            EnterWatching(engine, room, 10 * Second);
            ObservePair(engine, 30, 40, 36);
            Assert.Empty(_issuer.Issued);
            ObservePair(engine, 30, 70, 66);
            Assert.True(_rooms.GetRuntime(room.Id).Barrier.FromAutomaticDriftRepair);
        }

        [Theory]
        [InlineData(false, 5, .5)]
        [InlineData(true, 5, .2)]
        [InlineData(false, 3.5, .5)]
        public void WatchingDrift_CatchUpBetweenTwoDelayedReportsCancelsTheFirstHold(
            bool swap, double lag, double delay)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            void Report(double elapsed, double a, double b) =>
                ObservePair(engine, elapsed, swap ? b : a, swap ? a : b);

            Report(10, 60, 60 - lag);
            Assert.Equal(_clock.Now, runtime.DriftAboveRepairThresholdSinceUtc);
            Report(delay, 60, 60 + delay);
            Assert.Null(runtime.DriftAboveRepairThresholdSinceUtc);
            Report(10 - delay, 70, 70 - lag);
            Assert.Empty(_issuer.Issued);
            Assert.Equal(_clock.Now, runtime.DriftAboveRepairThresholdSinceUtc);
            Report(10, 80, 80 - lag);
            Assert.True(runtime.Barrier.FromAutomaticDriftRepair);
        }

        [Theory]
        [InlineData(10, 2, 4)]
        [InlineData(10, 8, -4)]
        [InlineData(10, 4, 3)]
        [InlineData(10, 6, -3)]
        [InlineData(12, 6, 15)]
        [InlineData(12, 6, -15)]
        [InlineData(12, 6, 3)]
        [InlineData(12, 6, -3)]
        [InlineData(12, 6, 0)]
        [InlineData(12, 6, 2.75)]
        [InlineData(10, 2, -2.75)]
        public void WatchingDrift_StaggeredSlowPlayersNeedTwoConsistentComparisons(
            int interval, int offset, double primaryLead)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room, 10 * Second);
            var runtime = _rooms.GetRuntime(room.Id);
            double a = 10, b = 10;
            DateTimeOffset? heldAt = null;
            for (int t = 1; t <= 6 * interval; t++)
            {
                if (t % interval == 0) a = 10 + Math.Max(0, t + Math.Min(0, primaryLead));
                if (t % interval == offset) b = 10 + Math.Max(0, t - Math.Max(0, primaryLead));
                ObservePair(engine, 1, a, b);
                if (runtime.Barrier != null) break;
                Assert.Empty(_issuer.Issued);
                heldAt = runtime.DriftAboveRepairThresholdSinceUtc;
            }

            if (Math.Abs(primaryLead) < SyncConstants.DriftRepairThresholdSeconds)
            {
                Assert.Empty(_issuer.Issued);
                Assert.Null(heldAt);
                return;
            }

            Assert.NotNull(heldAt);
            Assert.True((_clock.Now - heldAt.Value).TotalSeconds >= SyncConstants.DriftRepairHoldSeconds);
            Assert.Equal(1, runtime.AutoRepairCount);
            Assert.True(runtime.Barrier.FromAutomaticDriftRepair);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
            Assert.Equal(-Math.Sign(primaryLead), Math.Sign(runtime.LastAutoRepairDriftSeconds.Value));
            Assert.Equal(2, _issuer.Issued.Count);
            Assert.All(_issuer.Issued, issue => Assert.Equal(RemoteCommands.Pause, issue.command));
        }

        [Theory]
        [InlineData(3.0, true)]
        [InlineData(2.999, false)]
        public void WatchingDrift_FractionalReportSkewKeepsTheExactThreshold(double lead, bool repair)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room, 10 * Second);
            var runtime = _rooms.GetRuntime(room.Id);
            // The leading report arrives 1.1s later. Subtracting 1.1 from
            // 4.1 in floating-point seconds would lose the inclusive 3s edge.
            double b = 10;
            for (int i = 1; i <= 4; i++)
            {
                double a = 10 + 10 * i - lead;
                ObservePair(engine, i == 1 ? 10 : 8.9, a, b);
                b = 10 + 10 * i + 1.1;
                ObservePair(engine, 1.1, a, b);
                if (runtime.Barrier != null) break;
            }
            Assert.Equal(repair ? 1 : 0, runtime.AutoRepairCount);
            if (!repair) Assert.Empty(_issuer.Issued);
        }

        [Fact]
        public void WatchingDrift_StalledPeerDoesNotConfirmAnInterpolatedGap()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room, 10 * Second);
            ObservePair(engine, 10, 20, 10);
            ObservePair(engine, 2, 20, 18);
            ObservePair(engine, 8, 30, 18);
            ObservePair(engine, 2, 30, 28);
            ObservePair(engine, 8, 40, 28);
            // A 2-second advance over 10 seconds does not confirm normal playback.
            ObservePair(engine, 2, 40, 30);
            ObservePair(engine, 8, 50, 30);
            ObservePair(engine, 10, 60, 30);
            Assert.Empty(_issuer.Issued);
        }

        [Fact]
        public void WatchingDrift_RemoteRecoveryRequiresANewHold()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            ObservePair(engine, 10, 56, 60);
            Assert.Equal(_clock.Now, runtime.DriftAboveRepairThresholdSinceUtc);
            ObservePair(engine, 1, 57, 61, participantRemote: false);
            Assert.Null(runtime.DriftAboveRepairThresholdSinceUtc);

            ObservePair(engine, 5, 62, 66);
            Assert.Empty(_issuer.Issued);
            Assert.Equal(_clock.Now, runtime.DriftAboveRepairThresholdSinceUtc);
            ObservePair(engine, 5, 67, 71);
            Assert.True(runtime.Barrier.FromAutomaticDriftRepair);
        }

        [Fact]
        public void PreviousSnapshots_ChangingOneMemberResetsTheWholePairHistory()
        {
            var runtime = new RoomRuntime();
            var record = typeof(RoomRuntime).GetMethod("RecordPreviousSnapshots",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var pair = new Dictionary<string, SessionSnapshot>(StringComparer.OrdinalIgnoreCase)
            {
                ["u1"] = Snapshot("s1", "u1", false, 50 * Second),
                ["u2"] = Snapshot("s2", "u2", false, 50 * Second),
            };
            record.Invoke(runtime, new object[] { pair, _clock.Now, false });
            pair.Remove("u2");
            pair["u3"] = Snapshot("s3", "u3", false, 50 * Second);
            _clock.Advance(6);
            record.Invoke(runtime, new object[] { pair, _clock.Now, true });

            Assert.Equal(2, runtime.Previous.Count);
            Assert.DoesNotContain("u2", runtime.Previous.Keys);
            Assert.Same(pair["u3"], runtime.Previous["u3"]);
            var read = typeof(RoomRuntime).GetMethod("PreviousPosition",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var position = read.Invoke(runtime, new object[] { "u1" });
            var at = position.GetType().GetProperty("ObservedAtUtc",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.Equal(_clock.Now, (DateTimeOffset)at.GetValue(position));
        }

        [Fact]
        public void WatchingDrift_SlowFreshReportsCanConfirmDriftButRepeatedPollsCannot()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            // Both report every ten seconds and their actual positions are 3.5s apart.
            for (int tick = 1; tick < 40; tick++)
            {
                bool reported = tick >= 20;
                ObservePair(engine, .5, reported ? 60 : 50, reported ? 63.5 : 50);
                Assert.Empty(_issuer.Issued);
            }
            ObservePair(engine, .5, 70, 73.5);
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.True(runtime.Barrier.FromAutomaticDriftRepair);
            Assert.Equal(1, runtime.AutoRepairCount);
        }

        [Fact]
        public void WatchingTick_CatchUpAllowanceExpiresBeforeUnrelatedSkip()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            for (int i = 1; i <= 10; i++) ObservePair(engine, .5, 50 + i * .5, 50);
            ObservePair(engine, .1, 55.1, 50.5);
            ObservePair(engine, .6, 55.7, 51.1);
            Assert.Empty(_issuer.Issued);
            // The short burst window has elapsed. This fresh +5s action must
            // still be recognized even though the user's jump closes the gap.
            ObservePair(engine, .6, 56.3, 56.7);
            Assert.Equal("u2", _rooms.GetRuntime(room.Id).Barrier?.AnchorUserId);
        }

        [Theory]
        [InlineData(1, 17)]
        [InlineData(1, 20)]
        [InlineData(1, 24)]
        [InlineData(20, 20, 0)]
        [InlineData(20, 20, 3)]
        [InlineData(20, 20, 4)]
        [InlineData(20, 20, 5)]
        [InlineData(20, 20, 6)]
        [InlineData(20, 20, 7)]
        public void WatchingDrift_StaggeredProgressOfAlignedPlayersDoesNotInterruptPlayback(
            int primaryTicks, int peerTicks, int offsetSeconds = 0)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            EnterWatching(engine, room);
            double a = 50, b = 50;
            for (int tick = 1; tick <= 60; tick++)
            {
                if (tick % primaryTicks == offsetSeconds * 2) a = 50 + tick * .5;
                if (tick % peerTicks == 0) b = 50 + tick * .5;
                Assert.Equal(RoomState.Watching, ObservePair(engine, .5, a, b).State);
                Assert.Empty(_issuer.Issued);
            }
        }
    }
}
