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
        public sealed class FakeSocket
        {
            public Guid Id { get; } = Guid.NewGuid();
            public Guid UserGuid { get; }
            public string UserId => UserGuid.ToString("N");
            public string DeviceId { get; }
            public WebSocketState State { get; set; } = WebSocketState.Open;
            public List<object> Sent { get; } = new List<object>();
            public Mock<IWebSocketConnection> Mock { get; }

            public long Seq;
            public SyncOutput Last => ((WebSocketMessage<SyncOutput>)Sent.Last()).Data;
            public string Kind => ((WebSocketMessage<SyncOutput>)Sent.Last()).MessageType;
            public FakeSocket(Guid userGuid, string deviceId)
            {
                UserGuid = userGuid;
                DeviceId = deviceId;
                Mock = new Mock<IWebSocketConnection>();
                Mock.SetupGet(c => c.Id).Returns(Id);
                Mock.SetupGet(c => c.User).Returns(userGuid == Guid.Empty ? null : new User { Id = userGuid, Name = "U" });
                Mock.SetupGet(c => c.State).Returns(() => State);

                var query = new QueryParamCollection();
                if (!string.IsNullOrEmpty(deviceId))
                {
                    query.Add("deviceId", deviceId);
                }
                Mock.SetupGet(c => c.QueryString).Returns(query);

                Capture<SyncOutput>();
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

        public sealed class RecordingMessageIssuer : IMessageIssuer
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
        public sealed class Pair : IDisposable
        {
            public readonly FakeSocket A = new FakeSocket(Guid.NewGuid(), "a");
            public readonly FakeSocket B = new FakeSocket(Guid.NewGuid(), "b");
            public readonly RoomManager Rooms = new RoomManager();
            public readonly RecordingMessageIssuer Notices = new RecordingMessageIssuer();
            public readonly RealtimeSyncCoordinator Sync;
            public Room Room;
            public long Now = 10000;
            public Pair(bool create = true, bool display = true)
            {
                var sessions = new Mock<ISessionManager>();
                sessions.SetupGet(s => s.Sessions).Returns(new[] {
                    CreateCapableSession("a", A.UserId, "a", display), CreateCapableSession("b", B.UserId, "b", display)
                });
                var json = new Mock<IJsonSerializer>();
                var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                json.Setup(s => s.DeserializeFromString<SyncInput>(It.IsAny<string>()))
                    .Returns((string v) => JsonSerializer.Deserialize<SyncInput>(v, options));
                Sync = new RealtimeSyncCoordinator(Rooms, sessions.Object, json.Object, () => "srv", () => Now,
                    Notices, _ => "en");
                if (create) Create();
            }
            public void Create() => Room = Rooms.CreateSelfServiceRoom("srv", "", "test", A.UserId, B.UserId, DateTimeOffset.UtcNow);
            public async Task Wire(FakeSocket m, string kind, string json)
            {
                await Sync.ProcessMessageAsync(new WebSocketMessageInfo
                {
                    ServerId = "srv", Connection = m.Mock.Object,
                    MessageType = "WatchTogetherV2" + kind, Data = json
                });
                await Sync.FlushAsync();
            }
            public Task Register(FakeSocket m) => Wire(m, "Register", JsonSerializer.Serialize(new
                { version = 2, deviceId = m.DeviceId, sessionId = m.DeviceId }));
            public async Task Join(bool paused = true, long delay = 0, bool loading = false)
            {
                await Register(A);
                await Register(B);
                await Report(A, 120000, paused);
                Now += delay;
                await Report(B, 0, false, phase: loading ? "loading" : "ready");
                Assert.True(Sync.IsRoomRealtimeActive(Room.Id));
            }
            public Task Report(FakeSocket m, long position, bool pause, bool buffer = false, string phase = "ready",
                long? applied = null, string item = null, string epoch = null, long? clientSendMs = null,
                long sampleAgeMs = 0, string playback = null) =>
                Wire(m, "Report", JsonSerializer.Serialize(new {
                    version = 2, roomId = Room.Id, inviteId = m.Last.InviteId, epoch = epoch ?? m.Last.Epoch ?? "",
                    seq = ++m.Seq, mediaRev = m.Last.MediaRev, receivedRev = m.Last.Rev, appliedRev = applied ?? m.Last.Rev,
                    itemId = item ?? m.Last.ItemId ?? "ep1", mediaSourceId = "ms1", playbackId = playback ?? "p-" + m.DeviceId,
                    positionMs = position, paused = pause, buffering = buffer, phase, baseRate = 1, canSetRate = true,
                    clientSendMs, sampleAgeMs
                }));
            public Task Intent(FakeSocket m, string action, long position = 0, string item = "ep1",
                long? media = null, long? seq = null, double rate = 1, string reason = "", string playback = null) =>
                Wire(m, "Intent", JsonSerializer.Serialize(new {
                    version = 2, roomId = Room.Id, inviteId = m.Last.InviteId, epoch = m.Last.Epoch,
                    seq = seq ?? ++m.Seq, baseRev = m.Last.Rev, mediaRev = media ?? m.Last.MediaRev,
                    itemId = item, mediaSourceId = "ms1", positionMs = position, action, baseRate = rate, reason,
                    playbackId = playback
                }));
            public void Dispose() => Sync.Dispose();
        }

        [Fact]
        public async Task LatePlaybackStartRenewsBothInvitesWithoutDisturbingActivePlayback()
        {
            using var p = new Pair();
            await p.Register(p.A);
            await p.Register(p.B);
            await p.Report(p.A, 120000, true);
            var oldA = p.A.Last.InviteId;
            var oldB = p.B.Last.InviteId;
            p.Now += 22000;
            p.Sync.Wake(p.B.UserId, playbackStarted: true);
            await p.Sync.FlushAsync();
            Assert.NotEqual(oldA, p.A.Last.InviteId);
            Assert.NotEqual(oldB, p.B.Last.InviteId);
            await p.Report(p.A, 120000, true);
            p.Now += 5000;
            p.Sync.Sweep();
            await p.Sync.FlushAsync();
            await p.Report(p.B, 0, false);
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            var epoch = p.B.Last.Epoch;
            p.Sync.Wake(p.B.UserId, playbackStarted: true);
            await p.Sync.FlushAsync();
            Assert.Equal(epoch, p.B.Last.Epoch);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, false)]
        [InlineData(true, true)]
        [InlineData(false, true)]
        public async Task AmbiguousDevicesNeverBindBasedOnReportOrder(bool primary, bool secondReportsLast)
        {
            using var p = new Pair();
            var first = primary ? p.A : p.B;
            var peer = primary ? p.B : p.A;
            var second = new FakeSocket(first.UserGuid, "other");
            await p.Register(first);
            await p.Register(second);
            await p.Register(peer);
            await p.Report(first, 120000, true);
            if (!secondReportsLast) await p.Report(second, 120000, true);
            await p.Report(peer, 120000, true);
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            p.Now += 200;
            if (secondReportsLast) await p.Report(second, 120000, true);
            await p.Report(first, 120000, true);
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.Equal("bind", second.Last.Mode);
            second.Close();
            await p.Report(peer, 120000, true);
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
        }

        [Fact]
        public async Task MembershipWakeDoesNotProbeBoundDevicesOrRefreshUnrelatedInvites()
        {
            using var p = new Pair();
            await p.Join();
            var a2 = new FakeSocket(Guid.NewGuid(), "a2");
            var b2 = new FakeSocket(Guid.NewGuid(), "b2");
            var other = p.Rooms.CreateSelfServiceRoom("srv", "", "other", a2.UserId, b2.UserId, DateTimeOffset.UtcNow);
            await p.Register(a2);
            await p.Register(b2);
            var waiting = a2.Last.InviteId;
            var active = p.A.Last.Epoch;
            p.A.Mock.Invocations.Clear();
            p.B.Mock.Invocations.Clear();
            p.Sync.Wake(p.A.UserId, playbackStarted: true);
            p.Sync.Wake(null);
            await p.Sync.FlushAsync();
            Assert.Equal(active, p.A.Last.Epoch);
            Assert.Equal(waiting, a2.Last.InviteId);
            Assert.Equal("bind", b2.Last.Mode);
            p.A.Mock.VerifyGet(c => c.State, Times.Never);
            p.B.Mock.VerifyGet(c => c.State, Times.Never);

            p.Rooms.LeaveParticipant(other.Id, a2.UserId);
            await p.Sync.FlushAsync();
            Assert.Equal("dormant", a2.Last.Mode);
            Assert.Equal("dormant", b2.Last.Mode);
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            p.Rooms.SetParticipantJoined(other.Id, a2.UserId, true);
            await p.Sync.FlushAsync();
            Assert.Equal("bind", a2.Last.Mode);
            Assert.NotEqual(waiting, a2.Last.InviteId);
            Assert.Equal(active, p.B.Last.Epoch);
        }

        [Fact]
        public async Task MultipleWaitingDevicesProbeEachSocketOncePerMembershipWake()
        {
            using var p = new Pair();
            var extra = new FakeSocket(p.B.UserGuid, "extra");
            await p.Register(p.A);
            await p.Register(p.B);
            await p.Register(extra);
            foreach (var m in new[] { p.A, p.B, extra }) m.Mock.Invocations.Clear();
            p.Sync.Wake(null);
            await p.Sync.FlushAsync();
            foreach (var m in new[] { p.A, p.B, extra })
            {
                m.Mock.VerifyGet(c => c.State, Times.AtMostOnce);
                Assert.Equal("bind", m.Last.Mode);
            }
            p.B.Close();
            await p.Sync.FlushAsync();
            Assert.Equal("bind", p.A.Last.Mode);
            extra.Close();
            await p.Sync.FlushAsync();
            Assert.Equal("dormant", p.A.Last.Mode);
        }

        [Fact]
        public async Task StableReportReadsTheAuthenticatedUserOnce()
        {
            using var p = new Pair();
            await p.Join();
            p.A.Mock.Invocations.Clear();
            await p.Report(p.A, 120000, true);
            p.A.Mock.VerifyGet(c => c.User, Times.Once);
            Assert.Equal(p.A.Seq, p.A.Last.EchoReportSeq);
        }

        [Fact]
        public async Task RenewingOnePairDoesNotExtendAnotherInvitationOrExpireThePairEarly()
        {
            using var p = new Pair();
            await p.Join();
            var a = new FakeSocket(Guid.NewGuid(), "waiting-a");
            var b = new FakeSocket(Guid.NewGuid(), "waiting-b");
            p.Rooms.CreateSelfServiceRoom("srv", "", "waiting", a.UserId, b.UserId, DateTimeOffset.UtcNow);
            await p.Register(a);
            await p.Register(b);
            var start = p.Now;
            foreach (var elapsed in new[] { 12000, 15000, 24000 })
            {
                p.Now = start + elapsed;
                await p.Report(p.A, 120000, true);
                await p.Report(p.B, 120000, true);
                p.Sync.Sweep();
                await p.Sync.FlushAsync();
                Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
                Assert.Equal("bind", b.Last.Mode);
            }
            p.Now = start + 25000;
            p.Sync.Sweep();
            await p.Sync.FlushAsync();
            Assert.Equal("dormant", a.Last.Mode);
            Assert.Equal("dormant", b.Last.Mode);
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            p.Now = start + 38999;
            await p.Report(p.A, 120000, true);
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            p.Now++;
            p.Sync.Sweep();
            await p.Sync.FlushAsync();
            Assert.Equal("lease_expired", p.A.Last.Reason);
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
        }

        [Fact]
        public async Task OrdinaryWakeDoesNotRenewAndExpiredInvitationCannotBind()
        {
            using var p = new Pair();
            await p.Register(p.A);
            await p.Register(p.B);
            var first = p.A.Last.InviteId;
            p.Now += 22000;
            p.Sync.Wake(p.B.UserId);
            await p.Sync.FlushAsync();
            Assert.Equal(first, p.A.Last.InviteId);
            p.Now += 3000;
            p.Sync.Sweep();
            await p.Sync.FlushAsync();
            Assert.Equal("dormant", p.A.Last.Mode);
            Assert.Equal("dormant", p.B.Last.Mode);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task IdleOrSilentExtraDeviceDoesNotBlockAnUnambiguousPair(bool idle)
        {
            using var p = new Pair();
            var extra = new FakeSocket(p.A.UserGuid, "other");
            await p.Register(p.A);
            await p.Register(extra);
            await p.Register(p.B);
            await p.Report(p.A, 120000, true);
            await p.Report(p.B, 0, false);
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            if (idle) await p.Report(extra, 0, false, phase: "idle");
            else
            {
                p.Now += 3100;
                await p.Report(p.A, 120000, true);
            }
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.True(p.A.Last.IsPrimary);
            Assert.Equal("dormant", extra.Last.Mode);
        }

        [Fact]
        public async Task SharedWireFixtureAndMembershipWake()
        {
            using var p = new Pair(false);
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "v2.json");
            using var fixture = JsonDocument.Parse(System.IO.File.ReadAllText(file));
            await p.Wire(p.A, "Register", fixture.RootElement.GetProperty("register").GetRawText());
            await p.Register(p.B);
            Assert.Equal("dormant", p.A.Last.Mode);
            Assert.Equal(0, p.Sync.ActiveRealtimeRoomCount);
            p.Create();
            await p.Sync.FlushAsync();
            Assert.Equal("bind", p.A.Last.Mode);
            Assert.NotEqual(p.A.Last.InviteId, p.B.Last.InviteId);
            foreach (var m in new[] { p.A, p.B })
                await p.Wire(m, "Report", fixture.RootElement.GetProperty("report").GetRawText()
                    .Replace("\"r\"", JsonSerializer.Serialize(p.Room.Id))
                    .Replace("\"i1\"", JsonSerializer.Serialize(m.Last.InviteId)));
            Assert.Equal("WatchTogetherV2Target", p.A.Kind);
            Assert.Equal(120000, p.A.Last.AnchorMs);
            Assert.True(p.A.Last.IsPrimary);
            Assert.False(p.B.Last.IsPrimary);
        }

        [Theory]
        [InlineData("loading", false)]
        [InlineData("seeking", false)]
        [InlineData("ready", true)]
        public async Task PrimaryMustFinishStartupBeforeProvidingTheFirstAnchor(string phase, bool buffering)
        {
            using var p = new Pair();
            await p.Register(p.A);
            await p.Register(p.B);
            await p.Report(p.A, 0, false, buffer: buffering, phase: phase);
            await p.Report(p.B, 30000, false);
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.Equal("bind", p.B.Last.Mode);
            p.Now += 2500;
            await p.Report(p.A, 120000, true);
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.Equal(120000, p.B.Last.AnchorMs);
            Assert.Equal("pause", p.B.Last.Intent);
            Assert.Equal("", p.B.Last.Hold);
        }

        [Fact]
        public async Task LoadingSecondPrimaryStillPreventsAnAmbiguousBinding()
        {
            using var p = new Pair();
            var extra = new FakeSocket(p.A.UserGuid, "other");
            await p.Register(p.A);
            await p.Register(extra);
            await p.Register(p.B);
            await p.Report(p.A, 120000, true);
            await p.Report(extra, 0, false, phase: "loading");
            await p.Report(p.B, 0, false);
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            await p.Report(extra, 0, false, phase: "idle");
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.Equal(120000, p.B.Last.AnchorMs);
        }

        [Fact]
        public async Task PlaybackWithdrawnBeforeBindingCannotProvideAStaleAnchor()
        {
            using var p = new Pair();
            await p.Register(p.A);
            await p.Register(p.B);
            await p.Report(p.A, 120000, true);
            await p.Report(p.A, 0, false, phase: "released");
            await p.Report(p.B, 0, false);
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.Equal("dormant", p.A.Last.Mode);
            Assert.Equal("bind", p.B.Last.Mode);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task StopCrossingFirstTargetCancelsOnlyTheUnansweredPlayback(bool primary)
        {
            using var p = new Pair();
            await p.Join();
            var stopped = primary ? p.A : p.B;
            await p.Wire(stopped, "Report", JsonSerializer.Serialize(new {
                version = 2, roomId = p.Room.Id, inviteId = stopped.Last.InviteId, epoch = "",
                seq = ++stopped.Seq, phase = "released", playbackId = "p-" + stopped.DeviceId
            }));
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.Equal("released", p.A.Last.Reason);
            Assert.False(p.A.Last.Pause);
            Assert.False(p.B.Last.Pause);
        }

        [Theory]
        [InlineData("other_playback")]
        [InlineData("other_epoch")]
        [InlineData("answered")]
        [InlineData("acted")]
        public async Task AStaleWithdrawalCannotCancelLivePlayback(string reason)
        {
            using var p = new Pair();
            await p.Join();
            if (reason == "answered") await p.Report(p.A, 120000, true);
            if (reason == "acted") await p.Intent(p.A, "seek", 180000);
            var epoch = p.A.Last.Epoch;
            await p.Wire(p.A, "Report", JsonSerializer.Serialize(new {
                version = 2, roomId = p.Room.Id, inviteId = p.A.Last.InviteId,
                epoch = reason == "other_epoch" ? "old" : "", seq = ++p.A.Seq,
                phase = "released", playbackId = reason == "other_playback" ? "changed" : "p-a"
            }));
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.Equal(epoch, p.A.Last.Epoch);
        }

        [Theory]
        [InlineData(false, 122200)]
        [InlineData(true, 120000)]
        public async Task FreshAnchorAndNoForcedRollback(bool pause, long expected)
        {
            using var p = new Pair();
            await p.Join(pause, 2200);
            Assert.Equal(expected, p.A.Last.AnchorMs);
            Assert.Equal(p.A.Last.AnchorServerMs, p.Now);
            Assert.Equal(p.A.Last.Epoch, p.B.Last.Epoch);
            await p.Report(p.A, expected, pause);
            await p.Report(p.B, expected, pause);
            for (int i = 0; i < 24; i++)
            {
                p.Now += 2500;
                await p.Report(p.A, expected, pause);
                await p.Report(p.B, expected, pause);
            }
            Assert.Equal(1, p.A.Last.Rev);
            Assert.Equal(expected, p.A.Last.AnchorMs);
            Assert.Equal(p.Now, p.A.Last.ServerSendMs);
        }

        [Theory]
        [InlineData("primary")]
        [InlineData("peer")]
        public async Task SlowSeekAndReplacementDoNotPublishZero(string who)
        {
            using var p = new Pair();
            await p.Join(loading: true);
            var actor = who == "peer" ? p.B : p.A;
            await p.Report(p.B, 0, false, true, "seeking", 0);
            p.Now += 3100;
            await p.Intent(actor, "seek", 180000, rate: 0.96);
            await p.Report(p.B, 0, false, true, "seeking", 1);
            Assert.Equal(180000, p.B.Last.AnchorMs);
            Assert.Equal(1, p.B.Last.BaseRate);
            Assert.Equal("", p.B.Last.Hold);
            await p.Report(p.B, 180000, true, true);
            Assert.Equal("buffering", p.A.Last.Hold);
            Assert.Equal(180000, p.A.Last.AnchorMs);
            p.Now += 8000;
            await p.Report(p.B, 180000, true, false);
            Assert.Equal("", p.A.Last.Hold);
            Assert.Equal("pause", p.A.Last.Intent);
        }

        [Fact]
        public async Task ASlowLinkCannotRepeatedlyPullBothClocksBack()
        {
            using var p = new Pair();
            await p.Join(false);
            long activation = p.Now;
            // The first receipt follows a 450 ms journey in each direction.
            // Neither client clock shares the server's monotonic origin.
            p.Now += 900;
            for (int i = 0; i < 25; i++)
            {
                var age = i % 2 == 0 ? 0 : 130;
                var sentAt = p.Now - 450;
                var position = 120000 + sentAt - activation - age;
                await p.Report(p.A, position, false, clientSendMs: sentAt + 7200000, sampleAgeMs: age);
                await p.Report(p.B, position, false, clientSendMs: sentAt - 9000, sampleAgeMs: age);
                Assert.Equal(1, p.A.Last.Rev);
                Assert.Equal(1, p.B.Last.Rev);
                var status = p.Sync.Describe(p.Room.Id);
                Assert.Equal(120000 + p.Now - activation, status.PositionMs);
                Assert.All(status.Members, member => Assert.Equal(0L, member.DriftMs));
                p.Now += 2500;
            }
        }

        [Theory]
        [InlineData(700)]
        [InlineData(800)]
        [InlineData(1100)]
        public async Task SlowFirstAcknowledgementCannotAuthorizeAClockRollback(int delay)
        {
            using var p = new Pair();
            await p.Join(false);
            // A client without a trustworthy clock starts at the anchor as it
            // receives it. A high-latency path must not cause repeated seeks.
            p.Now += 2 * delay;
            for (int i = 0; i < 12; i++)
            {
                await p.Report(p.A, 120000 + i * 2500, false, clientSendMs: 300000 + 2500 * i);
                await p.Report(p.B, 120000 + i * 2500, false, clientSendMs: 200000 + 2500 * i);
                Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
                Assert.Equal(1, p.A.Last.Rev);
                p.Now += 2500;
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task CalibrationPreservesTheLastActionOriginWhileANewSeekChangesIt(bool primary)
        {
            using var p = new Pair();
            await p.Join();
            var actor = primary ? p.A : p.B;
            await p.Intent(actor, "play");
            var played = p.A.Last;
            Assert.Equal(primary ? "primary" : "peer", played.Origin.Member);
            Assert.Equal(actor.Seq, played.Origin.Seq);
            await p.Report(p.A, 120000, false);
            await p.Report(p.B, 120000, false);
            for (int i = 1; i <= 2; i++)
            {
                p.Now += 2500;
                await p.Report(p.A, 120465 + 2500 * i, false);
            }
            foreach (var target in new[] { p.A.Last, p.B.Last })
            {
                Assert.Equal(played.Rev + 1, target.Rev);
                Assert.Equal(played.MediaRev, target.MediaRev);
                Assert.Equal(played.Origin.Member, target.Origin.Member);
                Assert.Equal(played.Origin.Seq, target.Origin.Seq);
                Assert.Equal(125465, target.AnchorMs);
            }
            await p.Intent(actor, "seek", 125930);
            Assert.True(p.B.Last.Origin.Seq > played.Origin.Seq);
            Assert.Equal(actor.Seq, p.B.Last.Origin.Seq);
            Assert.Equal(125930, p.B.Last.AnchorMs);
        }

        [Fact]
        public async Task ADelayedPrimaryStillCalibratesARealDriftAtTheSamplingTime()
        {
            using var p = new Pair();
            await p.Join(false);
            p.Now += 900;
            await p.Report(p.A, 120450, false, clientSendMs: 300000);
            await p.Report(p.B, 120450, false, clientSendMs: 200000);
            // The receive delay varies, the actual clock is consistently 500 ms behind.
            p.Now += 2700;
            await p.Report(p.A, 122450, false, clientSendMs: 302500);
            Assert.Equal(1, p.A.Last.Rev);
            p.Now += 2300;
            await p.Report(p.A, 124950, false, clientSendMs: 305000);
            Assert.Equal(2, p.A.Last.Rev);
            Assert.Equal(124950, p.B.Last.AnchorMs);
            Assert.Equal(p.Now - 450, p.B.Last.AnchorServerMs);
            Assert.Equal(125400, p.Sync.Describe(p.Room.Id).PositionMs);
        }

        [Theory]
        [InlineData(150, -150, 2)]
        [InlineData(-150, 150, 2)]
        [InlineData(150, -100, 1)]
        [InlineData(150, 150, 1)]
        public async Task OppositeClockErrorsAreMeasuredBetweenTheTwoPlayers(int host, int peer, long revision)
        {
            using var p = new Pair();
            await p.Join(false);
            p.Now += 300;
            await p.Report(p.A, 120150 + host, false, clientSendMs: 900000);
            await p.Report(p.B, 120150 + peer, false, clientSendMs: 400000);
            for (int n = 1; n <= 2; n++)
            {
                p.Now += 2500;
                await p.Report(p.B, 120150 + peer + 2500 * n, false, clientSendMs: 400000 + 2500 * n);
                await p.Report(p.A, 120150 + host + 2500 * n, false, clientSendMs: 900000 + 2500 * n);
                if (n == 1) Assert.Equal(1, p.A.Last.Rev);
            }
            Assert.Equal(revision, p.A.Last.Rev);
            Assert.Equal(125300 + (revision == 2 ? host : 0), p.Sync.Describe(p.Room.Id).PositionMs);
        }

        [Fact]
        public async Task SmallDriftWithinTheClockEstimateUncertaintyDoesNotReissueATarget()
        {
            using var p = new Pair();
            await p.Join(false);
            p.Now += 400;
            for (int n = 0; n < 5; n++)
            {
                // Each estimate has a +/-200ms margin. The observed 80ms primary
                // error does not justify shifting the entire room timeline.
                await p.Report(p.B, 120380 + 2500 * n, false, clientSendMs: 400000 + 2500 * n);
                await p.Report(p.A, 120120 + 2500 * n, false, clientSendMs: 900000 + 2500 * n);
                Assert.Equal(1, p.A.Last.Rev);
                p.Now += 2500;
            }
        }

        [Fact]
        public async Task SustainedPrimaryDriftAboveTheDeadbandStillCorrectsOnAWiderLink()
        {
            using var p = new Pair();
            await p.Join(false);
            p.Now += 800;
            for (int n = 0; n < 3; n++)
            {
                // Host is consistently 300 ms ahead and the peer 100 ms behind.
                // This should settle early, not after a later network change.
                await p.Report(p.A, 120700 + 2500 * n, false, clientSendMs: 900000 + 2500 * n);
                await p.Report(p.B, 120300 + 2500 * n, false, clientSendMs: 400000 + 2500 * n);
                p.Now += 2500;
            }
            Assert.Equal(2, p.A.Last.Rev);
            Assert.Equal(125700, p.A.Last.AnchorMs);
        }

        [Fact]
        public async Task ATemporaryLossOfReadinessBreaksTheCalibrationSequence()
        {
            using var p = new Pair();
            await p.Join(false);
            await p.Report(p.A, 120000, false);
            await p.Report(p.B, 120000, false);
            p.Now += 2500;
            await p.Report(p.A, 122100, false);
            p.Now += 1000;
            await p.Report(p.A, 0, false, phase: "seeking");
            p.Now += 1500;
            await p.Report(p.A, 124600, false);
            Assert.Equal(1, p.A.Last.Rev);
            p.Now += 2500;
            await p.Report(p.A, 127100, false);
            Assert.Equal(2, p.A.Last.Rev);
        }

        [Fact]
        public async Task ANewInvitationDiscardsThePreviousLinkTiming()
        {
            using var p = new Pair();
            await p.Join(false);
            p.Now += 200;
            await p.Report(p.A, 120100, false, clientSendMs: 100000);
            await p.Report(p.B, 120100, false, clientSendMs: 100000);
            string old = p.A.Last.Epoch;
            p.Rooms.LeaveParticipant(p.Room.Id, p.A.UserId);
            p.Rooms.SetParticipantJoined(p.Room.Id, p.A.UserId, true);
            await p.Sync.FlushAsync();
            await p.Report(p.A, 60000, false);
            await p.Report(p.B, 60000, false);
            Assert.NotEqual(old, p.A.Last.Epoch);
            p.Now += 800;
            await p.Report(p.A, 60400, false, clientSendMs: 100500);
            await p.Report(p.B, 60400, false, clientSendMs: 100500);
            Assert.All(p.Sync.Describe(p.Room.Id).Members, m =>
            {
                Assert.Equal(400, m.SampleAgeMs);
                Assert.Equal(0, m.DriftMs);
            });
        }

        [Theory]
        [InlineData(-1L)]
        [InlineData(long.MaxValue)]
        public async Task InvalidClientTimesCannotChangeTheAnchorOrTheLease(long timestamp)
        {
            using var p = new Pair();
            await p.Join(false);
            await p.Report(p.A, 120000, false);
            await p.Report(p.B, 120000, false);
            for (int i = 1; i <= 3; i++)
            {
                p.Now += 2500;
                await p.Report(p.A, 119500 + 2500 * i, false, clientSendMs: timestamp);
                await p.Report(p.B, 120000 + 2500 * i, false);
            }
            Assert.Equal(1, p.B.Last.Rev);
            p.Now += 15000;
            p.Sync.Sweep();
            await p.Sync.FlushAsync();
            Assert.Equal("lease_expired", p.A.Last.Reason);
        }

        [Fact]
        public async Task DriftRequiresASampleFromTheCurrentTimeline()
        {
            using var p = new Pair();
            await p.Join(false);
            await p.Report(p.A, 120000, false);
            await p.Report(p.B, 120000, false);
            p.Now += 2500;
            await p.Report(p.A, 122965, false);
            p.Now += 2500;
            await p.Report(p.A, 125465, false);
            Assert.Equal(2, p.A.Last.Rev);
            RealtimeObservation Peer() => p.Sync.Describe(p.Room.Id).Members.Single(m => !m.Primary);
            Assert.Equal(5000, Peer().SampleAgeMs);
            Assert.Null(Peer().DriftMs);

            // The client has received the new target but its cached position
            // predates the anchor. Do not subtract it from the new timeline.
            p.Now += 100;
            await p.Report(p.B, 124800, false, applied: 1, sampleAgeMs: 300);
            Assert.Equal(2, Peer().ReceivedRev);
            Assert.Null(Peer().DriftMs);
            p.Now += 400;
            await p.Report(p.B, 121465, false, applied: 1);
            Assert.Equal(-4500, Peer().DriftMs);
        }

        [Fact]
        public async Task ASeekInTheSameMillisecondDoesNotReuseThePreviousDrift()
        {
            using var p = new Pair();
            await p.Join();
            await p.Report(p.A, 120000, true);
            await p.Report(p.B, 120000, true);
            await p.Intent(p.A, "seek", 45000);
            Assert.All(p.Sync.Describe(p.Room.Id).Members, m => Assert.Null(m.DriftMs));
            await p.Report(p.B, 45050, true);
            Assert.Equal(50, p.Sync.Describe(p.Room.Id).Members.Single(m => !m.Primary).DriftMs);
        }

        [Fact]
        public async Task AuthoritativeClockOnlyFollowsTwoIndependentStablePrimarySamples()
        {
            using var p = new Pair();
            await p.Join(false);
            await p.Report(p.A, 120000, false);
            await p.Report(p.B, 120000, false);
            p.Now += 2500;
            await p.Report(p.B, 122000, false);
            await p.Report(p.A, 122100, false);
            Assert.Equal(1, p.A.Last.Rev);
            p.Now += 2500;
            await p.Report(p.A, 124600, false);
            Assert.Equal(2, p.B.Last.Rev);
            Assert.Equal(124600, p.B.Last.AnchorMs);
            Assert.Equal(1, p.B.Last.MediaRev);
            var summary = p.Sync.Describe(p.Room.Id);
            Assert.Equal(2, summary.Members.Length);
            Assert.DoesNotContain(p.A.UserId, JsonSerializer.Serialize(summary));
            Assert.DoesNotContain(p.A.Last.Epoch, JsonSerializer.Serialize(summary));
        }

        [Fact]
        public async Task TwoBuffersAndManualPausePreserveLatestIntent()
        {
            using var p = new Pair();
            await p.Join(false);
            await p.Report(p.A, 120000, false);
            await p.Report(p.B, 120000, false, true);
            await p.Report(p.A, 120000, true, true);
            await p.Report(p.B, 120000, true);
            Assert.Equal("buffering", p.A.Last.Hold);
            Assert.Null(p.Rooms.Action(p.Room.Id, "pause", null, null, DateTimeOffset.UtcNow).Error);
            await p.Sync.FlushAsync();
            await p.Report(p.A, 120000, true);
            Assert.Equal("", p.B.Last.Hold);
            Assert.Equal("pause", p.B.Last.Intent);
            Assert.Equal(120000, p.B.Last.AnchorMs);
        }

        [Fact]
        public async Task SelectionDeadlineIsBoundedAcrossNewSelections()
        {
            using var p = new Pair();
            await p.Join();
            for (int i = 0; i < 6; i++)
            {
                await p.Intent(p.A, "select", item: "ep" + (i + 2));
                await p.Report(p.B, 0, false, phase: "loading", applied: 0);
                p.Now += 10000;
            }
            p.Sync.Sweep();
            await p.Sync.FlushAsync();
            Assert.Equal("load_timeout", p.B.Last.Reason);
            Assert.Equal("load_timeout", p.Rooms.GetRuntime(p.Room.Id).LastSyncExit);
        }

        [Fact]
        public async Task SharedRateIsExplicitAndPrimaryOnly()
        {
            using var p = new Pair();
            await p.Join(false);
            await p.Intent(p.B, "setRate", rate: 2);
            Assert.Equal(1, p.A.Last.BaseRate);
            await p.Intent(p.A, "setRate", rate: 1.5);
            p.Now += 2000;
            await p.Intent(p.B, "pause");
            Assert.Equal(123000, p.A.Last.AnchorMs);
            Assert.Equal(1.5, p.B.Last.BaseRate);
        }

        [Theory]
        [InlineData("pause", true)]
        [InlineData("play", false)]
        [InlineData("setRate", false)]
        public async Task RedundantControlsAcknowledgeOnlyTheSender(string action, bool paused)
        {
            using var p = new Pair();
            await p.Join(paused);
            await p.Report(p.A, 120000, paused);
            await p.Report(p.B, 120000, paused);
            await p.Sync.NotificationsIdle;
            var otherCount = p.B.Sent.Count;
            var notices = p.Notices.Messages.Count;
            var target = p.A.Last;
            p.Now += 500;
            await p.Intent(p.A, action);
            await p.Sync.NotificationsIdle;
            Assert.Equal(p.A.Seq, p.A.Last.AcceptedSeq);
            Assert.Equal(target.Rev, p.A.Last.Rev);
            Assert.Equal(target.AnchorServerMs, p.A.Last.AnchorServerMs);
            Assert.Equal(otherCount, p.B.Sent.Count);
            Assert.Equal(notices, p.Notices.Messages.Count);
        }

        [Fact]
        public async Task RepeatedPauseCannotRestartAnOutstandingAlignmentDeadline()
        {
            using var p = new Pair();
            await p.Join(false);
            await p.Intent(p.A, "pause");
            p.Now += 10000;
            await p.Report(p.A, 120000, true);
            await p.Intent(p.B, "pause");
            p.Now += 5000;
            p.Sync.Sweep();
            await p.Sync.FlushAsync();
            Assert.Equal("alignment_timeout", p.A.Last.Reason);
        }

        [Fact]
        public async Task ARealPauseDuringAnAutomaticHoldStillChangesTheIntent()
        {
            using var p = new Pair();
            await p.Join(false);
            await p.Report(p.A, 120000, false);
            await p.Report(p.B, 120000, false, true);
            var held = p.A.Last;
            await p.Intent(p.A, "pause");
            Assert.Equal(held.Rev + 1, p.B.Last.Rev);
            Assert.Equal("buffering", p.B.Last.Hold);
            Assert.Equal("pause", p.B.Last.Intent);
        }

        [Theory]
        [InlineData("ep4")]
        [InlineData("ep1")]
        public async Task RapidSelectionConvergesOnLatestEvenOnReturnToOriginal(string last)
        {
            using var p = new Pair();
            await p.Join();
            var epoch = p.A.Last.Epoch;
            await p.Intent(p.B, "select", item: "unauthorized");
            Assert.Equal("ep1", p.A.Last.ItemId);
            foreach (var id in new[] { "ep2", "ep3", last }) await p.Intent(p.A, "select", 5000, id, 1);
            Assert.Equal("loading", p.B.Last.Hold);
            Assert.Equal(last, p.B.Last.ItemId);
            Assert.Equal(4, p.B.Last.MediaRev);
            await p.Intent(p.B, "seek", 1000, media: 1);
            await p.Intent(p.A, "select", item: "stale", seq: 1);
            await p.Report(p.B, 0, false, phase: "loading", item: "ep2", applied: 0);
            Assert.Equal(5000, p.A.Last.AnchorMs);
            await p.Report(p.A, 5000, true);
            await p.Report(p.B, 5000, true);
            Assert.Equal("", p.A.Last.Hold);
            Assert.Equal("play", p.B.Last.Intent);
            Assert.Equal(epoch, p.B.Last.Epoch);
            Assert.Equal(5, p.B.Last.Rev);
        }

        [Theory]
        [InlineData("pause")]
        [InlineData("resume")]
        [InlineData("resync")]
        [InlineData("member")]
        public async Task RoomControlsDuringLoadingDoNotIssueHttp(string action)
        {
            using var p = new Pair();
            await p.Join();
            await p.Intent(p.A, "select", 1000, "new");
            if (action == "member")
                Assert.Equal("accepted", p.Rooms.RequestParticipantResync(p.Room.Id, p.B.UserId, () => "srv", DateTimeOffset.UtcNow).Status);
            else Assert.Null(p.Rooms.Action(p.Room.Id, action, null, null, DateTimeOffset.UtcNow).Error);
            await p.Sync.FlushAsync();
            Assert.Equal(3, p.A.Last.Rev);
            Assert.Equal("loading", p.B.Last.Hold);
            Assert.Empty(p.Rooms.GetRuntime(p.Room.Id).Pending);
            await p.Report(p.A, 1000, true);
            await p.Report(p.B, 1000, true);
            Assert.Equal(action == "pause" ? "pause" : "play", p.B.Last.Intent);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task ImmediateStopCanNameTheSelectionBeforeItsFirstReport(long media)
        {
            using var p = new Pair();
            await p.Join();
            await p.Intent(p.A, "select", item: "ep2", playback: "new");
            await p.Intent(p.A, "stop", media: media, playback: "new", reason: "playback_stopped");
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.Equal("playback_stopped", p.B.Last.Reason);
            Assert.True(p.B.Last.Pause);
            Assert.False(p.A.Last.Pause);
        }

        [Theory]
        [InlineData(1, "intermediate")]
        [InlineData(2, "latest")]
        [InlineData(3, "p-a")]
        [InlineData(3, null)]
        public async Task EarlierPlaybackCannotStopTheFinalSelection(long media, string playback)
        {
            using var p = new Pair();
            await p.Join();
            await p.Intent(p.A, "select", media: 1, item: "ep2", playback: "intermediate");
            await p.Intent(p.A, "select", media: 1, item: "ep3", playback: "latest");
            await p.Intent(p.A, "stop", media: media, playback: playback, reason: "playback_stopped");
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.Equal("ep3", p.B.Last.ItemId);
            await p.Intent(p.A, "stop", media: 1, playback: "latest", reason: "playback_stopped");
            Assert.Equal("playback_stopped", p.B.Last.Reason);
        }

        [Fact]
        public async Task ACurrentMediaReportEndsTheAllowanceForThePreviousRevision()
        {
            using var p = new Pair();
            await p.Join();
            await p.Intent(p.A, "select", item: "ep2", playback: "new");
            await p.Report(p.A, 0, true, playback: "new");
            await p.Intent(p.A, "stop", media: 1, playback: "new", reason: "playback_stopped");
            Assert.True(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            await p.Intent(p.A, "stop", media: 2, playback: "new", reason: "playback_stopped");
            Assert.Equal("playback_stopped", p.B.Last.Reason);
        }

        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task StopOnlyPausesSurvivor(bool primary, bool pause)
        {
            using var p = new Pair();
            p.Sync.UpdateOptions(new SyncEngineOptions(.5, pause, true));
            await p.Join();
            await p.Intent(primary ? p.A : p.B, "stop", reason: "playback_stopped");
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.False((primary ? p.A : p.B).Last.Pause);
            Assert.Equal(pause, (primary ? p.B : p.A).Last.Pause);
        }

        [Theory]
        [InlineData("lease")]
        [InlineData("closed")]
        [InlineData("left")]
        [InlineData("deleted")]
        [InlineData("failed")]
        [InlineData("different")]
        public async Task EndRevokesAndIgnoresLateOperations(string reason)
        {
            using var p = new Pair();
            await p.Join();
            switch (reason)
            {
                case "lease": p.Now += 15001; p.Sync.Sweep(); break;
                case "closed": p.A.Close(); break;
                case "left": p.Rooms.LeaveParticipant(p.Room.Id, p.A.UserId); break;
                case "deleted": p.Rooms.DeleteRoom(p.Room.Id); break;
                case "failed": await p.Report(p.A, 0, false, phase: "failed"); break;
                case "different": await p.Report(p.A, 0, false, item: "other"); break;
            }
            await p.Sync.FlushAsync();
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            Assert.EndsWith("Revoke", p.B.Kind);
            Assert.False(p.B.Last.Pause);
            int count = p.B.Sent.Count;
            if (reason != "deleted") await p.Intent(p.B, "seek", 0);
            Assert.Equal(count, p.B.Sent.Count);
        }

        [Theory]
        [InlineData("buffering", 20000)]
        [InlineData("loading", 25000)]
        [InlineData("seeking", 15000)]
        public async Task HeartbeatsDoNotProlongStalledWork(string reason, int deadline)
        {
            using var p = new Pair();
            await p.Join();
            if (reason == "loading") await p.Intent(p.A, "select", 120000, "new");
            if (reason == "seeking") await p.Intent(p.A, "seek", 180000);
            if (reason == "buffering") await p.Report(p.B, 120000, true, true);
            for (int i = 5000; i < deadline; i += 5000)
            {
                p.Now += 5000;
                await p.Report(p.A, 120000, true, phase: "loading", applied: 0);
                await p.Report(p.B, 120000, true, reason == "buffering", phase: "loading", applied: 0);
            }
            p.Now += 5000;
            p.Sync.Sweep();
            await p.Sync.FlushAsync();
            Assert.EndsWith("Revoke", p.A.Kind);
            Assert.EndsWith("_timeout", p.A.Last.Reason);
        }

        [Fact]
        public async Task DifferentMediaRequiresExplicitFollowerResync()
        {
            using var p = new Pair();
            await p.Register(p.A);
            await p.Register(p.B);
            await p.Report(p.A, 20000, true);
            await p.Report(p.B, 0, false, item: "other");
            Assert.False(p.Sync.IsRoomRealtimeActive(p.Room.Id));
            var result = p.Rooms.RequestParticipantResync(p.Room.Id, p.B.UserId, () => "srv", DateTimeOffset.UtcNow);
            Assert.Equal("accepted", result.Status);
            await p.Sync.FlushAsync();
            await p.Report(p.A, 20000, true);
            await p.Report(p.B, 0, false, item: "other");
            Assert.Equal("resync", p.B.Last.Hold);
            Assert.Equal("ep1", p.B.Last.ItemId);
            await p.Report(p.A, 20000, true);
            await p.Report(p.B, 20000, true);
            Assert.Equal("", p.B.Last.Hold);
            Assert.Equal("pause", p.B.Last.Intent);
        }

        [Fact]
        public async Task AnotherDeviceAndOldEpochCannotStealTheActivePair()
        {
            using var p = new Pair();
            await p.Join();
            var other = new FakeSocket(p.A.UserGuid, "other");
            await p.Register(other);
            Assert.Equal("dormant", other.Last.Mode);
            await p.Report(p.A, 0, false, item: "other", epoch: "stale");
            await p.Intent(p.A, "seek", 42000);
            Assert.Equal(42000, p.B.Last.AnchorMs);
            Assert.Single(other.Sent);
        }

        [Theory]
        [InlineData(true, true, 2)]
        [InlineData(false, true, 0)]
        [InlineData(true, false, 0)]
        public async Task AlignedToastIsBoundLocalizedAndOptional(bool display, bool enabled, int count)
        {
            using var p = new Pair(display: display);
            p.Sync.UpdateOptions(new SyncEngineOptions(.5, true, true, enabled));
            await p.Join();
            await p.Report(p.A, 120000, true);
            Assert.Empty(p.Notices.Messages);
            await p.Report(p.B, 120000, true);
            await p.Sync.NotificationsIdle;
            Assert.Equal(count, p.Notices.Messages.Count);
            Assert.All(p.Notices.Messages, x => Assert.DoesNotContain("同步", x.Text));
            await p.Report(p.B, 120000, true);
            await p.Sync.NotificationsIdle;
            Assert.Equal(count, p.Notices.Messages.Count);
        }
    }
}
