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
