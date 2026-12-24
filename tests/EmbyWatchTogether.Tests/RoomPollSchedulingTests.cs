using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Moq;
using Xunit;

namespace Emby.Plugins.WatchTogether.Tests
{
    [Collection(TransportTimingCollection.Name)]
    public sealed class RoomPollSchedulingTests
    {
        [Fact]
        public void BackgroundPoll_HealthyRoomCompletesAlignmentWhileOtherRoomSendIsBlocked()
        {
            var rooms = new RoomManager();
            var slow = rooms.CreateRoom("server", "", "slow", "admin", new[] { "a1", "a2" }, "a1");
            using var sending = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var player = new PlaybackFixture
            {
                ApplyCommand = command =>
                {
                    if (command.RoomId != slow.Id) return true;
                    sending.Set();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                    return true;
                }
            };
            player.SetPlaying("a1", 40);
            player.SetPlaying("a2", 10);
            using var engine = new SyncEngine(rooms, player, player, () => "server",
                pollIntervalSeconds: 0.05, notifyOnSyncActions: false);

            try
            {
                engine.Start();
                Assert.True(sending.Wait(TimeSpan.FromSeconds(3)), "The slow room did not enter the sender.");

                player.SetPlaying("b1", 40);
                player.SetPlaying("b2", 10);
                var healthy = rooms.CreateRoom("server", "", "healthy", "admin", new[] { "b1", "b2" }, "b1");
                var healthyRuntime = rooms.GetRuntime(healthy.Id);
                engine.RequestImmediatePoll();

                Assert.True(SpinWait.SpinUntil(() => healthyRuntime.State == RoomState.Watching,
                    TimeSpan.FromSeconds(4)), "The healthy room did not finish while the slow send was held.");
                Assert.False(release.IsSet);
                Assert.Single(player.Commands, command => command.RoomId == slow.Id);

                var healthyCommands = player.Commands.Where(command => command.RoomId == healthy.Id).ToArray();
                Assert.Equal(new[] { RemoteCommands.Pause, RemoteCommands.Pause, RemoteCommands.Seek,
                    RemoteCommands.Unpause, RemoteCommands.Unpause }, healthyCommands.Select(command => command.Name));
                var playback = player.GetSessionSnapshots().Where(snapshot => snapshot.UserId.StartsWith("b")).ToArray();
                Assert.Equal(2, playback.Length);
                Assert.All(playback, snapshot =>
                {
                    Assert.False(snapshot.IsPaused);
                    Assert.Equal(40 * SessionSnapshot.TicksPerSecond, snapshot.PositionTicks);
                });
            }
            finally
            {
                release.Set();
                engine.Stop();
            }
        }

        [Fact]
        public void ConfirmationTimeout_StartsAtEachDispatchWithinTheSameRoom()
        {
            var rooms = new RoomManager();
            var room = rooms.CreateRoom("server", "", "room", "admin", new[] { "a1", "a2" }, "a1");
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var pollStartedAt = now;
            string firstUser = null;
            var player = new PlaybackFixture
            {
                ApplyCommand = command =>
                {
                    if (firstUser != null) return false;
                    firstUser = command.UserId;
                    now = now.AddSeconds(4);
                    return true;
                }
            };
            player.SetPlaying("a1", 40);
            player.SetPlaying("a2", 40);
            using var engine = new SyncEngine(rooms, player, player, () => "server", () => now,
                notifyOnSyncActions: false);

            engine.PollOnce(now);
            var commands = player.Commands.ToArray();
            Assert.Equal(2, commands.Length);
            Assert.Equal(pollStartedAt, commands[0].IssuedAt);
            Assert.Equal(pollStartedAt.AddSeconds(4), commands[1].IssuedAt);
            var pending = rooms.GetRuntime(room.Id).Pending[commands[1].UserId];
            Assert.Equal(commands[1].IssuedAt, pending.IssuedAtUtc);

            now = commands[1].IssuedAt.AddSeconds(SyncConstants.PendingTimeoutSeconds).AddTicks(-1);
            engine.PollOnce(now);
            Assert.Equal(2, player.Commands.Count);

            now = now.AddTicks(1);
            engine.PollOnce(now);
            var retry = Assert.Single(player.Commands.Skip(2));
            Assert.Equal(commands[1].UserId, retry.UserId);
            Assert.Equal(RemoteCommands.Pause, retry.Name);
            Assert.Equal(now, retry.IssuedAt);
            Assert.Equal(now, rooms.GetRuntime(room.Id).Pending[retry.UserId].IssuedAtUtc);
        }

        [Fact]
        public void BuiltInSender_ConfirmationClockStartsWhenEmbyReceivesTheSendCall()
        {
            var rooms = new RoomManager();
            var room = rooms.CreateRoom("server", "", "room", "admin", new[] { "a1", "a2" }, "a1");
            var pollTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var transportTime = pollTime.AddSeconds(4);
            int callerThread = Environment.CurrentManagedThreadId;
            var player = new PlaybackFixture();
            player.SetPlaying("a1", 40);
            player.SetPlaying("a2", 40);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(manager => manager.SendPlaystateCommand(It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<PlaystateRequest>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sessionManager.Object);
            var issuer = new SessionBridgeCommandIssuer(bridge);
            using var engine = new SyncEngine(rooms, player, issuer, () => "server",
                () => Environment.CurrentManagedThreadId == callerThread ? pollTime : transportTime,
                notifyOnSyncActions: false);

            engine.PollOnce(pollTime);

            sessionManager.Verify(manager => manager.SendPlaystateCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<PlaystateRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            var pending = rooms.GetRuntime(room.Id).Pending.Values.ToArray();
            Assert.Equal(2, pending.Length);
            Assert.All(pending, command => Assert.Equal(transportTime, command.IssuedAtUtc));
        }

        [Fact]
        public void ProviderFailure_ProtectsHealthyRoomAndRevokesSlowRoomsOldObservation()
        {
            var rooms = new RoomManager();
            var slow = rooms.CreateRoom("server", "", "slow", "admin", new[] { "a1", "a2" }, "a1");
            var healthy = rooms.CreateRoom("server", "", "healthy", "admin", new[] { "b1", "b2" }, "b1");
            using var sending = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            long nowTicks = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).Ticks;
            var player = new PlaybackFixture
            {
                ApplyCommand = command =>
                {
                    if (command.RoomId == slow.Id)
                    {
                        sending.Set();
                        Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                    }
                    return true;
                }
            };
            player.SetPlaying("a1", 40);
            player.SetPlaying("a2", 10);
            player.SetPlaying("b1", 40, paused: true);
            player.SetPlaying("b2", 40, paused: true);
            using var engine = new SyncEngine(rooms, player, player, () => "server",
                () => new DateTimeOffset(Interlocked.Read(ref nowTicks), TimeSpan.Zero),
                pollIntervalSeconds: 0.05, notifyOnSyncActions: false);
            try
            {
                engine.Start();
                Assert.True(sending.Wait(TimeSpan.FromSeconds(3)));
                var healthyRuntime = rooms.GetRuntime(healthy.Id);
                Assert.True(SpinWait.SpinUntil(() => healthyRuntime.State == RoomState.Watching, TimeSpan.FromSeconds(3)));

                player.FailSnapshots = true;
                Assert.True(SpinWait.SpinUntil(() => player.FailedReads > 0, TimeSpan.FromSeconds(3)));
                Interlocked.Add(ref nowTicks, 3 * TimeSpan.TicksPerSecond);
                engine.RequestImmediatePoll();
                Assert.True(SpinWait.SpinUntil(() => healthyRuntime.SnapshotUnavailable, TimeSpan.FromSeconds(3)));
                Assert.False(release.IsSet);

                release.Set();
                var slowRuntime = rooms.GetRuntime(slow.Id);
                Assert.True(SpinWait.SpinUntil(() => slowRuntime.SnapshotUnavailable, TimeSpan.FromSeconds(3)));
                Assert.Single(player.Commands, command => command.RoomId == slow.Id);
                Assert.Empty(slowRuntime.Pending);
            }
            finally
            {
                release.Set();
                engine.Stop();
            }
        }

        [Fact]
        public void NewEngine_CanObserveAnExistingRoomOnItsFirstPoll()
        {
            var rooms = new RoomManager();
            var room = rooms.CreateRoom("server", "", "room", "admin", new[] { "a1", "a2" }, "a1");
            var player = new PlaybackFixture();
            player.SetPlaying("a1", 40, paused: true);
            player.SetPlaying("a2", 40, paused: true);
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using (var original = new SyncEngine(rooms, player, player, () => "server", () => now))
            {
                original.PollOnce(now);
                original.PollOnce(now.AddSeconds(1));
            }

            using var replacement = new SyncEngine(rooms, player, player, () => "server", () => now);
            Assert.Equal(room.Id, Assert.Single(replacement.PollOnce(now.AddSeconds(2))).RoomId);
        }

        [Fact]
        public void BackgroundPoll_EightRooms_RelaysAllHealthyRoomsWithinConcurrencyLimit()
        {
            var rooms = new RoomManager();
            var slow = rooms.CreateRoom("server", "", "slow", "admin", new[] { "a0_1", "a0_2" }, "a0_1");
            var healthyRooms = Enumerable.Range(1, 7)
                .Select(i => rooms.CreateRoom("server", "", $"healthy-{i}", "admin", new[] { $"b{i}_1", $"b{i}_2" }, $"b{i}_1"))
                .ToArray();

            using var sending = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            int activeCommands = 0;
            int maxConcurrentCommands = 0;

            void RecordConcurrency(int current)
            {
                while (true)
                {
                    int observed = Volatile.Read(ref maxConcurrentCommands);
                    if (current <= observed) return;
                    if (Interlocked.CompareExchange(ref maxConcurrentCommands, current, observed) == observed) return;
                }
            }

            var player = new PlaybackFixture
            {
                ApplyCommand = command =>
                {
                    int current = Interlocked.Increment(ref activeCommands);
                    RecordConcurrency(current);
                    try
                    {
                        if (command.RoomId == slow.Id)
                        {
                            sending.Set();
                            Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                            return true;
                        }

                        Thread.Sleep(5);
                        return true;
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeCommands);
                    }
                }
            };

            player.SetPlaying("a0_1", 40);
            player.SetPlaying("a0_2", 10);
            for (int i = 1; i <= 7; i++)
            {
                player.SetPlaying($"b{i}_1", 40);
                player.SetPlaying($"b{i}_2", 10);
            }

            using var engine = new SyncEngine(rooms, player, player, () => "server",
                pollIntervalSeconds: 10.0, notifyOnSyncActions: false);

            try
            {
                engine.Start();
                Assert.True(sending.Wait(TimeSpan.FromSeconds(3)), "The slow room did not enter the sender.");

                // All 7 healthy rooms must be relayed and processed in the first round
                // despite MaxConcurrentRoomPolls = 4 and slow occupying 1 slot.
                Assert.True(SpinWait.SpinUntil(() => healthyRooms.All(room =>
                    player.Commands.Count(command => command.RoomId == room.Id) >= 2),
                    TimeSpan.FromSeconds(4)), "Not all healthy rooms were processed in the initial round.");
                Assert.False(release.IsSet);
                Assert.InRange(Volatile.Read(ref maxConcurrentCommands), 1, 4);

                engine.UpdateOptions(new SyncEngineOptions(0.02, true, true, false));
                Assert.True(SpinWait.SpinUntil(() => healthyRooms.All(room =>
                    rooms.GetRuntime(room.Id).State == RoomState.Watching),
                    TimeSpan.FromSeconds(5)), "Not all healthy rooms completed alignment while slow was blocked.");
                Assert.False(release.IsSet);
                Assert.InRange(Volatile.Read(ref maxConcurrentCommands), 1, 4);
                Assert.Single(player.Commands, command => command.RoomId == slow.Id);
                Assert.All(healthyRooms, room =>
                {
                    var roomCommands = player.Commands.Where(command => command.RoomId == room.Id).ToArray();
                    Assert.Equal(new[]
                    {
                        RemoteCommands.Pause, RemoteCommands.Pause, RemoteCommands.Seek,
                        RemoteCommands.Unpause, RemoteCommands.Unpause
                    }, roomCommands.Select(command => command.Name));
                });
            }
            finally
            {
                release.Set();
                engine.Stop();
            }
        }

        [Fact]
        public void BackgroundPoll_ZeroRoomsSleepsUntilRoomCreatedJoinedOrResynced()
        {
            var rooms = new RoomManager();
            var player = new PlaybackFixture { ApplyCommand = _ => true };
            player.SetPlaying("a1", 40, paused: true);
            player.SetPlaying("a2", 40, paused: true);
            player.SetPlaying("c1", 40, paused: true);
            player.SetPlaying("c2", 40, paused: true);

            using var engine = new SyncEngine(rooms, player, player, () => "server",
                pollIntervalSeconds: 60.0, notifyOnSyncActions: false);

            try
            {
                engine.Start();
                Thread.Sleep(150);
                Assert.Equal(0, player.SnapshotReads);

                // 1. CreateRoom wakes engine immediately without RequestImmediatePoll.
                var room = rooms.CreateRoom("server", "", "room-1", "admin", new[] { "a1", "a2" }, "a1");
                var runtime = rooms.GetRuntime(room.Id);
                Assert.True(SpinWait.SpinUntil(() =>
                    player.SnapshotReads >= 1 && runtime.State == RoomState.Watching,
                    TimeSpan.FromSeconds(2)), "CreateRoom did not wake the engine.");

                // 2. Join (SetParticipantJoined true) wakes engine immediately.
                rooms.LeaveParticipant(room.Id, "a2");
                Assert.Equal(RoomState.Waiting, runtime.State);
                int readsBeforeJoin = player.SnapshotReads;
                Assert.True(rooms.SetParticipantJoined(room.Id, "a2", true));
                Assert.True(SpinWait.SpinUntil(() =>
                    player.SnapshotReads > readsBeforeJoin && runtime.State == RoomState.Watching,
                    TimeSpan.FromSeconds(2)), "Participant join did not wake the engine.");

                // 3. Admin Action("resync") wakes engine immediately.
                int readsBeforeAdminResync = player.SnapshotReads;
                var actionResult = rooms.Action(room.Id, "resync", null, player, DateTimeOffset.UtcNow);
                Assert.Null(actionResult.Error);
                Assert.True(SpinWait.SpinUntil(() =>
                    player.SnapshotReads > readsBeforeAdminResync && runtime.State == RoomState.Watching,
                    TimeSpan.FromSeconds(2)), "Admin resync did not wake the engine.");

                // 4. Participant RequestParticipantResync wakes engine immediately.
                int readsBeforeParticipantResync = player.SnapshotReads;
                var resyncResult = rooms.RequestParticipantResync(room.Id, "a2", () => "server", DateTimeOffset.UtcNow);
                Assert.Equal("accepted", resyncResult.Status);
                Assert.True(SpinWait.SpinUntil(() =>
                    player.SnapshotReads > readsBeforeParticipantResync && runtime.State == RoomState.Watching,
                    TimeSpan.FromSeconds(2)), "Participant resync did not wake the engine.");

                // 5. Back to 0 rooms stops polling even with short interval; CreateSelfServiceRoom wakes it again.
                engine.UpdateOptions(new SyncEngineOptions(0.02, true, true, false));
                Assert.True(SpinWait.SpinUntil(() => player.SnapshotReads > readsBeforeParticipantResync + 1,
                    TimeSpan.FromSeconds(2)));
                Assert.True(rooms.DeleteRoom(room.Id));
                Thread.Sleep(60);
                int readsAtZeroRooms = player.SnapshotReads;
                Thread.Sleep(150);
                Assert.Equal(readsAtZeroRooms, player.SnapshotReads);

                engine.UpdateOptions(new SyncEngineOptions(60.0, true, true, false));
                Thread.Sleep(40);
                int readsBeforeSelfService = player.SnapshotReads;
                var selfServiceRoom = rooms.CreateSelfServiceRoom("server", "", "self-service", "c1", "c2");
                Assert.True(SpinWait.SpinUntil(() =>
                    player.SnapshotReads > readsBeforeSelfService &&
                    rooms.GetRuntime(selfServiceRoom.Id).State == RoomState.Watching,
                    TimeSpan.FromSeconds(2)), "CreateSelfServiceRoom did not wake the engine.");
            }
            finally
            {
                engine.Stop();
            }
        }

        private sealed class PlaybackFixture : ISessionSnapshotProvider, ICommandIssuer
        {
            private readonly ConcurrentDictionary<string, SessionSnapshot> _players = new();
            private static readonly SessionCapabilityReport Capabilities =
                new SessionCapabilityReport(true, new[] { RemoteCommands.Pause, RemoteCommands.Seek, RemoteCommands.Unpause });

            internal ConcurrentQueue<(string RoomId, string UserId, string Name, DateTimeOffset IssuedAt)> Commands { get; } = new();

            internal Func<(string RoomId, string UserId, string Name, DateTimeOffset IssuedAt), bool> ApplyCommand { get; set; }

            internal volatile bool FailSnapshots;
            private int _failedReads;
            private int _snapshotReads;
            internal int FailedReads => Volatile.Read(ref _failedReads);
            internal int SnapshotReads => Volatile.Read(ref _snapshotReads);

            internal void SetPlaying(string userId, int positionSeconds, bool paused = false)
            {
                _players[userId] = Snapshot(userId, positionSeconds * SessionSnapshot.TicksPerSecond, paused);
            }

            public IReadOnlyList<SessionSnapshot> GetSessionSnapshots()
            {
                if (FailSnapshots)
                {
                    Interlocked.Increment(ref _failedReads);
                    throw new InvalidOperationException("No session observations.");
                }
                Interlocked.Increment(ref _snapshotReads);
                return _players.Values.ToArray();
            }

            public bool TryIssue(string roomId, string controllingUserId, string userId, SessionSnapshot snapshot,
                string command, long? positionTicks, DateTimeOffset now, out string error)
            {
                var entry = (roomId, userId, command, now);
                Commands.Enqueue(entry);
                if (ApplyCommand == null || ApplyCommand(entry))
                {
                    var current = _players[userId];
                    _players[userId] = Snapshot(userId, positionTicks ?? current.PositionTicks,
                        command == RemoteCommands.Pause || (command == RemoteCommands.Seek && current.IsPaused));
                }
                error = null;
                return true;
            }

            private static SessionSnapshot Snapshot(string userId, long position, bool paused) =>
                new SessionSnapshot(userId + "-session", userId, "item", "source", position,
                    100 * SessionSnapshot.TicksPerSecond, paused, 1, false, true, Capabilities);
        }
    }
}
