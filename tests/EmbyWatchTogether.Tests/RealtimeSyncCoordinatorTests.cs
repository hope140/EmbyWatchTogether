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
    }
}
