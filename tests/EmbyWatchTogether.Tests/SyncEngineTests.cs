using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Session;
using Moq;
using Xunit;

namespace Emby.Plugins.WatchTogether.Tests
{
    [Collection(TransportTimingCollection.Name)]
    public partial class SyncEngineTests
    {
        private readonly TestClock _clock = new TestClock();
        private readonly RecordingIssuer _issuer = new RecordingIssuer();
        private readonly RecordingMessageIssuer _messageIssuer = new RecordingMessageIssuer();
        private readonly RoomManager _rooms = new RoomManager();
        private readonly FakeSnapshotProvider _provider = new FakeSnapshotProvider();

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EligibleWaitingPairLetsManualCommandsFinish(bool exhausted)
        {
            var room = CreateRoom();
            var runtime = _rooms.GetRuntime(room.Id);
            using var engine = CreateEngine();
            _issuer.FailuresRemaining = 100;
            int attempts = exhausted ? SyncConstants.MaxWaitingPauseAttempts : 1;
            for (var i = 0; i < attempts; i++)
            {
                SetCandidates(Snapshot("s1", "u1", false, 0, playbackRate: 1.5, lastActivityDateUtc: _clock.Now),
                    Snapshot("s2", "u2", false, 0, playbackRate: 1.5, lastActivityDateUtc: _clock.Now));
                engine.PollOnce(_clock.Now);
                _clock.Advance(SyncConstants.WaitingPauseRetryDelaySeconds + 1);
            }
            Assert.Equal(RoomState.Waiting, runtime.State);
            Assert.All(runtime.WaitingPauseRetries.Values, r => Assert.Equal(exhausted, r.Exhausted));
            Assert.Equal(exhausted, runtime.Error == "waiting pause retry limit reached");
            Assert.Empty(runtime.Pending);
            var budgets = runtime.WaitingPauseRetries.Values.ToArray();
            _issuer.FailuresRemaining = 0;
            _issuer.Issued.Clear();
            SetCandidates(Snapshot("s1", "u1", true, 0, playbackRate: 1.5, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", true, 0, playbackRate: 1.5, lastActivityDateUtc: _clock.Now));
            var action = _rooms.Action(room.Id, "resume", _provider.Snapshots.ToDictionary(s => s.UserId),
                _issuer, _clock.Now);
            Assert.Null(action.Error);
            Assert.Equal(2, runtime.Pending.Count);
            _clock.Advance(0.25);
            SetCandidates(Snapshot("s1", "u1", true, 0, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", true, 0, lastActivityDateUtc: _clock.Now));
            engine.PollOnce(_clock.Now);
            Assert.Equal(budgets, runtime.WaitingPauseRetries.Values.ToArray());
            int pendingBeforeTimeout = runtime.Pending.Count;
            var stateBeforeTimeout = runtime.State;
            _clock.Advance(SyncConstants.PendingTimeoutSeconds + 0.25);
            engine.PollOnce(_clock.Now);
            int unpauses = _issuer.Issued.Count(i => i.command == RemoteCommands.Unpause);
            Assert.True(pendingBeforeTimeout == 2 && unpauses == 4,
                $"exhausted={exhausted}, first eligible poll state={stateBeforeTimeout}, pending={pendingBeforeTimeout}; total Unpause after timeout={unpauses}; expected both Pending and one retry per target");
        }
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AutomaticResumeRetryRequiresOriginalSourceDevice(bool replaceSourceSession)
        {
            var room = CreateRoom();
            var runtime = _rooms.GetRuntime(room.Id);
            using var engine = CreateEngine();
            SetFreshCandidates("i1", true, 0, 0);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, runtime.State);
            _issuer.Issued.Clear();
            _clock.Advance(1);
            SetCandidates(Snapshot("s1", "u1", false, 0, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", true, 0, lastActivityDateUtc: _clock.Now));
            engine.PollOnce(_clock.Now);
            Assert.Equal(RemoteCommands.Unpause, runtime.Pending["u2"].Command);
            Assert.Single(_issuer.Issued);
            _clock.Advance(SyncConstants.PendingTimeoutSeconds + 0.1);
            SetCandidates(Snapshot(replaceSourceSession ? "s1b" : "s1", "u1", false, 0, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", true, 0, lastActivityDateUtc: _clock.Now));
            engine.PollOnce(_clock.Now);
            var unpauses = _issuer.Issued.Count(i => i.command == RemoteCommands.Unpause && i.userId == "u2");
            Assert.True(unpauses == (replaceSourceSession ? 1 : 2),
                $"replaced={replaceSourceSession}, follower Unpause count={unpauses}, state={runtime.State}");
        }
        [Fact]
        public void RequestImmediatePoll_WakesBackgroundLoop_AndDisposeIsIdempotent()
        {
            var rooms = new RoomManager();
            rooms.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { "u1", "u2" }, "u1");
            var provider = new CountingSnapshotProvider();
            var engine = new SyncEngine(
                rooms,
                provider,
                new RecordingIssuer(),
                () => "server-1",
                pollIntervalSeconds: 5.0);

            try
            {
                engine.Start();
                Assert.True(provider.WaitForCount(1, TimeSpan.FromSeconds(2)));

                var countAfterInitialPoll = provider.Count;
                engine.RequestImmediatePoll();

                Assert.True(provider.WaitForCount(
                    countAfterInitialPoll + 1,
                    TimeSpan.FromSeconds(2)));

                engine.Stop();
                engine.Dispose();
                engine.Dispose();
                engine.RequestImmediatePoll();
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Fact]
        public void UpdateOptions_WakesLoopImmediately_WithNormalizedInterval()
        {
            var rooms = new RoomManager();
            rooms.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { "u1", "u2" }, "u1");
            var provider = new CountingSnapshotProvider();
            var engine = new SyncEngine(
                rooms,
                provider,
                new RecordingIssuer(),
                () => "server-1",
                pollIntervalSeconds: 60.0);

            try
            {
                engine.Start();
                Assert.True(provider.WaitForCount(1, TimeSpan.FromSeconds(2)));
                var countBeforeUpdate = provider.Count;

                engine.UpdateOptions(new SyncEngineOptions(0.01, true, true));

                Assert.True(provider.WaitForCount(
                    countBeforeUpdate + 1,
                    TimeSpan.FromSeconds(2)));
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Fact]
        public void UpdateOptions_ChangesStopBehaviorOnTheNextPoll()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            try
            {
                EnterWatching(engine, room);
                engine.UpdateOptions(new SyncEngineOptions(1.0, false, false));
                SetCandidates(
                    Snapshot("s1", "u1", paused: false, position: 0, stopped: true),
                    Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));

                _clock.Advance(1);
                var result = engine.PollOnce(_clock.Now).Single();

                Assert.Equal(RoomState.Watching, result.State);
                Assert.Null(result.Error);
                Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Pause);
                Assert.Empty(_messageIssuer.Issued);

                _clock.Advance(2);
                result = engine.PollOnce(_clock.Now).Single();
                Assert.Equal(RoomState.Waiting, result.State);
                Assert.Equal("播放已停止，等待双方重新打开同一视频", result.Error);
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Fact]
        public void PollOnce_IsolatesRoomExceptionAndContinuesWithOtherRooms()
        {
            var rooms = new RoomManager();
            var first = rooms.CreateRoom(
                "server-1", "http://emby", "first", "admin-1",
                new[] { "u1", "u2" }, "u1");
            var second = rooms.CreateRoom(
                "server-1", "http://emby", "second", "admin-2",
                new[] { "u3", "u4" }, "u3");
            var provider = new FakeSnapshotProvider
            {
                Snapshots = new List<SessionSnapshot>
                {
                    Snapshot("s1", "u1", paused: false, position: 0),
                    Snapshot("s2", "u2", paused: false, position: 0),
                    Snapshot("s3", "u3", paused: false, position: 0),
                    Snapshot("s4", "u4", paused: false, position: 0),
                },
            };
            var issuer = new ThrowOnceIssuer();
            var engine = new SyncEngine(
                rooms,
                provider,
                issuer,
                () => "server-1",
                () => _clock.Now);

            try
            {
                var results = engine.PollOnce(_clock.Now);

                Assert.NotNull(issuer.FailedRoomId);
                Assert.Contains(results, result =>
                    result.RoomId != issuer.FailedRoomId &&
                    (result.RoomId == first.Id || result.RoomId == second.Id));
                Assert.Contains(issuer.Issued, issue => issue.roomId != issuer.FailedRoomId);
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Fact]
        public void PollOnce_NoRooms_ReturnsEmpty()
        {
            var engine = CreateEngine();

            var results = engine.PollOnce(_clock.Now);

            Assert.Empty(results);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PollOnce_AfterShutdownDoesNotIssueCommands(bool dispose)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            SetCandidates(Snapshot("s1", "u1", false, 0), Snapshot("s2", "u2", false, 0));

            if (dispose) engine.Dispose(); else engine.Stop();

            Assert.Empty(engine.PollOnce(_clock.Now));
            Assert.Empty(_issuer.Issued);
            Assert.Equal(RoomState.Waiting, _rooms.GetRuntime(room.Id).State);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ShutdownDuringSnapshotRead_DiscardsReturnedSnapshots(bool dispose)
        {
            var room = CreateRoom();
            using var provider = new BlockingSnapshotProvider(new[]
            {
                Snapshot("s1", "u1", false, 0), Snapshot("s2", "u2", false, 0),
            });
            using var engine = new SyncEngine(_rooms, provider, _issuer, () => "server-1", () => _clock.Now);
            var poll = Task.Run(() => engine.PollOnce(_clock.Now));
            try
            {
                Assert.True(provider.Entered.Wait(TimeSpan.FromSeconds(2)));
                if (dispose) engine.Dispose(); else engine.Stop();
            }
            finally { provider.Release.Set(); }

            Assert.Empty(await poll.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Empty(_issuer.Issued);
            Assert.Equal(RoomState.Waiting, _rooms.GetRuntime(room.Id).State);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task ShutdownDuringIssue_DiscardsLateSuccessAndSkipsRemainingTargets(bool dispose, bool playItem)
        {
            var room = CreateRoom();
            using var issuer = new BlockingShutdownIssuer();
            using var engine = new SyncEngine(_rooms, _provider, issuer, () => "server-1", () => _clock.Now,
                notifyOnSyncActions: false);
            if (playItem) EnterWatching(engine, room);
            var next = _rooms.CreateRoom("server-1", "", "next", "admin-1", new[] { "u3", "u4" }, "u3");
            SetCandidates(
                Snapshot("s1", "u1", false, 0, itemId: playItem ? "i2" : "i1"),
                Snapshot("s2", "u2", false, 0),
                Snapshot("s3", "u3", false, 0), Snapshot("s4", "u4", false, 0));
            issuer.Block = true;
            issuer.Calls = 0;
            var poll = Task.Run(() => engine.PollOnce(_clock.Now));
            try
            {
                Assert.True(issuer.Entered.Wait(TimeSpan.FromSeconds(2)));
                if (dispose) engine.Dispose(); else engine.Stop();
            }
            finally { issuer.Release.Set(); }

            await poll.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, issuer.Calls);
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Empty(runtime.Pending);
            if (playItem)
            {
                Assert.NotNull(runtime.Handoff);
                Assert.False(runtime.Handoff.PlayItemPending);
                Assert.Null(runtime.Handoff.PlayItemIssuedAtUtc);
                Assert.Null(runtime.Handoff.NextRetryAtUtc);
            }
            Assert.Equal(RoomState.Waiting, _rooms.GetRuntime(next.Id).State);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task Shutdown_CancelsBuiltInPlaybackTransport(bool dispose, bool playItem)
        {
            var room = CreateRoom();
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool block = false;
            int calls = 0;
            Task Dispatch(CancellationToken token)
            {
                if (!block) return Task.CompletedTask;
                Interlocked.Increment(ref calls);
                token.Register(() => cancelled.TrySetResult(true));
                entered.TrySetResult(true);
                return release.Task;
            }
            var manager = new Mock<ISessionManager>();
            manager.Setup(m => m.SendPlaystateCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<PlaystateRequest>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, PlaystateRequest, CancellationToken>((_, __, ___, token) => Dispatch(token));
            manager.Setup(m => m.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, PlayRequest, CancellationToken>((_, __, ___, token) => Dispatch(token));
            using var bridge = new SessionBridge(manager.Object);
            using var engine = new SyncEngine(_rooms, _provider, new SessionBridgeCommandIssuer(bridge),
                () => "server-1", () => _clock.Now, notifyOnSyncActions: false);
            if (playItem) EnterWatching(engine, room);
            SetCandidates(
                Snapshot("s1", "u1", false, 0, itemId: playItem ? "2" : "i1"),
                Snapshot("s2", "u2", false, 0));
            block = true;
            engine.Start();
            Task shutdown = null;
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                shutdown = Task.Run(() => { if (dispose) engine.Dispose(); else engine.Stop(); });
                await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(1, Volatile.Read(ref calls));
                Assert.Empty(_rooms.GetRuntime(room.Id).Pending);
            }
            finally
            {
                release.TrySetResult(true);
                if (shutdown != null) await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Shutdown_DoesNotRunBlockingPlaybackCancellationOnCaller(bool dispose)
        {
            var room = CreateRoom();
            using var issuer = new BlockingShutdownIssuer { BlockCancellation = true };
            using var engine = new SyncEngine(_rooms, _provider, issuer, () => "server-1", () => _clock.Now,
                notifyOnSyncActions: false);
            EnterWatching(engine, room);
            SetCandidates(Snapshot("s1", "u1", false, 0, itemId: "i2"), Snapshot("s2", "u2", false, 0));
            issuer.Block = true;
            var poll = Task.Run(() => engine.PollOnce(_clock.Now));
            Task shutdown = null;
            try
            {
                Assert.True(issuer.Entered.Wait(TimeSpan.FromSeconds(2)));
                shutdown = Task.Run(() => { if (dispose) engine.Dispose(); else engine.Stop(); });
                await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.True(issuer.CancellationEntered.Wait(TimeSpan.FromSeconds(2)));
                Assert.False(issuer.CancellationExited.IsSet);
                // A transport callback must also be unable to hold the engine lock.
                await Task.Run(() => engine.UpdateOptions(new SyncEngineOptions(1, true, true)))
                    .WaitAsync(TimeSpan.FromSeconds(2));
            }
            finally
            {
                issuer.ReleaseCancellation.Set();
                issuer.Release.Set();
                if (shutdown != null) await shutdown.WaitAsync(TimeSpan.FromSeconds(2));
                await poll.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task Shutdown_CancellationWaitingForRoomGateDoesNotHoldPoll(bool dispose, bool playItem)
        {
            var room = CreateRoom();
            var roomGates = (Dictionary<string, object>)typeof(RoomManager)
                .GetField("_roomGates", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_rooms);
            object roomGate = roomGates[room.Id];
            var transportEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbackEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbackAcquiredGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var callbackExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTransport = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releaseCallback = new ManualResetEventSlim();
            bool block = false;
            Task Dispatch(CancellationToken token)
            {
                if (!block) return Task.CompletedTask;
                token.Register(() =>
                {
                    callbackEntered.TrySetResult(true);
                    try
                    {
                        // Timed admission gives a failing test an escape path;
                        // success requires the poll itself to release this gate.
                        while (!releaseCallback.IsSet)
                        {
                            if (Monitor.TryEnter(roomGate, TimeSpan.FromMilliseconds(20)))
                            {
                                try
                                {
                                    callbackAcquiredGate.TrySetResult(true);
                                    releaseCallback.Wait();
                                }
                                finally { Monitor.Exit(roomGate); }
                                return;
                            }
                        }
                    }
                    finally { callbackExited.TrySetResult(true); }
                });
                transportEntered.TrySetResult(true);
                return releaseTransport.Task;
            }
            var manager = new Mock<ISessionManager>();
            manager.Setup(m => m.SendPlaystateCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<PlaystateRequest>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, PlaystateRequest, CancellationToken>((_, __, ___, token) => Dispatch(token));
            manager.Setup(m => m.SendPlayCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, PlayRequest, CancellationToken>((_, __, ___, token) => Dispatch(token));
            using var bridge = new SessionBridge(manager.Object);
            using var engine = new SyncEngine(_rooms, _provider, new SessionBridgeCommandIssuer(bridge),
                () => "server-1", () => _clock.Now, notifyOnSyncActions: false);
            if (playItem) EnterWatching(engine, room);
            SetCandidates(
                Snapshot("s1", "u1", false, 0, itemId: playItem ? "2" : "i1"),
                Snapshot("s2", "u2", false, 0));
            block = true;
            var poll = Task.Run(() => engine.PollOnce(_clock.Now));
            try
            {
                await transportEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                if (dispose) engine.Dispose(); else engine.Stop();
                await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                releaseTransport.TrySetResult(true);

                // Neither poll completion nor room-gate release may depend on
                // returning from a transport's cancellation callback.
                await poll.WaitAsync(TimeSpan.FromSeconds(2));
                await callbackAcquiredGate.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.False(callbackExited.Task.IsCompleted);
                Assert.Empty(_rooms.GetRuntime(room.Id).Pending);
            }
            finally
            {
                releaseCallback.Set();
                releaseTransport.TrySetResult(true);
                await poll.WaitAsync(TimeSpan.FromSeconds(2));
                await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }

        [Fact]
        public void SnapshotProviderFailure_ProtectsAfterDebounce_AndRecoversFromFreshSnapshot()
        {
            var room = CreateRoom();
            var provider = new ToggleSnapshotProvider
            {
                Snapshots = new List<SessionSnapshot>
                {
                    Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                },
            };
            var engine = new SyncEngine(
                _rooms, provider, _issuer, () => "server-1", () => _clock.Now);
            try
            {
                engine.PollOnce(_clock.Now);
                var runtime = _rooms.GetRuntime(room.Id);
                _issuer.Issued.Clear();
                provider.Throw = true;

                _clock.Advance(1);
                Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
                Assert.False(runtime.SnapshotUnavailable);
                Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);

                _clock.Advance(1.1);
                Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
                Assert.False(runtime.SnapshotUnavailable);

                _clock.Advance(1.1);
                var protectedResult = engine.PollOnce(_clock.Now).Single();
                Assert.Equal(RoomState.Waiting, protectedResult.State);
                Assert.False(protectedResult.Eligible);
                Assert.True(runtime.SnapshotUnavailable);
                Assert.Empty(runtime.Pending);
                Assert.Null(runtime.Barrier);

                provider.Throw = false;
                provider.Snapshots = new List<SessionSnapshot>
                {
                    Snapshot("fresh-1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                    Snapshot("fresh-2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                };
                _clock.Advance(1);
                Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
                Assert.True(runtime.SnapshotUnavailable);

                _clock.Advance(1.1);
                engine.PollOnce(_clock.Now);
                Assert.True(runtime.SnapshotUnavailable);

                _clock.Advance(1.1);
                engine.PollOnce(_clock.Now);
                Assert.False(runtime.SnapshotUnavailable);
                Assert.DoesNotContain(_issuer.Issued, i => i.sessionId == "s1" || i.sessionId == "s2");
            }
            finally
            {
                engine.Dispose();
            }
        }

        [Fact]
        public void SnapshotProviderProtection_CoversMultipleRooms_AndClearsAllSyncState()
        {
            var first = CreateRoom();
            var second = _rooms.CreateRoom("server-1", "http://emby", "second", "admin-2", new[] { "u3", "u4" }, "u3");
            var provider = new ToggleSnapshotProvider();
            var engine = new SyncEngine(_rooms, provider, _issuer, () => "server-1", () => _clock.Now);
            try
            {
                foreach (var room in new[] { first, second })
                {
                    var runtime = _rooms.GetRuntime(room.Id);
                    runtime.Error = "command error";
                    runtime.Pending["u1"] = new PendingCommand();
                    runtime.WaitingPauseRetries["u1"] = new WaitingPauseRetryState();
                    runtime.Suppressed["u1"] = new SuppressedCommand();
                    runtime.PauseAlign["u1"] = new PauseAlignState();
                    runtime.LastSeekAtUtc["u1"] = _clock.Now;
                    runtime.Previous["u1"] = Snapshot("old", "u1", false, 0);
                    runtime.SyncItemId = "old-item";
                    runtime.State = RoomState.Barrier;
                }
                provider.Throw = true;
                engine.PollOnce(_clock.Now);
                _clock.Advance(2.1);
                var results = engine.PollOnce(_clock.Now);
                Assert.Equal(2, results.Count);
                foreach (var room in new[] { first, second })
                {
                    var runtime = _rooms.GetRuntime(room.Id);
                    Assert.True(runtime.SnapshotUnavailable);
                    Assert.Equal(RoomState.Waiting, runtime.State);
                    Assert.Equal("command error", runtime.Error);
                    Assert.Empty(runtime.Pending);
                    Assert.Empty(runtime.WaitingPauseRetries);
                    Assert.Empty(runtime.Suppressed);
                    Assert.Empty(runtime.PauseAlign);
                    Assert.Empty(runtime.Previous);
                    Assert.Null(runtime.SyncItemId);
                }
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void SnapshotProviderFailure_BackgroundLoopContinuesPolling()
        {
            var rooms = new RoomManager();
            rooms.CreateRoom("server-1", "http://emby", "room", "admin-1", new[] { "u1", "u2" }, "u1");
            var provider = new ThrowingCountingSnapshotProvider();
            var engine = new SyncEngine(rooms, provider, new RecordingIssuer(), () => "server-1", pollIntervalSeconds: 0.02);
            try { engine.Start(); Assert.True(provider.WaitForCount(4, TimeSpan.FromSeconds(2))); }
            finally { engine.Stop(); engine.Dispose(); }
        }

        [Fact]
        public void SnapshotProviderProtection_NewRoomDuringActiveFailureIsAlsoProtected()
        {
            var first = CreateRoom();
            var provider = new ToggleSnapshotProvider { Throw = true };
            var engine = new SyncEngine(_rooms, provider, _issuer, () => "server-1", () => _clock.Now);
            try
            {
                engine.PollOnce(_clock.Now);
                _clock.Advance(2.1);
                engine.PollOnce(_clock.Now);
                var second = _rooms.CreateRoom("server-1", "http://emby", "second", "admin-2", new[] { "u3", "u4" }, "u3");
                var results = engine.PollOnce(_clock.Now);
                Assert.Equal(2, results.Count);
                Assert.True(_rooms.GetRuntime(first.Id).SnapshotUnavailable);
                Assert.True(_rooms.GetRuntime(second.Id).SnapshotUnavailable);
                Assert.All(results, result => Assert.Equal(RoomState.Waiting, result.State));
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void SnapshotProviderRecovery_ShortSuccessThenFailureResetsWindow()
        {
            var room = CreateRoom();
            var provider = new ToggleSnapshotProvider { Throw = true };
            var engine = new SyncEngine(_rooms, provider, _issuer, () => "server-1", () => _clock.Now);
            try
            {
                engine.PollOnce(_clock.Now); _clock.Advance(2.1); engine.PollOnce(_clock.Now);
                provider.Throw = false;
                provider.Snapshots = new List<SessionSnapshot> { Snapshot("fresh-1", "u1", false, 0), Snapshot("fresh-2", "u2", false, 0) };
                _clock.Advance(1); engine.PollOnce(_clock.Now);
                provider.Throw = true; _clock.Advance(0.1); engine.PollOnce(_clock.Now);
                provider.Throw = false; _clock.Advance(1.9); engine.PollOnce(_clock.Now);
                Assert.True(_rooms.GetRuntime(room.Id).SnapshotUnavailable);
                _clock.Advance(2.1); engine.PollOnce(_clock.Now);
                Assert.False(_rooms.GetRuntime(room.Id).SnapshotUnavailable);
            }
            finally { engine.Dispose(); }
        }

        [Fact]
        public void EligibilityDiagnostics_LogOnReasonChangeOnly_AndResumeAfterRecovery()
        {
            var room = CreateRoom();
            var warnings = new List<string>();
            var logManager = CreateLogManager(warnings);
            var engine = CreateEngine(logManager: logManager.Object);

            SetCandidates(Snapshot("session-one", "u1", paused: false, position: 0));
            engine.PollOnce(_clock.Now);
            engine.PollOnce(_clock.Now);
            Assert.Single(warnings);
            Assert.Contains("reason=MissingSnapshot", warnings[0]);
            Assert.Contains("missing=u2", warnings[0]);
            Assert.Contains("reportedSupportsRemoteControl=True", warnings[0]);
            Assert.Contains("effectiveSupportsRemoteControl=True", warnings[0]);
            Assert.Contains("supportedCommandCount=4", warnings[0]);

            SetCandidates(
                Snapshot("session-one", "u1", paused: false, position: 0, itemId: "item-a"),
                Snapshot("session-two", "u2", paused: false, position: 0, itemId: "item-b"));
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, warnings.Count);
            Assert.Contains("reason=EmptyOrDifferentItem", warnings[1]);

            SetCandidates(
                Snapshot("session-one", "u1", paused: false, position: 0),
                Snapshot("session-two", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("session-one", "u1", paused: false, position: 0, itemId: "item-a"),
                Snapshot("session-two", "u2", paused: false, position: 0, itemId: "item-b"));
            engine.PollOnce(_clock.Now);

            Assert.Equal(3, warnings.Count);
            Assert.Contains("reason=EmptyOrDifferentItem", warnings[2]);
            Assert.DoesNotContain("http://emby", string.Join("\n", warnings));
        }

        [Fact]
        public void EligibilityAndMultipleSessionDiagnostics_IncludeReportedEffectiveAndCommandCount()
        {
            CreateRoom();
            var warnings = new List<string>();
            var engine = CreateEngine(logManager: CreateLogManager(warnings).Object);
            var reportedFalseEffectiveTrue = new SessionCapabilityReport(
                true,
                new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek });

            SetCandidates(
                Snapshot("session-long-ABCDEFGHIJK", "u1", paused: false, position: 0,
                    supportsRemoteControl: false,
                    capabilities: reportedFalseEffectiveTrue),
                Snapshot("session-older-XYZ", "u1", paused: false, position: 0,
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)),
                Snapshot("session-two-123456789", "u2", paused: false, position: 0));

            engine.PollOnce(_clock.Now);
            Assert.Contains(warnings, warning => warning.Contains("multiple-session selection"));
            Assert.Contains(warnings, warning => warning.Contains("selected=[u1=sessio...er-XYZ/i1"));
            Assert.Contains(warnings, warning => warning.Contains("eligibilityReason=None"));
            Assert.Contains(warnings, warning => warning.Contains("reportedSupportsRemoteControl=False"));
            Assert.Contains(warnings, warning => warning.Contains("effectiveSupportsRemoteControl=True"));
            Assert.Contains(warnings, warning => warning.Contains("supportedCommandCount=3"));
            Assert.DoesNotContain("session-long-ABCDEFGHIJK", string.Join("\n", warnings));
            Assert.DoesNotContain("http://emby", string.Join("\n", warnings));
        }

        [Fact]
        public void EligibilityDiagnostics_ResetToWaitingDoesNotForgetSameReason()
        {
            var room = CreateRoom();
            var warnings = new List<string>();
            var logManager = CreateLogManager(warnings);
            var engine = CreateEngine(logManager: logManager.Object);
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("session-one", "u1", paused: false, position: 0, itemId: "item-a"),
                Snapshot("session-two", "u2", paused: false, position: 0, itemId: "item-b"));
            engine.PollOnce(_clock.Now);
            engine.PollOnce(_clock.Now);

            Assert.Single(warnings);
            Assert.Contains("reason=EmptyOrDifferentItem", warnings[0]);
            Assert.Equal(RoomState.Waiting, _rooms.GetRuntime(room.Id).State);

            SetCandidates(
                Snapshot("session-one", "u1", paused: false, position: 0),
                Snapshot("session-two", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("session-one", "u1", paused: false, position: 0, itemId: "item-a"),
                Snapshot("session-two", "u2", paused: false, position: 0, itemId: "item-b"));
            engine.PollOnce(_clock.Now);

            Assert.Equal(2, warnings.Count);
            Assert.Contains("reason=EmptyOrDifferentItem", warnings[1]);
        }

        [Fact]
        public void MultipleSessionDiagnostics_AreDeduplicatedAndRearmedAfterRecovery()
        {
            CreateRoom();
            var warnings = new List<string>();
            var engine = CreateEngine(logManager: CreateLogManager(warnings).Object);
            var stale = Snapshot(
                "session-old-ABCDEFGHIJKL", "u1", paused: false, position: 10,
                lastActivityDateUtc: _clock.Now.AddSeconds(-61));
            var fresh = Snapshot("session-new-MNOPQRSTUVWX", "u1", paused: false, position: 20);
            SetCandidates(stale, fresh, Snapshot("session-two-123456789012", "u2", paused: false, position: 20));

            engine.PollOnce(_clock.Now);
            Assert.Single(warnings, warning => warning.Contains("multiple-session selection"));
            Assert.Contains("multiple-session selection", warnings[0]);
            Assert.Contains("disposition=expired", warnings[0]);
            Assert.Contains("disposition=selected", warnings[0]);
            Assert.Contains("session=sessio...GHIJKL", warnings[0]);
            Assert.Contains("session=sessio...STUVWX", warnings[0]);
            Assert.DoesNotContain("session-old-ABCDEFGHIJKL", warnings[0]);

            SetCandidates(
                Snapshot("session-old-ABCDEFGHIJKL", "u1", paused: false, position: 99,
                    lastActivityDateUtc: _clock.Now.AddSeconds(-61)),
                Snapshot("session-new-MNOPQRSTUVWX", "u1", paused: false, position: 30),
                Snapshot("session-two-123456789012", "u2", paused: true, position: 30));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Single(warnings, warning => warning.Contains("multiple-session selection"));

            SetCandidates(
                Snapshot("session-third-ABCDEFGHIJKLMNOP", "u1", paused: false, position: 30),
                Snapshot("session-new-MNOPQRSTUVWX", "u1", paused: false, position: 30),
                Snapshot("session-two-123456789012", "u2", paused: false, position: 30));
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, warnings.Count(warning => warning.Contains("multiple-session selection")));

            SetCandidates(
                Snapshot("session-third-ABCDEFGHIJKLMNOP", "u1", paused: false, position: 30),
                Snapshot("session-two-123456789012", "u2", paused: false, position: 30));
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, warnings.Count(warning => warning.Contains("multiple-session selection")));

            SetCandidates(
                Snapshot("session-third-ABCDEFGHIJKLMNOP", "u1", paused: false, position: 30),
                Snapshot("session-fourth-QRSTUVWXYZABCD", "u1", paused: false, position: 30),
                Snapshot("session-two-123456789012", "u2", paused: false, position: 30));
            engine.PollOnce(_clock.Now);
            Assert.Equal(3, warnings.Count(warning => warning.Contains("multiple-session selection")));
        }

        [Fact]
        public void MultipleSessionDiagnostics_DescribeLaggingCommonFilterAndAmbiguousStages()
        {
            CreateRoom();
            var warnings = new List<string>();
            var engine = CreateEngine(logManager: CreateLogManager(warnings).Object);
            SetCandidates(
                Snapshot("lagging", "u1", paused: false, position: 1, itemId: "item-a",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-20)),
                Snapshot("fresh", "u1", paused: false, position: 2, itemId: "item-b"),
                Snapshot("u2", "u2", paused: false, position: 2, itemId: "item-a"));
            engine.PollOnce(_clock.Now);
            Assert.Contains(warnings, warning => warning.Contains("disposition=lagging"));
            Assert.Contains(warnings, warning => warning.Contains("disposition=selected"));

            warnings.Clear();
            SetCandidates(
                Snapshot("common-a", "u1", paused: false, position: 1, itemId: "item-a"),
                Snapshot("common-b", "u1", paused: false, position: 1, itemId: "item-b"),
                Snapshot("u2", "u2", paused: false, position: 1, itemId: "item-a"));
            engine.PollOnce(_clock.Now);
            Assert.Contains(warnings, warning => warning.Contains("disposition=common-item-filtered"));

            warnings.Clear();
            SetCandidates(
                Snapshot("tie-a", "u1", paused: false, position: 1, itemId: "item-a"),
                Snapshot("tie-b", "u1", paused: false, position: 1, itemId: "item-a"),
                Snapshot("u2", "u2", paused: false, position: 1, itemId: "item-a"));
            engine.PollOnce(_clock.Now);
            Assert.Contains(warnings, warning => warning.Contains("disposition=ambiguous"));
            Assert.Contains(warnings, warning => warning.Contains("u1=-"));

            warnings.Clear();
            SetCandidates(
                Snapshot("ranked-capable-ABCDEFGHI", "u1", paused: false, position: 1, itemId: "item-a"),
                Snapshot("ranked-unknown-MNOPQRST", "u1", paused: false, position: 1, itemId: "item-a",
                    supportsRemoteControl: false),
                Snapshot("u2", "u2", paused: false, position: 1, itemId: "item-a"));
            engine.PollOnce(_clock.Now);
            Assert.Contains(warnings, warning => warning.Contains("disposition=lower-ranked"));
        }

        [Fact]
        public void CommandDiagnostics_DistinguishImmediateFailureFromAcceptedUnacknowledged()
        {
            var room = CreateRoom();
            var warnings = new List<string>();
            var infos = new List<string>();
            var logManager = CreateLogManager(warnings, infos);
            var engine = CreateEngine(logManager: logManager.Object);
            SetCandidates(
                Snapshot("session-one", "u1", paused: false, position: 0),
                Snapshot("session-two", "u2", paused: false, position: 0));

            _issuer.FailuresRemaining = 1;
            _issuer.FailureMessage = "X-Emby-Token=secret&api_key=secret";
            engine.PollOnce(_clock.Now);
            Assert.Contains(warnings, warning => warning.Contains("immediate-issue-failure") &&
                warning.Contains("command=Pause") && warning.Contains("targetUser=u1"));
            Assert.DoesNotContain(warnings, warning => warning.Contains("accepted-but-unacknowledged"));
            Assert.DoesNotContain("X-Emby-Token=secret", string.Join("\n", warnings.Concat(infos)));
            Assert.DoesNotContain("api_key=secret", string.Join("\n", warnings.Concat(infos)));

            warnings.Clear();
            _issuer.FailuresRemaining = 0;
            engine.PollOnce(_clock.Now);
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);
            _clock.Advance(4);
            engine.PollOnce(_clock.Now);
            _clock.Advance(4);
            engine.PollOnce(_clock.Now);

            Assert.Contains(warnings, warning => warning.Contains("accepted-but-unacknowledged") &&
                warning.Contains("command=Pause") && warning.Contains("targetUser=u2") &&
                warning.Contains("paused=") && warning.Contains("position="));
            Assert.DoesNotContain(warnings, warning => warning.Contains("http://emby"));
        }

        [Fact]
        public void PollExceptionDiagnostics_DoNotLogExceptionMessage()
        {
            var room = CreateRoom();
            var warnings = new List<string>();
            var logManager = CreateLogManager(warnings);
            var engine = CreateEngine(logManager: logManager.Object);
            _issuer.ThrowOnIssue = true;
            _issuer.ExceptionMessage = "X-Emby-Token=secret&api_key=secret";
            SetCandidates(
                Snapshot("session-one", "u1", paused: false, position: 0),
                Snapshot("session-two", "u2", paused: false, position: 0));

            engine.PollOnce(_clock.Now);

            Assert.Contains(warnings, warning => warning.Contains("poll failed"));
            Assert.DoesNotContain("X-Emby-Token=secret", string.Join("\n", warnings));
            Assert.DoesNotContain("api_key=secret", string.Join("\n", warnings));
        }

        [Fact]
        public void PollOnce_RoomDeletedAfterRuntimeLookup_DoesNotIssueCommands()
        {
            var timeout = TimeSpan.FromSeconds(10);
            var room = CreateRoom();
            using var provider = new BlockingSnapshotProvider(new[]
            {
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0),
            });
            using var engine = new SyncEngine(
                _rooms,
                provider,
                _issuer,
                () => "server-1",
                () => _clock.Now,
                messageIssuer: _messageIssuer);

            // Neither worker nor the entry handshake needs a free thread-pool
            // worker while the snapshot provider is deliberately blocked.
            IReadOnlyList<RoomPollResult> results = null;
            Exception pollFailure = null;
            Exception deleteFailure = null;
            bool deleted = false;
            var pollThread = new Thread(() =>
            {
                try { results = engine.PollOnce(_clock.Now); }
                catch (Exception ex) { pollFailure = ex; }
            }) { IsBackground = true };
            var deleteThread = new Thread(() =>
            {
                try { deleted = _rooms.DeleteRoom(room.Id); }
                catch (Exception ex) { deleteFailure = ex; }
            }) { IsBackground = true };
            bool deletionStarted = false;
            pollThread.Start();
            try
            {
                Assert.True(provider.Entered.Wait(timeout), "Poll did not enter the snapshot provider.");
                deleteThread.Start();
                deletionStarted = true;
                Assert.True(deleteThread.Join(timeout), "Room deletion blocked while snapshots were being read.");
                if (deleteFailure != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(deleteFailure).Throw();
                Assert.True(deleted);
            }
            finally
            {
                provider.Release.Set();
                bool pollStopped = pollThread.Join(timeout);
                bool deletionStopped = !deletionStarted || deleteThread.Join(timeout);
                Assert.True(pollStopped && deletionStopped,
                    $"Race workers did not finish after releasing snapshots: poll={pollStopped}, deletion={deletionStopped}.");
            }

            if (pollFailure != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(pollFailure).Throw();
            Assert.Empty(results);
            Assert.Empty(_issuer.Issued);
            Assert.Null(_rooms.GetRuntime(room.Id));
        }

        [Fact]
        public void PollOnce_ServerMismatch_MarksRoomUnavailable()
        {
            var room = CreateRoom();
            var engine = CreateEngine(serverId: "other-server");

            var results = engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Unavailable, results.Single().State);
            Assert.Equal("room server is unavailable", results.Single().Error);
        }

        [Fact]
        public void PollOnce_ServerMismatch_ClearsLatePrimaryTransitionCandidate()
        {
            var room = CreateRoom();
            string currentServerId = "server-1";
            var engine = new SyncEngine(
                _rooms, _provider, _issuer, () => currentServerId, () => _clock.Now,
                pollIntervalSeconds: 1.0,
                pauseOtherOnPlaybackStop: true,
                notifyOtherOnPlaybackStop: false,
                notifyOnSyncActions: false,
                messageIssuer: _messageIssuer);
            EnterWatching(engine, room);

            SetCandidates(Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.NotNull(GetInternalProperty(
                _rooms.GetRuntime(room.Id), "PrimaryItemTransitionCandidate"));

            currentServerId = "other-server";
            Assert.Equal(RoomState.Unavailable, engine.PollOnce(_clock.Now).Single().State);
            Assert.Null(GetInternalProperty(
                _rooms.GetRuntime(room.Id), "PrimaryItemTransitionCandidate"));
        }

        [Fact]
        public void PollOnce_ServerMismatch_ClearsTransientRuntimeStates()
        {
            var room = CreateRoom();
            string currentServerId = "server-1";
            var engine = new SyncEngine(
                _rooms, _provider, _issuer, () => currentServerId, () => _clock.Now,
                pollIntervalSeconds: 1.0,
                pauseOtherOnPlaybackStop: true,
                notifyOtherOnPlaybackStop: false,
                notifyOnSyncActions: false,
                messageIssuer: _messageIssuer);
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);

            // Populate transient states across public collections and real Recovery entry.
            runtime.Suppressed["u1"] = new SuppressedCommand { SessionId = "s1", ItemId = "i1", Command = RemoteCommands.Pause, UntilUtc = _clock.Now.AddSeconds(3) };
            runtime.PauseAlign["u2"] = new PauseAlignState { AnchorUserId = "u1", SessionId = "s2", ItemId = "i1", CreatedAtUtc = _clock.Now };
            runtime.WaitingPauseRetries["u2"] = new WaitingPauseRetryState { SessionId = "s2", ItemId = "i1", Attempts = 2 };
            runtime.MissingSessionSinceUtc = _clock.Now;
            SetCandidates(Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);
            Assert.NotNull(runtime.Recovery);

            currentServerId = "other-server";
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Unavailable, result.State);
            Assert.Empty(runtime.Previous);
            Assert.Empty(runtime.Suppressed);
            Assert.Empty(runtime.PauseAlign);
            Assert.Empty(runtime.WaitingPauseRetries);
            Assert.Null(runtime.MissingSessionSinceUtc);
            Assert.Null(runtime.SyncItemId);
            Assert.Null(runtime.CurrentDriftSeconds);
            Assert.Null(runtime.Recovery);
            Assert.Null(GetInternalProperty(runtime, "ParticipantResyncRequestedUserId"));
            Assert.Null(GetInternalProperty(runtime, "StopStartSequence"));
            Assert.Null(GetInternalProperty(runtime, "RemoteControlRecoveryStartedAtUtc"));
        }

        [Fact]
        public void BarrierPause_MissingPositionExceedingReadyTimeout_SchedulesRetryInsteadOfHanging()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            var primary = Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond);
            var followerWithoutPosition = Snapshot("s2", "u2", paused: false, position: 0);
            typeof(SessionSnapshot).GetProperty("HasPosition", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(followerWithoutPosition, false);

            SetCandidates(primary, followerWithoutPosition);
            Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(_issuer.Issued);

            // Still waiting gracefully at 6s so slow loaders are not disrupted.
            _clock.Advance(6);
            Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(_issuer.Issued);

            // Exceeding the dedicated 15s readiness timeout exits Barrier safely to Waiting retry.
            _clock.Advance(SyncConstants.BarrierPositionReadyTimeoutSeconds - 6 + 0.1);
            var timedOut = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Waiting, timedOut.State);
            Assert.NotNull(runtime.BarrierRetryAtUtc);
            Assert.Equal("barrier waiting for playback position timed out", runtime.Error);
        }

        [Fact]
        public void Barrier_ProgressesPauseSeekRestoreToWatching()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));

            // t0: pair eligible -> barrier starts, pause issued to both.
            var r1 = engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Barrier, r1.Single().State);
            Assert.Equal(2, _issuer.Issued.Count);
            Assert.All(_issuer.Issued, i => Assert.Equal(RemoteCommands.Pause, i.command));

            // t1: both paused -> acknowledgement advances directly to sending Seek.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(3, _issuer.Issued.Count);
            var seek = _issuer.Issued.Last();
            Assert.Equal(RemoteCommands.Seek, seek.command);
            Assert.Equal("u2", seek.userId);
            Assert.Equal(50 * SessionSnapshot.TicksPerSecond, seek.positionTicks);

            // t2: secondary at target -> acknowledgement immediately sends Restore.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(5, _issuer.Issued.Count);
            Assert.All(_issuer.Issued.Skip(3), issue => Assert.Equal(RemoteCommands.Unpause, issue.command));

            // t3: new resumed snapshots confirm Restore and enter Watching.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.Null(_rooms.GetRuntime(room.Id).Barrier);
        }

        [Fact]
        public void Barrier_ReanchorsPrimaryAfterPauseAcknowledgement()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));

            engine.PollOnce(_clock.Now);

            // The primary advances while the pause commands are being applied.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 53 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var seek = _issuer.Issued.Last();
            Assert.Equal(RemoteCommands.Seek, seek.command);
            Assert.Equal("u2", seek.userId);
            Assert.Equal(53 * SessionSnapshot.TicksPerSecond, seek.positionTicks);
        }

        [Fact]
        public void Barrier_EntersWatchingAfterRestore_WithoutSecondSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 53 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 53 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 53 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            // Both restore commands are acknowledged, but the secondary starts a
            // little behind because restore commands are delivered independently.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 53 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 49 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.Equal(5, _issuer.Issued.Count);
            Assert.Equal(1, _issuer.Issued.Count(i => i.command == RemoteCommands.Seek));
        }

        [Fact]
        public void PendingSeek_DifferentItem_DropsWithoutRetry()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 0));

            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.True(runtime.Pending.TryGetValue("u2", out var pending));
            Assert.Equal(RemoteCommands.Seek, pending.Command);
            Assert.Equal("s2", pending.SessionId);
            Assert.Equal("i1", pending.ItemId);
            _issuer.Issued.Clear();

            // Both users changed items before the old seek timed out. The
            // safety pause for a mismatched pair is allowed, but the old seek
            // must not be retried against the new item.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i2"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i3"));
            _clock.Advance(3);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Contains("不同视频", result.Error);
            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
            Assert.DoesNotContain(runtime.Pending.Values, pending => pending.Command == RemoteCommands.Seek);
            Assert.Null(runtime.Barrier);
        }

        [Fact]
        public void PendingAndSuppressed_CaptureSessionAndItemIdentity()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));

            engine.PollOnce(_clock.Now);
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal("s1", runtime.Pending["u1"].SessionId);
            Assert.Equal("i1", runtime.Pending["u1"].ItemId);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 0),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal("s1", runtime.Suppressed["u1"].SessionId);
            Assert.Equal("i1", runtime.Suppressed["u1"].ItemId);
        }

        [Fact]
        public void Barrier_ImmediateIssueFailure_SchedulesRetryBeforeAdvancingStage()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            _issuer.FailuresRemaining = 1;
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));

            var failed = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Waiting, failed.State);
            Assert.NotNull(failed.Error);
            Assert.NotNull(runtime.BarrierRetryAtUtc);
            Assert.Null(runtime.Barrier);

            int issuedBeforeRetry = _issuer.Issued.Count;
            _clock.Advance(SyncConstants.AutomaticBarrierRetryDelaySeconds - 0.1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(issuedBeforeRetry, _issuer.Issued.Count);

            _clock.Advance(0.1);
            var retried = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Barrier, retried.State);
            Assert.True(runtime.Barrier.PauseSent);
            Assert.All(runtime.Pending.Values, pending => Assert.Equal(0, pending.Retries));
            Assert.Contains(_issuer.Issued, i =>
                i.userId == "u1" && i.sessionId == "s1" && i.itemId == "i1");
        }

        [Fact]
        public void SeekFailure_PreservesBarrier_FreezesAndRetriesOriginalTarget()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: true);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            var originalBarrier = runtime.Barrier;
            Assert.Equal(RemoteCommands.Seek, runtime.Pending["u2"].Command);

            _clock.Advance(SyncConstants.PendingTimeoutSeconds + 0.1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(SyncConstants.PendingTimeoutSeconds + SyncConstants.PendingRetryGraceSeconds + 1.1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Same(originalBarrier, runtime.Barrier);
            Assert.Equal(50 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);
            Assert.NotNull(runtime.Barrier.SeekRetryAtUtc);
            var issuedBeforeCooldown = _issuer.Issued.Count;

            // The anchor resumes and moves during cooldown. It is paused again,
            // but the failed seek target remains the original locked position.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(issuedBeforeCooldown + 1, _issuer.Issued.Count);
            Assert.Equal(RemoteCommands.Pause, _issuer.Issued.Last().command);
            Assert.Equal("u1", _issuer.Issued.Last().userId);
            Assert.Equal(50 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);

            _clock.Advance(SyncConstants.AutomaticBarrierRetryDelaySeconds - 1.1);
            engine.PollOnce(_clock.Now);
            Assert.DoesNotContain(_issuer.Issued.Skip(issuedBeforeCooldown + 1), i => i.command == RemoteCommands.Seek);
            Assert.Empty(_messageIssuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 0));
            _clock.Advance(0.1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(issuedBeforeCooldown + 2, _issuer.Issued.Count);
            Assert.Equal(RemoteCommands.Pause, _issuer.Issued.Last().command);
            Assert.Equal("u2", _issuer.Issued.Last().userId);
            Assert.Empty(_messageIssuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            var retrySeek = _issuer.Issued.Last(i => i.command == RemoteCommands.Seek);
            Assert.Equal(50 * SessionSnapshot.TicksPerSecond, retrySeek.positionTicks);
            Assert.Equal(2, _messageIssuer.Issued.Count);
            Assert.Equal(new[] { "u1", "u2" }, _messageIssuer.Issued.Select(message => message.userId).OrderBy(userId => userId));

            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _messageIssuer.Issued.Count);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _issuer.Issued.Count(i => i.command == RemoteCommands.Unpause));

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 60 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, runtime.State);
        }

        [Fact]
        public void SeekTimeout_LateAlignmentAndRestore_ClearsCurrentErrorButKeepsDiagnostics()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            const long target = 80 * SessionSnapshot.TicksPerSecond;
            const long followerStart = 51 * SessionSnapshot.TicksPerSecond;

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: target),
                Snapshot("s2", "u2", paused: false, position: followerStart));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: target),
                Snapshot("s2", "u2", paused: true, position: followerStart));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RemoteCommands.Seek, runtime.Pending["u2"].Command);

            _clock.Advance(SyncConstants.PendingTimeoutSeconds + 0.1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(SyncConstants.PendingTimeoutSeconds + SyncConstants.PendingRetryGraceSeconds + 1.1);
            var timedOut = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Barrier, timedOut.State);
            Assert.Equal(BarrierStage.Seek, runtime.Barrier.Stage);
            Assert.Equal("playback command was not acknowledged", timedOut.Error);
            Assert.NotNull(runtime.Barrier.SeekRetryAtUtc);
            Assert.Empty(runtime.Pending);
            Assert.Equal(2, _issuer.Issued.Count(command => command.command == RemoteCommands.Seek));

            // A late snapshot reaches the original target before another seek is due.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: target),
                Snapshot("s2", "u2", paused: true, position: target));
            _clock.Advance(1);
            var restoring = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Barrier, restoring.State);
            Assert.Equal(BarrierStage.Restore, runtime.Barrier.Stage);
            Assert.Equal(timedOut.Error, restoring.Error);
            Assert.Equal(2, runtime.Pending.Count);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: target),
                Snapshot("s2", "u2", paused: true, position: target));
            _clock.Advance(0.5);
            var partlyRestored = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Barrier, partlyRestored.State);
            Assert.Equal(timedOut.Error, partlyRestored.Error);
            Assert.Single(runtime.Pending);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: target),
                Snapshot("s2", "u2", paused: false, position: target));
            _clock.Advance(0.5);
            var recovered = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, recovered.State);
            Assert.Null(recovered.Error);
            Assert.Empty(runtime.Pending);
            Assert.Equal(2, _issuer.Issued.Count(command => command.command == RemoteCommands.Seek));
            var diagnostics = SyncDiagnostics.Build(room, runtime, "server-1", "test", "watching", _clock.Now);
            Assert.Null(diagnostics.LastError);
            var failedSeek = Assert.Single(diagnostics.Events, entry =>
                entry.Type == "command_failed" && entry.Command == RemoteCommands.Seek);
            Assert.Contains(diagnostics.Events, entry =>
                entry.Type == "entered_watching" && entry.AtUtc > failedSeek.AtUtc);
        }

        [Fact]
        public void SeekImmediateIssueFailure_PreservesBarrierUntilCooldownRetry()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _issuer.FailuresRemaining = 1;
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal(50 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);
            Assert.NotNull(runtime.Barrier.SeekRetryAtUtc);
            Assert.False(runtime.Pending.ContainsKey("u2"));
        }

        [Fact]
        public void BarrierSeek_AnchorJumpDuringRetry_RebuildsInsteadOfRestoringOldTarget()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 0),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _issuer.FailuresRemaining = 1;
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Seek fails and enters cooldown

            int issuedBeforeJump = _issuer.Issued.Count;
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1729 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal(BarrierStage.Seek, runtime.Barrier.Stage);
            Assert.Equal(1729 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);
            Assert.Contains(
                _issuer.Issued.Skip(issuedBeforeJump),
                issued => issued.userId == "u2" &&
                          issued.command == RemoteCommands.Seek &&
                          issued.positionTicks == 1729 * SessionSnapshot.TicksPerSecond);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);

            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);
            Assert.Contains(_issuer.Issued, issued => issued.command == RemoteCommands.Pause);
        }

        [Fact]
        public void BarrierSeek_AnchorUnpauseJump_PauseAcknowledgementPromotesCandidate()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 0),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // enter Seek

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 1729 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // record candidate and issue Pause

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(0, runtime.Barrier.PrimaryPositionTicks);
            Assert.Equal(
                1729 * SessionSnapshot.TicksPerSecond,
                runtime.Barrier.AnchorPositionCandidateTicks);
            Assert.Contains(_issuer.Issued, issued =>
                issued.userId == "u1" && issued.command == RemoteCommands.Pause);

            int issuedBeforePromotion = _issuer.Issued.Count;
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1729 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal(BarrierStage.Seek, runtime.Barrier.Stage);
            Assert.Equal(1729 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);
            Assert.Null(runtime.Barrier.AnchorPositionCandidateTicks);
            Assert.Contains(
                _issuer.Issued.Skip(issuedBeforePromotion),
                issued => issued.userId == "u2" &&
                          issued.command == RemoteCommands.Seek &&
                          issued.positionTicks == 1729 * SessionSnapshot.TicksPerSecond);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1729 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 1729 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Seek acknowledges; Restore issues Unpause
            Assert.Contains(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 1729 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 1729 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, runtime.State);
            Assert.Null(runtime.Barrier);
        }

        [Fact]
        public void BarrierSeek_AnchorCandidateUpdatesWhileStillPlaying()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 0),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // enter Seek

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 1729 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // create candidate and issue Pause

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 1732 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // update candidate before Pause acknowledgement

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(1732 * SessionSnapshot.TicksPerSecond, runtime.Barrier.AnchorPositionCandidateTicks);

            int issuedBeforePromotion = _issuer.Issued.Count;
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1732 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(BarrierStage.Seek, runtime.Barrier.Stage);
            Assert.Equal(1732 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);
            Assert.Contains(
                _issuer.Issued.Skip(issuedBeforePromotion),
                issued => issued.userId == "u2" &&
                          issued.command == RemoteCommands.Seek &&
                          issued.positionTicks == 1732 * SessionSnapshot.TicksPerSecond);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);
        }

        [Fact]
        public void BarrierSeek_PausedAnchorSeek_PreservesPausedIntentAfterRebuild()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 0),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // enter Seek

            int issuedBeforeRebuild = _issuer.Issued.Count;
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1729 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // rebuild from paused anchor seek and advance into Seek

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(BarrierStage.Seek, runtime.Barrier.Stage);
            Assert.True(runtime.Barrier.PrimaryPaused);
            Assert.Equal(1729 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);
            Assert.Contains(
                _issuer.Issued.Skip(issuedBeforeRebuild),
                issued => issued.userId == "u2" &&
                          issued.command == RemoteCommands.Seek &&
                          issued.positionTicks == 1729 * SessionSnapshot.TicksPerSecond);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1729 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 1729 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Seek acknowledgement enters Restore and completes Watching
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);
            Assert.Equal(RoomState.Watching, runtime.State);
        }

        [Fact]
        public void BarrierSeek_AnchorPauseLandingSmallMovement_KeepsOriginalTarget()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 0),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // enter Seek

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 1 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Pause is issued for the small movement

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Pause lands; original target remains locked

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal(BarrierStage.Seek, runtime.Barrier.Stage);
            Assert.Equal(0, runtime.Barrier.PrimaryPositionTicks);
            Assert.Null(runtime.Barrier.AnchorPositionCandidateTicks);
            Assert.Contains(_issuer.Issued, issued =>
                issued.command == RemoteCommands.Seek &&
                issued.positionTicks == 0);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);
        }

        [Fact]
        public void BarrierSeek_SmallPausedAnchorAdvance_KeepsOriginalTarget()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 0),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _issuer.FailuresRemaining = 1;
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // fail the original target Seek

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // small anchor movement is not a re-anchor

            _clock.Advance(SyncConstants.AutomaticBarrierRetryDelaySeconds - 1);
            engine.PollOnce(_clock.Now);
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(0, runtime.Barrier.PrimaryPositionTicks);

            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(0, _issuer.Issued.Last(issued => issued.command == RemoteCommands.Seek).positionTicks);
            Assert.Equal(0, runtime.Barrier.PrimaryPositionTicks);
        }

        [Fact]
        public void BarrierSeek_RestoreRequiresAnchorAndFollowerWithinTolerance()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // enter Seek
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // issue Seek

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 53 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal(BarrierStage.Seek, runtime.Barrier.Stage);
            Assert.Equal(50 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);
        }

        [Fact]
        public void BarrierSeek_IdentityChangeResetsInsteadOfReusingAnchor()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 0),
                Snapshot("s2", "u2", paused: true, position: 10 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // enter Seek
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // issue Seek

            _issuer.Issued.Clear();
            SetCandidates(
                Snapshot("s1-reconnected", "u1", paused: true, position: 1729 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, result.State);
            Assert.Equal("s1-reconnected", runtime.Barrier.SessionIds["u1"]);
            Assert.False(runtime.Pending.ContainsKey("u1")); // already paused: no redundant Pause
            Assert.Equal(RemoteCommands.Seek, runtime.Pending["u2"].Command);
            Assert.Equal(1729 * SessionSnapshot.TicksPerSecond, runtime.Pending["u2"].PositionTicks);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);
        }

        [Fact]
        public void BarrierSeek_MixedSeekAndPauseFailure_UsesFullBarrierRetry()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now); // initial barrier pause commands

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // pause acknowledgement enters Seek
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Seek is pending for u2

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(BarrierStage.Seek, runtime.Barrier.Stage);
            Assert.Equal(RemoteCommands.Seek, runtime.Pending["u2"].Command);

            // Reproduce a same-round Seek + Pause failure. The Pause is the
            // hold request issued while the anchor resumes during Barrier Seek.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            DateTimeOffset expiredAt = _clock.Now.AddSeconds(
                -(SyncConstants.PendingTimeoutSeconds + 1));
            runtime.Pending["u2"].IssuedAtUtc = expiredAt;
            runtime.Pending["u1"] = new PendingCommand
            {
                UserId = "u1",
                SessionId = "s1",
                ItemId = "i1",
                Command = RemoteCommands.Pause,
                IssuedAtUtc = expiredAt,
            };
            _issuer.FailuresRemaining = 2;

            _clock.Advance(1);
            var failed = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, failed.State);
            Assert.Equal("playback command was not acknowledged", failed.Error);
            Assert.Null(runtime.Barrier);
            Assert.NotNull(runtime.BarrierRetryAtUtc);
        }

        [Fact]
        public void BarrierSeek_ImmediateFailures_StopAtSharedRetryBudget()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: true);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _issuer.FailuresRemaining = 1000;
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // first immediate Seek failure

            var runtime = _rooms.GetRuntime(room.Id);
            int seekCountAtFailure = _issuer.Issued.Count(i => i.command == RemoteCommands.Seek);
            int messageCountAtFailure = _messageIssuer.Issued.Count;
            for (int attempt = 0; attempt < 20 && runtime.State == RoomState.Barrier; attempt++)
            {
                _clock.Advance(SyncConstants.AutomaticBarrierRetryDelaySeconds);
                engine.PollOnce(_clock.Now);
                WaitForNotifications(engine);
            }

            Assert.Equal(RoomState.Waiting, runtime.State);
            Assert.Contains("seek", runtime.Error.ToLowerInvariant());
            Assert.Contains("budget", runtime.Error.ToLowerInvariant());
            Assert.Equal(seekCountAtFailure + 4, _issuer.Issued.Count(i => i.command == RemoteCommands.Seek));

            _clock.Advance(100);
            engine.PollOnce(_clock.Now);
            Assert.Equal(seekCountAtFailure + 4, _issuer.Issued.Count(i => i.command == RemoteCommands.Seek));
            Assert.Equal(messageCountAtFailure + 2, _messageIssuer.Issued.Count);
        }

        [Fact]
        public void BarrierSeek_UnconfirmedAttempts_StopAtSharedRetryBudget()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // enter Seek
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // initial Seek remains unconfirmed

            var runtime = _rooms.GetRuntime(room.Id);
            for (int attempt = 0; attempt < 40 && runtime.State == RoomState.Barrier; attempt++)
            {
                _clock.Advance(1);
                engine.PollOnce(_clock.Now);
            }

            Assert.Equal(RoomState.Waiting, runtime.State);
            Assert.Contains("seek", runtime.Error.ToLowerInvariant());
            Assert.Contains("budget", runtime.Error.ToLowerInvariant());
            int seekCountAtFailure = _issuer.Issued.Count(i => i.command == RemoteCommands.Seek);
            int messageCountAtFailure = _messageIssuer.Issued.Count;

            _clock.Advance(100);
            engine.PollOnce(_clock.Now);
            Assert.Equal(seekCountAtFailure, _issuer.Issued.Count(i => i.command == RemoteCommands.Seek));
            Assert.Equal(messageCountAtFailure, _messageIssuer.Issued.Count);
        }

        [Fact]
        public void SoloPlayer_IsNeverPausedWhileWaitingForSecond()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(Snapshot("s1", "u1", paused: false, position: 0));

            engine.PollOnce(_clock.Now);

            Assert.Empty(_issuer.Issued);
            Assert.Equal(RoomState.Waiting, _rooms.GetRuntime(room.Id).State);
        }

        [Fact]
        public void DifferentItems_DoNotSeek_AndPauseActiveSessions()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "i1"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i2"));

            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Contains("不同视频", result.Error);
            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
            Assert.Equal(2, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));
        }

        [Fact]
        public void DifferentItems_WaitingPauseAcknowledgementUsesEachParticipantIdentity()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "i1"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i2"));

            engine.PollOnce(_clock.Now);
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(2, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));
            Assert.Equal(2, runtime.Pending.Count);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 0, itemId: "i1"),
                Snapshot("s2", "u2", paused: true, position: 0, itemId: "i2"));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Empty(runtime.Pending);
            Assert.Equal(1, runtime.WaitingPauseRetries["u1"].Attempts);
            Assert.Equal(1, runtime.WaitingPauseRetries["u2"].Attempts);
            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
        }

        [Fact]
        public void DifferentItems_WaitingPauseAfterAcknowledgement_IsBoundedAcrossUnpauses()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "i1"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i2"));

            engine.PollOnce(_clock.Now);
            var runtime = _rooms.GetRuntime(room.Id);

            for (var attempt = 1; attempt < SyncConstants.MaxWaitingPauseAttempts; attempt++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: true, position: 0, itemId: "i1"),
                    Snapshot("s2", "u2", paused: true, position: 0, itemId: "i2"));
                _clock.Advance(1);
                engine.PollOnce(_clock.Now);

                SetCandidates(
                    Snapshot("s1", "u1", paused: false, position: 0, itemId: "i1"),
                    Snapshot("s2", "u2", paused: false, position: 0, itemId: "i2"));
                _clock.Advance(SyncConstants.WaitingPauseRetryDelaySeconds);
                engine.PollOnce(_clock.Now);
            }

            Assert.Equal(
                2 * SyncConstants.MaxWaitingPauseAttempts,
                _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));
            Assert.All(runtime.WaitingPauseRetries.Values, retry =>
                Assert.True(retry.Exhausted));
            Assert.Equal("waiting pause retry limit reached", runtime.Error);

            _clock.Advance(100);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "i1",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i2",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)));
            engine.PollOnce(_clock.Now);
            Assert.Equal(
                2 * SyncConstants.MaxWaitingPauseAttempts,
                _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));

            SetCandidates(
                Snapshot("s1-reconnected", "u1", paused: false, position: 0, itemId: "i1",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i2",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)));
            _clock.Advance(0.1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(
                2 * SyncConstants.MaxWaitingPauseAttempts + 1,
                _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));
            Assert.False(runtime.WaitingPauseRetries["u1"].Exhausted);
            Assert.True(runtime.WaitingPauseRetries["u2"].Exhausted);
            Assert.Equal(1, runtime.WaitingPauseRetries["u1"].Attempts);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void WaitingPauseRetryLimit_SameItemIneligibilityRemainsBounded(bool immediateFailure)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            _issuer.FailuresRemaining = immediateFailure ? 1000 : 0;
            var capabilities = new SessionCapabilityReport(true, new[] { "Pause", "Unpause", "Seek" });
            var runtime = _rooms.GetRuntime(room.Id);
            for (int poll = 0; poll < 20; poll++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", false, 0, playbackRate: 1.5,
                        capabilities: capabilities, lastActivityDateUtc: _clock.Now),
                    Snapshot("s2", "u2", false, 0, playbackRate: 1.5,
                        capabilities: capabilities, lastActivityDateUtc: _clock.Now));
                engine.PollOnce(_clock.Now);
                // Repeated polls of the same snapshot must not renew the budget.
                engine.PollOnce(_clock.Now);
                _clock.Advance(SyncConstants.PendingTimeoutSeconds + SyncConstants.WaitingPauseRetryDelaySeconds + 1);
            }
            Assert.Equal(2 * SyncConstants.MaxWaitingPauseAttempts, _issuer.Issued.Count);
            Assert.All(runtime.WaitingPauseRetries.Values, retry => Assert.True(retry.Exhausted));
            Assert.Equal("waiting pause retry limit reached", runtime.Error);
            Assert.Empty(runtime.Pending);

            // Late pause confirmation does not restore the required playback rate.
            SetCandidates(
                Snapshot("s1", "u1", true, 0, playbackRate: 1.5,
                    capabilities: capabilities, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", true, 0, playbackRate: 1.5,
                    capabilities: capabilities, lastActivityDateUtc: _clock.Now));
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Waiting, runtime.State);
            Assert.Equal("waiting pause retry limit reached", runtime.Error);
            Assert.Equal(2 * SyncConstants.MaxWaitingPauseAttempts, _issuer.Issued.Count);

            // Actual eligibility recovery may start synchronization again.
            _issuer.FailuresRemaining = 0;
            SetCandidates(
                Snapshot("s1", "u1", false, 0, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", false, 0, lastActivityDateUtc: _clock.Now));
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Null(runtime.Error);
            Assert.Empty(runtime.WaitingPauseRetries);
            SetCandidates(
                Snapshot("s1", "u1", true, 0, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", true, 0, lastActivityDateUtc: _clock.Now));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("s1", "u1", false, 0, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", false, 0, lastActivityDateUtc: _clock.Now));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, runtime.State);
        }

        [Theory]
        [InlineData("session", true)]
        [InlineData("session", false)]
        [InlineData("item", true)]
        [InlineData("item", false)]
        [InlineData("capability", true)]
        [InlineData("capability", false)]
        public void WaitingPauseRetryLimit_OnlyChangedTargetGetsNewBudget(string change, bool immediateFailure)
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            _issuer.FailuresRemaining = immediateFailure ? 1000 : 0;
            var capabilities = new SessionCapabilityReport(true, new[] { "Pause", "Unpause", "Seek" });
            for (int attempt = 0; attempt < SyncConstants.MaxWaitingPauseAttempts; attempt++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", false, 0, playbackRate: 1.5,
                        capabilities: capabilities, lastActivityDateUtc: _clock.Now),
                    Snapshot("s2", "u2", false, 0, playbackRate: 1.5,
                        capabilities: capabilities, lastActivityDateUtc: _clock.Now));
                engine.PollOnce(_clock.Now);
                _clock.Advance(SyncConstants.PendingTimeoutSeconds + SyncConstants.WaitingPauseRetryDelaySeconds + 1);
            }
            int count = _issuer.Issued.Count;
            SetCandidates(
                Snapshot(change == "session" ? "s1-new" : "s1", "u1", false, 0,
                    itemId: change == "item" ? "i2" : "i1", playbackRate: 1.5,
                    capabilities: change == "capability"
                        ? new SessionCapabilityReport(true, new[] { "Pause", "Unpause", "Seek", "DisplayMessage" })
                        : capabilities, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", false, 0, playbackRate: 1.5,
                    capabilities: capabilities, lastActivityDateUtc: _clock.Now));
            engine.PollOnce(_clock.Now);
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(count + 1, _issuer.Issued.Count);
            Assert.Equal(1, runtime.WaitingPauseRetries["u1"].Attempts);
            Assert.True(runtime.WaitingPauseRetries["u2"].Exhausted);
            Assert.Equal("waiting pause retry limit reached", runtime.Error);
        }
        [Fact]
        public void WaitingPauseRetryLimit_SameItemRecoveryStartsNewBarrier()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            _issuer.FailuresRemaining = 1000;
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "i1"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i2"));

            engine.PollOnce(_clock.Now);
            _clock.Advance(SyncConstants.WaitingPauseRetryDelaySeconds);
            engine.PollOnce(_clock.Now);
            _clock.Advance(SyncConstants.WaitingPauseRetryDelaySeconds);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal("waiting pause retry limit reached", runtime.Error);
            Assert.All(runtime.WaitingPauseRetries.Values, retry =>
                Assert.True(retry.Exhausted));

            _issuer.FailuresRemaining = 0;
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "i1",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i1",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)));
            _clock.Advance(0.1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Barrier, result.State);
            Assert.Null(result.Error);
            Assert.NotNull(runtime.Barrier);
            Assert.Equal("i1", runtime.Barrier.ItemId);
            Assert.Empty(runtime.WaitingPauseRetries);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Seek);
        }

        [Fact]
        public void ParticipantLeavingBeforePlaybackStarts_DoesNotStickStoppedError()
        {
            var room = CreateRoom();
            var engine = CreateEngine();

            // Both participants only opened the item. The coordinator has
            // started the barrier, but neither side has produced playback.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Barrier, _rooms.GetRuntime(room.Id).State);

            // The secondary closes before playback starts. SessionSelector
            // omits the stopped session, so the barrier should simply reset.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0, stopped: true));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Null(result.Error);
            Assert.Null(_rooms.GetRuntime(room.Id).Barrier);

            // Both reopen later at different positions. A fresh barrier must
            // start automatically without pressing the manual resync action.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Barrier, result.State);
            Assert.Null(result.Error);
        }

        [Fact]
        public void PrimaryPositionResetToZero_IsNotTreatedAsStop()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, result.State);
            Assert.DoesNotContain("播放已停止", result.Error ?? string.Empty);
            Assert.NotNull(runtime.Barrier);

            // Re-opening the same item near the same position starts a new barrier;
            // the old watching snapshot is never reused.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            _clock.Advance(1);
            result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Barrier, result.State);
            Assert.Contains(_issuer.Issued, i => i.command == RemoteCommands.Pause);
        }

        [Fact]
        public void StoppedParticipant_PausesOnlyTheOnlineParticipant()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, stopped: true),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Empty(_issuer.Issued);

            _clock.Advance(1);
            result = engine.PollOnce(_clock.Now).Single();
            _clock.Advance(1);
            result = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Contains(_issuer.Issued, i =>
                i.userId == "u2" && i.command == RemoteCommands.Pause);
            Assert.DoesNotContain(_issuer.Issued, i =>
                i.userId == "u1" && i.command == RemoteCommands.Pause);
        }

        [Fact]
        public void StoppedParticipant_NotifiesOnlyTheOnlineParticipant_WhenEnabled()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, stopped: true),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var message = Assert.Single(_messageIssuer.Issued);
            Assert.Equal("u2", message.userId);
            Assert.Contains("对方已停止播放", message.text);
            Assert.Equal(3000, message.timeoutMs);
        }

        [Fact]
        public void SupportedDisplayMessage_IsForwardedToRemoteSession()
        {
            var manager = new Mock<ISessionManager>();
            manager.Setup(m => m.SendMessageCommand(
                    It.IsAny<string>(),
                    "s2",
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(manager.Object);
            var issuer = new SessionBridgeCommandIssuer(bridge);
            var snapshot = new SessionSnapshot(
                "s2", "u2", "i1", "m1", 10 * SessionSnapshot.TicksPerSecond,
                100 * SessionSnapshot.TicksPerSecond, false, 1.0, stopped: false,
                supportsRemoteControl: true,
                new SessionCapabilityReport(true, new[] { RemoteCommands.DisplayMessage }),
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

            var ok = issuer.TryIssueMessage(
                "room-1", "admin-1", "u2", snapshot,
                "一起观看", "对方已停止播放，请重新打开视频", 3000,
                DateTimeOffset.UtcNow, out var error);

            Assert.True(ok);
            Assert.Null(error);
            manager.Verify(m => m.SendMessageCommand(
                It.IsAny<string>(),
                "s2",
                It.Is<MessageCommand>(c =>
                    c.Header == "一起观看" &&
                    c.Text == "对方已停止播放，请重新打开视频" &&
                    c.TimeoutMs == 3000),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public void StoppedParticipant_NotifiesOnlyOnceUntilPlaybackResumes()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, stopped: true),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Single(_messageIssuer.Issued);
        }

        [Fact]
        public void TransientStoppedSnapshot_RecoversBeforeDebounceWithoutSideEffects()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, stopped: true),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Empty(_issuer.Issued);
            Assert.Empty(_messageIssuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Null(result.Error);
            Assert.Empty(_issuer.Issued);
            Assert.Empty(_messageIssuer.Issued);
        }

        [Fact]
        public void TransientRecovery_DifferentSessionFallsBackToWaiting()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _messageIssuer.Issued.Clear();

            // The participant u2 session disappears and enters the explicit
            // transient recovery state without sending a command.
            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Recovering, result.State);
            Assert.NotNull(runtime.Recovery);
            Assert.Equal("s2", runtime.Recovery.ExpectedSessionId);
            Assert.Equal("i1", runtime.Recovery.ExpectedItemId);
            Assert.Null(runtime.MissingSessionSinceUtc);
            Assert.Empty(_issuer.Issued);

            // A different session is never accepted as recovery, even when it
            // reports the same item.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2-new", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false));
            _clock.Advance(0.5);
            result = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Null(runtime.Recovery);
            Assert.Contains(_issuer.Issued, issued =>
                issued.userId == "u1" && issued.command == RemoteCommands.Pause);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.PlayItem);
        }

        [Fact]
        public void TransientRecovery_DifferentControllableSessionFallsBackToWaiting()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _messageIssuer.Issued.Clear();

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Recovering, result.State);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2-reconnected", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(0.5);
            result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Null(runtime.Recovery);
            Assert.Contains(_issuer.Issued, issued => issued.command == RemoteCommands.Pause);
            Assert.Empty(_messageIssuer.Issued);
        }

        [Fact]
        public void TransientRecovery_SameIdentityStartsBarrier()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _messageIssuer.Issued.Clear();

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Recovering, result.State);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(0.5);
            result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Barrier, result.State);
            Assert.Null(runtime.Recovery);
            Assert.Null(result.Error);
            Assert.Contains(_issuer.Issued, issued => issued.command == RemoteCommands.Pause);
            Assert.Empty(_messageIssuer.Issued);
        }

        [Fact]
        public void TransientRecovery_SameSessionDifferentItemFallsBackToWaiting()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Null(_rooms.GetRuntime(room.Id).Recovery);
            Assert.DoesNotContain(_issuer.Issued, issue => issue.command == RemoteCommands.PlayItem);
        }

        [Fact]
        public void BetaPrimaryStopGraceKeepsWatchingAfterOriginalSessionReturns()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Empty(_issuer.Issued);
        }

        [Fact]
        public void BetaPrimaryStopGraceKeepsWatchingAfterBothSessionsReturn()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates();
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Null(runtime.Recovery);
            Assert.NotNull(runtime.MissingSessionSinceUtc);
            Assert.Empty(_issuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Null(runtime.Recovery);
            Assert.Null(runtime.MissingSessionSinceUtc);
        }

        [Fact]
        public void TransientRecovery_ExplicitStopDoesNotEnterRecovering()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, stopped: true),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Null(_rooms.GetRuntime(room.Id).Recovery);
            Assert.NotNull(_rooms.GetRuntime(room.Id).MissingSessionSinceUtc);
        }

        [Fact]
        public void TransientRecovery_ParticipantResyncIsBusy()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);

            var result = _rooms.RequestParticipantResync(
                room.Id, "u2", () => "server-1", _clock.Now);

            Assert.Equal("busy", result.Status);
            Assert.Equal("synchronization_in_progress", result.Reason);
            Assert.Equal(RoomState.Recovering, result.State);
        }

        [Fact]
        public void OldStoppedCandidate_IsIgnoredWhenCurrentCommonItemIsSelected()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var baseActivity = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            // The old stopped session is newer than u1's current snapshot and
            // has the same item, but its stale session lacks remote control.
            // SessionSelector must still retain the current s1 session.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond,
                    itemId: "i1", lastActivityDateUtc: baseActivity),
                Snapshot("old-s1", "u1", paused: false, position: 0,
                    itemId: "i1", stopped: true, supportsRemoteControl: false,
                    lastActivityDateUtc: baseActivity.AddSeconds(10)),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond,
                    itemId: "i1", lastActivityDateUtc: baseActivity));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Empty(_issuer.Issued);
            Assert.Empty(_messageIssuer.Issued);

            _clock.Advance(3);
            result = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Watching, result.State);
            Assert.Empty(_issuer.Issued);
            Assert.Empty(_messageIssuer.Issued);
        }

        [Fact]
        public void WatchingTie_ReusesPreviousSessionIdentityWithoutRestartingOrIssuingCommands()
        {
            var room = CreateRoom();
            var warnings = new List<string>();
            var engine = CreateEngine(logManager: CreateLogManager(warnings).Object);
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1-alt", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Empty(_issuer.Issued);
            Assert.DoesNotContain(warnings, warning => warning.Contains("reason=EmptyOrDifferentItem"));
            Assert.Contains(warnings, warning => warning.Contains("disposition=previous-selection-filtered"));
        }

        [Fact]
        public void WatchingDualSessions_PausedWindowsClientAt40sAndActiveEtlpAt5mDoNotFlipOrRewindPeer()
        {
            var room = CreateRoom();
            var warnings = new List<string>();
            var engine = CreateEngine(logManager: CreateLogManager(warnings).Object);

            long fiveMinutesTenSeconds = 310 * SessionSnapshot.TicksPerSecond;
            long staleWindowsPosition = 40 * SessionSnapshot.TicksPerSecond;

            // Establish Watching with ETLP at 05:10 and peer u2 aligned.
            SetCandidates(
                Snapshot("s1-etlp", "u1", paused: false, position: fiveMinutesTenSeconds,
                    lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: fiveMinutesTenSeconds,
                    lastActivityDateUtc: _clock.Now));
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            SetCandidates(
                Snapshot("s1-etlp", "u1", paused: true, position: fiveMinutesTenSeconds,
                    lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: true, position: fiveMinutesTenSeconds,
                    lastActivityDateUtc: _clock.Now));
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            SetCandidates(
                Snapshot("s1-etlp", "u1", paused: false, position: fiveMinutesTenSeconds,
                    lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: fiveMinutesTenSeconds,
                    lastActivityDateUtc: _clock.Now));
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            _issuer.Issued.Clear();

            // Old Windows client remains paused at 40s while ETLP plays past 05:10.
            // Their LastActivityDateUtc alternate which one is fresher within the 15s window.
            for (int step = 1; step <= 4; step++)
            {
                _clock.Advance(1);
                var now = _clock.Now;
                long activePosition = (310 + step) * SessionSnapshot.TicksPerSecond;
                bool windowsFresher = step % 2 == 1;
                SetCandidates(
                    Snapshot("s1-win", "u1", paused: true, position: staleWindowsPosition,
                        lastActivityDateUtc: windowsFresher ? now : now.AddSeconds(-2)),
                    Snapshot("s1-etlp", "u1", paused: false, position: activePosition,
                        lastActivityDateUtc: windowsFresher ? now.AddSeconds(-2) : now),
                    Snapshot("s2", "u2", paused: false, position: activePosition,
                        lastActivityDateUtc: now));

                var result = engine.PollOnce(now).Single();
                Assert.Equal(RoomState.Watching, result.State);
                Assert.Empty(_issuer.Issued);
                Assert.Equal("s1-etlp", _rooms.GetRuntime(room.Id).Previous["u1"].SessionId);
            }

            Assert.Contains(warnings, warning => warning.Contains("disposition=previous-selection-filtered"));

            // Once ETLP actually exits, the room switches cleanly to the remaining device.
            _clock.Advance(1);
            SetCandidates(
                Snapshot("s1-win", "u1", paused: true, position: staleWindowsPosition,
                    lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: 315 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: _clock.Now));
            var switched = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Waiting, switched.State);

            _clock.Advance(1);
            var rebarrier = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Barrier, rebarrier.State);
            Assert.Equal("s1-win", _rooms.GetRuntime(room.Id).Barrier.SessionIds["u1"]);
        }

        [Fact]
        public void BarrierDualSessions_NewerActivityOnOtherDeviceDoesNotInterruptBarrier()
        {
            var room = CreateRoom();
            var engine = CreateEngine();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: 20 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: _clock.Now));
            var started = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Barrier, started.State);
            Assert.Equal("s1", _rooms.GetRuntime(room.Id).Barrier.SessionIds["u1"]);

            // During Barrier, another session for u1 reports a newer activity timestamp.
            _clock.Advance(2);
            var now = _clock.Now;
            SetCandidates(
                Snapshot("s1-win", "u1", paused: false, position: 5 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: now),
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: now.AddSeconds(-1)),
                Snapshot("s2", "u2", paused: true, position: 20 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: now));
            var seeking = engine.PollOnce(now).Single();

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, seeking.State);
            Assert.Equal(BarrierStage.Seek, runtime.Barrier.Stage);
            Assert.Equal("s1", runtime.Barrier.SessionIds["u1"]);
            Assert.Equal(50 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);
        }

        [Fact]
        public void WatchingDualSessions_ExplicitResyncOrLaggingAllowsSwitchingToNewerDevice()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            // Explicit resync clears previous bindings so the room can pick the fresher device.
            var resync = _rooms.Action(room.Id, "resync", null, _issuer, _clock.Now);
            Assert.Null(resync.Error);

            _clock.Advance(1);
            var now = _clock.Now;
            SetCandidates(
                Snapshot("s1-win", "u1", paused: false, position: 10 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: now),
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: now.AddSeconds(-2)),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: now));
            var afterResync = engine.PollOnce(now).Single();
            Assert.Equal(RoomState.Barrier, afterResync.State);
            Assert.Equal("s1-win", _rooms.GetRuntime(room.Id).Barrier.SessionIds["u1"]);

            // Once bound, if the old device goes idle for >15s while another stays active,
            // normal lagging filtering allows switching to the active device.
            var runtime = _rooms.GetRuntime(room.Id);
            runtime.ResetToWaiting();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            _clock.Advance(20);
            now = _clock.Now;
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 52 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: now.AddSeconds(-17)),
                Snapshot("s1-win", "u1", paused: false, position: 52 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: now),
                Snapshot("s2", "u2", paused: false, position: 52 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: now));
            var afterLag = engine.PollOnce(now).Single();
            Assert.Equal(RoomState.Waiting, afterLag.State);
            _clock.Advance(1);
            var rebarrier = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Barrier, rebarrier.State);
            Assert.Equal("s1-win", runtime.Barrier.SessionIds["u1"]);
        }

        [Fact]
        public void WatchingTick_CaseInsensitiveUserIdMatchesRuntimeDictionaries()
        {
            var room = _rooms.CreateRoom(
                "server-1", "http://emby", "case-room", "admin-1",
                new[] { "UserA", "UserB" }, "UserA", _clock.Now);
            var engine = CreateEngine();

            SetCandidates(
                Snapshot("s1", "usera", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "userb", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            SetCandidates(
                Snapshot("s1", "usera", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "userb", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            SetCandidates(
                Snapshot("s1", "usera", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "userb", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            var watching = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Watching, watching.State);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.True(runtime.Previous.ContainsKey("usera"));
            Assert.True(runtime.Previous.ContainsKey("USERA"));

            _issuer.Issued.Clear();
            _clock.Advance(1);
            SetCandidates(
                Snapshot("s1", "USERA", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "USERB", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            engine.PollOnce(_clock.Now);

            Assert.Contains(_issuer.Issued, call =>
                string.Equals(call.userId, "UserB", StringComparison.OrdinalIgnoreCase) &&
                call.command == RemoteCommands.Pause);
            Assert.True(runtime.Pending.ContainsKey("userb"));
            Assert.True(runtime.Pending.ContainsKey("USERB"));
        }

        [Fact]
        public void PollOnce_ExpiredGhostSessionCannotFormPairOrTriggerSync()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            var now = _clock.Now;

            SetCandidates(
                Snapshot("s1-stale", "u1", paused: false, position: 0,
                    itemId: "item-old", lastActivityDateUtc: now.AddSeconds(-61)),
                Snapshot("s2", "u2", paused: false, position: 0,
                    itemId: "item-old", lastActivityDateUtc: now.AddSeconds(-1)));

            var result = engine.PollOnce(now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.False(result.Eligible);
            Assert.Empty(_issuer.Issued);
        }

        [Fact]
        public void PollOnce_MultipleCommonItems_SelectsOneItemForBothParticipants()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            var now = _clock.Now;

            SetCandidates(
                Snapshot("u1-a", "u1", paused: false, position: 0,
                    itemId: "item-a", lastActivityDateUtc: now.AddSeconds(2)),
                Snapshot("u1-b", "u1", paused: false, position: 0,
                    itemId: "item-b", lastActivityDateUtc: now),
                Snapshot("u2-a", "u2", paused: false, position: 0,
                    itemId: "item-a", lastActivityDateUtc: now),
                Snapshot("u2-b", "u2", paused: false, position: 0,
                    itemId: "item-b", lastActivityDateUtc: now.AddSeconds(1)));

            var result = engine.PollOnce(now).Single();

            Assert.Equal(room.Id, result.RoomId);
            Assert.True(result.Eligible);
            Assert.Equal(RoomState.Barrier, result.State);
            Assert.NotEmpty(_issuer.Issued);
            Assert.All(_issuer.Issued, issue =>
            {
                Assert.Equal(RemoteCommands.Pause, issue.command);
                Assert.Equal("item-a", issue.itemId);
            });
            Assert.Contains(_issuer.Issued, issue => issue.userId == "u1" && issue.sessionId == "u1-a");
            Assert.Contains(_issuer.Issued, issue => issue.userId == "u2" && issue.sessionId == "u2-a");
            Assert.DoesNotContain(_issuer.Issued, issue => issue.sessionId == "u1-b" || issue.sessionId == "u2-b");
        }

        [Fact]
        public void TransientMissingParticipant_EntersRecoveryAndReturnsThroughBarrier()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Recovering, result.State);
            Assert.Empty(_issuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Barrier, result.State);
            Assert.Null(result.Error);
            Assert.Contains(_issuer.Issued, issued => issued.command == RemoteCommands.Pause);
        }

        [Fact]
        public void StoppedParticipant_NotifiesAgainAfterResumingSameItem()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, stopped: true),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Single(_messageIssuer.Issued);

            // Reopen the same item and complete a fresh pause/seek/restore barrier.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // pause acknowledged, enter seek stage
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // seek issued
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // seek acknowledged, enter restore stage

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // restore issued
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // restore acknowledged, enter final alignment stage
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, stopped: true),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(2, _messageIssuer.Issued.Count);
        }

        [Fact]
        public void StoppedParticipant_DoesNotNotifyWhenDisabled()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOtherOnPlaybackStop: false);
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, stopped: true),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Empty(_messageIssuer.Issued);
        }

        [Fact]
        public void UnsupportedDisplayMessage_DoesNotBlockStopHandling()
        {
            var room = CreateRoom();
            var manager = new Mock<ISessionManager>();
            using var bridge = new SessionBridge(manager.Object);
            var engine = CreateEngine(messageIssuer: new SessionBridgeCommandIssuer(bridge));
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, stopped: true),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Empty(_issuer.Issued);
            _clock.Advance(1);
            result = engine.PollOnce(_clock.Now).Single();
            _clock.Advance(1);
            result = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Contains(_issuer.Issued, i =>
                i.userId == "u2" && i.command == RemoteCommands.Pause);
        }

        [Fact]
        public void MissingParticipant_TimeoutReturnsToWaitingWithoutControllingMissingSession()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Recovering, result.State);
            Assert.Empty(_issuer.Issued);

            _clock.Advance(SyncConstants.TransientRecoveryTimeoutSeconds);
            result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Empty(_issuer.Issued);
        }

        [Fact]
        public void PrimaryPositionReset_DoesNotTriggerStopWhenDisabled()
        {
            var room = CreateRoom();
            var engine = CreateEngine(pauseOtherOnPlaybackStop: false);
            EnterWatching(engine, room);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, result.State);
            Assert.DoesNotContain("播放已停止", result.Error ?? string.Empty);
            Assert.NotNull(runtime.Barrier);
        }

        [Fact]
        public void WatchingRemoteControlRecovery_HoldsWatchingUntilCapabilityRestores()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var effectiveCapabilities = new SessionCapabilityReport(
                true,
                new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek });

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s1-newer", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(_issuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 57 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s1-newer", "u1", paused: false, position: 57 * SessionSnapshot.TicksPerSecond,
                    lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: 57 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(6);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(_issuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 58 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 58 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Empty(_issuer.Issued);
        }

        [Fact]
        public void WatchingRemoteControlRecovery_ExpiresAndUsesStrictWaitingPath()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var effectiveCapabilities = new SessionCapabilityReport(
                true,
                new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek });

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);

            _clock.Advance(SyncConstants.RemoteControlRecoveryGraceSeconds + 0.1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Contains(_issuer.Issued, issued => issued.command == RemoteCommands.Pause);
        }

        [Fact]
        public void WaitingRoom_DoesNotEnterRemoteControlRecovery()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            var effectiveCapabilities = new SessionCapabilityReport(
                true,
                new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek });
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 0));

            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            var pause = Assert.Single(_issuer.Issued);
            Assert.Equal("u2", pause.userId);
            Assert.Equal(RemoteCommands.Pause, pause.command);
        }

        [Fact]
        public void WatchingRemoteControlRecovery_SessionChangeFallsThroughToWaiting()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var effectiveCapabilities = new SessionCapabilityReport(
                true,
                new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek });
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);

            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Contains(_issuer.Issued, issued => issued.command == RemoteCommands.Pause);
        }

        [Fact]
        public void WatchingRemoteControlRecovery_DoesNotHidePendingCommand()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            runtime.Pending["u1"] = new PendingCommand
            {
                UserId = "u1",
                SessionId = "s1",
                ItemId = "i1",
                Command = RemoteCommands.Seek,
                PositionTicks = 90 * SessionSnapshot.TicksPerSecond,
                IssuedAtUtc = _clock.Now,
            };
            var effectiveCapabilities = new SessionCapabilityReport(
                true,
                new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek });
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);

            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
        }

        [Fact]
        public void WatchingRemoteControlRecovery_RequiresEffectiveCapability()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false,
                    capabilities: new SessionCapabilityReport(false, Array.Empty<string>())),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);

            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
        }

        [Fact]
        public void WatchingRemoteControlRecovery_PauseDuringWindow_IsPropagatedOnceAfterRecovery()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var effectiveCapabilities = new SessionCapabilityReport(
                true,
                new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek });

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(_issuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 52 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 52 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(_issuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 52 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 53 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);

            Assert.Single(_issuer.Issued, issued =>
                issued.userId == "u2" && issued.command == RemoteCommands.Pause);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 52 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 52 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Single(_issuer.Issued, issued =>
                issued.userId == "u2" && issued.command == RemoteCommands.Pause);
        }

        [Fact]
        public void WatchingRemoteControlRecovery_SeekDuringWindow_StartsOneBarrierAfterRecovery()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var effectiveCapabilities = new SessionCapabilityReport(
                true,
                new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek });

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(_issuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 80 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 52 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(_issuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 80 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 53 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, result.State);
            Assert.NotNull(runtime.Barrier);
            Assert.Equal(BarrierStage.Pause, runtime.Barrier.Stage);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
            Assert.Equal(2, _issuer.Issued.Count);
            Assert.All(_issuer.Issued, issue => Assert.Equal(RemoteCommands.Pause, issue.command));
            Assert.DoesNotContain(_issuer.Issued, issue => issue.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingRemoteControlRecovery_ItemChangeFallsThroughToWaiting()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var effectiveCapabilities = new SessionCapabilityReport(
                true,
                new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek });

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(_issuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    itemId: "i2", supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    itemId: "i2"));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Single(_issuer.Issued);
            Assert.Equal("u2", _issuer.Issued[0].userId);
            Assert.Equal(RemoteCommands.Pause, _issuer.Issued[0].command);
        }

        [Fact]
        public void RemoteControlRecovery_ResetPathsClearStartAndSignature()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            var effectiveCapabilities = new SessionCapabilityReport(
                true,
                new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek });

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.NotNull(GetRecoveryProperty(runtime, "RemoteControlRecoveryStartedAtUtc"));
            Assert.NotNull(GetRecoveryProperty(runtime, "RemoteControlRecoverySignature"));

            runtime.ResetToWaiting();
            Assert.Null(GetRecoveryProperty(runtime, "RemoteControlRecoveryStartedAtUtc"));
            Assert.Null(GetRecoveryProperty(runtime, "RemoteControlRecoverySignature"));

            EnterWatching(engine, room);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond,
                    supportsRemoteControl: false, capabilities: effectiveCapabilities),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.NotNull(GetRecoveryProperty(runtime, "RemoteControlRecoveryStartedAtUtc"));
            Assert.NotNull(GetRecoveryProperty(runtime, "RemoteControlRecoverySignature"));

            _provider.Throw = true;
            engine.PollOnce(_clock.Now);
            _clock.Advance(2.1);
            engine.PollOnce(_clock.Now);

            Assert.Null(GetRecoveryProperty(runtime, "RemoteControlRecoveryStartedAtUtc"));
            Assert.Null(GetRecoveryProperty(runtime, "RemoteControlRecoverySignature"));
        }

        [Fact]
        public void WatchingTick_PropagatesPauseFromPrimary()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            // Primary pauses; secondary should receive Unpause? No: primary paused -> Pause to secondary.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Contains(_issuer.Issued, i =>
                i.userId == "u2" && i.command == RemoteCommands.Pause);
        }

        [Fact]
        public void WatchingTick_SessionIdChange_ResetsAndRebarriers()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            SetCandidates(
                Snapshot("s1-reconnected", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var reset = engine.PollOnce(_clock.Now).Single();

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Waiting, reset.State);
            Assert.Null(runtime.Barrier);
            Assert.Empty(runtime.Pending);
            Assert.Empty(_issuer.Issued);

            // The next eligible poll starts a fresh barrier using the new
            // session identity instead of reusing Watching state.
            _clock.Advance(1);
            var rebarrier = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Barrier, rebarrier.State);
            Assert.Contains(_issuer.Issued, i =>
                i.userId == "u1" && i.sessionId == "s1-reconnected" && i.itemId == "i1");
        }

        [Fact]
        public void WatchingTick_PlayPauseTransitionDoesNotLookLikeSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            // A pause acknowledgement is observed first.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            // The users resume after a delayed poll. The ten-second movement is
            // caused by resuming playback, not by a seek, so only Unpause should
            // be propagated.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 60 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(10);
            engine.PollOnce(_clock.Now);

            Assert.Contains(_issuer.Issued, i =>
                i.userId == "u2" && i.command == RemoteCommands.Unpause);
            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingTick_PlayingTenSecondsThenPauseAtNaturalPosition_OnlyPropagatesPause()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room, 50 * SessionSnapshot.TicksPerSecond);

            // The pause may have happened at any point during the ten-second
            // interval. 51s is inside the natural [50s, 60s] interval.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(10);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Watching, runtime.State);
            Assert.Null(runtime.Barrier);
            Assert.Contains(_issuer.Issued, issued =>
                issued.userId == "u2" && issued.command == RemoteCommands.Pause);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingTick_PausedTenSecondsThenUnpauseAtNaturalPosition_OnlyPropagatesUnpause()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatchingPaused(engine, room, 50);

            // The resume may have happened at any point during the ten-second
            // interval. 51s is inside the natural [50s, 60s] interval.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(10);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Watching, runtime.State);
            Assert.Null(runtime.Barrier);
            Assert.Contains(_issuer.Issued, issued =>
                issued.userId == "u2" && issued.command == RemoteCommands.Unpause);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingTick_PauseTransitionsAtNaturalIntervalBoundaries_DoNotSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room, 50 * SessionSnapshot.TicksPerSecond);

            // Lower boundary: playing -> paused at the previous position.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(10);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Seek);

            // Acknowledge the propagated pause before testing the upper
            // boundary of the reverse transition.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            // Upper boundary: paused -> playing at the fully elapsed natural
            // position after ten seconds.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 60 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(10);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingTick_SeekAndUnpause_StartsBarrierWithPlayingIntent()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatchingPaused(engine, room, 1761);

            // The anchor resumes and seeks in one client update. The seek must
            // win over the pause transition, while the barrier remembers that
            // the final state should be playing.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 1771 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 1761 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
            Assert.Equal(1771 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);
            Assert.False(runtime.Barrier.PrimaryPaused);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);

            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // issue the barrier Pause hold
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1771 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 1761 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // enter Seek
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // seek follower to 1771

            Assert.Contains(_issuer.Issued, issued =>
                issued.userId == "u2" &&
                issued.command == RemoteCommands.Seek &&
                issued.positionTicks == 1771 * SessionSnapshot.TicksPerSecond);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1771 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 1771 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Seek acknowledgement enters Restore
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // restore issues Unpause
            Assert.Contains(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 1771 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 1771 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, runtime.State);
        }

        [Fact]
        public void WatchingTick_SeekAndPause_StartsBarrierWithPausedIntent()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room, 1761 * SessionSnapshot.TicksPerSecond);

            // The anchor seeks and pauses in one client update. The barrier
            // target is the new position and Restore must keep both paused.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1771 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 1761 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
            Assert.Equal(1771 * SessionSnapshot.TicksPerSecond, runtime.Barrier.PrimaryPositionTicks);
            Assert.True(runtime.Barrier.PrimaryPaused);

            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // issue the barrier Pause hold
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1771 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 1761 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // enter Seek
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // seek follower to 1771

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1771 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 1771 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Seek acknowledgement enters Restore
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // restore issues Pause
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);

            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, runtime.State);
        }

        [Fact]
        public void WatchingTick_NormalPauseAndUnpauseMovement_PropagatesOnlyState()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            // Normal pause movement follows the previous playing projection.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.Contains(_issuer.Issued, issued =>
                issued.userId == "u2" && issued.command == RemoteCommands.Pause);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Seek);

            // Acknowledging that pause and resuming with normal movement also
            // stays in Watching and only propagates Unpause.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 53 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.Contains(_issuer.Issued, issued =>
                issued.userId == "u2" && issued.command == RemoteCommands.Unpause);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Seek);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void WatchingTick_RemotePauseOrUnpauseAckWithPositionMovement_DoesNotEnterSeekBarrier(bool unpause)
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            if (unpause)
            {
                EnterWatchingPaused(engine, room, 50);
                SetCandidates(
                    Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            }
            else
            {
                EnterWatching(engine, room);
                SetCandidates(
                    Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            }

            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // issue the propagated state command
            int issuedBeforeAck = _issuer.Issued.Count;

            // The remote acknowledgement lands with a deliberately large
            // position movement in the same snapshot.
            SetCandidates(
                Snapshot("s1", "u1", paused: unpause ? false : true,
                    position: (unpause ? 51 : 50) * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: unpause ? false : true,
                    position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.Null(_rooms.GetRuntime(room.Id).Barrier);
            Assert.True(_issuer.Issued.Count >= issuedBeforeAck);
        }

        [Fact]
        public void WatchingTick_CombinedPauseAndSmallPositionChangeBelowThreshold_DoesNotSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room, 1761 * SessionSnapshot.TicksPerSecond);
            _issuer.Issued.Clear();

            // The pause and two-second position movement are below the four-
            // second seek floor, so only Pause is propagated.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 1764 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 1762 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.Contains(_issuer.Issued, issued =>
                issued.userId == "u2" && issued.command == RemoteCommands.Pause);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingTick_LongPollingIntervalUsesExpectedPosition_AndDoesNotSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            // A delayed poll reports ten seconds of normal playback in one
            // snapshot. Raw delta logic would treat this as a manual seek.
            _clock.Advance(10);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 60 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            engine.PollOnce(_clock.Now);

            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingTick_DifferentPlaybackRatesFollowTheirProjection_AndDoNotSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            // Establish different, but stable playback rates before the long
            // polling interval. Their resulting position gap is intentional.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, playbackRate: 1.0),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, playbackRate: 1.5));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            _clock.Advance(10);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 60 * SessionSnapshot.TicksPerSecond, playbackRate: 1.0),
                Snapshot("s2", "u2", paused: false, position: 65 * SessionSnapshot.TicksPerSecond, playbackRate: 1.5));
            engine.PollOnce(_clock.Now);

            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingTick_NaturalRateDifferenceAndSustainedDriftDoNotSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            // Each round advances normally, but the playback-rate difference
            // gradually grows the position gap beyond the seek threshold.
            for (int round = 1; round <= 6; round++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: false, position: (50 + round) * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: false, position: (50 + 2 * round) * SessionSnapshot.TicksPerSecond));
                _clock.Advance(1);
                engine.PollOnce(_clock.Now);

                Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
            }

            Assert.Equal(0, _issuer.Issued.Count(i => i.command == RemoteCommands.Seek));
        }

        [Fact]
        public void WatchingDrift_BelowObserveThresholdRecordsTelemetryWithoutRepair()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false,
                    position: (long)(50.5 * SessionSnapshot.TicksPerSecond)));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Equal(0.5, runtime.CurrentDriftSeconds.Value, precision: 3);
            Assert.Equal(0.5, runtime.MaxObservedAbsoluteDriftSeconds, precision: 3);
            Assert.Equal(0, runtime.AutoRepairCount);
            Assert.DoesNotContain(_issuer.Issued, issue => issue.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingDrift_ObserveRangeDoesNotRepair()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            for (int round = 1; round <= 8; round++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: false,
                        position: (50 + round) * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: false,
                        position: (52 + round) * SessionSnapshot.TicksPerSecond));
                _clock.Advance(1);
                var result = engine.PollOnce(_clock.Now).Single();
                Assert.Equal(RoomState.Watching, result.State);
            }

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(2, runtime.CurrentDriftSeconds.Value, precision: 3);
            Assert.Equal(2, runtime.MaxObservedAbsoluteDriftSeconds, precision: 3);
            Assert.Equal(0, runtime.AutoRepairCount);
            Assert.Null(runtime.DriftAboveRepairThresholdSinceUtc);
            Assert.DoesNotContain(_issuer.Issued, issue => issue.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingDrift_TransientLargeSpikeClearsHoldWithoutRepair()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 54 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(0.5);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.NotNull(_rooms.GetRuntime(room.Id).DriftAboveRepairThresholdSinceUtc);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 55 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 52 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 53 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Null(runtime.DriftAboveRepairThresholdSinceUtc);
            Assert.Equal(0, runtime.AutoRepairCount);
            Assert.DoesNotContain(_issuer.Issued, issue => issue.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingDrift_PersistentLargeDriftStartsOneBarrier()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            for (int round = 0; round <= 5; round++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: false,
                        position: (50 + round) * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: false,
                        position: (54 + round) * SessionSnapshot.TicksPerSecond));
                _clock.Advance(round == 0 ? 0.5 : 1);
                var result = engine.PollOnce(_clock.Now).Single();
                if (round < 5)
                {
                    Assert.Equal(RoomState.Watching, result.State);
                }
            }

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.NotNull(runtime.Barrier);
            Assert.True(runtime.Barrier.FromAutomaticDriftRepair);
            Assert.Equal(1, runtime.AutoRepairCount);
            Assert.Equal(4, runtime.LastAutoRepairDriftSeconds.Value, precision: 3);
            Assert.Equal(2, _issuer.Issued.Count(issue => issue.command == RemoteCommands.Pause));
            var diagnostics = SyncDiagnostics.Build(
                room, runtime, "server-1", "1.6.0.1", "barrier", _clock.Now);
            Assert.Contains(diagnostics.Events, item => item.Type == "drift_threshold_entered");
            Assert.Contains(diagnostics.Events, item =>
                item.Type == "drift_auto_repair_started" &&
                item.DriftSeconds.HasValue &&
                Math.Abs(item.DriftSeconds.Value - 4) < 0.001);

            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(1, runtime.AutoRepairCount);
            Assert.Equal(2, _issuer.Issued.Count(issue => issue.command == RemoteCommands.Pause));
        }

        [Fact]
        public void WatchingDrift_AutoRepairCooldownSuppressesSecondRepair()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            for (int round = 0; round <= 5; round++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: false,
                        position: (50 + round) * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: false,
                        position: (54 + round) * SessionSnapshot.TicksPerSecond));
                _clock.Advance(round == 0 ? 0.5 : 1);
                engine.PollOnce(_clock.Now);
            }

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal(1, runtime.AutoRepairCount);
            var firstRepairAt = runtime.LastAutoRepairAtUtc;

            // Acknowledge the barrier with both clients at the anchor position.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 55 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 55 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Pause acknowledgement -> Seek
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Both already at target -> Restore

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 55 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 55 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Restore issues Unpause
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);

            Assert.Equal(1, runtime.AutoRepairCount);
            Assert.Equal(firstRepairAt, runtime.LastAutoRepairAtUtc);

            // A new persistent four-second drift inside the cooldown is still
            // observed but cannot create another Barrier.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 55 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 59 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(0.5);
            engine.PollOnce(_clock.Now);
            for (int round = 1; round <= 6; round++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: false,
                        position: (55 + round) * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: false,
                        position: (59 + round) * SessionSnapshot.TicksPerSecond));
                _clock.Advance(1);
                var result = engine.PollOnce(_clock.Now).Single();
                Assert.Equal(RoomState.Watching, result.State);
            }

            Assert.Equal(1, runtime.AutoRepairCount);
            Assert.Null(runtime.Barrier);

            // Once cooldown has elapsed, the same persistent drift must be
            // allowed to trigger a second one-shot Barrier after a new hold.
            double elapsedSinceRepair = (_clock.Now - firstRepairAt.Value).TotalSeconds;
            double untilCooldown = Math.Max(0.1,
                SyncConstants.DriftRepairCooldownSeconds - elapsedSinceRepair + 0.1);
            _clock.Advance(untilCooldown);
            long elapsedTicks = (long)(untilCooldown * SessionSnapshot.TicksPerSecond);
            long primaryPosition = 61 * SessionSnapshot.TicksPerSecond + elapsedTicks;
            long participantPosition = 65 * SessionSnapshot.TicksPerSecond + elapsedTicks;
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: primaryPosition,
                    lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: participantPosition,
                    lastActivityDateUtc: _clock.Now));
            engine.PollOnce(_clock.Now);

            for (int round = 1; round <= 5; round++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: false,
                        position: primaryPosition + round * SessionSnapshot.TicksPerSecond,
                        lastActivityDateUtc: _clock.Now),
                    Snapshot("s2", "u2", paused: false,
                        position: participantPosition + round * SessionSnapshot.TicksPerSecond,
                        lastActivityDateUtc: _clock.Now));
                _clock.Advance(1);
                engine.PollOnce(_clock.Now);
            }

            Assert.Equal(2, runtime.AutoRepairCount);
            Assert.Equal(RoomState.Barrier, runtime.State);
        }

        [Fact]
        public void WatchingDrift_PendingSeekDoesNotRepair()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            runtime.Pending["u1"] = new PendingCommand
            {
                UserId = "u1",
                SessionId = "s1",
                ItemId = "i1",
                Command = RemoteCommands.Seek,
                PositionTicks = 90 * SessionSnapshot.TicksPerSecond,
                IssuedAtUtc = _clock.Now,
            };
            _issuer.Issued.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 54 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Equal(0, runtime.AutoRepairCount);
            Assert.Null(runtime.DriftAboveRepairThresholdSinceUtc);
            Assert.Null(runtime.Barrier);
        }

        [Fact]
        public void WatchingDrift_DoesNotRepairDuringRecovery()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);
            Assert.Equal(0, runtime.AutoRepairCount);

            Assert.Empty(runtime.Pending);
        }

        [Fact]
        public void WatchingDrift_NegativePersistentDriftUsesAbsoluteValue()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            for (int round = 0; round <= 5; round++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: false,
                        position: (54 + round) * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: false,
                        position: (50 + round) * SessionSnapshot.TicksPerSecond));
                _clock.Advance(round == 0 ? 0.5 : 1);
                engine.PollOnce(_clock.Now);
            }

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal(-4, runtime.LastAutoRepairDriftSeconds.Value, precision: 3);
            Assert.Equal(1, runtime.AutoRepairCount);
        }

        [Fact]
        public void WatchingDrift_PausedPairDoesNotRepairStaticPositionDifference()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 54 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 54 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Equal(0, runtime.AutoRepairCount);
            Assert.Null(runtime.CurrentDriftSeconds);
            Assert.Null(runtime.Barrier);
        }

        [Fact]
        public void WatchingDrift_NonNormalPlaybackRateDoesNotRepair()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false,
                    position: 54 * SessionSnapshot.TicksPerSecond, playbackRate: 1.5));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(0, runtime.AutoRepairCount);
            Assert.Null(runtime.Barrier);
            Assert.DoesNotContain(_issuer.Issued, issue => issue.command == RemoteCommands.Seek);
            Assert.NotEqual(RoomState.Barrier, result.State);
        }

        [Fact]
        public void PlaybackStabilitySoak_FixedPatternRemainsBounded()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            var runtime = _rooms.GetRuntime(room.Id);
            var jitterPattern = new[] { 0.0, 0.5, -0.5, 1.0, -1.0, 0.25, -0.25 };
            string itemId = "i1";
            long positionTicks = runtime.Previous[room.PrimaryUserId].PositionTicks;

            for (int round = 0; round < 720; round++)
            {
                if (round == 120)
                {
                    _clock.Advance(10);
                    positionTicks += 10 * SessionSnapshot.TicksPerSecond;
                    SetFreshCandidates(itemId, false, positionTicks,
                        positionTicks + (long)(3.5 * SessionSnapshot.TicksPerSecond));
                    engine.PollOnce(_clock.Now);

                    _clock.Advance(10);
                    positionTicks += 10 * SessionSnapshot.TicksPerSecond;
                    SetFreshCandidates(itemId, false, positionTicks,
                        positionTicks + SessionSnapshot.TicksPerSecond);
                    engine.PollOnce(_clock.Now);
                    continue;
                }

                if (round == 240)
                {
                    for (int sample = 0; sample < 7 && runtime.State != RoomState.Barrier; sample++)
                    {
                        _clock.Advance(10);
                        positionTicks += 10 * SessionSnapshot.TicksPerSecond;
                        long driftTicks = (sample == 0 ? 3 : 4) * SessionSnapshot.TicksPerSecond;
                        SetFreshCandidates(itemId, false, positionTicks, positionTicks + driftTicks);
                        engine.PollOnce(_clock.Now);
                    }

                    Assert.Equal(RoomState.Barrier, runtime.State);
                    CompleteBarrierAtTarget(engine, room);
                    positionTicks = runtime.Previous[room.PrimaryUserId].PositionTicks;
                    continue;
                }

                if (round == 360)
                {
                    _clock.Advance(10);
                    positionTicks += 10 * SessionSnapshot.TicksPerSecond;
                    SetCandidates(Snapshot("s1", "u1", paused: false, position: positionTicks,
                        lastActivityDateUtc: _clock.Now));
                    Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);

                    _clock.Advance(3);
                    SetFreshCandidates(itemId, false, positionTicks, positionTicks);
                    Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
                    CompleteBarrierAtTarget(engine, room);
                    positionTicks = runtime.Previous[room.PrimaryUserId].PositionTicks;
                    continue;
                }

                if (round == 480)
                {
                    _clock.Advance(10);
                    positionTicks += 10 * SessionSnapshot.TicksPerSecond;
                    long soughtPositionTicks = positionTicks + 20 * SessionSnapshot.TicksPerSecond;
                    SetFreshCandidates(itemId, false, soughtPositionTicks, positionTicks);
                    Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
                    CompleteBarrierAtTarget(engine, room);
                    positionTicks = soughtPositionTicks;
                    continue;
                }

                if (round == 600)
                {
                    _clock.Advance(10);
                    positionTicks += 10 * SessionSnapshot.TicksPerSecond;
                    SetFreshCandidates(itemId, true, positionTicks, positionTicks);
                    engine.PollOnce(_clock.Now);
                    SetFreshCandidates(itemId, true, positionTicks, positionTicks);
                    _clock.Advance(1);
                    engine.PollOnce(_clock.Now);
                    SetFreshCandidates(itemId, false, positionTicks, positionTicks);
                    _clock.Advance(1);
                    engine.PollOnce(_clock.Now);
                    SetFreshCandidates(itemId, false, positionTicks, positionTicks);
                    _clock.Advance(1);
                    Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
                    continue;
                }

                if (round == 680)
                {
                    _clock.Advance(10);
                    positionTicks += 10 * SessionSnapshot.TicksPerSecond;
                    SetCandidates(
                        Snapshot("s1", "u1", paused: false, position: positionTicks,
                            itemId: "item-b", lastActivityDateUtc: _clock.Now),
                        Snapshot("s2", "u2", paused: false, position: positionTicks,
                            itemId: itemId, lastActivityDateUtc: _clock.Now));
                    Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);

                    itemId = "item-b";
                    ConfirmAutomaticHandoffReady(engine, "s1", itemId, positionTicks);
                    CompleteBarrierAtTarget(engine, room);
                    positionTicks = runtime.Previous[room.PrimaryUserId].PositionTicks;
                    continue;
                }

                _clock.Advance(10);
                positionTicks += 10 * SessionSnapshot.TicksPerSecond;
                long jitterTicks = (long)(jitterPattern[round % jitterPattern.Length] * SessionSnapshot.TicksPerSecond);
                SetFreshCandidates(itemId, false, positionTicks, positionTicks + jitterTicks);
                var result = engine.PollOnce(_clock.Now).Single();
                Assert.NotEqual(RoomState.Unavailable, result.State);
            }

            var diagnostics = SyncDiagnostics.Build(
                room, runtime, "server-1", "1.6.0.1", "watching", _clock.Now);
            Assert.Equal(RoomState.Watching, runtime.State);
            Assert.Empty(runtime.Pending);
            Assert.Null(runtime.Barrier);
            Assert.Null(runtime.Handoff);
            Assert.True(runtime.AutoRepairCount >= 1);
            Assert.True(issuer.Commands.Count <= 80);
            Assert.Single(issuer.PlayItems);
            Assert.True(diagnostics.Events.Count <= SyncDiagnostics.MaxEvents);
        }

        [Fact]
        public void PlaybackStabilityRace_SameSessionPrimaryItemChangeCancelsRecoveryForHandoff()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);

            Assert.Equal(RoomState.Handoff, result.State);
            Assert.Null(runtime.Recovery);
            Assert.Null(runtime.Barrier);
            Assert.NotNull(runtime.Handoff);
            Assert.Equal("item-b", runtime.Handoff.TargetItemId);
            Assert.Single(issuer.PlayItems, item =>
                item.userId == "u2" && item.itemId == "item-b");
            Assert.DoesNotContain(issuer.PlayItems, item => item.userId == "u1");
        }

        [Fact]
        public void PlaybackStabilityRace_ParticipantReplacementSessionDoesNotBecomeHandoff()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"),
                Snapshot("s2-new", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Null(runtime.Recovery);
            Assert.Null(runtime.Handoff);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void PlaybackStabilityRace_SameSessionPrimaryChangeWaitsForParticipantThenUsesHandoff()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"));
            _clock.Advance(1);
            var waitingForParticipant = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Handoff, waitingForParticipant.State);
            Assert.Null(runtime.Recovery);
            Assert.NotNull(runtime.Handoff);
            Assert.Empty(issuer.PlayItems);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            Assert.Single(issuer.PlayItems, item =>
                item.userId == "u2" && item.itemId == "item-b");
            Assert.DoesNotContain(issuer.PlayItems, item => item.userId == "u1");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BetaPrimaryStopGraceDuringParticipantRecoveryUsesLateHandoff(bool primaryReportsStopped)
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.Commands.Clear();
            issuer.PlayItems.Clear();

            // The participant disappears first, so only the non-primary side
            // enters Recovery.
            SetCandidates(
                Snapshot("s1", "u1", paused: false,
                    position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);

            // The original participant returns while the primary is either
            // absent from raw candidates or explicitly stopped. Both cases
            // must hand control back to the beta stop debounce in this poll.
            if (primaryReportsStopped)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: false,
                        position: 50 * SessionSnapshot.TicksPerSecond,
                        itemId: "i1", stopped: true),
                    Snapshot("s2", "u2", paused: false,
                        position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            }
            else
            {
                SetCandidates(
                    Snapshot("s2", "u2", paused: false,
                        position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            }

            _clock.Advance(1);
            var returned = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Watching, returned.State);
            Assert.Null(runtime.Recovery);
            Assert.Empty(issuer.PlayItems);
            Assert.Empty(issuer.Commands);

            // The first primary-missing observation starts the beta stop
            // debounce. Confirmation pauses the remaining participant once.
            _clock.Advance(2.1);
            var stopped = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Waiting, stopped.State);
            Assert.Single(issuer.Commands, command =>
                command.userId == "u2" && command.command == RemoteCommands.Pause);
            Assert.Empty(issuer.PlayItems);

            // At four seconds from the first primary-missing observation, a
            // trusted replacement primary on Item B uses the preserved late
            // candidate and hands off only the participant.
            _clock.Advance(1.9);
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false,
                    position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false,
                    position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            var handoff = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Handoff, handoff.State);
            Assert.Null(runtime.Recovery);
            Assert.Single(issuer.PlayItems, item =>
                item.userId == "u2" && item.itemId == "item-b");
            Assert.DoesNotContain(issuer.Commands, command => command.command == RemoteCommands.Seek);
            Assert.Single(issuer.Commands, command =>
                command.userId == "u2" && command.command == RemoteCommands.Pause);
        }

        [Fact]
        public void ParticipantRecovery_PrimaryReplacementReturnsToBetaHandoff()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.Commands.Clear();
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false,
                    position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(
                Snapshot("s1-new", "u1", paused: false,
                    position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false,
                    position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);

            Assert.Equal(RoomState.Handoff, result.State);
            Assert.Null(runtime.Recovery);
            Assert.NotNull(runtime.Handoff);
            Assert.Single(issuer.PlayItems, item =>
                item.userId == "u2" && item.itemId == "item-b");
            Assert.DoesNotContain(issuer.Commands, command => command.command == RemoteCommands.Seek);
        }

        [Fact]
        public void PlaybackStabilityRace_ManualSeekWinsOverPendingDriftRepair()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            for (int round = 0; round < 5; round++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: false,
                        position: (50 + round) * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: false,
                        position: (54 + round) * SessionSnapshot.TicksPerSecond));
                _clock.Advance(round == 0 ? 0.5 : 1);
                engine.PollOnce(_clock.Now);
            }

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 60 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 55 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);

            Assert.Equal(RoomState.Barrier, result.State);
            Assert.NotNull(runtime.Barrier);
            Assert.False(runtime.Barrier.FromAutomaticDriftRepair);
            Assert.Equal(0, runtime.AutoRepairCount);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
        }

        [Fact]
        public void PlaybackStabilityRace_HandoffWinsOverPendingDriftRepair()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);

            for (int round = 0; round < 5; round++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", paused: false,
                        position: (50 + round) * SessionSnapshot.TicksPerSecond),
                    Snapshot("s2", "u2", paused: false,
                        position: (54 + round) * SessionSnapshot.TicksPerSecond));
                _clock.Advance(round == 0 ? 0.5 : 1);
                engine.PollOnce(_clock.Now);
            }

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 55 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 55 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);

            Assert.Equal(RoomState.Handoff, result.State);
            Assert.Equal(0, runtime.AutoRepairCount);
            Assert.Single(issuer.PlayItems);
        }

        [Fact]
        public void PlaybackStabilityRace_LateOldSessionAfterRecoveryTimeoutDoesNotRestoreWatching()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Recovering, engine.PollOnce(_clock.Now).Single().State);

            _clock.Advance(SyncConstants.TransientRecoveryTimeoutSeconds);
            SetCandidates(Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.NotEqual(RoomState.Watching, result.State);
            Assert.Equal(RoomState.Barrier, result.State);
            Assert.Null(_rooms.GetRuntime(room.Id).Recovery);
        }

        [Fact]
        public void WatchingTick_ManualSeek_StartsAlignBarrier_AndAlignsFollower()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            // u1 drags from 50s to 60s: a fresh align barrier starts (pause
            // both sides) instead of a raw seek to the peer.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 60 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);

            // Pause is issued to both by the first barrier tick.
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));

            // Both paused -> re-anchor at u1's position, move to seek stage.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 60 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));

            // Seek stage: follower (u2) is seeked to the anchor position.
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            var seek = _issuer.Issued.Last(i => i.command == RemoteCommands.Seek);
            Assert.Equal("u2", seek.userId);
            Assert.Equal(60 * SessionSnapshot.TicksPerSecond, seek.positionTicks);

            // Follower in place -> restore (both were playing -> unpause).
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 60 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Contains(_issuer.Issued, i => i.command == RemoteCommands.Unpause);

            // Both resumed at the anchor -> final align -> back to Watching.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 60 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
        }

        [Fact]
        public void WatchingTick_ManualSeek_SecondaryDragUsesSecondaryAsAnchor()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            // u2 (secondary) drags from 50s to 60s.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u2", runtime.Barrier.AnchorUserId);

            // Pause is issued to both by the first barrier tick.
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            // Both paused -> seek stage targets the primary with u2's position.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 60 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var seek = _issuer.Issued.Last(i => i.command == RemoteCommands.Seek);
            Assert.Equal("u1", seek.userId);
            Assert.Equal(60 * SessionSnapshot.TicksPerSecond, seek.positionTicks);
        }

        [Fact]
        public void WatchingTick_SmallBackwardJump_WithinSeekWindow_IsIgnored()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            // A remote seek was just issued to u1, so a small rewind is the
            // player's clock re-basing, not a user action.
            _rooms.GetRuntime(room.Id).LastSeekAtUtc["u1"] = _clock.Now;
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 44 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Pause);
        }

        [Fact]
        public void WatchingTick_SmallBackwardJump_OutsideSeekWindow_StartsAlignBarrier()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            // No recent remote seek: a small rewind (e.g. the user presses -5s
            // on the player) is a real manual seek.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 44 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
        }

        [Fact]
        public void WatchingTick_ForwardFiveSecondJump_StartsAlignBarrier()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            // Pressing the +5s button is a real user seek and must trigger the
            // same align barrier as dragging.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 55 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
        }

        [Fact]
        public void WatchingTick_LargeBackwardJumpStartsAlignBarrier()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            // A real backward drag (30s) is a manual seek and starts alignment.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 20 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
        }
        [Fact]
        public void InitialBarrier_DelayedSnapshotAcknowledgementWithinGrace_DoesNotFail()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));

            engine.PollOnce(_clock.Now); // pause issued, pending recorded
            Assert.Equal(RoomState.Barrier, _rooms.GetRuntime(room.Id).State);

            // The first retry is issued after 3s, but the SessionInfo snapshot
            // still exposes the pre-command state at that exact poll.
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);
            Assert.Equal(4, _issuer.Issued.Count);

            // At the retry timeout, keep waiting for the bounded snapshot grace
            // instead of racing BarrierTick into a false failure.
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Barrier, _rooms.GetRuntime(room.Id).State);
            Assert.Null(_rooms.GetRuntime(room.Id).Error);

            // The delayed acknowledgement arrives within the one-second grace.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 0),
                Snapshot("s2", "u2", paused: true, position: 0));
            _clock.Advance(0.5);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Null(runtime.Error);
            Assert.Equal(6, _issuer.Issued.Count);
            Assert.All(_issuer.Issued.Skip(4), issue => Assert.Equal(RemoteCommands.Unpause, issue.command));
        }

        [Fact]
        public void PendingCommand_NotAcknowledged_RetriesThenFailsToWaiting()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));

            engine.PollOnce(_clock.Now); // pause issued, pending recorded
            Assert.Equal(RoomState.Barrier, _rooms.GetRuntime(room.Id).State);

            // 3s pass without acknowledgement; first retry re-issues. The
            // bounded grace expires one second later and still fails.
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);
            _clock.Advance(4);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Waiting, runtime.State);
            Assert.Equal("playback command was not acknowledged", runtime.Error);
        }

        [Fact]
        public void PendingCommandFailure_AutomaticallyRetriesWhenBothClientsRemainReady()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: true);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));

            engine.PollOnce(_clock.Now); // initial pause commands
            _clock.Advance(3);
            engine.PollOnce(_clock.Now); // first retry
            _clock.Advance(4);
            var failed = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, failed.State);
            Assert.Equal("playback command was not acknowledged", failed.Error);
            var issuedBeforeRetry = _issuer.Issued.Count;

            // Cooldown prevents an immediate command storm.
            _clock.Advance(SyncConstants.AutomaticBarrierRetryDelaySeconds - 0.1);
            var coolingDown = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Waiting, coolingDown.State);
            Assert.Equal("playback command was not acknowledged", coolingDown.Error);
            Assert.Equal(issuedBeforeRetry, _issuer.Issued.Count);

            // Once the cooldown expires, both ready clients automatically get a
            // fresh barrier without the manual resync action.
            _clock.Advance(0.1);
            var retried = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Barrier, retried.State);
            Assert.Null(retried.Error);
            Assert.True(_issuer.Issued.Count > issuedBeforeRetry);
            Assert.Equal(2, _messageIssuer.Issued.Count);
            Assert.Equal(new[] { "u1", "u2" }, _messageIssuer.Issued.Select(message => message.userId).OrderBy(userId => userId));
            Assert.All(_messageIssuer.Issued, message =>
            {
                Assert.True(
                    message.text.Contains("自动") || message.text.Contains("重新同步"),
                    $"Unexpected automatic retry message: {message.text}");
                Assert.Equal(3000, message.timeoutMs);
            });

            // Later barrier polling must not repeat the automatic retry notice.
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _messageIssuer.Issued.Count);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AutomaticRetry_MessageFailure_DoesNotBlockBarrier(bool throwException)
        {
            var room = CreateRoom();
            var messageIssuer = new RecordingMessageIssuer
            {
                ReturnFalse = !throwException,
                ThrowOnIssue = throwException,
            };
            var engine = CreateEngine(messageIssuer: messageIssuer, notifyOnSyncActions: true);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));

            engine.PollOnce(_clock.Now);
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);
            _clock.Advance(4);
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);

            _clock.Advance(SyncConstants.AutomaticBarrierRetryDelaySeconds);
            var retried = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Barrier, retried.State);
            Assert.Equal(2, messageIssuer.Issued.Count);
        }

        [Fact]
        public void Resync_AfterError_AllowsBarrierAgain()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));

            engine.PollOnce(_clock.Now);
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);
            _clock.Advance(4);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Waiting, _rooms.GetRuntime(room.Id).State);
            Assert.NotNull(_rooms.GetRuntime(room.Id).Error);

            _rooms.Action(room.Id, "resync", new Dictionary<string, SessionSnapshot>(), null, _clock.Now);
            var issuedBefore = _issuer.Issued.Count;
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Barrier, _rooms.GetRuntime(room.Id).State);
            Assert.True(_issuer.Issued.Count > issuedBefore);
        }

        [Fact]
        public void ManualActionFailure_DoesNotBlockNextEligibleBarrier()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            var snapshots = new Dictionary<string, SessionSnapshot>
            {
                ["u1"] = Snapshot("s1", "u1", paused: false, position: 0),
                ["u2"] = Snapshot("s2", "u2", paused: false, position: 0),
            };
            _issuer.FailuresRemaining = 2;

            var manual = _rooms.Action(room.Id, "pause", snapshots, _issuer, _clock.Now);

            Assert.Contains("Pause command failed", manual.Error);
            Assert.Null(_rooms.GetRuntime(room.Id).Error);

            _issuer.FailuresRemaining = 0;
            SetCandidates(snapshots["u1"], snapshots["u2"]);
            var poll = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Barrier, poll.State);
        }

        [Fact]
        public void AckLatency_IsRecordedWhenPendingCommandIsAcknowledged()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.True(runtime.AckLatencySeconds["u1"] > 0);
            Assert.True(runtime.AckLatencySeconds["u2"] > 0);
        }

        [Fact]
        public void WatchingTick_SlowAckLatency_RaisesSeekDetectionThreshold()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _rooms.GetRuntime(room.Id).AckLatencySeconds["u2"] = 6.0;

            // A 4s out-of-band jump (55 vs expected 51) is below the raised 6s
            // threshold, so the slow client's stale snapshot is not treated as
            // a manual seek.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 55 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);

            // A jump at or above the raised threshold is still a manual seek.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 52 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 63 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u2", runtime.Barrier.AnchorUserId);
        }

        [Fact]
        public void WatchingTick_DelayedProgressReport_DoesNotTriggerManualSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            // u1 reports every 0.5s while u2's progress stays frozen for 5.0s
            // (simulating a brief network/progress reporting gap).
            for (int step = 1; step <= 10; step++)
            {
                double elapsed = step * 0.5;
                SetCandidates(
                    Snapshot("s1", "u1", paused: false, position: (long)((50.0 + elapsed) * SessionSnapshot.TicksPerSecond)),
                    Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
                _clock.Advance(0.5);
                engine.PollOnce(_clock.Now);
            }

            // At t = 5.2s, u2 catches up with its natural playback position (55.2s).
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: (long)(55.2 * SessionSnapshot.TicksPerSecond)),
                Snapshot("s2", "u2", paused: false, position: (long)(55.2 * SessionSnapshot.TicksPerSecond)));
            _clock.Advance(0.2);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.Empty(_issuer.Issued);
        }

        [Fact]
        public void WatchingTick_BufferingStallThenResume_DoesNotTriggerManualSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            // u2 stalls at 50s while buffering for 6.0s; u1 keeps advancing.
            for (int step = 1; step <= 12; step++)
            {
                double elapsed = step * 0.5;
                SetCandidates(
                    Snapshot("s1", "u1", paused: false, position: (long)((50.0 + elapsed) * SessionSnapshot.TicksPerSecond)),
                    Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
                _clock.Advance(0.5);
                engine.PollOnce(_clock.Now);
            }

            // u2 resumes from buffering at 50.5s; must not be mistaken for a
            // backward manual seek anchoring the room back to u2.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: (long)(56.2 * SessionSnapshot.TicksPerSecond)),
                Snapshot("s2", "u2", paused: false, position: (long)(50.5 * SessionSnapshot.TicksPerSecond)));
            _clock.Advance(0.2);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.Empty(_issuer.Issued);
        }

        [Theory]
        [InlineData(60.0)]
        [InlineData(45.0)]
        public void WatchingTick_DelayedProgressReport_RealSeekStillTriggersBarrier(double seekedPositionSeconds)
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            for (int step = 1; step <= 10; step++)
            {
                double elapsed = step * 0.5;
                SetCandidates(
                    Snapshot("s1", "u1", paused: false, position: (long)((50.0 + elapsed) * SessionSnapshot.TicksPerSecond)),
                    Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
                _clock.Advance(0.5);
                engine.PollOnce(_clock.Now);
            }

            // A jump clearly outside [50.2s, 55.2s] by >= 4s still counts as a manual seek.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: (long)(55.2 * SessionSnapshot.TicksPerSecond)),
                Snapshot("s2", "u2", paused: false, position: (long)(seekedPositionSeconds * SessionSnapshot.TicksPerSecond)));
            _clock.Advance(0.2);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u2", runtime.Barrier.AnchorUserId);
        }

        [Fact]
        public void WatchingTick_DelayedProgressReportThenPause_PropagatesPauseWithoutManualSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            for (int step = 1; step <= 10; step++)
            {
                double elapsed = step * 0.5;
                SetCandidates(
                    Snapshot("s1", "u1", paused: false, position: (long)((50.0 + elapsed) * SessionSnapshot.TicksPerSecond)),
                    Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
                _clock.Advance(0.5);
                engine.PollOnce(_clock.Now);
            }

            // u2 pauses after 5.2s of stale reports at its natural position 55.0s.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: (long)(55.2 * SessionSnapshot.TicksPerSecond)),
                Snapshot("s2", "u2", paused: true, position: (long)(55.0 * SessionSnapshot.TicksPerSecond)));
            _clock.Advance(0.2);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Watching, runtime.State);
            Assert.Contains(_issuer.Issued, i => i.userId == "u1" && i.command == RemoteCommands.Pause);
            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingTick_PausedForLongTimeThenResumeAndSeek_StillTriggersManualSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatchingPaused(engine, room, 50);
            _issuer.Issued.Clear();

            // Both remain paused at 50s for 60s with fresh session activity.
            for (int step = 1; step <= 60; step++)
            {
                _clock.Advance(1.0);
                SetCandidates(
                    Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond, lastActivityDateUtc: _clock.Now),
                    Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond, lastActivityDateUtc: _clock.Now));
                engine.PollOnce(_clock.Now);
            }

            // u1 resumes and jumps to 70s in one update; paused duration must
            // not be projected as playback.
            _clock.Advance(0.5);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 70 * SessionSnapshot.TicksPerSecond, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond, lastActivityDateUtc: _clock.Now));
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
        }

        [Theory]
        [InlineData(56.0)]
        [InlineData(46.0)]
        public void WatchingTick_NormalOneSecondHeartbeat_FiveSecondSkipStillTriggersBarrier(double seekedPositionSeconds)
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            // Intervening 0.5s poll with unchanged position before the 1s client tick.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(0.5);
            engine.PollOnce(_clock.Now);

            // At t = 1.0s (natural position 51s), u1 skips +5s (56s) or -5s (46s).
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: (long)(seekedPositionSeconds * SessionSnapshot.TicksPerSecond)),
                Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(0.5);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RoomState.Barrier, runtime.State);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
        }

        [Fact]
        public void WatchingTick_PausePropagation_AlignsFollower()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _rooms.GetRuntime(room.Id).AckLatencySeconds["u2"] = 10.0;

            // Primary pauses at 51s while the secondary is 8s ahead; the gap is
            // below the raised threshold so it is not mistaken for a seek.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 59 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Contains(_issuer.Issued, i => i.userId == "u2" && i.command == RemoteCommands.Pause);

            // Once the secondary confirms the pause, it is seeked back to the
            // paused primary's position while the room stays Watching.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 59 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var seek = _issuer.Issued.Single(i => i.command == RemoteCommands.Seek);
            Assert.Equal("u2", seek.userId);
            Assert.Equal(51 * SessionSnapshot.TicksPerSecond, seek.positionTicks);
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);

            // The seek lands without being reinterpreted as a manual seek.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(1, _issuer.Issued.Count(i => i.command == RemoteCommands.Seek));
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
        }

        [Fact]
        public void WatchingTick_PausePropagation_SmallDifference_DoesNotSeek()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);

            // Both pause; the follower is within the 2s seek tolerance of the
            // paused anchor, so no alignment seek is needed.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Contains(_issuer.Issued, i => i.userId == "u2" && i.command == RemoteCommands.Pause);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
        }

        [Fact]
        public void WatchingTick_PauseAlign_AbortsWhenAnchorResumes()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _rooms.GetRuntime(room.Id).AckLatencySeconds["u2"] = 10.0;

            // Primary pauses; alignment is deferred until the secondary
            // confirms its pause.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 55 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Contains(_issuer.Issued, i => i.userId == "u2" && i.command == RemoteCommands.Pause);
            Assert.Single(_rooms.GetRuntime(room.Id).PauseAlign);

            // The anchor resumes before the secondary pauses: the stale target
            // must be dropped and no seek may be issued.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 56 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.DoesNotContain(_issuer.Issued, i => i.command == RemoteCommands.Seek);
            Assert.Empty(_rooms.GetRuntime(room.Id).PauseAlign);
        }

        [Fact]
        public void WatchingTick_PauseAlign_UsesLatestSettledAnchorPosition()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _rooms.GetRuntime(room.Id).AckLatencySeconds["u2"] = 10.0;

            // Primary pauses at 50.0s; follower is still playing at 56.0s.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 56 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            // Primary settles 0.8s further at 50.8s while paused; follower confirms pause at 56.5s.
            long settledAnchorTicks = 508 * SessionSnapshot.TicksPerSecond / 10;
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: settledAnchorTicks),
                Snapshot("s2", "u2", paused: true, position: 565 * SessionSnapshot.TicksPerSecond / 10));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Contains(_issuer.Issued, i =>
                i.userId == "u2" &&
                i.command == RemoteCommands.Seek &&
                i.positionTicks == settledAnchorTicks);
        }

        [Fact]
        public void PauseAlignSeekPending_AnchorResume_RebuildsBarrierBeforeUnpause()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _rooms.GetRuntime(room.Id).AckLatencySeconds["u2"] = 10.0;

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 59 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 51 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 59 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RemoteCommands.Seek, runtime.Pending["u2"].Command);
            int issuedBeforeAnchorResume = _issuer.Issued.Count;

            // The anchor resumes while the follower's Seek is still pending.
            // The resume must not overwrite that Pending Seek with Unpause, and
            // the rebuilt barrier must pause the resumed anchor in the same poll.
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 52 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 59 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var rebuilt = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Barrier, rebuilt.State);
            Assert.Equal(BarrierStage.Pause, runtime.Barrier.Stage);
            Assert.Equal("u1", runtime.Barrier.AnchorUserId);
            Assert.Equal(RemoteCommands.Pause, runtime.Pending["u1"].Command);
            Assert.Contains(
                _issuer.Issued.Skip(issuedBeforeAnchorResume),
                issued => issued.userId == "u1" && issued.command == RemoteCommands.Pause);
            Assert.DoesNotContain(
                _issuer.Issued.Skip(issuedBeforeAnchorResume),
                issued => issued.command == RemoteCommands.Unpause);

            // Complete the rebuilt Pause -> Seek -> acknowledgement -> Restore
            // path; only now is Unpause allowed to be issued.
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 52 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 59 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Pause acknowledgement enters Seek and issues Seek
            Assert.Equal(BarrierStage.Seek, runtime.Barrier.Stage);
            Assert.Equal(RemoteCommands.Seek, runtime.Pending["u2"].Command);
            Assert.DoesNotContain(
                _issuer.Issued.Skip(issuedBeforeAnchorResume),
                issued => issued.command == RemoteCommands.Unpause);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 52 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 52 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now); // Seek acknowledgement enters Restore and issues Unpause
            Assert.Contains(
                _issuer.Issued.Skip(issuedBeforeAnchorResume),
                issued => issued.command == RemoteCommands.Unpause);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 52 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 52 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(RoomState.Watching, runtime.State);
        }

        [Fact]
        public void WaitingPauseImmediateFailure_IsCooledBoundedAndRecoversOnIdentityOrCapabilityChange()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            _issuer.FailuresRemaining = 1000;
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "i1"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i2"));

            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));

            // A short polling interval must not resend an immediately failed
            // Pause before the retry cooldown.
            _clock.Advance(0.5);
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));

            _clock.Advance(SyncConstants.WaitingPauseRetryDelaySeconds - 0.5);
            engine.PollOnce(_clock.Now);
            Assert.Equal(4, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));
            _clock.Advance(SyncConstants.WaitingPauseRetryDelaySeconds);
            engine.PollOnce(_clock.Now);
            Assert.Equal(6, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));

            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal("waiting pause retry limit reached", runtime.Error);
            int issuedAtLimit = _issuer.Issued.Count(i => i.command == RemoteCommands.Pause);
            _clock.Advance(100);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "i1",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i2",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)));
            engine.PollOnce(_clock.Now);
            Assert.Equal(issuedAtLimit, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));

            Assert.True(runtime.WaitingPauseRetries["u1"].Exhausted);
            Assert.True(runtime.WaitingPauseRetries["u2"].Exhausted);

            // Changing only one identity permits that user to retry. The other
            // exhausted user must remain suppressed and must keep the limit
            // error visible.
            SetCandidates(
                Snapshot("s1-reconnected", "u1", paused: false, position: 0, itemId: "i1",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "i2",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)));
            _clock.Advance(0.1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(issuedAtLimit + 1, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));
            Assert.False(runtime.WaitingPauseRetries["u1"].Exhausted);
            Assert.Equal(1, runtime.WaitingPauseRetries["u1"].Attempts);
            Assert.True(runtime.WaitingPauseRetries["u2"].Exhausted);
            Assert.Equal("waiting pause retry limit reached", runtime.Error);

            // Only after the second exhausted user's identity changes may the
            // limit error clear and a new retry cycle begin for that user.
            SetCandidates(
                Snapshot("s1-reconnected", "u1", paused: false, position: 0, itemId: "i1",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)),
                Snapshot("s2-reconnected", "u2", paused: false, position: 0, itemId: "i2",
                    lastActivityDateUtc: _clock.Now.AddSeconds(-1)));
            _clock.Advance(0.1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(issuedAtLimit + 2, _issuer.Issued.Count(i => i.command == RemoteCommands.Pause));
            Assert.False(runtime.WaitingPauseRetries["u1"].Exhausted);
            Assert.False(runtime.WaitingPauseRetries["u2"].Exhausted);
            Assert.NotEqual("waiting pause retry limit reached", runtime.Error);
        }

        [Fact]
        public void MediaHandoff_PrimaryChangesToNewItem_RequestsOnceThenUsesBarrier()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b", lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            Assert.Single(issuer.PlayItems);
            Assert.Equal("item-b", issuer.PlayItems[0].itemId);

            engine.PollOnce(_clock.Now);
            Assert.Single(issuer.PlayItems);

            ConfirmAutomaticHandoffReady(engine, "s1", "item-b", 50 * SessionSnapshot.TicksPerSecond);
            Assert.Single(issuer.PlayItems);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b", lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b", lastActivityDateUtc: _clock.Now));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b", lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b", lastActivityDateUtc: _clock.Now));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
        }

        [Fact]
        public void MediaHandoff_ParticipantAlreadyAtTarget_SkipsPlayItem()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var infos = new List<string>();
            var engine = CreateHandoffEngine(issuer, CreateLogManager(new List<string>(), infos).Object);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();
            infos.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
            var trace = infos.Where(message => message.StartsWith("WT_HANDOFF", StringComparison.Ordinal)).ToList();
            Assert.DoesNotContain(trace, message => message.Contains("event=attempt ") ||
                message.Contains("event=dispatch "));
            Assert.Contains(trace, message => message.Contains("event=target_confirmed ") &&
                message.Contains("requestHash=none"));
        }

        [Fact]
        public void MediaHandoff_StopThenPrimaryStartsNewItemInsideGrace_SkipsStopSideEffects()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.Commands.Clear();
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            _clock.Advance(0.5);
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            Assert.Single(issuer.PlayItems);
            Assert.DoesNotContain(issuer.Commands, command => command.command == RemoteCommands.Pause);
        }

        [Fact]
        public void MediaHandoff_PrimaryStartsNewItemAfterStopGrace_RecoversWithinCandidateWindow()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.Commands.Clear();
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);

            // The replacement session arrives just after the 2-second stop
            // debounce, matching the observed ~2.1s same-round boundary.
            _clock.Advance(2.1);
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));

            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Handoff, result.State);
            Assert.Single(issuer.PlayItems);
            Assert.Equal("u2", issuer.PlayItems[0].userId);
            Assert.Equal("item-b", issuer.PlayItems[0].itemId);
            Assert.DoesNotContain(issuer.Commands, command => command.command == RemoteCommands.Pause);
        }

        [Theory]
        [InlineData(4.0)]
        [InlineData(7.0)]
        public void MediaHandoff_PrimaryStartsNewItemAfterStopConfirmation_RecoversWithinTenSeconds(double replacementAfterSeconds)
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.Commands.Clear();
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);

            _clock.Advance(2.1);
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Contains(issuer.Commands, command => command.userId == "u2" && command.command == RemoteCommands.Pause);

            _clock.Advance(replacementAfterSeconds - 2.1);
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b", lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            Assert.Single(issuer.PlayItems);

            ConfirmAutomaticHandoffReady(engine, "s1-new", "item-b", 50 * SessionSnapshot.TicksPerSecond);

            SetCandidates(
                Snapshot("s1-new", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b", lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b", lastActivityDateUtc: _clock.Now));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b", lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b", lastActivityDateUtc: _clock.Now));

            RoomState finalState = RoomState.Barrier;
            for (int attempt = 0; attempt < 5 && finalState != RoomState.Watching; attempt++)
            {
                _clock.Advance(1);
                finalState = engine.PollOnce(_clock.Now).Single().State;
            }

            Assert.Equal(RoomState.Watching, finalState);
            Assert.Single(issuer.PlayItems);
            Assert.DoesNotContain(issuer.CommandDetails,
                command => command.command == RemoteCommands.Seek && command.itemId != "item-b");
        }

        [Theory]
        [InlineData(true, 0.5)]
        [InlineData(false, 0.5)]
        [InlineData(true, 3.3)]
        [InlineData(false, 3.3)]
        [InlineData(true, 7.0)]
        [InlineData(false, 7.0)]
        public void MediaHandoff_RawControlFlap_RetainsBoundCandidateUntilControlReturns(
            bool dropsAtFirstStop, double primaryReturnsAfter)
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            using var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            var runtime = _rooms.GetRuntime(room.Id);
            _clock.Advance(1);
            var started = _clock.Now;
            SetCandidates(LateFollowParticipant(rawControl: !dropsAtFirstStop));
            engine.PollOnce(_clock.Now);
            if (dropsAtFirstStop)
                Assert.Single(SyncDiagnostics.Build(room, runtime, "server-1", "test", "waiting", _clock.Now).Events,
                    e => e.Type == "primary_transition_waiting");
            if (!dropsAtFirstStop)
            {
                _clock.Advance(0.2);
                SetCandidates(LateFollowParticipant(rawControl: false));
                engine.PollOnce(_clock.Now);
            }
            Assert.NotNull(GetRecoveryProperty(runtime, "PrimaryItemTransitionCandidate"));

            _clock.Advance(primaryReturnsAfter - (_clock.Now - started).TotalSeconds);
            SetCandidates(
                Snapshot("s1-new", "u1", false, 0, itemId: "item-b"),
                LateFollowParticipant(rawControl: false));
            engine.PollOnce(_clock.Now);
            Assert.Empty(issuer.PlayItems);
            Assert.Empty(issuer.Commands);
            Assert.NotNull(GetRecoveryProperty(runtime, "PrimaryItemTransitionCandidate"));
            // An additional poll must not let generic Waiting/error handling
            // discard the retained old-item identity.
            _clock.Advance(0.1);
            engine.PollOnce(_clock.Now);
            Assert.Empty(issuer.PlayItems);
            Assert.Empty(issuer.Commands);

            _clock.Advance(0.1);
            SetCandidates(
                Snapshot("s1-new", "u1", false, 0, itemId: "item-b"),
                LateFollowParticipant(rawControl: true));
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            Assert.Single(issuer.PlayItems);
            Assert.Equal(("u2", "item-b", "s2", "i1"), issuer.PlayItems[0]);
            Assert.Null(GetRecoveryProperty(runtime, "PrimaryItemTransitionCandidate"));
            engine.PollOnce(_clock.Now);
            Assert.Single(issuer.PlayItems);
            Assert.Single(SyncDiagnostics.Build(room, runtime, "server-1", "test", "waiting", _clock.Now).Events,
                e => e.Type == "primary_transition_waiting");
        }

        [Theory]
        [InlineData(9.999, true)]
        [InlineData(10.0, false)]
        [InlineData(10.1, false)]
        public void MediaHandoff_RawControlFlap_UsesOriginalAbsoluteDeadline(double restoredAt, bool follows)
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            using var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            _clock.Advance(1);
            var started = _clock.Now;
            SetCandidates(LateFollowParticipant(rawControl: false));
            engine.PollOnce(_clock.Now);
            foreach (var offset in new[] { 2.1, 4.0, 7.0, 9.0 })
            {
                _clock.Advance(offset - (_clock.Now - started).TotalSeconds);
                SetCandidates(LateFollowParticipant(rawControl: offset == 4.0));
                engine.PollOnce(_clock.Now);
            }
            _clock.Advance(restoredAt - (_clock.Now - started).TotalSeconds);
            SetCandidates(Snapshot("s1-new", "u1", false, 0, itemId: "item-b"), LateFollowParticipant(true));
            engine.PollOnce(_clock.Now);
            Assert.Equal(follows ? 1 : 0, issuer.PlayItems.Count);
        }

        [Theory]
        [InlineData("stopped")]
        [InlineData("missing")]
        [InlineData("session")]
        [InlineData("item")]
        [InlineData("capability")]
        [InlineData("runtime")]
        [InlineData("runtime-change")]
        [InlineData("rate")]
        [InlineData("membership")]
        [InlineData("ambiguous")]
        public void MediaHandoff_RawControlFlap_InvalidParticipantCannotReviveCandidate(string change)
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            using var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            _clock.Advance(1);
            SetCandidates(LateFollowParticipant(true));
            engine.PollOnce(_clock.Now);
            _clock.Advance(2.1);
            SetCandidates(LateFollowParticipant(false));
            engine.PollOnce(_clock.Now);
            Assert.NotNull(GetRecoveryProperty(_rooms.GetRuntime(room.Id), "PrimaryItemTransitionCandidate"));
            SessionSnapshot participant = LateFollowParticipant(false);
            if (change == "stopped") participant = Snapshot("s2", "u2", false, 0, stopped: true);
            if (change == "session") participant = Snapshot("s2-new", "u2", false, 50 * SessionSnapshot.TicksPerSecond);
            if (change == "item") participant = Snapshot("s2", "u2", false, 0, itemId: "item-c");
            if (change == "capability") participant = Snapshot("s2", "u2", false, 50 * SessionSnapshot.TicksPerSecond, supportsRemoteControl: false);
            if (change == "runtime") participant = new SessionSnapshot("s2", "u2", "i1", "m1", 0, 0, false, 1, false, false, participant.Capabilities);
            if (change == "runtime-change") participant = new SessionSnapshot("s2", "u2", "i1", "m1", 0, 200 * SessionSnapshot.TicksPerSecond, false, 1, false, false, participant.Capabilities);
            if (change == "rate") participant = Snapshot("s2", "u2", false, 50 * SessionSnapshot.TicksPerSecond, playbackRate: 1.5,
                supportsRemoteControl: false, capabilities: participant.Capabilities);
            if (change == "membership")
            {
                Assert.True(_rooms.LeaveParticipant(room.Id, "u2"));
                Assert.True(_rooms.SetParticipantJoined(room.Id, "u2", joined: true));
            }
            SetCandidates(change == "missing" ? Array.Empty<SessionSnapshot>() :
                change == "ambiguous" ? new[] {
                    Snapshot("s2-other-a", "u2", false, 0), Snapshot("s2-other-b", "u2", false, 0) } : new[] { participant });
            _clock.Advance(0.1);
            engine.PollOnce(_clock.Now);
            Assert.Null(GetRecoveryProperty(_rooms.GetRuntime(room.Id), "PrimaryItemTransitionCandidate"));

            SetCandidates(Snapshot("s1-new", "u1", false, 0, itemId: "item-b"), LateFollowParticipant(true));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Empty(issuer.PlayItems);
        }

        [Theory]
        [InlineData("Pause")]
        [InlineData("DisplayMessage")]
        [InlineData("MoveUp")]
        [InlineData("")]
        public void MediaHandoff_OmittedPlaystateCommandsStillRequireRawPermission(string advertised)
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            using var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            var capabilities = new SessionCapabilityReport(true,
                advertised.Length == 0 ? Array.Empty<string>() : new[] { advertised });
            SessionSnapshot Peer(bool raw) => Snapshot("s2", "u2", false,
                50 * SessionSnapshot.TicksPerSecond, supportsRemoteControl: raw, capabilities: capabilities);
            _clock.Advance(1);
            SetCandidates(Peer(false));
            engine.PollOnce(_clock.Now);
            Assert.NotNull(GetRecoveryProperty(_rooms.GetRuntime(room.Id), "PrimaryItemTransitionCandidate"));
            _clock.Advance(3.3);
            SetCandidates(Snapshot("s1-new", "u1", false, 0, itemId: "item-b"), Peer(false));
            for (int i = 0; i < 3; i++) {
                engine.PollOnce(_clock.Now); _clock.Advance(.1);
                Assert.Empty(issuer.Commands); Assert.Empty(issuer.PlayItems);
            }
            Assert.NotNull(GetRecoveryProperty(_rooms.GetRuntime(room.Id), "PrimaryItemTransitionCandidate"));
            SetCandidates(Snapshot("s1-new", "u1", false, 0, itemId: "item-b"), Peer(true));
            engine.PollOnce(_clock.Now);
            Assert.Single(issuer.PlayItems);
            Assert.Equal(("u2", "item-b", "s2", "i1"), issuer.PlayItems[0]);
        }

        [Fact]
        public void MediaHandoff_RawControlFlap_PrimaryReturnsToSourceClearsCandidate()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            using var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            _clock.Advance(1);
            SetCandidates(LateFollowParticipant(false));
            engine.PollOnce(_clock.Now);
            _clock.Advance(2.1);
            engine.PollOnce(_clock.Now);
            SetCandidates(Snapshot("s1", "u1", false, 0), LateFollowParticipant(false));
            _clock.Advance(0.1);
            engine.PollOnce(_clock.Now);
            Assert.Null(GetRecoveryProperty(_rooms.GetRuntime(room.Id), "PrimaryItemTransitionCandidate"));
            SetCandidates(Snapshot("s1", "u1", false, 0, itemId: "item-b"), LateFollowParticipant(true));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_RawControlFlap_ConfirmsOnlyPrimaryStopWithoutSendingPause()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var infos = new List<string>();
            using var engine = CreateHandoffEngine(issuer, CreateLogManager(new List<string>(), infos).Object);
            EnterWatchingWithIssuer(engine, room, issuer);
            SetCandidates(LateFollowParticipant(false));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(2.0);
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            var stops = infos.Where(message => message.Contains("playback stopped by")).ToList();
            Assert.Single(stops);
            Assert.Contains("playback stopped by u1;", stops[0]);
            Assert.Empty(issuer.Commands);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_RawControlFlap_DirectTransitionAndRetryWaitForRawControl()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            using var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            SetCandidates(Snapshot("s1", "u1", false, 0, itemId: "item-b"), LateFollowParticipant(false));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Empty(issuer.PlayItems);
            Assert.Empty(issuer.Commands);
            SetCandidates(Snapshot("s1", "u1", false, 0, itemId: "item-b"), LateFollowParticipant(true));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Single(issuer.PlayItems);
            SetCandidates(Snapshot("s1", "u1", false, 0, itemId: "item-b"), LateFollowParticipant(false));
            _clock.Advance(SyncConstants.PendingTimeoutSeconds + 0.1);
            engine.PollOnce(_clock.Now);
            Assert.Single(issuer.PlayItems);
            Assert.Empty(issuer.Commands);
            SetCandidates(Snapshot("s1", "u1", false, 0, itemId: "item-b"), LateFollowParticipant(true));
            _clock.Advance(0.1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, issuer.PlayItems.Count);
        }

        [Theory]
        [InlineData("capability")]
        [InlineData("participant-session")]
        [InlineData("participant-item")]
        [InlineData("primary-session")]
        [InlineData("primary-item")]
        [InlineData("missing")]
        [InlineData("stopped")]
        [InlineData("runtime")]
        public void MediaHandoff_RawControlFlap_RecoveredHandoffMustRevalidateHeldIdentity(string change)
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            using var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            SetCandidates(Snapshot("s1", "u1", false, 0, itemId: "item-b"), LateFollowParticipant(false));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Empty(issuer.PlayItems);
            var primary = Snapshot(change == "primary-session" ? "s1-new" : "s1", "u1", false, 0,
                itemId: change == "primary-item" ? "item-c" : "item-b");
            var participant = Snapshot(change == "participant-session" ? "s2-new" : "s2", "u2", false, 50 * SessionSnapshot.TicksPerSecond,
                itemId: change == "participant-item" ? "item-c" : "i1", stopped: change == "stopped",
                capabilities: change == "capability" ? new SessionCapabilityReport(false, Array.Empty<string>()) : null);
            if (change == "runtime") participant = new SessionSnapshot("s2", "u2", "i1", "m1", 0,
                200 * SessionSnapshot.TicksPerSecond, false, 1, false, true, participant.Capabilities);
            SetCandidates(change == "missing" ? new[] { primary } : new[] { primary, participant });
            _clock.Advance(1);
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
            Assert.Empty(issuer.Commands);
        }

        [Fact]
        public void MediaHandoff_RawControlFlap_HandoffDeadlineCannotRenewOnRecovery()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            using var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            SetCandidates(Snapshot("s1", "u1", false, 0, itemId: "item-b"), LateFollowParticipant(false));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(SyncConstants.MediaHandoffTimeoutSeconds);
            SetCandidates(Snapshot("s1", "u1", false, 0, itemId: "item-b"),
                Snapshot("s2", "u2", false, 0, itemId: "item-b"));
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
            Assert.Empty(issuer.Commands);
        }

        [Theory]
        [InlineData("server")]
        [InlineData("reset")]
        [InlineData("snapshot-protection")]
        public void MediaHandoff_RawControlFlap_LifecycleChangeClearsCandidate(string change)
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            string server = "server-1";
            using var engine = new SyncEngine(_rooms, _provider, issuer, () => server, () => _clock.Now,
                notifyOnSyncActions: false, notifyOtherOnPlaybackStop: false);
            EnterWatchingWithIssuer(engine, room, issuer);
            SetCandidates(LateFollowParticipant(false));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.NotNull(GetRecoveryProperty(runtime, "PrimaryItemTransitionCandidate"));
            if (change == "server")
            {
                server = "other-server";
                engine.PollOnce(_clock.Now);
                server = "server-1";
            }
            else if (change == "reset") runtime.ResetToWaiting();
            else typeof(RoomRuntime).GetMethod("EnterSnapshotUnavailableProtection", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(runtime, null);
            Assert.Null(GetRecoveryProperty(runtime, "PrimaryItemTransitionCandidate"));
            SetCandidates(Snapshot("s1-new", "u1", false, 0, itemId: "item-b"), LateFollowParticipant(true));
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_RawControlFlap_WaitingNeverDispatchesToCachedOnlyControl()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            using var engine = CreateHandoffEngine(issuer);
            for (int poll = 0; poll < 12; poll++)
            {
                SetCandidates(
                    Snapshot("s1", "u1", false, 0, supportsRemoteControl: false,
                        capabilities: LateFollowParticipant(false).Capabilities, lastActivityDateUtc: _clock.Now),
                    Snapshot("s2", "u2", false, 0, supportsRemoteControl: false,
                        capabilities: LateFollowParticipant(false).Capabilities, lastActivityDateUtc: _clock.Now));
                engine.PollOnce(_clock.Now);
                _clock.Advance(4);
            }
            Assert.Equal(RoomState.Waiting, _rooms.GetRuntime(room.Id).State);
            Assert.Empty(issuer.Commands);
            Assert.Empty(issuer.PlayItems);
            Assert.Empty(_rooms.GetRuntime(room.Id).Pending);
        }

        private static SessionSnapshot LateFollowParticipant(bool rawControl)
        {
            return Snapshot("s2", "u2", false, 50 * SessionSnapshot.TicksPerSecond,
                supportsRemoteControl: rawControl,
                capabilities: new SessionCapabilityReport(true, new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek }));
        }

        [Fact]
        public void MediaHandoff_LatePrimaryItemTransitionExpiresWithoutPlayItem()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.Commands.Clear();
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(2.1);
            var stopResult = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Waiting, stopResult.State);
            int pauseCountAtStopConfirmation =
                issuer.Commands.Count(command => command.command == RemoteCommands.Pause);
            Assert.Equal(1, pauseCountAtStopConfirmation);

            _clock.Advance(8.0);
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_LatePrimaryReplacementWithoutRemoteControl_DoesNotPlayItem()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.Commands.Clear();
            issuer.PlayItems.Clear();

            SetCandidates(Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(2.1);
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond,
                    itemId: "item-b", supportsRemoteControl: false),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));

            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_LatePrimaryTransitionParticipantChangesItem_DoesNotPlayItem()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.Commands.Clear();
            issuer.PlayItems.Clear();

            SetCandidates(Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(2.1);
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-c"));

            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_LatePrimaryTransitionParticipantChangesSession_DoesNotPlayItem()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();

            SetCandidates(Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(2.1);
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2-new", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));

            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_LatePrimaryTransitionClearedWhenRoomMembershipChanges()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.Commands.Clear();
            issuer.PlayItems.Clear();

            SetCandidates(Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.True(_rooms.LeaveParticipant(room.Id, "u2"));
            Assert.True(_rooms.SetParticipantJoined(room.Id, "u2", joined: true));
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            _clock.Advance(1);

            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_LatePrimaryTransitionRequiresParticipantObservation()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();

            SetCandidates();
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(3.1);
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));

            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_LatePrimaryTransitionParticipantStops_ClearsCandidate()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();

            SetCandidates(Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            SetCandidates(Snapshot("s2", "u2", paused: false,
                position: 50 * SessionSnapshot.TicksPerSecond, stopped: true));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(2.1);
            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));

            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_LatePrimaryTransitionPrimaryReturnsToSource_ClearsCandidate()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();

            SetCandidates(Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"));
            _clock.Advance(1);

            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_ParticipantChangesItem_DoesNotFollowParticipant()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "i1"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-c"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void MediaHandoff_PlayItemFailureIsBoundedAndCanRecover()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer { FailPlayItem = true };
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            _clock.Advance(SyncConstants.PendingRetryGraceSeconds);
            var failed = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, failed.State);
            Assert.Equal("media handoff play item failed", failed.Error);
            Assert.Null(_rooms.GetRuntime(room.Id).Handoff);
            Assert.Equal(2, issuer.PlayItems.Count);

            issuer.FailPlayItem = false;
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Equal("accepted", _rooms.RequestParticipantResync(room.Id, "u2", () => "server-1", _clock.Now).Status);
            Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
        }

        [Fact]
        public void MediaHandoff_PlayItemConfirmationTimeoutIsBounded()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(SyncConstants.PendingTimeoutSeconds + 0.1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(SyncConstants.PendingTimeoutSeconds + 0.1);
            var failed = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, failed.State);
            Assert.Equal("media handoff play item failed", failed.Error);
            Assert.Null(_rooms.GetRuntime(room.Id).Handoff);
            Assert.Equal(2, issuer.PlayItems.Count);
        }

        [Fact]
        public void MediaHandoff_WithoutPlayItemIssuerFailsClosed()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatching(engine, room);
            _issuer.Issued.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            var failed = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, failed.State);
            Assert.Equal("media handoff play item issuer unavailable", failed.Error);
            Assert.Null(_rooms.GetRuntime(room.Id).Handoff);
            Assert.Empty(_issuer.Issued);
        }

        [Fact]
        public void MediaHandoff_TargetChangeSupersedesOldOperationAndIgnoresLateTarget()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-c"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, issuer.PlayItems.Count);
            Assert.Equal("item-c", _rooms.GetRuntime(room.Id).Handoff.TargetItemId);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            Assert.Equal(2, issuer.PlayItems.Count);
        }

        [Fact]
        public void MediaHandoff_PrimarySessionRebindCancelsAutomaticHold()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Single(issuer.PlayItems);
            Assert.Null(_rooms.GetRuntime(room.Id).Handoff);
            Assert.Equal(RoomState.Waiting, _rooms.GetRuntime(room.Id).State);
        }

        [Fact]
        public void MediaHandoff_ParticipantChangesToThirdItemWhilePending_CancelsHandoff()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            issuer.PlayItems.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            Assert.Single(issuer.PlayItems);
            Assert.Equal("item-b", issuer.PlayItems[0].itemId);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-c"));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();
            var runtime = _rooms.GetRuntime(room.Id);

            Assert.Equal(RoomState.Waiting, result.State);
            Assert.Null(runtime.Handoff);
            Assert.Equal("media handoff participant changed item", runtime.Error);
            Assert.Single(issuer.PlayItems);
            Assert.DoesNotContain(issuer.PlayItems, item => item.userId == "u1");
            Assert.DoesNotContain(issuer.Commands, command => command.userId == "u1" && command.command == RemoteCommands.PlayItem);
        }

        [Fact]
        public void ParticipantResync_DifferentItem_HandsOffOnlyParticipantThenStartsBarrier()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);

            var accepted = _rooms.RequestParticipantResync(
                room.Id, "u2", () => "server-1", _clock.Now);
            Assert.Equal("accepted", accepted.Status);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 10 * SessionSnapshot.TicksPerSecond, itemId: "item-c"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            var play = Assert.Single(issuer.PlayItems);
            Assert.Equal("u2", play.userId);
            Assert.Equal("item-b", play.itemId);
            Assert.DoesNotContain(issuer.PlayItems, item => item.userId == "u1");

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
            Assert.Single(issuer.PlayItems);
        }

        [Fact]
        public void ParticipantResync_AlreadyAtPrimaryItem_SkipsPlayItem()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            Assert.Equal("accepted", _rooms.RequestParticipantResync(
                room.Id, "u2", () => "server-1", _clock.Now).Status);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
            Assert.Empty(issuer.PlayItems);
        }

        [Fact]
        public void ParticipantResync_RequestedByPrimary_StillTargetsOnlyNonPrimary()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            Assert.Equal("accepted", _rooms.RequestParticipantResync(
                room.Id, "u1", () => "server-1", _clock.Now).Status);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 10 * SessionSnapshot.TicksPerSecond, itemId: "item-c"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Single(issuer.PlayItems);
            Assert.Equal("u2", issuer.PlayItems[0].userId);
            Assert.DoesNotContain(issuer.PlayItems, item => item.userId == "u1");
        }

        [Fact]
        public void ParticipantResync_FailureClearsRequestAndSecondRequestCanRecover()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer { FailPlayItem = true };
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            Assert.Equal("accepted", _rooms.RequestParticipantResync(
                room.Id, "u2", () => "server-1", _clock.Now).Status);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 10 * SessionSnapshot.TicksPerSecond, itemId: "item-c"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(SyncConstants.PendingRetryGraceSeconds);
            var failed = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Waiting, failed.State);
            Assert.Null(_rooms.GetRuntime(room.Id).Handoff);
            Assert.Null(GetInternalProperty(_rooms.GetRuntime(room.Id), "ParticipantResyncRequestedUserId"));

            issuer.FailPlayItem = false;
            _clock.Advance(SyncConstants.ParticipantResyncCooldownSeconds + 0.1);
            Assert.Equal("accepted", _rooms.RequestParticipantResync(
                room.Id, "u2", () => "server-1", _clock.Now).Status);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 10 * SessionSnapshot.TicksPerSecond, itemId: "item-c"));
            _clock.Advance(1);
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            Assert.Equal(3, issuer.PlayItems.Count);
        }

        [Fact]
        public void ParticipantResync_IsBusyDuringMediaHandoffAndDoesNotClearIt()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var engine = CreateHandoffEngine(issuer);
            EnterWatchingWithIssuer(engine, room, issuer);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 10 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            var handoff = _rooms.GetRuntime(room.Id).Handoff;

            var result = _rooms.RequestParticipantResync(
                room.Id, "u2", () => "server-1", _clock.Now.AddSeconds(1));
            Assert.Equal("busy", result.Status);
            Assert.Same(handoff, _rooms.GetRuntime(room.Id).Handoff);
        }

        private static object GetInternalProperty(RoomRuntime runtime, string name)
        {
            return typeof(RoomRuntime).GetProperty(
                name,
                BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(runtime);
        }

        [Fact]
        public void MediaHandoffTrace_NormalAttemptLogsOneAttemptAndAcceptedResult()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var infos = new List<string>();
            var engine = CreateHandoffEngine(issuer, CreateLogManager(new List<string>(), infos).Object);
            EnterWatchingWithIssuer(engine, room, issuer);
            infos.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Single(infos, message => message.Contains("event=attempt "));
            Assert.Single(infos, message => message.Contains("event=issue_result ") &&
                message.Contains("accepted=true") && message.Contains("result=accepted"));
            var trace = infos.Where(message => message.StartsWith("WT_HANDOFF", StringComparison.Ordinal)).ToList();
            Assert.DoesNotContain(trace, message => message.Contains("item-b"));
            Assert.Contains(trace, message => message.Contains("operationHash=") &&
                message.Contains("requestHash="));
        }

        [Fact]
        public void MediaHandoffTrace_ConfirmationTimeoutAndRetryHaveDistinctRequests()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var infos = new List<string>();
            var engine = CreateHandoffEngine(issuer, CreateLogManager(new List<string>(), infos).Object);
            EnterWatchingWithIssuer(engine, room, issuer);
            infos.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(SyncConstants.PendingTimeoutSeconds + 0.1);
            engine.PollOnce(_clock.Now);

            var attempts = infos.Where(message => message.Contains("event=attempt ")).ToList();
            var requests = attempts
                .Select(message => message.Split(new[] { "requestHash=" }, StringSplitOptions.None)[1]
                    .Split(' ')[0])
                .ToList();
            Assert.Equal(2, attempts.Count);
            Assert.Equal(2, requests.Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(2, issuer.PlayItems.Count);
            Assert.Contains(infos, message => message.Contains("event=confirmation_timeout ") &&
                message.Contains("result=confirmation_timeout"));
        }

        [Fact]
        public void MediaHandoffTrace_TargetAndSessionChangesAreSeparated()
        {
            var room = CreateRoom();
            var issuer = new HandoffIssuer();
            var infos = new List<string>();
            var engine = CreateHandoffEngine(issuer, CreateLogManager(new List<string>(), infos).Object);
            EnterWatchingWithIssuer(engine, room, issuer);
            Assert.Equal("accepted", _rooms.RequestParticipantResync(room.Id, "u2", () => "server-1", _clock.Now).Status);
            infos.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-b"),
                Snapshot("s2-new", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1-new", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-c"),
                Snapshot("s2-new", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "item-a"));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Contains(infos, message => message.Contains("event=target_superseded "));
            Assert.Contains(infos, message => message.Contains("event=session_rebind ") &&
                message.Contains("role=primary"));
            Assert.Contains(infos, message => message.Contains("event=session_rebind ") &&
                message.Contains("role=participant"));
            Assert.Contains(infos, message => message.Contains("event=session_rebind ") &&
                message.Contains("role=primary") && message.Contains("generation=2"));
            Assert.Contains(infos, message => message.Contains("event=session_rebind ") &&
                message.Contains("role=participant") && message.Contains("generation=3"));
            var started = infos.Where(message => message.Contains("event=handoff_started "))
                .Select(message => message.Split(new[] { "operationHash=" }, StringSplitOptions.None)[1]
                    .Split(' ')[0])
                .ToList();
            Assert.True(started.Count >= 2);
            Assert.NotEqual(started[0], started[started.Count - 1]);
            Assert.Contains(infos, message => message.Contains("event=attempt ") &&
                message.Contains("generation=4") && message.Contains("attempt=1"));
            var trace = infos.Where(message => message.StartsWith("WT_HANDOFF", StringComparison.Ordinal)).ToList();
            Assert.DoesNotContain(trace, message => message.Contains("s1-new") ||
                message.Contains("s2-new") || message.Contains("item-c"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void MediaHandoffTrace_EngineAttemptAndIssuerDispatchShareRequestHash(
            bool confirmationTimeout)
        {
            var room = CreateRoom();
            var manager = new Mock<ISessionManager>();
            manager.Setup(m => m.SendPlaystateCommand(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlaystateRequest>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            manager.Setup(m => m.SendPlayCommand(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            var infos = new List<string>();
            var logger = new Mock<ILogger>();
            logger.Setup(l => l.Info(It.IsAny<string>(), It.IsAny<object[]>()))
                .Callback<string, object[]>((message, _) => infos.Add(message));
            var logManager = new Mock<ILogManager>();
            logManager.Setup(l => l.GetLogger(It.IsAny<string>())).Returns(logger.Object);

            using (var bridge = new SessionBridge(manager.Object))
            using (var engine = new SyncEngine(
                _rooms,
                _provider,
                new SessionBridgeCommandIssuer(bridge, logManager.Object),
                () => "server-1",
                () => _clock.Now,
                pollIntervalSeconds: 1.0,
                pauseOtherOnPlaybackStop: true,
                notifyOtherOnPlaybackStop: false,
                notifyOnSyncActions: false,
                messageIssuer: _messageIssuer,
                logManager: logManager.Object))
            {
                EnterWatching(engine, room);
                Assert.Equal("accepted", _rooms.RequestParticipantResync(room.Id, "u2", () => "server-1", _clock.Now).Status);
                infos.Clear();

                SetCandidates(
                    Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "43"),
                    Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "42"));
                _clock.Advance(1);
                engine.PollOnce(_clock.Now);

                if (confirmationTimeout)
                {
                    _clock.Advance(SyncConstants.PendingTimeoutSeconds + 0.1);
                    engine.PollOnce(_clock.Now);
                }

                var attempts = infos.Where(message => message.Contains("event=attempt ")).ToList();
                var dispatches = infos.Where(message => message.Contains("event=dispatch ")).ToList();
                var dispatchResults = infos.Where(message => message.Contains("event=dispatch_result ")).ToList();
                var expectedCalls = confirmationTimeout ? 2 : 1;
                Assert.Equal(expectedCalls, attempts.Count);
                Assert.Equal(expectedCalls, dispatches.Count);
                Assert.Equal(expectedCalls, dispatchResults.Count);
                var requests = new List<string>();
                for (var i = 0; i < expectedCalls; i++)
                {
                    var request = attempts[i].Split(new[] { "requestHash=" }, StringSplitOptions.None)[1]
                        .Split(' ')[0];
                    requests.Add(request);
                    Assert.Contains("requestHash=" + request, dispatches[i]);
                    Assert.Contains("requestHash=" + request, dispatchResults[i]);
                    Assert.Contains("result=returned", dispatchResults[i]);
                }
                Assert.Equal(expectedCalls, requests.Distinct(StringComparer.Ordinal).Count());

                SetCandidates(
                    Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "43"),
                    Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond, itemId: "43"));
                _clock.Advance(1);
                engine.PollOnce(_clock.Now);
                var confirmed = Assert.Single(infos, message => message.Contains("event=target_confirmed "));
                Assert.Contains("requestHash=" + requests[requests.Count - 1], confirmed);
                if (confirmationTimeout)
                {
                    manager.Verify(m => m.SendPlayCommand(
                        It.IsAny<string>(), "s2", It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
                        Times.Exactly(2));
                }
                else
                {
                    manager.Verify(m => m.SendPlayCommand(
                        It.IsAny<string>(), "s2", It.IsAny<PlayRequest>(), It.IsAny<CancellationToken>()),
                        Times.Once);
                }
            }
        }

        private void ConfirmAutomaticHandoffReady(SyncEngine engine, string primarySession, string item, long position)
        {
            SetCandidates(
                Snapshot(primarySession, "u1", false, position + SessionSnapshot.TicksPerSecond, itemId: item, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", false, position, itemId: item, lastActivityDateUtc: _clock.Now));
            _clock.Advance(1);
            Assert.Equal(RoomState.Handoff, engine.PollOnce(_clock.Now).Single().State);
            SetCandidates(
                Snapshot(primarySession, "u1", true, position + SessionSnapshot.TicksPerSecond, itemId: item, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", false, position + SessionSnapshot.TicksPerSecond, itemId: item, lastActivityDateUtc: _clock.Now));
            _clock.Advance(1);
            Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
        }

        private SyncEngine CreateHandoffEngine(HandoffIssuer issuer, ILogManager logManager = null)
        {
            return new SyncEngine(
                _rooms, _provider, issuer, () => "server-1", () => _clock.Now,
                pollIntervalSeconds: 1.0,
                pauseOtherOnPlaybackStop: true,
                notifyOtherOnPlaybackStop: false,
                notifyOnSyncActions: false,
                messageIssuer: _messageIssuer,
                logManager: logManager);
        }

        private void EnterWatchingWithIssuer(SyncEngine engine, Room room, HandoffIssuer issuer)
        {
            EnterWatching(engine, room);
            issuer.Commands.Clear();
            issuer.CommandDetails.Clear();
            issuer.PlayItems.Clear();
        }

        private SyncEngine CreateEngine(
            string serverId = "server-1",
            bool pauseOtherOnPlaybackStop = true,
            bool notifyOtherOnPlaybackStop = true,
            bool notifyOnSyncActions = false,
            IMessageIssuer messageIssuer = null,
            ILogManager logManager = null,
            Func<string, string> notificationLanguage = null)
        {
            var engine = new SyncEngine(
                _rooms, _provider, _issuer, () => serverId, () => _clock.Now,
                pollIntervalSeconds: 1.0,
                pauseOtherOnPlaybackStop: pauseOtherOnPlaybackStop,
                notifyOtherOnPlaybackStop: notifyOtherOnPlaybackStop,
                notifyOnSyncActions: notifyOnSyncActions,
                messageIssuer: messageIssuer ?? _messageIssuer,
                logManager: logManager, notificationLanguage: notificationLanguage);
            if ((messageIssuer ?? _messageIssuer) is RecordingMessageIssuer recording)
                recording.WaitForIdle = () => WaitForNotifications(engine);
            return engine;
        }

        private static void WaitForNotifications(SyncEngine engine)
        {
            var idle = (Task)typeof(SyncEngine).GetProperty("NotificationsIdle",
                BindingFlags.Instance | BindingFlags.NonPublic).GetValue(engine);
            Assert.True(idle.Wait(TimeSpan.FromSeconds(5)), "Notification queue did not become idle");
        }

        private static Mock<ILogManager> CreateLogManager(
            List<string> warnings,
            List<string> infos = null)
        {
            var logger = new Mock<ILogger>();
            logger.Setup(x => x.Warn(It.IsAny<string>(), It.IsAny<object[]>()))
                .Callback<string, object[]>((message, _) => warnings.Add(message));
            logger.Setup(x => x.Info(It.IsAny<string>(), It.IsAny<object[]>()))
                .Callback<string, object[]>((message, _) => infos?.Add(message));
            var logManager = new Mock<ILogManager>();
            logManager.Setup(x => x.GetLogger("WatchTogether.SyncEngine"))
                .Returns(logger.Object);
            return logManager;
        }

        private Room CreateRoom()
        {
            return _rooms.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { "u1", "u2" }, "u1");
        }

        private void EnterWatching(
            SyncEngine engine,
            Room room,
            long positionTicks = 50 * SessionSnapshot.TicksPerSecond)
        {
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: positionTicks),
                Snapshot("s2", "u2", paused: false, position: positionTicks));
            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: positionTicks),
                Snapshot("s2", "u2", paused: true, position: positionTicks));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: positionTicks),
                Snapshot("s2", "u2", paused: false, position: positionTicks));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            WaitForNotifications(engine);
            _issuer.Issued.Clear();
        }

        private void EnterWatchingPaused(SyncEngine engine, Room room, long positionSeconds)
        {
            EnterWatching(engine, room, positionSeconds * SessionSnapshot.TicksPerSecond);
            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: positionSeconds * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: positionSeconds * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: positionSeconds * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: positionSeconds * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            _issuer.Issued.Clear();
        }

        [Fact]
        public void WatchingTick_UserPause_ControlsPeerWithoutRoutineToast()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: true);
            EnterWatching(engine, room);
            _messageIssuer.Issued.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Contains(_issuer.Issued, issued => issued.userId == "u2" && issued.command == RemoteCommands.Pause);
            Assert.Empty(_messageIssuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Empty(_messageIssuer.Issued);
        }

        [Fact]
        public void WatchingTick_UserResume_ControlsPeerWithoutRoutineToast()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: true);
            EnterWatchingPaused(engine, room, 50);
            _messageIssuer.Issued.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Contains(_issuer.Issued, issued => issued.userId == "u2" && issued.command == RemoteCommands.Unpause);
            Assert.Empty(_messageIssuer.Issued);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            Assert.Empty(_messageIssuer.Issued);
        }

        [Fact]
        public void WatchingTick_ManualSeek_LeavesNotificationUntilCompletion()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: true);
            EnterWatching(engine, room);
            _messageIssuer.Issued.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 80 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);

            Assert.Empty(_messageIssuer.Issued);
        }

        [Fact]
        public void EnterWatching_NotifiesBothParticipantsOnce_WithThreeSecondTimeout()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: true);
            EnterWatching(engine, room);

            Assert.Equal(2, _messageIssuer.Issued.Count);
            Assert.Equal(new[] { "u1", "u2" }, _messageIssuer.Issued
                .Select(message => message.userId)
                .OrderBy(userId => userId));
            Assert.All(_messageIssuer.Issued, message =>
            {
                Assert.Equal("一起观看", message.header);
                Assert.Equal("播放进度已对齐", message.text);
                Assert.Equal(3000, message.timeoutMs);
            });

            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _messageIssuer.Issued.Count);
        }

        [Theory]
        [InlineData("en", "Watch Together", "Different videos")]
        [InlineData("zh-Hant", "一起觀看", "雙方開啟")]
        public void DifferentVideoNotice_UsesEachRecipientsLanguage(string language, string header, string body)
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: true, notificationLanguage: id => id == "u1" ? language : "zh");
            SetCandidates(Snapshot("s1", "u1", paused: false, position: 0, itemId: "a"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "b"));
            engine.PollOnce(_clock.Now);
            var messages = _messageIssuer.Issued;
            Assert.Equal(2, messages.Count);
            Assert.Equal(header, messages.Single(m => m.userId == "u1").header);
            Assert.Contains(body, messages.Single(m => m.userId == "u1").text);
            Assert.Equal("双方打开了不同视频，已暂停同步；请打开同一视频", messages.Single(m => m.userId == "u2").text);
        }

        [Fact]
        public void DifferentVideoNotice_IsDeduplicated_RearmedAfterRecovery_AndRequiresNonEmptyItems()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: true);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "a"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "b"));
            engine.PollOnce(_clock.Now);

            Assert.Equal(2, _messageIssuer.Issued.Count);
            Assert.Equal(new[] { "u1", "u2" }, _messageIssuer.Issued
                .Select(message => message.userId)
                .OrderBy(userId => userId));
            Assert.All(_messageIssuer.Issued, message =>
            {
                Assert.Equal("一起观看", message.header);
                Assert.Equal("双方打开了不同视频，已暂停同步；请打开同一视频", message.text);
                Assert.Equal(3000, message.timeoutMs);
            });

            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _messageIssuer.Issued.Count);

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "a"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "a"));
            engine.PollOnce(_clock.Now);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "a"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "b"));
            engine.PollOnce(_clock.Now);

            Assert.Equal(4, _messageIssuer.Issued.Count);
            Assert.All(_messageIssuer.Issued.Skip(2), message =>
            {
                Assert.Contains(message.userId, new[] { "u1", "u2" });
                Assert.Equal("一起观看", message.header);
                Assert.Equal("双方打开了不同视频，已暂停同步；请打开同一视频", message.text);
                Assert.Equal(3000, message.timeoutMs);
            });

            _messageIssuer.Issued.Clear();
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: ""),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "b"));
            engine.PollOnce(_clock.Now);
            Assert.DoesNotContain(
                _messageIssuer.Issued,
                message => message.text == "双方打开了不同视频，已暂停同步；请打开同一视频");
        }

        [Fact]
        public void DifferentVideoNotice_DisabledDoesNotConsumeEvent_EnablingNotifiesNextPoll()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: false);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, itemId: "a"),
                Snapshot("s2", "u2", paused: false, position: 0, itemId: "b"));
            engine.PollOnce(_clock.Now);

            Assert.Empty(_messageIssuer.Issued);

            engine.UpdateOptions(new SyncEngineOptions(1, true, true, true));
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _messageIssuer.Issued.Count);
            Assert.Equal(new[] { "u1", "u2" }, _messageIssuer.Issued
                .Select(message => message.userId)
                .OrderBy(userId => userId));
            Assert.All(_messageIssuer.Issued, message =>
            {
                Assert.Equal("一起观看", message.header);
                Assert.Equal("双方打开了不同视频，已暂停同步；请打开同一视频", message.text);
                Assert.Equal(3000, message.timeoutMs);
            });
        }

        [Fact]
        public void NotifyOnSyncActionsDisabled_SuppressesAutomaticRetryNotice()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: false);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0),
                Snapshot("s2", "u2", paused: false, position: 0));
            engine.PollOnce(_clock.Now);
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);
            _clock.Advance(4);
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);

            _clock.Advance(SyncConstants.AutomaticBarrierRetryDelaySeconds);
            Assert.Equal(RoomState.Barrier, engine.PollOnce(_clock.Now).Single().State);
            Assert.DoesNotContain(
                _messageIssuer.Issued,
                message => message.text == "正在自动重新同步，请稍候");
        }

        [Fact]
        public void NotifyOnSyncActionsDisabled_StopNoticeRemainsIndependent()
        {
            var room = CreateRoom();
            var engine = CreateEngine(notifyOnSyncActions: false, notifyOtherOnPlaybackStop: true);
            EnterWatching(engine, room);
            _messageIssuer.Issued.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 0, stopped: true),
                Snapshot("s2", "u2", paused: false, position: 0));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);

            var message = Assert.Single(_messageIssuer.Issued);
            Assert.Equal("u2", message.userId);
            Assert.Equal("一起观看", message.header);
            Assert.Equal("对方已停止播放，同步已暂停", message.text);
            Assert.Equal(3000, message.timeoutMs);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SyncActionMessageFailure_DoesNotChangePlaybackState(bool throwOnIssue)
        {
            var room = CreateRoom();
            _messageIssuer.ThrowOnIssue = throwOnIssue;
            _messageIssuer.ReturnFalse = !throwOnIssue;
            var engine = CreateEngine(notifyOnSyncActions: true);
            EnterWatching(engine, room);
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.Equal(2, _messageIssuer.Issued.Count); // Completion sends really exercised the failing issuer.
            _messageIssuer.Issued.Clear();

            SetCandidates(
                Snapshot("s1", "u1", paused: true, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: false, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            Assert.Equal(RoomState.Watching, _rooms.GetRuntime(room.Id).State);
            Assert.Contains(
                _issuer.Issued,
                issued => issued.userId == "u2" && issued.command == RemoteCommands.Pause);
            Assert.DoesNotContain(
                _issuer.Issued,
                issued => issued.userId == "u1" && issued.command == RemoteCommands.Pause);

            Assert.Empty(_messageIssuer.Issued);
        }

        [Fact]
        public void ConfirmedStop_AcknowledgedUnpauseDuringDebounceDoesNotSuppressPeerPause()
        {
            var room = CreateRoom();
            var engine = CreateEngine();
            EnterWatchingPaused(engine, room, 50);
            SetCandidates(
                Snapshot("s1", "u1", paused: false, position: 50 * SessionSnapshot.TicksPerSecond),
                Snapshot("s2", "u2", paused: true, position: 50 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            var runtime = _rooms.GetRuntime(room.Id);
            Assert.Equal(RemoteCommands.Unpause, runtime.Pending["u2"].Command);

            SetCandidates(Snapshot("s2", "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Equal(RemoteCommands.Unpause, runtime.Pending["u2"].Command);
            _issuer.Issued.Clear();
            _clock.Advance(2.1);
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            Assert.Single(_issuer.Issued, issue => issue.userId == "u2" && issue.command == RemoteCommands.Pause);
            Assert.Empty(runtime.Pending);
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);
            Assert.Single(_issuer.Issued);
        }

        [Theory]
        [InlineData("Pause", true, false)]
        [InlineData("Seek", true, false)]
        [InlineData("Unpause", false, false)]
        [InlineData("Seek", true, true)]
        public void ConfirmedStop_TerminatesPendingSequenceWhileRespectingCurrentTargetAndPauseOption(
            string pendingCommand, bool pauseEnabled, bool replacementSession)
        {
            var room = CreateRoom();
            var engine = CreateEngine(pauseOtherOnPlaybackStop: pauseEnabled);
            EnterWatching(engine, room);
            var runtime = _rooms.GetRuntime(room.Id);
            runtime.Pending["u2"] = new PendingCommand
            {
                UserId = "u2", SessionId = "s2", ItemId = "i1",
                Command = pendingCommand, PositionTicks = 55 * SessionSnapshot.TicksPerSecond,
                IssuedAtUtc = _clock.Now,
            };
            string currentSession = replacementSession ? "s2-replacement" : "s2";
            SetCandidates(Snapshot(currentSession, "u2", paused: false, position: 51 * SessionSnapshot.TicksPerSecond));
            _clock.Advance(1);
            engine.PollOnce(_clock.Now);
            _issuer.Issued.Clear();
            _clock.Advance(2.1);
            Assert.Equal(RoomState.Waiting, engine.PollOnce(_clock.Now).Single().State);
            if (pauseEnabled && !replacementSession)
            {
                var pause = Assert.Single(_issuer.Issued);
                Assert.Equal("u2", pause.userId);
                Assert.Equal("s2", pause.sessionId);
                Assert.Equal(RemoteCommands.Pause, pause.command);
            }
            else
            {
                // A replacement observed inside the stop window is itself a
                // stopped target; it must not inherit the old session's command.
                Assert.Empty(_issuer.Issued);
            }
            Assert.Empty(runtime.Pending);
            _clock.Advance(3);
            engine.PollOnce(_clock.Now);
            Assert.Equal(pauseEnabled && !replacementSession ? 1 : 0, _issuer.Issued.Count);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task PollOnce_UncooperativeTransportTimesOutAndNextRoomStillRuns(bool lateFault)
        {
            var first = CreateRoom();
            var second = _rooms.CreateRoom("server-1", "http://emby", "second", "admin-1",
                new[] { "u3", "u4" }, "u3");
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int blockedDispatches = 0;
            var manager = new Mock<ISessionManager>();
            manager.Setup(m => m.SendPlaystateCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<PlaystateRequest>(), It.IsAny<CancellationToken>()))
                .Returns<string, string, PlaystateRequest, CancellationToken>((_, sessionId, request, token) =>
                {
                    if (sessionId == "s1")
                    {
                        Interlocked.Increment(ref blockedDispatches);
                        entered.TrySetResult(true);
                        return release.Task;
                    }
                    return Task.CompletedTask;
                });
            using var bridge = new SessionBridge(manager.Object);
            var issuer = (SessionBridgeCommandIssuer)Activator.CreateInstance(
                typeof(SessionBridgeCommandIssuer), BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[] { bridge, null, TimeSpan.FromMilliseconds(100) }, null);
            using var engine = new SyncEngine(_rooms, _provider, issuer, () => "server-1", () => _clock.Now,
                notifyOtherOnPlaybackStop: false, notifyOnSyncActions: false);
            SetCandidates(
                Snapshot("s1", "u1", false, 0), Snapshot("s2", "u2", false, 0),
                Snapshot("s3", "u3", false, 0), Snapshot("s4", "u4", false, 0));
            try
            {
                var poll = Task.Run(() => engine.PollOnce(_clock.Now));
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var results = await poll.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(2, results.Count);
                Assert.Equal(RoomState.Waiting, _rooms.GetRuntime(first.Id).State);
                Assert.Equal(RoomState.Barrier, _rooms.GetRuntime(second.Id).State);
                var firstRuntime = _rooms.GetRuntime(first.Id);
                var error = firstRuntime.Error;
                var pending = firstRuntime.Pending.Count;
                if (lateFault) release.TrySetException(new InvalidOperationException("late transport detail"));
                else release.TrySetResult(true);
                await Task.Delay(30);
                Assert.Equal(error, firstRuntime.Error);
                Assert.Equal(pending, firstRuntime.Pending.Count);
                Assert.Equal(RoomState.Waiting, firstRuntime.State);
                Assert.Equal(1, Volatile.Read(ref blockedDispatches));
            }
            finally
            {
                release.TrySetResult(true);
            }
        }

        [Fact]
        public void PausedHostStartupPreview_DelaysOnlyTheFollowerPause()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            SetCandidates(Snapshot("s1", "u1", true, 12500000),
                Snapshot("s2", "u2", false, 0));

            engine.PollOnce(_clock.Now);
            _clock.Advance(0.5);
            engine.PollOnce(_clock.Now);
            _clock.Advance(0.5);
            // Still stalled at 0s (no actual playback advance yet): keep waiting.
            engine.PollOnce(_clock.Now);
            Assert.Empty(_issuer.Issued);

            // Once playback actually advances and the 1s observation window has elapsed, issue Pause.
            SetCandidates(Snapshot("s1", "u1", true, 12500000),
                Snapshot("s2", "u2", false, 10000000));
            _clock.Advance(0.1);
            engine.PollOnce(_clock.Now);
            var command = Assert.Single(_issuer.Issued);
            Assert.Equal(RemoteCommands.Pause, command.command);

            SetCandidates(Snapshot("s1", "u1", true, 12500000),
                Snapshot("s2", "u2", true, 10000000));
            _clock.Advance(0.1);
            Assert.Equal(RoomState.Watching, engine.PollOnce(_clock.Now).Single().State);
            Assert.Single(_issuer.Issued);
        }

        [Fact]
        public void PausedHostStartup_CrossPositionPlayingFollowerSeeksBeforePausing()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            long hostTarget = 120 * SessionSnapshot.TicksPerSecond;

            // Host is paused at 120s; follower joins playing from 0s (or another position).
            SetCandidates(Snapshot("s1", "u1", true, hostTarget),
                Snapshot("s2", "u2", false, 30 * SessionSnapshot.TicksPerSecond));
            engine.PollOnce(_clock.Now);

            var firstCommand = Assert.Single(_issuer.Issued);
            Assert.Equal("u2", firstCommand.userId);
            Assert.Equal(RemoteCommands.Seek, firstCommand.command);
            Assert.Equal(hostTarget, firstCommand.positionTicks);

            // Follower lands at 120s while still playing; do not pause immediately before progress.
            _clock.Advance(0.5);
            SetCandidates(Snapshot("s1", "u1", true, hostTarget),
                Snapshot("s2", "u2", false, hostTarget));
            engine.PollOnce(_clock.Now);
            Assert.Single(_issuer.Issued);

            // Follower advances playback at the target position; now issue Pause to freeze on a rendered frame.
            _clock.Advance(1.0);
            SetCandidates(Snapshot("s1", "u1", true, hostTarget),
                Snapshot("s2", "u2", false, hostTarget + SessionSnapshot.TicksPerSecond));
            engine.PollOnce(_clock.Now);
            Assert.Equal(2, _issuer.Issued.Count);
            Assert.Equal(RemoteCommands.Pause, _issuer.Issued[1].command);
            Assert.Equal("u2", _issuer.Issued[1].userId);

            // Follower acknowledges Pause within tolerance -> enter Watching with zero Unpause and no second Seek.
            _clock.Advance(0.1);
            SetCandidates(Snapshot("s1", "u1", true, hostTarget),
                Snapshot("s2", "u2", true, hostTarget + SessionSnapshot.TicksPerSecond));
            var result = engine.PollOnce(_clock.Now).Single();
            Assert.Equal(RoomState.Watching, result.State);
            Assert.Equal(2, _issuer.Issued.Count);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);
        }

        [Fact]
        public void PausedHostStartup_ResumePositionSameAsHostWaitsForProgressBeforePausing()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            long hostTarget = 3860 * SessionSnapshot.TicksPerSecond;
            long followerStart = 38597 * SessionSnapshot.TicksPerSecond / 10;

            // Reproduce the 2026-12-20 21:18:54 case: follower resumes at 3859.7s while host is paused at 3860s.
            SetCandidates(Snapshot("s1", "u1", true, hostTarget),
                Snapshot("s2", "u2", false, followerStart));
            engine.PollOnce(_clock.Now);
            Assert.Empty(_issuer.Issued);

            // Still static after 0.5s: do not prematurely pause before playback progresses.
            _clock.Advance(0.5);
            engine.PollOnce(_clock.Now);
            Assert.Empty(_issuer.Issued);

            // Once follower progresses and reaches the 1s observation mark, pause cleanly.
            _clock.Advance(0.5);
            SetCandidates(Snapshot("s1", "u1", true, hostTarget),
                Snapshot("s2", "u2", false, followerStart + SessionSnapshot.TicksPerSecond));
            engine.PollOnce(_clock.Now);
            var pause = Assert.Single(_issuer.Issued);
            Assert.Equal(RemoteCommands.Pause, pause.command);
            Assert.Equal("u2", pause.userId);
        }

        [Fact]
        public void PausedHostStartup_FallbackTimeoutPausesStalledFollowerWithoutUnpause()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            long hostTarget = 50 * SessionSnapshot.TicksPerSecond;

            SetCandidates(Snapshot("s1", "u1", true, hostTarget),
                Snapshot("s2", "u2", false, hostTarget));
            engine.PollOnce(_clock.Now);
            Assert.Empty(_issuer.Issued);

            _clock.Advance(SyncConstants.StartupFollowerReadyTimeoutSeconds - 0.1);
            engine.PollOnce(_clock.Now);
            Assert.Empty(_issuer.Issued);

            // At the bounded 5s fallback timeout, pause even if the client never reported progress.
            _clock.Advance(0.2);
            engine.PollOnce(_clock.Now);
            var pause = Assert.Single(_issuer.Issued);
            Assert.Equal(RemoteCommands.Pause, pause.command);
            Assert.DoesNotContain(_issuer.Issued, issued => issued.command == RemoteCommands.Unpause);
        }

        [Fact]
        public void PausedHostStartup_NearUpperTolerancePausesImmediatelyOnceProgressObserved()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            long hostTarget = 120 * SessionSnapshot.TicksPerSecond;
            long followerStart = 1212 * SessionSnapshot.TicksPerSecond / 10; // 121.2s (1.2s ahead of host)

            SetCandidates(Snapshot("s1", "u1", true, hostTarget),
                Snapshot("s2", "u2", false, followerStart));
            engine.PollOnce(_clock.Now);
            Assert.Empty(_issuer.Issued);

            // Only 0.3s elapsed, but follower already advanced and is near the upper 2s tolerance -> pause immediately
            // so it stays within tolerance and avoids triggering a second paused Seek.
            _clock.Advance(0.3);
            SetCandidates(Snapshot("s1", "u1", true, hostTarget),
                Snapshot("s2", "u2", false, followerStart + 3 * SessionSnapshot.TicksPerSecond / 10));
            engine.PollOnce(_clock.Now);
            var pause = Assert.Single(_issuer.Issued);
            Assert.Equal(RemoteCommands.Pause, pause.command);
        }

        [Fact]
        public void PausedHostStartupPreview_RefreshesIntentIfHostResumesDuringWait()
        {
            var room = CreateRoom();
            using var engine = CreateEngine();
            SetCandidates(Snapshot("s1", "u1", true, 12500000),
                Snapshot("s2", "u2", false, 0));
            engine.PollOnce(_clock.Now);
            Assert.Empty(_issuer.Issued);

            _clock.Advance(0.2);
            SetCandidates(Snapshot("s1", "u1", false, 12500000),
                Snapshot("s2", "u2", false, 2000000));
            engine.PollOnce(_clock.Now);
            Assert.False(_rooms.GetRuntime(room.Id).Barrier.PrimaryPaused);
            Assert.Equal(2, _issuer.Issued.Count);
        }

        [Fact]
        public async Task BuiltInSnapshotProvider_IgnoresUnrelatedUserSessionTransitions()
        {
            var room = CreateRoom();
            var roomController = new Mock<ISessionController>();
            roomController.SetupGet(c => c.SupportsMediaControl).Returns(true);
            var unrelatedController = new Mock<ISessionController>();
            unrelatedController.SetupGet(c => c.SupportsMediaControl).Returns(true);

            var manager = new Mock<ISessionManager>();

            SessionInfo BuildSession(string sessionId, string userId, ISessionController controller, string itemId, long positionTicks, bool paused, out PlaySessionInfo playback)
            {
                var session = new SessionInfo(manager.Object, Mock.Of<ILogger>())
                {
                    Id = sessionId,
                    UserId = userId,
                    LastActivityDate = _clock.Now.UtcDateTime,
                    Capabilities = new ClientCapabilities
                    {
                        SupportsMediaControl = true,
                        SupportedCommands = new[] { "Pause", "Unpause", "Seek", "DisplayMessage" },
                    },
                    SessionControllers = new[] { controller },
                };
                playback = session.GetOrAddPlaySessionInfo(new MediaBrowser.Model.Session.PlaybackProgressInfo
                {
                    PlaySessionId = sessionId + "-play",
                    Item = new MediaBrowser.Model.Dto.BaseItemDto
                    {
                        Id = itemId,
                        RunTimeTicks = 100 * SessionSnapshot.TicksPerSecond,
                    },
                    PositionTicks = positionTicks,
                    IsPaused = paused,
                    PlaybackRate = 1.0,
                    MediaSourceId = "m1",
                });
                return session;
            }

            var s1 = BuildSession("s1", "u1", roomController.Object, "i1", 40 * SessionSnapshot.TicksPerSecond, paused: false, out var p1);
            var s2 = BuildSession("s2", "u2", roomController.Object, "i1", 40 * SessionSnapshot.TicksPerSecond, paused: false, out var p2);
            var bystander = BuildSession("s-other", "bystander", unrelatedController.Object, "other-item", 10 * SessionSnapshot.TicksPerSecond, paused: false, out var pOther);

            manager.Setup(m => m.Sessions).Returns(() => new List<SessionInfo> { s1, s2, bystander });

            using var bridge = new SessionBridge(manager.Object);
            var provider = new SessionBridgeSnapshotProvider(bridge);
            using var engine = new SyncEngine(
                _rooms,
                provider,
                _issuer,
                () => "server-1",
                () => _clock.Now,
                messageIssuer: _messageIssuer,
                notifyOnSyncActions: true);

            // Poll 1: enter Barrier -> Pause
            engine.PollOnce(_clock.Now);
            p1.PlayState.IsPaused = true;
            p2.PlayState.IsPaused = true;
            // Bystander transitions item and pauses while room syncs.
            pOther.NowPlayingItem = new MediaBrowser.Model.Dto.BaseItemDto
            {
                Id = "other-item-2",
                RunTimeTicks = 100 * SessionSnapshot.TicksPerSecond,
            };
            pOther.PlayState.IsPaused = true;
            pOther.PlayState.PositionTicks = 90 * SessionSnapshot.TicksPerSecond;

            _clock.Advance(1);
            s1.LastActivityDate = _clock.Now.UtcDateTime;
            s2.LastActivityDate = _clock.Now.UtcDateTime;
            bystander.LastActivityDate = _clock.Now.UtcDateTime;
            engine.PollOnce(_clock.Now); // Pause ACK -> Seek (aligned) -> Restore -> Unpause

            p1.PlayState.IsPaused = false;
            p2.PlayState.IsPaused = false;
            // Bystander stops playback completely.
            pOther.NowPlayingItem = null;
            pOther.PlayState = new PlayerStateInfo();

            _clock.Advance(1);
            s1.LastActivityDate = _clock.Now.UtcDateTime;
            s2.LastActivityDate = _clock.Now.UtcDateTime;
            bystander.LastActivityDate = _clock.Now.UtcDateTime;
            var result = engine.PollOnce(_clock.Now).Single();

            Assert.Equal(RoomState.Watching, result.State);
            var notificationsIdle = (Task)typeof(SyncEngine)
                .GetProperty("NotificationsIdle", BindingFlags.NonPublic | BindingFlags.Instance)
                .GetValue(engine);
            await notificationsIdle.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, _messageIssuer.Issued.Count);
            Assert.DoesNotContain(_issuer.Issued, i => i.userId == "bystander");
            roomController.VerifyGet(c => c.SupportsMediaControl, Times.AtLeastOnce);
            unrelatedController.VerifyGet(c => c.SupportsMediaControl, Times.Never);
        }


        private void SetCandidates(params SessionSnapshot[] snapshots)
        {
            _provider.Snapshots = snapshots.ToList();
        }

        private void SetFreshCandidates(
            string itemId,
            bool paused,
            long primaryPositionTicks,
            long participantPositionTicks)
        {
            SetCandidates(
                Snapshot("s1", "u1", paused, primaryPositionTicks,
                    itemId: itemId, lastActivityDateUtc: _clock.Now),
                Snapshot("s2", "u2", paused, participantPositionTicks,
                    itemId: itemId, lastActivityDateUtc: _clock.Now));
        }

        private void CompleteBarrierAtTarget(SyncEngine engine, Room room)
        {
            var runtime = _rooms.GetRuntime(room.Id);
            RoomPollResult result = null;
            for (int attempt = 0; attempt < 12 && runtime.State != RoomState.Watching; attempt++)
            {
                Assert.NotNull(runtime.Barrier);
                string itemId = runtime.Barrier.ItemId;
                long targetPositionTicks = runtime.Barrier.PrimaryPositionTicks;
                bool paused = runtime.Barrier.Stage == BarrierStage.Restore
                    ? runtime.Barrier.PrimaryPaused
                    : true;
                SetFreshCandidates(itemId, paused, targetPositionTicks, targetPositionTicks);
                _clock.Advance(1);
                result = engine.PollOnce(_clock.Now).Single();
            }

            Assert.Equal(RoomState.Watching, result?.State ?? runtime.State);
        }

        private static object GetRecoveryProperty(RoomRuntime runtime, string propertyName)
        {
            return typeof(RoomRuntime)
                .GetProperty(propertyName, BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(runtime);
        }

        private static SessionSnapshot Snapshot(
            string sessionId,
            string userId,
            bool paused,
            long position,
            string itemId = "i1",
            bool stopped = false,
            double playbackRate = 1.0,
            DateTimeOffset? lastActivityDateUtc = null,
            bool supportsRemoteControl = true,
            SessionCapabilityReport capabilities = null)
        {
            return new SessionSnapshot(
                sessionId, userId, itemId, "m1",
                position, 100 * SessionSnapshot.TicksPerSecond, paused, playbackRate,
                stopped: stopped, supportsRemoteControl: supportsRemoteControl,
                capabilities ?? new SessionCapabilityReport(
                    supportsRemoteControl,
                    supportsRemoteControl
                        ? new[] { "Pause", "Unpause", "Seek", "DisplayMessage" }
                        : Array.Empty<string>()),
                lastActivityDateUtc ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        }

        private sealed class TestClock
        {
            public DateTimeOffset Now { get; private set; } =
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            public void Advance(double seconds)
            {
                Now = Now.AddSeconds(seconds);
            }
        }

        private sealed class CountingSnapshotProvider : ISessionSnapshotProvider
        {
            private int _count;

            public int Count => Volatile.Read(ref _count);

            public IReadOnlyList<SessionSnapshot> GetSessionSnapshots()
            {
                Interlocked.Increment(ref _count);
                return Array.Empty<SessionSnapshot>();
            }

            public bool WaitForCount(int expected, TimeSpan timeout)
            {
                var deadline = DateTime.UtcNow + timeout;
                while (Count < expected && DateTime.UtcNow < deadline)
                {
                    Thread.Sleep(10);
                }

                return Count >= expected;
            }
        }

        private sealed class FakeSnapshotProvider : ISessionSnapshotProvider
        {
            public List<SessionSnapshot> Snapshots { get; set; } = new List<SessionSnapshot>();

            public bool Throw { get; set; }

            public IReadOnlyList<SessionSnapshot> GetSessionSnapshots()
            {
                if (Throw)
                {
                    throw new InvalidOperationException("snapshot provider unavailable");
                }

                return Snapshots;
            }
        }

        private sealed class ToggleSnapshotProvider : ISessionSnapshotProvider
        {
            public bool Throw { get; set; }

            public List<SessionSnapshot> Snapshots { get; set; } = new List<SessionSnapshot>();

            public IReadOnlyList<SessionSnapshot> GetSessionSnapshots()
            {
                if (Throw)
                {
                    throw new InvalidOperationException("snapshot provider unavailable");
                }

                return Snapshots;
            }
        }

        private sealed class ThrowingCountingSnapshotProvider : ISessionSnapshotProvider
        {
            private int _count;
            public int Count => Volatile.Read(ref _count);
            public IReadOnlyList<SessionSnapshot> GetSessionSnapshots()
            {
                Interlocked.Increment(ref _count);
                throw new InvalidOperationException("snapshot provider unavailable");
            }
            public bool WaitForCount(int expected, TimeSpan timeout)
            {
                var deadline = DateTime.UtcNow + timeout;
                while (Count < expected && DateTime.UtcNow < deadline) Thread.Sleep(10);
                return Count >= expected;
            }
        }

        private sealed class BlockingSnapshotProvider : ISessionSnapshotProvider, IDisposable
        {
            private readonly IReadOnlyList<SessionSnapshot> _snapshots;

            public BlockingSnapshotProvider(IReadOnlyList<SessionSnapshot> snapshots)
            {
                _snapshots = snapshots;
            }

            public ManualResetEventSlim Entered { get; } = new ManualResetEventSlim(false);

            public ManualResetEventSlim Release { get; } = new ManualResetEventSlim(false);

            public IReadOnlyList<SessionSnapshot> GetSessionSnapshots()
            {
                Entered.Set();
                // Only the test's finally block may release this checkpoint.
                Release.Wait();
                return _snapshots;
            }

            public void Dispose()
            {
                Entered.Dispose();
                Release.Dispose();
            }
        }

        private sealed class BlockingShutdownIssuer : ICommandIssuer, IPlayItemIssuer, IDisposable
        {
            internal bool Block;
            internal bool BlockCancellation;
            internal int Calls;
            internal readonly ManualResetEventSlim Entered = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim Release = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim CancellationEntered = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim CancellationExited = new ManualResetEventSlim();
            internal readonly ManualResetEventSlim ReleaseCancellation = new ManualResetEventSlim();

            public bool TryIssue(string roomId, string controllingUserId, string userId, SessionSnapshot snapshot,
                string command, long? positionTicks, DateTimeOffset now, out string error) =>
                Issue(CancellationToken.None, out error);

            public bool TryIssuePlayItem(string roomId, string controllingUserId, string userId, SessionSnapshot snapshot,
                string itemId, DateTimeOffset now, CancellationToken cancellationToken, out string error) =>
                Issue(cancellationToken, out error);

            private bool Issue(CancellationToken token, out string error)
            {
                Calls++;
                if (Block)
                {
                    if (BlockCancellation)
                    {
                        token.Register(() =>
                        {
                            CancellationEntered.Set();
                            ReleaseCancellation.Wait();
                            CancellationExited.Set();
                        });
                    }
                    Entered.Set();
                    Release.Wait();
                }
                error = null;
                return true;
            }

            public void Dispose()
            {
                Release.Set();
                ReleaseCancellation.Set();
            }
        }

        private sealed class RecordingMessageIssuer : IMessageIssuer
        {
            private readonly List<(string userId, string header, string text, int? timeoutMs)> _issued =
                new List<(string, string, string, int?)>();

            public Action WaitForIdle { get; set; }

            public List<(string userId, string header, string text, int? timeoutMs)> Issued
            {
                get { WaitForIdle?.Invoke(); return _issued; }
            }

            public bool ReturnFalse { get; set; }

            public bool ThrowOnIssue { get; set; }

            public bool TryIssueMessage(
                string roomId,
                string controllingUserId,
                string userId,
                SessionSnapshot snapshot,
                string header,
                string text,
                int? timeoutMs,
                DateTimeOffset now,
                out string error)
            {
                _issued.Add((userId, header, text, timeoutMs));
                if (ThrowOnIssue)
                {
                    throw new InvalidOperationException("message delivery failed");
                }

                error = ReturnFalse ? "message delivery failed" : null;
                return !ReturnFalse;
            }
        }

        private sealed class HandoffIssuer : ICommandIssuer, IPlayItemIssuer
        {
            public List<(string userId, string command)> Commands { get; } =
                new List<(string, string)>();

            public List<(string userId, string command, string itemId)> CommandDetails { get; } =
                new List<(string, string, string)>();

            public List<(string userId, string itemId, string sessionId, string snapshotItemId)> PlayItems { get; } =
                new List<(string, string, string, string)>();

            public bool FailPlayItem { get; set; }

            public bool TryIssue(
                string roomId,
                string controllingUserId,
                string userId,
                SessionSnapshot snapshot,
                string command,
                long? positionTicks,
                DateTimeOffset now,
                out string error)
            {
                Commands.Add((userId, command));
                CommandDetails.Add((userId, command, snapshot?.ItemId));
                error = null;
                return true;
            }

            public bool TryIssuePlayItem(
                string roomId,
                string controllingUserId,
                string userId,
                SessionSnapshot snapshot,
                string itemId,
                DateTimeOffset now,
                CancellationToken cancellationToken,
                out string error)
            {
                PlayItems.Add((userId, itemId, snapshot?.SessionId, snapshot?.ItemId));
                error = FailPlayItem ? "play item failed" : null;
                return !FailPlayItem;
            }
        }

        private sealed class RecordingIssuer : ICommandIssuer
        {
            public List<(string userId, string command, long? positionTicks, string sessionId, string itemId)> Issued { get; } =
                new List<(string, string, long?, string, string)>();

            public int FailuresRemaining { get; set; }

            public string FailureMessage { get; set; } = "command delivery failed";

            public bool ThrowOnIssue { get; set; }

            public string ExceptionMessage { get; set; } = "command delivery failed";

            public bool TryIssue(
                string roomId,
                string controllingUserId,
                string userId,
                SessionSnapshot snapshot,
                string command,
                long? positionTicks,
                DateTimeOffset now,
                out string error)
            {
                Issued.Add((userId, command, positionTicks, snapshot?.SessionId, snapshot?.ItemId));
                if (ThrowOnIssue)
                {
                    throw new InvalidOperationException(ExceptionMessage);
                }

                if (FailuresRemaining > 0)
                {
                    FailuresRemaining--;
                    error = FailureMessage;
                    return false;
                }

                error = null;
                return true;
            }
        }

        private sealed class ThrowOnceIssuer : ICommandIssuer
        {
            public List<(string roomId, string userId, string command)> Issued { get; } =
                new List<(string, string, string)>();

            public string FailedRoomId { get; private set; }

            public bool TryIssue(
                string roomId,
                string controllingUserId,
                string userId,
                SessionSnapshot snapshot,
                string command,
                long? positionTicks,
                DateTimeOffset now,
                out string error)
            {
                Issued.Add((roomId, userId, command));
                if (FailedRoomId == null)
                {
                    FailedRoomId = roomId;
                    throw new InvalidOperationException("room command failed");
                }

                error = null;
                return true;
            }
        }
    }
}
