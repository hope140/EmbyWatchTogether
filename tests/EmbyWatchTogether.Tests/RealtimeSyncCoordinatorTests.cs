using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Net;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Services;
using Moq;
using Xunit;

namespace Emby.Plugins.WatchTogether.Tests
{
    public sealed class RealtimeSyncCoordinatorTests
    {
        private static readonly System.Text.Json.JsonSerializerOptions JsonOptions =
            new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            };

        private static Mock<IJsonSerializer> CreateJsonSerializer()
        {
            var mock = new Mock<IJsonSerializer>();
            mock.Setup(s => s.DeserializeFromString<RealtimeSyncHelloPayload>(It.IsAny<string>()))
                .Returns((string t) => JsonSerializer.Deserialize<RealtimeSyncHelloPayload>(t, JsonOptions));
            mock.Setup(s => s.DeserializeFromString<RealtimeSyncPingPayload>(It.IsAny<string>()))
                .Returns((string t) => JsonSerializer.Deserialize<RealtimeSyncPingPayload>(t, JsonOptions));
            mock.Setup(s => s.DeserializeFromString<RealtimeSyncEventPayload>(It.IsAny<string>()))
                .Returns((string t) => JsonSerializer.Deserialize<RealtimeSyncEventPayload>(t, JsonOptions));
            mock.Setup(s => s.DeserializeFromString<RealtimeSyncAckPayload>(It.IsAny<string>()))
                .Returns((string t) => JsonSerializer.Deserialize<RealtimeSyncAckPayload>(t, JsonOptions));
            mock.Setup(s => s.DeserializeFromString<RealtimeSyncLeavePayload>(It.IsAny<string>()))
                .Returns((string t) => JsonSerializer.Deserialize<RealtimeSyncLeavePayload>(t, JsonOptions));
            mock.Setup(s => s.DeserializeFromString<RealtimeSyncBufferPayload>(It.IsAny<string>()))
                .Returns((string t) => JsonSerializer.Deserialize<RealtimeSyncBufferPayload>(t, JsonOptions));
            mock.Setup(s => s.DeserializeFromString<RealtimeSyncSwitchItemPayload>(It.IsAny<string>()))
                .Returns((string t) => JsonSerializer.Deserialize<RealtimeSyncSwitchItemPayload>(t, JsonOptions));
            return mock;
        }

        private sealed class FakeSocket
        {
            public Guid Id { get; } = Guid.NewGuid();
            public Guid UserGuid { get; }
            public string UserId => UserGuid.ToString("N");
            public string DeviceId { get; }
            public WebSocketState State { get; set; } = WebSocketState.Open;
            public List<object> Sent { get; } = new List<object>();
            public Mock<IWebSocketConnection> Mock { get; }

            public FakeSocket(Guid userGuid, string deviceId)
            {
                UserGuid = userGuid;
                DeviceId = deviceId;
                Mock = new Mock<IWebSocketConnection>();
                Mock.SetupGet(c => c.Id).Returns(Id);
                Mock.SetupGet(c => c.User).Returns(userGuid == Guid.Empty ? null : new User { Id = userGuid, Name = "U" });
                Mock.SetupGet(c => c.State).Returns(() => State);

                var query = new QueryParamCollection();
                query.Add("api_key", "secret-token");
                if (!string.IsNullOrEmpty(deviceId))
                {
                    query.Add("deviceId", deviceId);
                }
                Mock.SetupGet(c => c.QueryString).Returns(query);

                Capture<RealtimeSyncWelcomeData>();
                Capture<RealtimeSyncPongData>();
                Capture<RealtimeSyncStateData>();
                Capture<RealtimeSyncServerAckData>();
                Capture<RealtimeSyncFallbackData>();
                Capture<RealtimeSyncSwitchItemEventData>();
            }

            private void Capture<T>()
            {
                Mock.Setup(c => c.SendAsync(It.IsAny<WebSocketMessage<T>>(), It.IsAny<CancellationToken>()))
                    .Callback((WebSocketMessage<T> msg, CancellationToken _) => Sent.Add(msg))
                    .Returns(Task.CompletedTask);
            }

            public void Close()
            {
                State = WebSocketState.Closed;
                Mock.Raise(c => c.Closed += null, Mock.Object, EventArgs.Empty);
            }
        }

        private sealed class FakeSnapshotProvider : ISessionSnapshotProvider
        {
            public List<SessionSnapshot> Snapshots { get; set; } = new List<SessionSnapshot>();
            public IReadOnlyList<SessionSnapshot> GetSessionSnapshots() => Snapshots;
        }

        private sealed class RecordingIssuer : ICommandIssuer
        {
            public List<(string UserId, string Command, long? PositionTicks)> Commands { get; } =
                new List<(string, string, long?)>();

            public bool TryIssue(
                string roomId,
                string controllingUserId,
                string targetUserId,
                SessionSnapshot target,
                string command,
                long? positionTicks,
                DateTimeOffset now,
                out string error)
            {
                Commands.Add((targetUserId, command, positionTicks));
                error = null;
                return true;
            }
        }

        private static SessionSnapshot MakeSnap(
            string userId,
            string sessionId,
            string itemId,
            long posSec,
            bool paused,
            DateTimeOffset now)
        {
            return new SessionSnapshot(
                sessionId,
                userId,
                itemId,
                "ms-1",
                posSec * SessionSnapshot.TicksPerSecond,
                1800 * SessionSnapshot.TicksPerSecond,
                paused,
                1.0,
                stopped: false,
                supportsRemoteControl: true,
                capabilities: new SessionCapabilityReport(true, new[] { "Pause", "Unpause", "Seek" }),
                lastActivityDateUtc: now);
        }

        [Fact]
        public async Task DualHelloSameItem_ActivatesRealtime_YieldsSyncEngine_AndSupportsDualControl()
        {
            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();
            var now = new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);

            var rooms = new RoomManager();
            var room = rooms.CreateSelfServiceRoom("srv-1", "", "test", userA.ToString("N"), userB.ToString("N"), now);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.SetupGet(s => s.Sessions).Returns(Array.Empty<SessionInfo>());

            using var coordinator = new RealtimeSyncCoordinator(
                rooms,
                sessionManager.Object,
                CreateJsonSerializer().Object,
                () => "srv-1",
                clock: () => now);

            var provider = new FakeSnapshotProvider();
            var issuer = new RecordingIssuer();
            using var engine = new SyncEngine(
                rooms,
                provider,
                issuer,
                () => "srv-1",
                clock: () => now,
                realtimeSync: coordinator);

            var sockA = new FakeSocket(userA, "etlp-a");
            var sockB = new FakeSocket(userB, "pc-b");

            // 1. Primary says Hello -> waiting
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockA.Mock.Object,
                MessageType = RealtimeSyncProtocol.HelloMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    deviceId = "etlp-a",
                    clientTag = "etlp",
                    itemId = "item-100",
                    positionMs = 45000,
                    isPaused = false,
                    capabilities = new[] { "play", "pause", "seek" },
                }),
            });

            var welcomeA = Assert.Single(sockA.Sent.OfType<WebSocketMessage<RealtimeSyncWelcomeData>>());
            Assert.True(welcomeA.Data.Accepted);
            Assert.Equal(RealtimeSyncProtocol.ModeWaiting, welcomeA.Data.Mode);
            Assert.False(coordinator.IsRoomRealtimeActive(room.Id));

            // 2. Participant says Hello with same ItemId -> activates realtime, broadcasts initial state anchored on Primary
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockB.Mock.Object,
                MessageType = RealtimeSyncProtocol.HelloMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    deviceId = "pc-b",
                    clientTag = "emby-pc",
                    itemId = "item-100",
                    positionMs = 12000,
                    isPaused = true,
                    capabilities = new[] { "play", "pause", "seek" },
                }),
            });

            Assert.True(coordinator.IsRoomRealtimeActive(room.Id));
            var welcomeB = Assert.Single(sockB.Sent.OfType<WebSocketMessage<RealtimeSyncWelcomeData>>());
            Assert.Equal(RealtimeSyncProtocol.ModeRealtime, welcomeB.Data.Mode);
            Assert.True(welcomeB.Data.PeerConnected);

            var stateA = Assert.Single(sockA.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>());
            var stateB = Assert.Single(sockB.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>());
            Assert.Equal(1, stateA.Data.Revision);
            Assert.Equal("activate", stateA.Data.Action);
            Assert.Equal(45000, stateA.Data.PositionMs);
            Assert.False(stateA.Data.IsPaused);
            Assert.Equal(userA.ToString("N"), stateB.Data.ActorUserId);

            // 3. Legacy SyncEngine polls with large drift (45s vs 12s) -> MUST yield and issue ZERO legacy commands
            provider.Snapshots = new List<SessionSnapshot>
            {
                MakeSnap(userA.ToString("N"), "sess-a", "item-100", 45, paused: false, now),
                MakeSnap(userB.ToString("N"), "sess-b", "item-100", 12, paused: true, now),
            };
            engine.PollOnce(now);
            Assert.Empty(issuer.Commands);
            var runtime = rooms.GetRuntime(room.Id);
            Assert.True(runtime.RealtimeSyncActive);
            Assert.Equal(RoomState.Watching, runtime.State);

            // 4. Option 1A: Participant (non-primary) pauses & seeks -> accepted, revision++, pushed to Primary
            sockA.Sent.Clear();
            sockB.Sent.Clear();
            now = now.AddSeconds(2);
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockB.Mock.Object,
                MessageType = RealtimeSyncProtocol.EventMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    eventId = "ev-b-1",
                    baseRevision = 1,
                    action = "pause",
                    itemId = "item-100",
                    positionMs = 47250,
                    isPaused = true,
                }),
            });

            var ackB = Assert.Single(sockB.Sent.OfType<WebSocketMessage<RealtimeSyncServerAckData>>());
            Assert.True(ackB.Data.Accepted);
            Assert.Equal(2, ackB.Data.Revision);
            Assert.Equal("ev-b-1", ackB.Data.EventId);

            var pushedToA = Assert.Single(sockA.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>());
            Assert.Equal(2, pushedToA.Data.Revision);
            Assert.Equal("pause", pushedToA.Data.Action);
            Assert.Equal(47250, pushedToA.Data.PositionMs);
            Assert.True(pushedToA.Data.IsPaused);
            Assert.Equal(userB.ToString("N"), pushedToA.Data.ActorUserId);

            // 5. Duplicate eventId is idempotent and does not re-broadcast
            sockA.Sent.Clear();
            sockB.Sent.Clear();
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockB.Mock.Object,
                MessageType = RealtimeSyncProtocol.EventMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    eventId = "ev-b-1",
                    baseRevision = 1,
                    action = "pause",
                    itemId = "item-100",
                    positionMs = 47250,
                    isPaused = true,
                }),
            });
            var dupAck = Assert.Single(sockB.Sent.OfType<WebSocketMessage<RealtimeSyncServerAckData>>());
            Assert.True(dupAck.Data.Accepted);
            Assert.Equal("duplicate", dupAck.Data.Reason);
            Assert.Empty(sockA.Sent);
        }

        [Fact]
        public async Task DisconnectOrLeaseExpiry_NotifiesPeerWithResetRate_AndHandsBackToSyncEngineCleanly()
        {
            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();
            var now = new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);

            var rooms = new RoomManager();
            var room = rooms.CreateSelfServiceRoom("srv-1", "", "test", userA.ToString("N"), userB.ToString("N"), now);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.SetupGet(s => s.Sessions).Returns(Array.Empty<SessionInfo>());

            using var coordinator = new RealtimeSyncCoordinator(
                rooms,
                sessionManager.Object,
                CreateJsonSerializer().Object,
                () => "srv-1",
                clock: () => now,
                leaseTimeout: TimeSpan.FromSeconds(10));

            var provider = new FakeSnapshotProvider();
            var issuer = new RecordingIssuer();
            using var engine = new SyncEngine(
                rooms,
                provider,
                issuer,
                () => "srv-1",
                clock: () => now,
                realtimeSync: coordinator);

            var sockA = new FakeSocket(userA, "etlp-a");
            var sockB = new FakeSocket(userB, "etlp-b");

            foreach (var s in new[] { sockA, sockB })
            {
                await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
                {
                    Connection = s.Mock.Object,
                    MessageType = RealtimeSyncProtocol.HelloMessageType,
                    ServerId = "srv-1",
                    Data = JsonSerializer.Serialize(new
                    {
                        protocolVersion = 1,
                        deviceId = s.DeviceId,
                        itemId = "item-200",
                        positionMs = 60000,
                        isPaused = false,
                    }),
                });
            }

            provider.Snapshots = new List<SessionSnapshot>
            {
                MakeSnap(userA.ToString("N"), "sess-a", "item-200", 60, paused: false, now),
                MakeSnap(userB.ToString("N"), "sess-b", "item-200", 10, paused: false, now),
            };
            engine.PollOnce(now);
            Assert.True(rooms.GetRuntime(room.Id).RealtimeSyncActive);
            Assert.Empty(issuer.Commands);

            // Disconnect B -> A must receive Fallback(resetPlaybackRate=true) and SyncEngine takes over on next poll
            sockA.Sent.Clear();
            sockB.Close();
            await Task.Delay(50);

            Assert.False(coordinator.IsRoomRealtimeActive(room.Id));
            var fallbackA = Assert.Single(sockA.Sent.OfType<WebSocketMessage<RealtimeSyncFallbackData>>());
            Assert.Equal("peer_disconnected", fallbackA.Data.Reason);
            Assert.True(fallbackA.Data.ResetPlaybackRate);
            Assert.True(fallbackA.Data.Revision > 1);

            now = now.AddSeconds(1);
            provider.Snapshots = new List<SessionSnapshot>
            {
                MakeSnap(userA.ToString("N"), "sess-a", "item-200", 61, paused: false, now),
                MakeSnap(userB.ToString("N"), "sess-b", "item-200", 11, paused: false, now),
            };
            engine.PollOnce(now);
            Assert.False(rooms.GetRuntime(room.Id).RealtimeSyncActive);
            // Legacy SyncEngine immediately takes over and starts Barrier/Pause on the 50s drift!
            Assert.NotEmpty(issuer.Commands);
        }

        [Fact]
        public async Task Ping_ReturnsServerTimestamps_AndTriggersFallbackWhenItemChanges()
        {
            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();
            var now = new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);

            var rooms = new RoomManager();
            var room = rooms.CreateSelfServiceRoom("srv-1", "", "test", userA.ToString("N"), userB.ToString("N"), now);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.SetupGet(s => s.Sessions).Returns(Array.Empty<SessionInfo>());

            using var coordinator = new RealtimeSyncCoordinator(
                rooms,
                sessionManager.Object,
                CreateJsonSerializer().Object,
                () => "srv-1",
                clock: () => now);

            var sockA = new FakeSocket(userA, "etlp-a");
            var sockB = new FakeSocket(userB, "etlp-b");

            foreach (var s in new[] { sockA, sockB })
            {
                await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
                {
                    Connection = s.Mock.Object,
                    MessageType = RealtimeSyncProtocol.HelloMessageType,
                    ServerId = "srv-1",
                    Data = JsonSerializer.Serialize(new
                    {
                        protocolVersion = 1,
                        deviceId = s.DeviceId,
                        itemId = "ep-1",
                        positionMs = 10000,
                        isPaused = false,
                    }),
                });
            }

            sockA.Sent.Clear();
            sockB.Sent.Clear();

            // Regular ping on same item
            now = now.AddSeconds(5);
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockA.Mock.Object,
                MessageType = RealtimeSyncProtocol.PingMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    seq = 42,
                    clientSentUtcMs = now.ToUnixTimeMilliseconds() - 50,
                    itemId = "ep-1",
                    positionMs = 15000,
                    isPaused = false,
                }),
            });

            var pong = Assert.Single(sockA.Sent.OfType<WebSocketMessage<RealtimeSyncPongData>>());
            Assert.Equal(42, pong.Data.Seq);
            Assert.Equal(RealtimeSyncProtocol.ModeRealtime, pong.Data.Mode);
            Assert.True(pong.Data.PeerConnected);
            Assert.Equal("ep-1", pong.Data.PeerItemId);
            Assert.NotNull(pong.Data.State);

            // Ping reporting a new episode -> triggers fallback so legacy handoff/waiting handles item change
            sockA.Sent.Clear();
            sockB.Sent.Clear();
            now = now.AddSeconds(5);
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockA.Mock.Object,
                MessageType = RealtimeSyncProtocol.PingMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    seq = 43,
                    clientSentUtcMs = now.ToUnixTimeMilliseconds(),
                    itemId = "ep-2",
                    positionMs = 0,
                    isPaused = false,
                }),
            });

            Assert.False(coordinator.IsRoomRealtimeActive(room.Id));
            var fbB = Assert.Single(sockB.Sent.OfType<WebSocketMessage<RealtimeSyncFallbackData>>());
            Assert.Equal("item_changed", fbB.Data.Reason);
            Assert.True(fbB.Data.ResetPlaybackRate);
        }

        [Fact]
        public async Task BufferingWait_PausesPeerAndResumesBothWhenReady()
        {
            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();
            var now = new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);
            var rooms = new RoomManager();
            rooms.CreateSelfServiceRoom("srv-1", "", "test", userA.ToString("N"), userB.ToString("N"), now);
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.SetupGet(s => s.Sessions).Returns(Array.Empty<SessionInfo>());

            using var coordinator = new RealtimeSyncCoordinator(
                rooms, sessionManager.Object, CreateJsonSerializer().Object, () => "srv-1", clock: () => now);
            var sockA = new FakeSocket(userA, "etlp-a");
            var sockB = new FakeSocket(userB, "pc-b");

            foreach (var s in new[] { sockA, sockB })
            {
                await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
                {
                    Connection = s.Mock.Object,
                    MessageType = RealtimeSyncProtocol.HelloMessageType,
                    ServerId = "srv-1",
                    Data = JsonSerializer.Serialize(new
                    {
                        protocolVersion = 1,
                        deviceId = s.DeviceId,
                        itemId = "ep-9",
                        positionMs = 30000,
                        isPaused = false,
                        capabilities = new[] { "play", "pause", "seek", "buffering", "switch_item" },
                    }),
                });
            }
            sockA.Sent.Clear();
            sockB.Sent.Clear();

            // B starts buffering -> A receives buffer_pause
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockB.Mock.Object,
                MessageType = RealtimeSyncProtocol.BufferMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    state = "buffering",
                    itemId = "ep-9",
                    positionMs = 31200,
                }),
            });

            var pauseA = Assert.Single(sockA.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>());
            Assert.Equal("buffer_pause", pauseA.Data.Action);
            Assert.True(pauseA.Data.IsPaused);
            Assert.True(pauseA.Data.WaitingForBuffer);
            Assert.Contains(userB.ToString("N"), pauseA.Data.BufferingUserIds);

            sockA.Sent.Clear();
            sockB.Sent.Clear();

            // B finishes buffering -> both A and B receive buffer_resume
            now = now.AddSeconds(2);
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockB.Mock.Object,
                MessageType = RealtimeSyncProtocol.BufferMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    state = "ready",
                    itemId = "ep-9",
                    positionMs = 31200,
                }),
            });

            var resumeA = Assert.Single(sockA.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>());
            var resumeB = Assert.Single(sockB.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>());
            Assert.Equal("buffer_resume", resumeA.Data.Action);
            Assert.False(resumeA.Data.IsPaused);
            Assert.False(resumeA.Data.WaitingForBuffer);
            Assert.Equal(resumeA.Data.Revision, resumeB.Data.Revision);
        }

        [Fact]
        public async Task SwitchItem_PrimaryOnly_DispatchesToCapablePeerAndReactivatesOnNewItem()
        {
            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();
            var now = new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);
            var rooms = new RoomManager();
            var room = rooms.CreateSelfServiceRoom("srv-1", "", "test", userA.ToString("N"), userB.ToString("N"), now);
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.SetupGet(s => s.Sessions).Returns(Array.Empty<SessionInfo>());

            using var coordinator = new RealtimeSyncCoordinator(
                rooms, sessionManager.Object, CreateJsonSerializer().Object, () => "srv-1", clock: () => now);
            var sockA = new FakeSocket(userA, "etlp-a");
            var sockB = new FakeSocket(userB, "pc-b");

            foreach (var s in new[] { sockA, sockB })
            {
                await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
                {
                    Connection = s.Mock.Object,
                    MessageType = RealtimeSyncProtocol.HelloMessageType,
                    ServerId = "srv-1",
                    Data = JsonSerializer.Serialize(new
                    {
                        protocolVersion = 1,
                        deviceId = s.DeviceId,
                        itemId = "ep-1",
                        positionMs = 10000,
                        isPaused = false,
                        capabilities = new[] { "play", "pause", "seek", "buffering", "switch_item" },
                    }),
                });
            }
            sockA.Sent.Clear();
            sockB.Sent.Clear();

            // Non-primary B cannot switch item
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockB.Mock.Object,
                MessageType = RealtimeSyncProtocol.SwitchItemMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new { protocolVersion = 1, eventId = "sw-b", itemId = "ep-2" }),
            });
            var rejB = Assert.Single(sockB.Sent.OfType<WebSocketMessage<RealtimeSyncServerAckData>>());
            Assert.False(rejB.Data.Accepted);
            Assert.Equal("primary_only", rejB.Data.Reason);

            sockA.Sent.Clear();
            sockB.Sent.Clear();

            // Primary A switches to ep-2 -> B receives SwitchItem event
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockA.Mock.Object,
                MessageType = RealtimeSyncProtocol.SwitchItemMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    eventId = "sw-a-1",
                    itemId = "ep-2",
                    mediaSourceId = "ms-2",
                    startPositionMs = 0,
                    isPaused = false,
                }),
            });

            var ackA = Assert.Single(sockA.Sent.OfType<WebSocketMessage<RealtimeSyncServerAckData>>());
            Assert.True(ackA.Data.Accepted);
            Assert.Equal("dispatched_to_peer", ackA.Data.Reason);
            var swB = Assert.Single(sockB.Sent.OfType<WebSocketMessage<RealtimeSyncSwitchItemEventData>>());
            Assert.Equal("ep-2", swB.Data.ItemId);
            Assert.Equal("ms-2", swB.Data.MediaSourceId);

            // Peer B finishes loading ep-2 and sends Hello(ep-2) -> room automatically re-activates!
            sockA.Sent.Clear();
            sockB.Sent.Clear();
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                Connection = sockB.Mock.Object,
                MessageType = RealtimeSyncProtocol.HelloMessageType,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    deviceId = sockB.DeviceId,
                    itemId = "ep-2",
                    positionMs = 0,
                    isPaused = false,
                    capabilities = new[] { "play", "pause", "seek", "buffering", "switch_item" },
                }),
            });
            Assert.True(coordinator.IsRoomRealtimeActive(room.Id));
            var actA = Assert.Single(sockA.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>());
            Assert.Equal("ep-2", actA.Data.ItemId);
            Assert.Equal("activate", actA.Data.Action);
        }

        private sealed class Pair : IDisposable
        {
            public DateTimeOffset Now = new DateTimeOffset(2026, 12, 28, 6, 0, 0, TimeSpan.Zero);
            public readonly RoomManager Rooms = new RoomManager();
            public readonly FakeSocket A = new FakeSocket(Guid.NewGuid(), "a");
            public readonly FakeSocket B = new FakeSocket(Guid.NewGuid(), "b");
            public readonly FakeSnapshotProvider Provider = new FakeSnapshotProvider();
            public readonly RecordingIssuer Issuer = new RecordingIssuer();
            public readonly Room Room;
            public readonly RealtimeSyncCoordinator Sync;
            public readonly SyncEngine Engine;

            public Pair(bool pauseOther = true)
            {
                Room = Rooms.CreateSelfServiceRoom("srv-1", "", "test", A.UserId, B.UserId, Now);
                var manager = new Mock<ISessionManager>();
                manager.SetupGet(m => m.Sessions).Returns(Array.Empty<SessionInfo>());
                Sync = new RealtimeSyncCoordinator(Rooms, manager.Object, CreateJsonSerializer().Object,
                    () => "srv-1", clock: () => Now);
                Engine = new SyncEngine(Rooms, Provider, Issuer, () => "srv-1", clock: () => Now,
                    pauseOtherOnPlaybackStop: pauseOther, realtimeSync: Sync);
            }

            public Task Hello(FakeSocket socket, string item = "movie") => Send(Sync, socket, "Hello", new
            {
                protocolVersion = 1, deviceId = socket.DeviceId, sessionId = socket.DeviceId,
                itemId = item, positionMs = 20000, isPaused = false, capabilities = new[] { "play", "pause", "seek", "switch_item" },
            });

            public async Task Connect()
            {
                await Hello(A);
                await Hello(B);
                await Confirm(Sync, A);
                await Confirm(Sync, B);
                Poll(A, B);
            }

            public void Poll(params FakeSocket[] sockets)
            {
                Provider.Snapshots = sockets.Select(s => MakeSnap(s.UserId, s.DeviceId, "movie", 20, false, Now)).ToList();
                Engine.PollOnce(Now);
            }

            public async Task<RealtimeSyncPongData> Ping(FakeSocket socket)
            {
                await Send(Sync, socket, "Ping", new { protocolVersion = 1, itemId = "movie", positionMs = 20000 });
                return socket.Sent.OfType<WebSocketMessage<RealtimeSyncPongData>>().Last().Data;
            }

            public void Dispose()
            {
                Engine.Dispose();
                Sync.Dispose();
            }
        }

        [Fact]
        public async Task Heartbeats_ProjectSixtySeconds_AndFreezeWhilePausedOrBuffering()
        {
            using var p = new Pair();
            await p.Connect();
            for (int i = 1; i <= 24; i++)
            {
                p.Now = p.Now.AddMilliseconds(2500);
                await p.Ping(p.A);
                var pong = await p.Ping(p.B);
                Assert.Equal(20000 + i * 2500, pong.State.PositionMs);
                Assert.Equal(p.Now.ToUnixTimeMilliseconds(), pong.State.ServerUtcMs);
                p.Poll(p.A, p.B);
            }
            await Send(p.Sync, p.A, "Buffer", new { protocolVersion = 1, itemId = "movie", state = "buffering", positionMs = 80000 });
            await Confirm(p.Sync, p.B);
            p.Now = p.Now.AddSeconds(5);
            Assert.Equal(80000, (await p.Ping(p.B)).State.PositionMs);
            await Send(p.Sync, p.A, "Event", new { protocolVersion = 1, itemId = "movie", action = "pause", eventId = "pause", positionMs = 81000 });
            await Confirm(p.Sync, p.B);
            await Send(p.Sync, p.A, "Buffer", new { protocolVersion = 1, itemId = "movie", state = "ready" });
            p.Now = p.Now.AddSeconds(5);
            Assert.Equal(81000, (await p.Ping(p.B)).State.PositionMs);
            Assert.Empty(p.Issuer.Commands);
        }

        [Fact]
        public async Task ReplacementRevokesOldDeviceAndRejectsItsSwitchAndHeartbeat()
        {
            using var p = new Pair();
            await p.Connect();
            var replacement = new FakeSocket(p.A.UserGuid, "new");
            await p.Hello(replacement);
            Assert.Equal(2, p.Sync.ActiveConnectionCount);
            Assert.Equal("connection_replaced", p.A.Sent.OfType<WebSocketMessage<RealtimeSyncFallbackData>>().Single().Data.Reason);
            var old = await p.Ping(p.A);
            Assert.Null(old.State);
            Assert.False(old.RequiresHello);
            await Send(p.Sync, p.A, "SwitchItem", new { protocolVersion = 1, itemId = "new", eventId = "switch" });
            Assert.False(p.A.Sent.OfType<WebSocketMessage<RealtimeSyncServerAckData>>().Single().Data.Accepted);
            Assert.Empty(p.B.Sent.OfType<WebSocketMessage<RealtimeSyncSwitchItemEventData>>());
            Assert.True((await p.Ping(replacement)).IsPrimary);
            p.Now = p.Now.AddSeconds(16);
            Assert.True((await p.Ping(replacement)).RequiresHello);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task NegativeOrMissingAck_RetriesOnceThenHandsOver(bool explicitFailure)
        {
            using var p = new Pair();
            await p.Connect();
            await Send(p.Sync, p.A, "Event", new { protocolVersion = 1, itemId = "movie", action = "pause", eventId = "pause", positionMs = 20000 });
            await Send(p.Sync, p.B, "Ack", new { protocolVersion = 1, eventId = "old", revision = 2, applied = false });
            Assert.Equal(2, p.B.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>().Count());
            for (int i = 0; i < 2; i++)
            {
                if (explicitFailure) await Confirm(p.Sync, p.B, false);
                else
                {
                    p.Now = p.Now.AddSeconds(5);
                    p.Poll(p.A, p.B);
                    if (i == 0) Assert.True(SpinWait.SpinUntil(() => p.B.Sent.Count >= 4, 3000));
                }
                Assert.Equal(i == 0, p.Sync.IsRoomRealtimeActive(p.Room.Id));
            }
            Assert.True(SpinWait.SpinUntil(() => p.B.Sent.Count >= 5, 3000));
            Assert.Equal(3, p.B.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>().Count());
            Assert.Equal(explicitFailure ? "command_failed" : "ack_timeout",
                p.B.Sent.OfType<WebSocketMessage<RealtimeSyncFallbackData>>().Single().Data.Reason);
            Assert.Null((await p.Ping(p.A)).State);
        }

        [Fact]
        public async Task RoomControlsUseRealtimeAndLeaveLegacyQueueEmpty()
        {
            using var p = new Pair();
            await p.Connect();
            int expected = 2;
            foreach (string action in new[] { "pause", "resume", "resync", "member" })
            {
                if (action == "member")
                    Assert.Equal("accepted", p.Rooms.RequestParticipantResync(p.Room.Id, p.B.UserId, () => "srv-1", p.Now).Status);
                else
                    Assert.Null(p.Rooms.Action(p.Room.Id, action, null, p.Issuer, p.Now).Error);
                expected++;
                Assert.True(SpinWait.SpinUntil(() => p.A.Sent.Count >= expected && p.B.Sent.Count >= expected, 3000));
                foreach (var socket in new[] { p.A, p.B })
                {
                    var last = socket.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>().Last().Data;
                    Assert.Equal(action == "resume" ? "play" : action == "member" ? "resync" : action, last.Action);
                    await Confirm(p.Sync, socket);
                }
                p.Poll(p.A, p.B);
                Assert.Empty(p.Rooms.GetRuntime(p.Room.Id).Pending);
            }
            Assert.Empty(p.Issuer.Commands);
        }

        [Theory]
        [InlineData(true, true, false)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, true)]
        public async Task ExplicitStopUsesOriginalPairAndPauseSetting(bool primary, bool pause, bool replaced)
        {
            using var p = new Pair(pause);
            await p.Connect();
            var peer = primary ? p.B : p.A;
            await Send(p.Sync, primary ? p.A : p.B, "Leave", new { protocolVersion = 1, reason = "playback_stopped" });
            p.Poll(p.A, p.B);
            Assert.Empty(p.Issuer.Commands);
            p.Now = p.Now.AddSeconds(1);
            p.Poll(peer);
            if (replaced) peer = new FakeSocket(peer.UserGuid, "other");
            p.Now = p.Now.AddSeconds(3);
            p.Poll(peer);
            if (pause && !replaced)
                Assert.Contains(p.Issuer.Commands, c => c.UserId == peer.UserId && c.Command == RemoteCommands.Pause);
            else
                Assert.Empty(p.Issuer.Commands);
        }

        [Fact]
        public async Task ClosedSocketWithMissingPlaybackAlsoConfirmsStop()
        {
            using var p = new Pair();
            await p.Connect();
            p.B.Close();
            p.Poll(p.A);
            Assert.Empty(p.Issuer.Commands);
            p.Now = p.Now.AddSeconds(3);
            p.Poll(p.A);
            Assert.Contains(p.Issuer.Commands, c => c.UserId == p.A.UserId && c.Command == RemoteCommands.Pause);
        }

        [Fact]
        public async Task BackgroundPrunesDeletedRoomWhileAnotherRoomExists()
        {
            using var p = new Pair();
            await p.Connect();
            p.Rooms.CreateSelfServiceRoom("srv-1", "", "other", Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"), p.Now);
            Assert.True(p.Rooms.DeleteRoom(p.Room.Id));
            p.Engine.Start();
            Assert.True(SpinWait.SpinUntil(() => !p.Sync.IsRoomRealtimeActive(p.Room.Id), 3000));
            Assert.True(SpinWait.SpinUntil(() => p.A.Sent.Count >= 3, 3000));
            Assert.Equal("room_deleted", p.A.Sent.OfType<WebSocketMessage<RealtimeSyncFallbackData>>().Single().Data.Reason);
        }

        private sealed class RecordingMessageIssuer : IMessageIssuer
        {
            private readonly object _gate = new object();
            public List<(string UserId, string SessionId, string Header, string Text, int? TimeoutMs)> Messages { get; } =
                new List<(string, string, string, string, int?)>();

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
                lock (_gate)
                {
                    Messages.Add((userId, snapshot?.SessionId, header, text, timeoutMs));
                }
                error = null;
                return true;
            }
        }

        private static Task Send(RealtimeSyncCoordinator coordinator, FakeSocket socket, string type, object data) =>
            coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                ServerId = "srv-1", Connection = socket.Mock.Object,
                MessageType = "WatchTogetherSync" + type, Data = JsonSerializer.Serialize(data),
            });

        private static Task Confirm(RealtimeSyncCoordinator coordinator, FakeSocket socket, bool success = true)
        {
            var state = socket.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>().Last().Data;
            return Send(coordinator, socket, "Ack", new
            {
                protocolVersion = 1, state.EventId, state.Revision, applied = success,
                actualPositionMs = state.PositionMs, actualPaused = state.IsPaused,
            });
        }

        private static Task WaitNotificationsIdleAsync(RealtimeSyncCoordinator coordinator)
        {
            var prop = typeof(RealtimeSyncCoordinator).GetProperty(
                "NotificationsIdle",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            return (Task)prop.GetValue(coordinator);
        }

        private static SessionInfo CreateCapableSession(string sessionId, string userId, string deviceId, bool canDisplayMessage = true)
        {
            var session = new SessionInfo(null, null)
            {
                Id = sessionId,
                UserId = userId,
                DeviceId = deviceId,
            };
            if (canDisplayMessage)
            {
                session.Capabilities = new MediaBrowser.Model.Session.ClientCapabilities
                {
                    SupportsMediaControl = true,
                    SupportedCommands = new[] { "Pause", "Unpause", "Seek", "DisplayMessage" },
                };
            }
            else
            {
                session.Capabilities = new MediaBrowser.Model.Session.ClientCapabilities
                {
                    SupportsMediaControl = false,
                    SupportedCommands = Array.Empty<string>(),
                };
            }
            return session;
        }

        [Fact]
        public async Task RealtimeActions_SendLocalizedToastsToTargetOnly_AndHonorSettingsToggle()
        {
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();
            var sockA = new FakeSocket(userA, "dev-a");
            var sockB = new FakeSocket(userB, "dev-b");

            var rooms = new RoomManager();
            var room = rooms.CreateSelfServiceRoom("srv-1", "", "toast-test", sockA.UserId, sockB.UserId, now);

            var sessionA = CreateCapableSession("sess-a", sockA.UserId, sockA.DeviceId, canDisplayMessage: true);
            var sessionB = CreateCapableSession("sess-b", sockB.UserId, sockB.DeviceId, canDisplayMessage: true);
            var sessionMgr = new Mock<ISessionManager>();
            sessionMgr.SetupGet(m => m.Sessions).Returns(new[] { sessionA, sessionB });

            var msgIssuer = new RecordingMessageIssuer();
            using var coordinator = new RealtimeSyncCoordinator(
                rooms,
                sessionMgr.Object,
                CreateJsonSerializer().Object,
                () => "srv-1",
                clock: () => now,
                messageIssuer: msgIssuer,
                notifyOnSyncActions: true,
                notificationLanguage: uid => string.Equals(uid, sockB.UserId, StringComparison.OrdinalIgnoreCase) ? "en" : "zh");

            // 1. Both peers Hello -> Activation sends "播放进度已对齐" / localized to BOTH
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.HelloMessageType,
                Connection = sockA.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    deviceId = sockA.DeviceId,
                    itemId = "ep-1",
                    positionMs = 10000,
                    isPaused = false,
                    capabilities = new[] { "play", "pause", "seek", "buffering", "switch_item" },
                }),
            });
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.HelloMessageType,
                Connection = sockB.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    deviceId = sockB.DeviceId,
                    itemId = "ep-1",
                    positionMs = 10000,
                    isPaused = false,
                    capabilities = new[] { "play", "pause", "seek", "buffering", "switch_item" },
                }),
            });
            await WaitNotificationsIdleAsync(coordinator);

            Assert.Empty(msgIssuer.Messages);
            await Confirm(coordinator, sockA);
            await WaitNotificationsIdleAsync(coordinator);
            Assert.Empty(msgIssuer.Messages);
            await Confirm(coordinator, sockB);
            await WaitNotificationsIdleAsync(coordinator);
            Assert.Equal(2, msgIssuer.Messages.Count);
            Assert.Contains(msgIssuer.Messages, m => m.UserId == sockA.UserId && m.Header == "一起观看" && m.Text == "播放进度已对齐");
            Assert.Contains(msgIssuer.Messages, m => m.UserId == sockB.UserId && m.Header == "Watch Together" && m.Text == "Playback positions are aligned.");
            msgIssuer.Messages.Clear();

            // 2. Ping/Pong MUST NOT emit any Toast
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.PingMessageType,
                Connection = sockA.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new { protocolVersion = 1, seq = 1, clientSentUtcMs = now.ToUnixTimeMilliseconds() }),
            });
            await WaitNotificationsIdleAsync(coordinator);
            Assert.Empty(msgIssuer.Messages);

            // 3. A pauses -> ONLY B receives English pause Toast
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.EventMessageType,
                Connection = sockA.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    eventId = "ev-pause",
                    action = "pause",
                    itemId = "ep-1",
                    positionMs = 15000,
                    isPaused = true,
                }),
            });
            await WaitNotificationsIdleAsync(coordinator);
            var pauseMsg = Assert.Single(msgIssuer.Messages);
            Assert.Equal(sockB.UserId, pauseMsg.UserId);
            Assert.Equal("Watch Together", pauseMsg.Header);
            Assert.Equal("The other participant paused playback.", pauseMsg.Text);
            msgIssuer.Messages.Clear();

            // 4. B plays -> ONLY A receives Chinese play Toast
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.EventMessageType,
                Connection = sockB.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    eventId = "ev-play",
                    action = "play",
                    itemId = "ep-1",
                    positionMs = 15000,
                    isPaused = false,
                }),
            });
            await WaitNotificationsIdleAsync(coordinator);
            var playMsg = Assert.Single(msgIssuer.Messages);
            Assert.Equal(sockA.UserId, playMsg.UserId);
            Assert.Equal("一起观看", playMsg.Header);
            Assert.Equal("对方已继续播放", playMsg.Text);
            msgIssuer.Messages.Clear();

            // 5. B seeks -> ONLY A receives Chinese seek Toast
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.EventMessageType,
                Connection = sockB.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    eventId = "ev-seek",
                    action = "seek",
                    itemId = "ep-1",
                    positionMs = 30000,
                    isPaused = false,
                }),
            });
            await WaitNotificationsIdleAsync(coordinator);
            var seekMsg = Assert.Single(msgIssuer.Messages);
            Assert.Equal(sockA.UserId, seekMsg.UserId);
            Assert.Equal("对方已调整播放进度", seekMsg.Text);
            msgIssuer.Messages.Clear();

            // 6. B buffers -> A receives waiting Toast; B ready -> A receives resume Toast
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.BufferMessageType,
                Connection = sockB.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new { protocolVersion = 1, state = "buffering", itemId = "ep-1", positionMs = 31000 }),
            });
            await WaitNotificationsIdleAsync(coordinator);
            var bufMsg = Assert.Single(msgIssuer.Messages);
            Assert.Equal(sockA.UserId, bufMsg.UserId);
            Assert.Equal("正在等待另一端载入，准备好后会自动继续", bufMsg.Text);
            msgIssuer.Messages.Clear();

            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.BufferMessageType,
                Connection = sockB.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new { protocolVersion = 1, state = "ready", itemId = "ep-1", positionMs = 31000 }),
            });
            await WaitNotificationsIdleAsync(coordinator);
            var resMsg = Assert.Single(msgIssuer.Messages);
            Assert.Equal(sockA.UserId, resMsg.UserId);
            Assert.Equal("对方已缓冲完成，继续播放", resMsg.Text);
            msgIssuer.Messages.Clear();

            // 7. Primary SwitchItem -> A receives waiting Toast; B re-Hellos -> both receive "已跟随切换，同步完成"
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.SwitchItemMessageType,
                Connection = sockA.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    eventId = "sw-1",
                    itemId = "ep-2",
                    startPositionMs = 0,
                    isPaused = false,
                }),
            });
            await WaitNotificationsIdleAsync(coordinator);
            var swWait = Assert.Single(msgIssuer.Messages);
            Assert.Equal(sockA.UserId, swWait.UserId);
            Assert.Equal("正在等待另一端载入，准备好后会自动继续", swWait.Text);
            msgIssuer.Messages.Clear();

            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.HelloMessageType,
                Connection = sockB.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    deviceId = sockB.DeviceId,
                    itemId = "ep-2",
                    positionMs = 0,
                    isPaused = false,
                    capabilities = new[] { "play", "pause", "seek", "buffering", "switch_item" },
                }),
            });
            await WaitNotificationsIdleAsync(coordinator);
            Assert.Empty(msgIssuer.Messages);
            await Confirm(coordinator, sockA);
            await WaitNotificationsIdleAsync(coordinator);
            Assert.Empty(msgIssuer.Messages);
            await Confirm(coordinator, sockB);
            await WaitNotificationsIdleAsync(coordinator);
            Assert.Equal(2, msgIssuer.Messages.Count);
            Assert.Contains(msgIssuer.Messages, m => m.UserId == sockA.UserId && m.Text == "已跟随切换，同步完成");
            Assert.Contains(msgIssuer.Messages, m => m.UserId == sockB.UserId && m.Text == "Media change followed. Synchronization complete.");
            msgIssuer.Messages.Clear();

            // 8. Disabling NotifyOnSyncActions via UpdateOptions suppresses all Toasts immediately
            coordinator.UpdateOptions(new SyncEngineOptions(0.5, true, true, notifyOnSyncActions: false));
            await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
            {
                MessageType = RealtimeSyncProtocol.EventMessageType,
                Connection = sockA.Mock.Object,
                ServerId = "srv-1",
                Data = JsonSerializer.Serialize(new
                {
                    protocolVersion = 1,
                    eventId = "ev-pause-silent",
                    action = "pause",
                    itemId = "ep-2",
                    positionMs = 5000,
                    isPaused = true,
                }),
            });
            await WaitNotificationsIdleAsync(coordinator);
            Assert.Empty(msgIssuer.Messages);
        }

        [Fact]
        public async Task RealtimeToasts_SkipSessionWithoutDisplayMessageCapability()
        {
            var now = new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();
            var sockA = new FakeSocket(userA, "dev-a");
            var sockB = new FakeSocket(userB, "dev-b");

            var rooms = new RoomManager();
            var room = rooms.CreateSelfServiceRoom("srv-1", "", "toast-test", sockA.UserId, sockB.UserId, now);

            var sessionA = CreateCapableSession("sess-a", sockA.UserId, sockA.DeviceId, canDisplayMessage: true);
            var sessionB = CreateCapableSession("sess-b", sockB.UserId, sockB.DeviceId, canDisplayMessage: false);
            var sessionMgr = new Mock<ISessionManager>();
            sessionMgr.SetupGet(m => m.Sessions).Returns(new[] { sessionA, sessionB });

            var msgIssuer = new RecordingMessageIssuer();
            using var coordinator = new RealtimeSyncCoordinator(
                rooms,
                sessionMgr.Object,
                CreateJsonSerializer().Object,
                () => "srv-1",
                clock: () => now,
                messageIssuer: msgIssuer,
                notifyOnSyncActions: true);

            foreach (var sock in new[] { sockA, sockB })
            {
                await coordinator.ProcessMessageAsync(new WebSocketMessageInfo
                {
                    MessageType = RealtimeSyncProtocol.HelloMessageType,
                    Connection = sock.Mock.Object,
                    ServerId = "srv-1",
                    Data = JsonSerializer.Serialize(new
                    {
                        protocolVersion = 1,
                        deviceId = sock.DeviceId,
                        itemId = "ep-1",
                        positionMs = 0,
                        isPaused = false,
                        capabilities = new[] { "play", "pause", "seek" },
                    }),
                });
            }
            await WaitNotificationsIdleAsync(coordinator);

            Assert.Empty(msgIssuer.Messages);
            await Confirm(coordinator, sockA);
            await WaitNotificationsIdleAsync(coordinator);
            Assert.Empty(msgIssuer.Messages);
            await Confirm(coordinator, sockB);
            await WaitNotificationsIdleAsync(coordinator);
            // Only A receives activation Toast; B without DisplayMessage is skipped cleanly
            var onlyA = Assert.Single(msgIssuer.Messages);
            Assert.Equal(sockA.UserId, onlyA.UserId);
        }

        [Fact]
        public async Task PausedHostWithStartupPendingFollower_HoldsRealtimeBeyondStandardAckWindow_AndCompletesOnAck()
        {
            var now = new DateTimeOffset(2026, 12, 30, 13, 0, 0, TimeSpan.Zero);
            var userA = Guid.NewGuid();
            var userB = Guid.NewGuid();
            var sockA = new FakeSocket(userA, "pc-host");
            var sockB = new FakeSocket(userB, "pc-follower");

            var rooms = new RoomManager();
            var room = rooms.CreateSelfServiceRoom("srv-1", "", "startup-wait", sockA.UserId, sockB.UserId, now);

            var sessionA = CreateCapableSession("sess-a", sockA.UserId, sockA.DeviceId, canDisplayMessage: true);
            var sessionB = CreateCapableSession("sess-b", sockB.UserId, sockB.DeviceId, canDisplayMessage: true);
            var sessionMgr = new Mock<ISessionManager>();
            sessionMgr.SetupGet(m => m.Sessions).Returns(new[] { sessionA, sessionB });

            var msgIssuer = new RecordingMessageIssuer();
            using var coordinator = new RealtimeSyncCoordinator(
                rooms,
                sessionMgr.Object,
                CreateJsonSerializer().Object,
                () => "srv-1",
                clock: () => now,
                messageIssuer: msgIssuer,
                notifyOnSyncActions: true);

            var provider = new FakeSnapshotProvider();
            var issuer = new RecordingIssuer();
            using var engine = new SyncEngine(
                rooms,
                provider,
                issuer,
                () => "srv-1",
                clock: () => now,
                realtimeSync: coordinator);

            // 1. Host enters and pauses at 120s (already past startup).
            await Send(coordinator, sockA, "Hello", new
            {
                protocolVersion = 1,
                deviceId = sockA.DeviceId,
                sessionId = "sess-a",
                itemId = "movie-1",
                positionMs = 120000,
                isPaused = true,
                startupPending = false,
                capabilities = new[] { "play", "pause", "seek", "buffering", "speed", "switch_item" },
            });

            // 2. Follower opens the same item with startupPending=true while loading/waiting for OSD.
            await Send(coordinator, sockB, "Hello", new
            {
                protocolVersion = 1,
                deviceId = sockB.DeviceId,
                sessionId = "sess-b",
                itemId = "movie-1",
                positionMs = 0,
                isPaused = false,
                startupPending = true,
                capabilities = new[] { "play", "pause", "seek", "buffering", "speed", "switch_item" },
            });

            Assert.True(coordinator.IsRoomRealtimeActive(room.Id));
            // Host ACKs activation immediately; follower defers pause/seek until OSD opens.
            await Confirm(coordinator, sockA);
            Assert.Empty(msgIssuer.Messages);

            // 3. Advance 12s (well beyond standard 4s + 4s ack timeout) with heartbeats keeping lease alive.
            for (int step = 1; step <= 4; step++)
            {
                now = now.AddSeconds(3);
                await Send(coordinator, sockA, "Ping", new { protocolVersion = 1, seq = step, itemId = "movie-1", positionMs = 120000, isPaused = true, startupPending = false });
                await Send(coordinator, sockB, "Ping", new { protocolVersion = 1, seq = step, itemId = "movie-1", positionMs = 0, isPaused = false, startupPending = true });
                provider.Snapshots = new List<SessionSnapshot>
                {
                    MakeSnap(sockA.UserId, "sess-a", "movie-1", 120, paused: true, now),
                    MakeSnap(sockB.UserId, "sess-b", "movie-1", 0, paused: false, now),
                };
                engine.PollOnce(now);
                Assert.True(coordinator.IsRoomRealtimeActive(room.Id));
                Assert.Empty(issuer.Commands);
                Assert.Empty(sockB.Sent.OfType<WebSocketMessage<RealtimeSyncFallbackData>>());
            }

            // No duplicate activation retry was sent during the startup wait window.
            Assert.Single(sockB.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>());

            // 4. Follower enters OSD, applies paused state at 120s, and ACKs -> room stays realtime and emits alignment toast.
            await Confirm(coordinator, sockB);
            await WaitNotificationsIdleAsync(coordinator);
            Assert.True(coordinator.IsRoomRealtimeActive(room.Id));
            Assert.Equal(2, msgIssuer.Messages.Count);
            Assert.Empty(issuer.Commands);
        }

        [Fact]
        public async Task StartupPendingFollower_KeepsExtendedWindowAcrossHostResume_AndTightensAfterReadyPing()
        {
            using var p = new Pair();
            await Send(p.Sync, p.A, "Hello", new
            {
                protocolVersion = 1,
                deviceId = p.A.DeviceId,
                sessionId = p.A.DeviceId,
                itemId = "movie",
                positionMs = 60000,
                isPaused = true,
                startupPending = false,
                capabilities = new[] { "play", "pause", "seek", "switch_item" },
            });
            await Send(p.Sync, p.B, "Hello", new
            {
                protocolVersion = 1,
                deviceId = p.B.DeviceId,
                sessionId = p.B.DeviceId,
                itemId = "movie",
                positionMs = 0,
                isPaused = false,
                startupPending = true,
                capabilities = new[] { "play", "pause", "seek", "switch_item" },
            });
            await Confirm(p.Sync, p.A);

            // Host resumes playback while follower is still starting up -> revision 2 keeps startup Ack window.
            p.Now = p.Now.AddSeconds(2);
            await Send(p.Sync, p.A, "Event", new
            {
                protocolVersion = 1,
                eventId = "host-play-2",
                baseRevision = 1,
                action = "play",
                itemId = "movie",
                positionMs = 60000,
                isPaused = false,
            });
            p.Now = p.Now.AddSeconds(6);
            await Send(p.Sync, p.A, "Ping", new { protocolVersion = 1, seq = 1, itemId = "movie", positionMs = 66000, isPaused = false, startupPending = false });
            await Send(p.Sync, p.B, "Ping", new { protocolVersion = 1, seq = 1, itemId = "movie", positionMs = 0, isPaused = false, startupPending = true });
            p.Poll(p.A, p.B);
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.Equal(2, p.B.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>().Count());

            // Once follower reports startupPending=false via Ping without Acking, deadline tightens back to standard 4s.
            p.Now = p.Now.AddSeconds(1);
            await Send(p.Sync, p.B, "Ping", new { protocolVersion = 1, seq = 2, itemId = "movie", positionMs = 67000, isPaused = false, startupPending = false });
            p.Now = p.Now.AddSeconds(5);
            await Send(p.Sync, p.A, "Ping", new { protocolVersion = 1, seq = 2, itemId = "movie", positionMs = 72000, isPaused = false, startupPending = false });
            await Send(p.Sync, p.B, "Ping", new { protocolVersion = 1, seq = 3, itemId = "movie", positionMs = 72000, isPaused = false, startupPending = false });
            p.Poll(p.A, p.B);
            // First timeout triggers retry (3rd State message) within standard 4s after ready.
            Assert.True(SpinWait.SpinUntil(() => p.B.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>().Count() >= 3, 3000));
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));

            // Second timeout falls back cleanly on ack_timeout.
            p.Now = p.Now.AddSeconds(5);
            await Send(p.Sync, p.A, "Ping", new { protocolVersion = 1, seq = 3, itemId = "movie", positionMs = 77000, isPaused = false, startupPending = false });
            await Send(p.Sync, p.B, "Ping", new { protocolVersion = 1, seq = 4, itemId = "movie", positionMs = 77000, isPaused = false, startupPending = false });
            p.Poll(p.A, p.B);
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.True(SpinWait.SpinUntil(() => p.B.Sent.OfType<WebSocketMessage<RealtimeSyncFallbackData>>().Any(), 3000));
            Assert.Equal("ack_timeout", p.B.Sent.OfType<WebSocketMessage<RealtimeSyncFallbackData>>().Single().Data.Reason);
        }

        [Fact]
        public async Task StartupPendingFollower_BoundedTimeoutStillFallsBackAfterStartupWindow()
        {
            using var p = new Pair();
            await Send(p.Sync, p.A, "Hello", new
            {
                protocolVersion = 1,
                deviceId = p.A.DeviceId,
                sessionId = p.A.DeviceId,
                itemId = "movie",
                positionMs = 30000,
                isPaused = true,
                startupPending = false,
            });
            await Send(p.Sync, p.B, "Hello", new
            {
                protocolVersion = 1,
                deviceId = p.B.DeviceId,
                sessionId = p.B.DeviceId,
                itemId = "movie",
                positionMs = 0,
                isPaused = false,
                startupPending = true,
            });
            await Confirm(p.Sync, p.A);

            // Keep leases alive past the 25s startup window without ever ACKing.
            for (int i = 1; i <= 3; i++)
            {
                p.Now = p.Now.AddSeconds(9);
                await Send(p.Sync, p.A, "Ping", new { protocolVersion = 1, seq = i, itemId = "movie", positionMs = 30000, isPaused = true });
                await Send(p.Sync, p.B, "Ping", new { protocolVersion = 1, seq = i, itemId = "movie", positionMs = 0, isPaused = false, startupPending = true });
                p.Poll(p.A, p.B);
            }

            // At 27s (>25s), first retry fires.
            Assert.True(SpinWait.SpinUntil(() => p.B.Sent.OfType<WebSocketMessage<RealtimeSyncStateData>>().Count() >= 2, 3000));
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));

            // 5s later (retry uses standard 4s window), room falls back cleanly on ack_timeout.
            p.Now = p.Now.AddSeconds(5);
            await Send(p.Sync, p.A, "Ping", new { protocolVersion = 1, seq = 4, itemId = "movie", positionMs = 30000, isPaused = true });
            await Send(p.Sync, p.B, "Ping", new { protocolVersion = 1, seq = 4, itemId = "movie", positionMs = 0, isPaused = false, startupPending = true });
            p.Poll(p.A, p.B);
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.True(SpinWait.SpinUntil(() => p.B.Sent.OfType<WebSocketMessage<RealtimeSyncFallbackData>>().Any(), 3000));
            Assert.Equal("ack_timeout", p.B.Sent.OfType<WebSocketMessage<RealtimeSyncFallbackData>>().Single().Data.Reason);
        }
    }
}
