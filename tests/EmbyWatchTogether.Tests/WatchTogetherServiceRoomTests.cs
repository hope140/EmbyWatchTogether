using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Extensions;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Services;
using MediaBrowser.Model.Session;
using MediaBrowser.Model.Users;
using Moq;
using Xunit;

namespace Emby.Plugins.WatchTogether.Tests
{
    [CollectionDefinition("Plugin singleton", DisableParallelization = true)]
    public sealed class PluginSingletonCollection : ICollectionFixture<object>
    {
    }

    [Collection("Plugin singleton")]
    public class WatchTogetherServiceRoomTests
    {
        [Fact]
        public void RoomScopesSeparateAdminOverviewFromOwnRoomsAndEnforceServerPermissions()
        {
            var adminId = Guid.NewGuid().ToString("N");
            var a = Guid.NewGuid().ToString("N");
            var b = Guid.NewGuid().ToString("N");
            var c = Guid.NewGuid().ToString("N");
            var d = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var first = manager.CreateRoom("server-1", "", "first", adminId, new[] { a, b }, a);
            manager.CreateRoom("server-1", "", "second", adminId, new[] { c, d }, c);
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var admin = NewService(adminId, true);
            var member = NewService(a);
            var outsider = NewService(Guid.NewGuid().ToString("N"));
            object Rooms(WatchTogetherService service, string scope) => WithPlugin(plugin, () => service.Get(new GetRoomsRequest { Scope = scope }));
            Assert.Empty((System.Collections.IEnumerable)Rooms(admin, "mine"));
            Assert.Equal(2, ((System.Collections.IEnumerable)Rooms(admin, "all")).Cast<object>().Count());
            Assert.Single(((System.Collections.IEnumerable)Rooms(member, "mine")).Cast<object>());
            Assert.Single(((System.Collections.IEnumerable)Rooms(member, null)).Cast<object>());
            Assert.Empty((System.Collections.IEnumerable)Rooms(outsider, "mine"));
            Assert.Throws<UnauthorizedAccessException>(() => Rooms(member, "all"));
            Assert.Throws<UnauthorizedAccessException>(() => Rooms(outsider, "all"));
            Assert.Throws<ArgumentException>(() => Rooms(admin, "invalid"));
            Assert.Throws<UnauthorizedAccessException>(() => WithPlugin(plugin, () => outsider.Get(new GetRoomStateRequest { Id = first.Id })));
            Assert.Throws<UnauthorizedAccessException>(() => WithPlugin(plugin, () => outsider.Get(new GetRoomDiagnosticsRequest { Id = first.Id })));
            Assert.Throws<UnauthorizedAccessException>(() => WithPlugin(plugin, () => outsider.Delete(new DeleteRoomRequest { Id = first.Id })));
            Assert.True(GetBoolean(WithPlugin(plugin, () => admin.Delete(new DeleteRoomRequest { Id = first.Id })), "Deleted"));
            Assert.False(GetBoolean(WithPlugin(plugin, () => admin.Delete(new DeleteRoomRequest { Id = first.Id })), "Deleted"));
            var mine = manager.CreateRoom("server-1", "", "mine", adminId, new[] { adminId, b }, adminId);
            Assert.Equal(mine.Id, GetString(((System.Collections.IEnumerable)Rooms(admin, "mine")).Cast<object>().Single(), "RoomId"));
        }

        private static object ReadAdminCard(Plugin plugin, string roomId)
        {
            var admin = NewService(Guid.NewGuid().ToString("N"), true);
            var response = WithPlugin(plugin, () => admin.Get(new GetRoomsRequest { Scope = "all", IncludePlayback = true }));
            var row = GetRoomResponse(response, roomId);
            return row.GetType().GetProperty("Playback").GetValue(row);
        }

        [Fact]
        public async Task RealtimeAdminPreviewShowsIndependentPausesAndVerifiedPrimaryProgress()
        {
            using var pair = new RealtimeSyncCoordinatorTests.Pair();
            var sessions = new Mock<ISessionManager>();
            var primary = NewSession(sessions, "a", pair.A.UserId, "ep1");
            primary.DeviceId = pair.A.DeviceId;
            primary.LastActivityDate = DateTime.UtcNow;
            primary.NowPlayingItem.RunTimeTicks = 200 * SessionSnapshot.TicksPerSecond;
            primary.PlayState.MediaSourceId = "ms1";
            sessions.SetupGet(sm => sm.Sessions).Returns(new[] { primary });
            using var bridge = new SessionBridge(sessions.Object);
            var plugin = NewPlugin(pair.Rooms, bridge, null, "srv");
            plugin.RealtimeSync = pair.Sync;
            object Card() => ReadAdminCard(plugin, pair.Room.Id);
            await pair.Join(false);
            await pair.Report(pair.A, 120000, false);
            await pair.Report(pair.B, 120000, false, true);
            await pair.Report(pair.A, 120000, true);
            Assert.Equal("buffering", pair.A.Last.Hold);
            var member = NewService(pair.B.UserId);
            WithPlugin(plugin, () => member.Get(new GetRoomsRequest { Scope = "mine" }));
            Assert.Throws<UnauthorizedAccessException>(() => WithPlugin(plugin, () =>
                member.Get(new GetRoomsRequest { Scope = "all", IncludePlayback = true })));
            sessions.VerifyGet(sm => sm.Sessions, Times.Never);
            var card = Card();
            Assert.Equal("ep1", GetString(card, "ItemId"));
            Assert.True(GetBoolean(card, "PrimaryPaused"));
            Assert.False(GetBoolean(card, "OtherPaused"));
            Assert.Equal(60, card.GetType().GetProperty("Percent").GetValue(card));
            sessions.VerifyGet(sm => sm.Sessions, Times.Once);
            Assert.Equal(new[] { "ItemId", "OtherPaused", "Percent", "PrimaryPaused", "ValidForMs" },
                card.GetType().GetProperties().Select(p => p.Name).OrderBy(x => x));
            primary.DeviceId = "another";
            Assert.Null(card.GetType().GetProperty("Percent").GetValue(Card()));
            primary.DeviceId = "a";
            primary.Id = "another-session";
            Assert.Null(card.GetType().GetProperty("Percent").GetValue(Card()));
            primary.Id = "a";
            primary.PlayState.MediaSourceId = "another-cut";
            Assert.Null(card.GetType().GetProperty("Percent").GetValue(Card()));
            primary.PlayState.MediaSourceId = "ms1";
            primary.LastActivityDate = DateTime.UtcNow.AddMinutes(-2);
            Assert.Null(card.GetType().GetProperty("Percent").GetValue(Card()));
            primary.LastActivityDate = DateTime.UtcNow;
            primary.NowPlayingItem.RunTimeTicks = 0;
            Assert.Null(card.GetType().GetProperty("Percent").GetValue(Card()));
            primary.NowPlayingItem.RunTimeTicks = 200 * SessionSnapshot.TicksPerSecond;
            sessions.SetupGet(sm => sm.Sessions).Returns(new[] { primary, primary });
            Assert.Null(card.GetType().GetProperty("Percent").GetValue(Card()));
            sessions.SetupGet(sm => sm.Sessions).Throws(new InvalidOperationException());
            Assert.Null(card.GetType().GetProperty("Percent").GetValue(Card()));
            pair.Now += 9800;
            Assert.Equal(200, card.GetType().GetProperty("ValidForMs").GetValue(Card()));
            pair.Now += 200;
            Assert.Null(Card());
        }

        [Fact]
        public async Task RealtimePreviewWaitsForBothPlayersToConfirmTheSelectedEpisode()
        {
            using var pair = new RealtimeSyncCoordinatorTests.Pair();
            var plugin = NewPlugin(pair.Rooms, null, null, "srv");
            plugin.RealtimeSync = pair.Sync;
            object Card() => ReadAdminCard(plugin, pair.Room.Id);
            await pair.Join();
            Assert.Null(Card());
            await pair.Report(pair.A, 120000, true);
            await pair.Report(pair.B, 120000, true);
            Assert.Equal("ep1", GetString(Card(), "ItemId"));
            await pair.Intent(pair.A, "select", item: "ep2");
            await pair.Report(pair.A, 0, true);
            Assert.Null(Card());
            await pair.Report(pair.B, 0, true);
            Assert.Equal("ep2", GetString(Card(), "ItemId"));
            SetPluginProperty(plugin, "ServerId", "other");
            Assert.Null(Card());
        }

        [Fact]
        public void AdminCardPlaybackUsesTheSelectedPairAndRejectsUnverifiedSamples()
        {
            var adminId = Guid.NewGuid().ToString("N");
            var a = Guid.NewGuid().ToString("N");
            var b = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "pair", adminId, new[] { a, b }, a);
            var plugin = NewPlugin(manager, null, null, "server-1");
            var runtime = manager.GetRuntime(room.Id);
            runtime.State = RoomState.Watching;
            runtime.SyncItemId = "film";
            var now = DateTimeOffset.UtcNow;
            SessionSnapshot Sample(string user, string item, bool paused, DateTimeOffset at, long duration = 100) =>
                new SessionSnapshot("session-" + user, user, item, "source", user == a ? 57 : 22,
                    duration, paused, 1, false, true, null, at);
            var pair = new Dictionary<string, SessionSnapshot> {
                [a] = Sample(a, "film", true, now), [b] = Sample(b, "film", false, now)
            };
            typeof(RoomRuntime).GetProperty("CommandSnapshots", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(runtime, pair);
            var admin = NewService(adminId, true);
            object Card(WatchTogetherService service, string scope, bool include) {
                var rows = (System.Collections.IEnumerable)WithPlugin(plugin, () =>
                    service.Get(new GetRoomsRequest { Scope = scope, IncludePlayback = include }));
                var row = rows.Cast<object>().Single();
                return row.GetType().GetProperty("Playback").GetValue(row);
            }
            var playback = Card(admin, "all", true);
            Assert.Equal("film", GetString(playback, "ItemId"));
            Assert.True(GetBoolean(playback, "PrimaryPaused"));
            Assert.False(GetBoolean(playback, "OtherPaused"));
            Assert.Equal(57, playback.GetType().GetProperty("Percent").GetValue(playback));
            Assert.Null(Card(admin, "all", false));
            Assert.Throws<UnauthorizedAccessException>(() => Card(NewService(a), "mine", true));
            Assert.Throws<UnauthorizedAccessException>(() => Card(NewService(a), "all", true));
            pair[b] = Sample(b, "film", false, now.AddMinutes(-2));
            Assert.Null(Card(admin, "all", true));
            pair[b] = Sample(b, "next", false, now);
            Assert.Null(Card(admin, "all", true));
            pair[b] = Sample(b, "film", false, now, 0);
            Assert.Null(Card(admin, "all", true));
            pair[b] = Sample(b, "film", false, now);
            runtime.State = RoomState.Handoff;
            Assert.Null(Card(admin, "all", true));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("周末电影")]
        public void CreateAndAccept_ExposeResolvedNamesWithoutChangingPermissions(string name)
        {
            var creator = Guid.NewGuid().ToString("N");
            var accepter = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var plugin = NewPlugin(manager, null, null, "server-1");
            using var invitations = new RoomInvitationManager();
            SetPluginProperty(plugin, "Invitations", invitations);
            var admin = NewService(creator, true);
            var request = new CreateRoomRequest { Name = name, ParticipantUserIds = new[] { creator, accepter }, PrimaryUserId = creator };
            var created = WithPlugin(plugin, () => admin.Post(request));
            if (name == null) Assert.Matches("^房间 #[0-9]{4}$", GetString(created, "Name"));
            else Assert.Equal(name, GetString(created, "Name"));
            manager.DeleteRoom(GetString(created, "RoomId"));
            var ordinary = NewService(accepter);
            Assert.Throws<UnauthorizedAccessException>(() => WithPlugin(plugin, () => ordinary.Post(request)));
            var invitation = invitations.Create(creator, name);
            var accepted = WithPlugin(plugin, () => ordinary.Post(new AcceptInvitationRequest { Code = invitation.Code }));
            Assert.True(GetBoolean(accepted, "Accepted"));
            if (name == null) Assert.Matches("^房间 #[0-9]{4}$", GetString(accepted, "Name"));
            else Assert.Equal(name, GetString(accepted, "Name"));
            Assert.Equal(creator, GetString(accepted, "PrimaryUserId"));
            Assert.Empty(invitations.List(creator));
        }

        [Theory]
        [InlineData("zh", "房间 #")]
        [InlineData("zh-Hant", "房間 #")]
        [InlineData("en", "Room #")]
        [InlineData("ja", "ルーム #")]
        [InlineData("ko", "방 #")]
        [InlineData("ru", "Комната №")]
        [InlineData("fr", "Salon n° ")]
        [InlineData("de", "Raum #")]
        [InlineData("es", "Sala #")]
        [InlineData("pt", "Sala #")]
        [InlineData(null, "房间 #")]
        [InlineData("unsupported", "房间 #")]
        public void RoomCreationUsesRequestLanguageForBothEntryPoints(string language, string prefix)
        {
            var creator = Guid.NewGuid().ToString("N");
            var accepter = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var plugin = NewPlugin(manager, null, null, "server-1");
            using var invitations = new RoomInvitationManager();
            SetPluginProperty(plugin, "Invitations", invitations);
            var admin = NewService(creator, true);
            var request = new CreateRoomRequest { Language = language, ParticipantUserIds = new[] { creator, accepter }, PrimaryUserId = creator };
            var created = WithPlugin(plugin, () => admin.Post(request));
            Assert.Matches("^" + prefix + "[0-9]{4}$", GetString(created, "Name"));
            var originalName = GetString(created, "Name");
            Assert.Equal(originalName, manager.GetRoom(GetString(created, "RoomId")).Name);
            manager.DeleteRoom(GetString(created, "RoomId"));
            var invitation = invitations.Create(creator, "");
            var accepted = WithPlugin(plugin, () => NewService(accepter).Post(new AcceptInvitationRequest { Code = invitation.Code, Language = language }));
            Assert.True(GetBoolean(accepted, "Accepted"));
            Assert.Matches("^" + prefix + "[0-9]{4}$", GetString(accepted, "Name"));
        }

        [Theory]
        [InlineData("zh")]
        [InlineData("zh-Hant")]
        [InlineData("en")]
        [InlineData("ja")]
        [InlineData("ko")]
        [InlineData("ru")]
        [InlineData("fr")]
        [InlineData("de")]
        [InlineData("es")]
        [InlineData("pt")]
        public void ExplicitRoomNamesRemainUnchangedForAllLanguages(string language)
        {
            var creator = Guid.NewGuid().ToString("N"); var accepter = Guid.NewGuid().ToString("N");
            var manager = new RoomManager(); var plugin = NewPlugin(manager, null, null, "server-1");
            var request = new CreateRoomRequest { Name = " 自定義名稱 ", Language = language, ParticipantUserIds = new[] { creator, accepter }, PrimaryUserId = creator };
            var created = WithPlugin(plugin, () => NewService(creator, true).Post(request));
            Assert.Equal(" 自定義名稱 ", GetString(created, "Name"));
            manager.DeleteRoom(GetString(created, "RoomId"));
            using var invitations = new RoomInvitationManager(); SetPluginProperty(plugin, "Invitations", invitations);
            var code = invitations.Create(creator, " 自定義名稱 ").Code;
            var accepted = WithPlugin(plugin, () => NewService(accepter).Post(new AcceptInvitationRequest { Code = code, Language = language }));
            Assert.Equal(" 自定義名稱 ", GetString(accepted, "Name"));
        }

        [Fact]
        public void Rooms_ExposeRestrictedParticipantSummariesAndSanitizeRuntimeError()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "", "room", primaryUserId,
                new[] { primaryUserId, otherUserId }, primaryUserId);
            manager.GetRuntime(room.Id).Error = "Pause command failed: private transport detail";
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(primaryUserId, true);
            var userManager = new Mock<IUserManager>();
            userManager.Setup(m => m.GetUserById(primaryUserId)).Returns(NewUser(primaryUserId, "主用户"));
            userManager.Setup(m => m.GetUserById(otherUserId)).Returns(NewUser(otherUserId, "另一位用户"));
            service.UserManager = userManager.Object;

            var response = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            var roomResponse = GetRoomResponse(response, room.Id);
            var summaries = ((System.Collections.IEnumerable)roomResponse.GetType()
                .GetProperty("Participants").GetValue(roomResponse)).Cast<object>().ToList();

            Assert.Equal("command_failed", GetString(roomResponse, "Error"));
            Assert.Equal(2, summaries.Count);
            Assert.Equal(primaryUserId, GetString(summaries[0], "Id"));
            Assert.Equal("主用户", GetString(summaries[0], "Name"));
            Assert.True(GetBoolean(summaries[0], "Joined"));
            Assert.True(GetBoolean(summaries[0], "IsPrimary"));
            Assert.Equal("另一位用户", GetString(summaries[1], "Name"));
            Assert.False(GetBoolean(summaries[1], "IsPrimary"));
        }

        [Fact]
        public void MissingParticipantNameIsNullSoClientsCanLocalizeFallback()
        {
            var a = Guid.NewGuid().ToString("N"); var b = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", a, new[] { a, b }, a);
            var plugin = NewPlugin(manager, null, null, "server-1");
            var service = NewService(a);
            var response = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            var item = GetRoomResponse(response, room.Id);
            var participants = ((System.Collections.IEnumerable)item.GetType().GetProperty("Participants").GetValue(item)).Cast<object>().ToArray();
            Assert.All(participants, participant => Assert.Null(participant.GetType().GetProperty("Name").GetValue(participant)));
        }

        [Fact]
        public void Rooms_WhenRuntimeIsNotReady_ReturnsRetryableServiceUnavailable()
        {
            var plugin = NewPlugin(null, null, null, "server-1");
            var service = NewService(Guid.NewGuid().ToString("N"), true);

            var exception = Assert.Throws<ServiceUnavailableException>(() =>
                WithPlugin(plugin, () => service.Get(new GetRoomsRequest())));

            Assert.Contains("retry", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Control_WhenBridgeOrIssuerIsNotReady_ReturnsRetryableServiceUnavailable()
        {
            var manager = new RoomManager();
            var userId = Guid.NewGuid().ToString("N");
            var room = manager.CreateRoom("server-1", "", "room", userId, new[] { userId, Guid.NewGuid().ToString("N") }, userId);
            var plugin = NewPlugin(manager, null, null, "server-1");
            var service = NewService(userId, true);

            Assert.Throws<ServiceUnavailableException>(() =>
                WithPlugin(plugin, () => service.Post(new ControlRoomRequest { Id = room.Id, Action = "pause" })));
        }

        [Fact]
        public void Create_WhenServerIdentityIsNotReady_ReturnsRetryableServiceUnavailable()
        {
            var plugin = NewPlugin(new RoomManager(), null, null, null);
            var service = NewService(Guid.NewGuid().ToString("N"), true);

            var exception = Assert.Throws<ServiceUnavailableException>(() =>
                WithPlugin(plugin, () => service.Post(new CreateRoomRequest
                {
                    Name = "room",
                    ParticipantUserIds = new[] { Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N") },
                    PrimaryUserId = Guid.NewGuid().ToString("N"),
                })));

            Assert.Contains("retry", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Users_WhenUserManagerIsNotReady_ReturnsRetryableServiceUnavailable()
        {
            var plugin = NewPlugin(new RoomManager(), null, null, "server-1");
            var service = NewService(Guid.NewGuid().ToString("N"), true);

            var exception = Assert.Throws<ServiceUnavailableException>(() =>
                WithPlugin(plugin, () => service.Get(new GetUsersRequest())));

            Assert.Contains("retry", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void CreateInvitation_WhenLimitReached_ReturnsStableErrorWithoutInternalDetails()
        {
            var userId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            SetPluginProperty(plugin, "Invitations", new RoomInvitationManager(() => DateTimeOffset.UtcNow, () => Guid.NewGuid().ToString("N")));
            var service = NewService(userId);

            WithPlugin(plugin, () =>
            {
                var created = service.Post(new CreateInvitationRequest { Name = "one" });
                Assert.True(GetBoolean(created, "Created"));
                Assert.Equal("created", GetString(created, "Status"));
                service.Post(new CreateInvitationRequest { Name = "two" });
                service.Post(new CreateInvitationRequest { Name = "three" });
                var response = service.Post(new CreateInvitationRequest { Name = "four" });
                Assert.False(GetBoolean(response, "Created"));
                Assert.Equal(RoomInvitationManager.InvitationUnavailableStatus, GetString(response, "Status"));
                Assert.Equal(RoomInvitationManager.InvitationUnavailableStatus, GetString(response, "Reason"));
                Assert.DoesNotContain("limit", GetString(response, "Reason"), StringComparison.OrdinalIgnoreCase);
                return null;
            });
        }

        [Fact]
        public void CreateInvitation_WhenCreatorAlreadyInRoom_ReturnsStableResult()
        {
            var creator = Guid.NewGuid().ToString("N");
            var member = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            manager.CreateSelfServiceRoom("server-1", "", "room", creator, member);
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            SetPluginProperty(plugin, "Invitations", new RoomInvitationManager(() => DateTimeOffset.UtcNow, () => Guid.NewGuid().ToString("N")));
            var service = NewService(creator);

            var response = WithPlugin(plugin, () => service.Post(new CreateInvitationRequest { Name = "new room" }));

            Assert.False(GetBoolean(response, "Created"));
            Assert.Equal(RoomInvitationManager.CreatorAlreadyInRoomStatus, GetString(response, "Status"));
            Assert.Equal(RoomInvitationManager.CreatorAlreadyInRoomStatus, GetString(response, "Reason"));
        }

        [Fact]
        public void DeleteRoom_AllowsAnyParticipantAndExposesCanEnd()
        {
            var creator = Guid.NewGuid().ToString("N");
            var member = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateSelfServiceRoom("server-1", "", "room", creator, member);
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");

            var otherService = NewService(member);
            var selfServiceSummary = GetRoomResponse(
                WithPlugin(plugin, () => otherService.Get(new GetRoomsRequest())),
                room.Id);
            Assert.True(GetBoolean(selfServiceSummary, "CanEnd"));
            Assert.True(GetBoolean(
                WithPlugin(plugin, () => otherService.Get(new GetRoomStateRequest { Id = room.Id })),
                "CanEnd"));
            var response = WithPlugin(plugin, () => otherService.Delete(new DeleteRoomRequest { Id = room.Id }));
            Assert.True(GetBoolean(response, "Deleted"));

            var legacyRoom = manager.CreateRoom("server-1", "", "legacy", creator,
                new[] { creator, member }, creator);
            var legacySummary = GetRoomResponse(
                WithPlugin(plugin, () => otherService.Get(new GetRoomsRequest())),
                legacyRoom.Id);
            Assert.True(GetBoolean(legacySummary, "CanEnd"));
            Assert.True(GetBoolean(
                WithPlugin(plugin, () => otherService.Get(new GetRoomStateRequest { Id = legacyRoom.Id })),
                "CanEnd"));
            response = WithPlugin(plugin, () => otherService.Delete(new DeleteRoomRequest { Id = legacyRoom.Id }));
            Assert.True(GetBoolean(response, "Deleted"));
        }

        [Fact]
        public void RoomResponses_ExposeCurrentUserIdentityAndSessionRuntime()
        {
            var administratorId = Guid.NewGuid().ToString("N");
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var outsiderId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "", "room", administratorId,
                new[] { primaryUserId, otherUserId }, primaryUserId);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-other", otherUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");

            var adminRooms = GetRoomResponse(
                WithPlugin(plugin, () => NewService(administratorId, true).Get(new GetRoomsRequest())),
                room.Id);
            Assert.False(GetBoolean(adminRooms, "CurrentUserIsParticipant"));
            Assert.False(GetBoolean(adminRooms, "CurrentUserJoined"));
            Assert.True(GetBoolean(adminRooms, "IsAdmin"));
            Assert.True(GetBoolean(adminRooms, "CanEnd"));

            var adminState = WithPlugin(plugin, () => NewService(administratorId, true)
                .Get(new GetRoomStateRequest { Id = room.Id }));
            Assert.False(GetBoolean(adminState, "CurrentUserIsParticipant"));
            Assert.True(GetBoolean(adminState, "IsAdmin"));
            var sessions = ((System.Collections.IEnumerable)adminState.GetType()
                .GetProperty("Sessions").GetValue(adminState)).Cast<object>().ToList();
            Assert.Equal(2, sessions.Count);
            Assert.All(sessions, session => Assert.Equal(
                100 * SessionSnapshot.TicksPerSecond,
                GetLong(session, "RunTimeTicks")));

            var memberService = NewService(primaryUserId);
            var memberRooms = GetRoomResponse(
                WithPlugin(plugin, () => memberService.Get(new GetRoomsRequest())),
                room.Id);
            Assert.True(GetBoolean(memberRooms, "CurrentUserIsParticipant"));
            Assert.True(GetBoolean(memberRooms, "CurrentUserJoined"));
            Assert.False(GetBoolean(memberRooms, "IsAdmin"));
            Assert.True(GetBoolean(memberRooms, "CanEnd"));

            Assert.True(manager.SetParticipantJoined(room.Id, primaryUserId, false));
            var awayRooms = GetRoomResponse(
                WithPlugin(plugin, () => memberService.Get(new GetRoomsRequest())),
                room.Id);
            Assert.True(GetBoolean(awayRooms, "CurrentUserIsParticipant"));
            Assert.False(GetBoolean(awayRooms, "CurrentUserJoined"));
            Assert.True(GetBoolean(awayRooms, "CanEnd"));

            var outsider = NewService(outsiderId);
            Assert.Empty((System.Collections.IEnumerable)WithPlugin(
                plugin, () => outsider.Get(new GetRoomsRequest())));
            Assert.Throws<UnauthorizedAccessException>(() => WithPlugin(
                plugin, () => outsider.Get(new GetRoomStateRequest { Id = room.Id })));
        }

        [Fact]
        public void Leave_FromWatching_PausesTheOtherOnlineParticipant()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-leaving", leavingUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(leavingUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Single(issuer.Issued);
            Assert.Equal(primaryUserId, issuer.Issued[0].userId);
            Assert.Equal(RemoteCommands.Pause, issuer.Issued[0].command);
            Assert.Equal(1, GetInt(response, "PauseAttempted"));
            Assert.Equal(1, GetInt(response, "PauseSucceeded"));
            Assert.Equal(0, GetInt(response, "PauseFailed"));
        }

        [Fact]
        public void Leave_PauseIssuerFailureIsReportedWithoutThrowing()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            var issuer = new RecordingIssuer { Succeed = false, Error = "private transport detail" };
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(leavingUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Equal(1, GetInt(response, "PauseAttempted"));
            Assert.Equal(0, GetInt(response, "PauseSucceeded"));
            Assert.Equal(1, GetInt(response, "PauseFailed"));
            Assert.Equal("pause_failed", GetString(response, "PauseError"));
        }

        [Fact]
        public void Leave_PauseIssuerExceptionIsReportedWithoutThrowing()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            var issuer = new RecordingIssuer { ThrowOnTry = true };
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(leavingUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Equal(1, GetInt(response, "PauseAttempted"));
            Assert.Equal(0, GetInt(response, "PauseSucceeded"));
            Assert.Equal(1, GetInt(response, "PauseFailed"));
            Assert.Equal("pause_failed", GetString(response, "PauseError"));
        }

        [Fact]
        public void Leave_NullIssuerDoesNotClaimPauseSuccess()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, null, "server-1");
            var service = NewService(leavingUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Equal(0, GetInt(response, "PauseAttempted"));
            Assert.Equal(0, GetInt(response, "PauseSucceeded"));
            Assert.Equal(0, GetInt(response, "PauseFailed"));
            Assert.Equal("issuer_unavailable", GetString(response, "PauseError"));
        }

        [Fact]
        public void Leave_PrimaryFromWatching_PausesTheOtherOnlineParticipant()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-leaving", leavingUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(primaryUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Single(issuer.Issued);
            Assert.Equal(leavingUserId, issuer.Issued[0].userId);
            Assert.Equal(RemoteCommands.Pause, issuer.Issued[0].command);
        }

        [Fact]
        public void Leave_RepeatedRequestReturnsSuccessWithoutPausingAgain()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(leavingUserId);

            WithPlugin(plugin, () => service.Post(new LeaveRoomRequest { Id = room.Id }));
            issuer.Issued.Clear();
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            object repeatedResponse = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.False(GetBoolean(repeatedResponse, "Changed"));
            Assert.Empty(issuer.Issued);
        }

        [Fact]
        public void Join_ChangedNotifiesOnlyOtherJoinedParticipant()
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            manager.SetParticipantJoined(room.Id, u2, false);
            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(new[] { NewSession(sm, "s1", u1), NewSession(sm, "s2", u2) });
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(u2);
            WithPlugin(plugin, () => service.Post(new JoinRoomRequest { Id = room.Id }));
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s1", It.Is<MessageCommand>(m => m.Header == "一起观看" && m.Text == "对方已加入房间，请打开同一视频" && m.TimeoutMs == 3000), It.IsAny<CancellationToken>()), Times.Once);
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s2", It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Never);
            WithPlugin(plugin, () => service.Post(new JoinRoomRequest { Id = room.Id }));
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s1", It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Theory]
        [InlineData("en", "An administrator requested that playback be paused.")]
        [InlineData("zh-Hant", "管理員已請求暫停播放")]
        [InlineData("ja", "管理者が再生の一時停止をリクエストしました。")]
        [InlineData("ko", "관리자가 재생 일시 정지를 요청했습니다.")]
        [InlineData("ru", "Администратор запросил паузу воспроизведения.")]
        [InlineData("fr", "Un administrateur a demandé de mettre la lecture en pause.")]
        [InlineData("de", "Ein Administrator hat angefordert, die Wiedergabe zu pausieren.")]
        [InlineData("es", "Un administrador ha solicitado pausar la reproducción.")]
        [InlineData("pt", "Um administrador solicitou que a reprodução fosse pausada.")]
        public void AdministratorControlUsesRecipientLanguagesButCustomMessageIsVerbatim(string language, string expectedNotice)
        {
            var u1 = Guid.NewGuid().ToString("N"); var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(new[] { NewSession(sm, "s1", u1), NewSession(sm, "s2", u2) });
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var serializer = new Mock<MediaBrowser.Model.Serialization.IJsonSerializer>();
            serializer.Setup(x => x.SerializeToString(It.IsAny<object>())).Returns<object>(x => System.Text.Json.JsonSerializer.Serialize(x));
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wt-pref-" + Guid.NewGuid().ToString("N"), "language.json");
            try
            {
                var languages = new NotificationLanguageStore(path, serializer.Object);
                languages.SetLanguage(u1, language);
                SetPluginProperty(plugin, "NotificationLanguages", languages);
                var service = NewService(u1, true);
                WithPlugin(plugin, () => service.Post(new ControlRoomRequest { Id = room.Id, Action = "pause" }));
                sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s1", It.Is<MessageCommand>(m => m.Text == expectedNotice), It.IsAny<CancellationToken>()), Times.Once);
                sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s2", It.Is<MessageCommand>(m => m.Text == "管理员已请求暂停播放"), It.IsAny<CancellationToken>()), Times.Once);
                sm.Invocations.Clear();
                const string custom = "管理员已请求暂停播放";
                WithPlugin(plugin, () => service.Post(new SendRoomMessageRequest { Id = room.Id, Text = custom }));
                sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.Is<MessageCommand>(m => m.Text == custom), It.IsAny<CancellationToken>()), Times.Exactly(2));
            }
            finally { var directory = System.IO.Path.GetDirectoryName(path); if (System.IO.Directory.Exists(directory)) System.IO.Directory.Delete(directory, true); }
        }

        [Theory]
        [InlineData("pause", "管理员已请求暂停播放")]
        [InlineData("resume", "管理员已请求继续播放")]
        public void Control_PauseAndResume_NotifyOnlyIssuedCurrentSessions(string action, string text)
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            var issuer = new RecordingIssuer();
            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(new[] { NewSession(sm, "s1", u1), NewSession(sm, "s2", u2) });
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(u1, true);
            WithPlugin(plugin, () => service.Post(new ControlRoomRequest { Id = room.Id, Action = action }));
            var expectedTargets = issuer.Issued.Select(x => x.userId == u1 ? "s1" : "s2").ToHashSet(StringComparer.OrdinalIgnoreCase);
            var actualTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            sm.Invocations.Where(i => i.Method.Name == nameof(ISessionManager.SendMessageCommand)).ToList().ForEach(i => actualTargets.Add((string)i.Arguments[1]));
            Assert.Equal(expectedTargets, actualTargets);
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.Is<MessageCommand>(m => m.Header == "一起观看" && m.Text == text && m.TimeoutMs == 3000), It.IsAny<CancellationToken>()), Times.Exactly(expectedTargets.Count));
        }

        [Fact]
        public void Leave_ChangedNotifiesRemainingParticipant_AndRepeatedLeaveDoesNotNotify()
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(new[] { NewSession(sm, "s1", u1), NewSession(sm, "s2", u2) });
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(u2);
            WithPlugin(plugin, () => service.Post(new LeaveRoomRequest { Id = room.Id }));
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s1", It.Is<MessageCommand>(m => m.Header == "一起观看" && m.Text == "对方已退出房间，自动同步已停止" && m.TimeoutMs == 3000), It.IsAny<CancellationToken>()), Times.Once);
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s2", It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Never);
            WithPlugin(plugin, () => service.Post(new LeaveRoomRequest { Id = room.Id }));
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s1", It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public void Control_Resync_NotifiesCurrentJoinedDisplayCapableSessions()
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(new[] { NewSession(sm, "s1", u1, new[] { "DisplayMessage" }), NewSession(sm, "s2", u2, Array.Empty<string>()) });
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(u1, true);
            SetRuntimePlugin(service, plugin);
            var response = service.Post(new ControlRoomRequest { Id = room.Id, Action = "resync" });
            Assert.Null(GetString(response, "Error"));
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s1", It.Is<MessageCommand>(m => m.Header == "一起观看" && m.Text == "管理员已发起重新同步，请稍候" && m.TimeoutMs == 3000), It.IsAny<CancellationToken>()), Times.Once);
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s2", It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Theory]
        [InlineData("barrier")]
        [InlineData("pending")]
        public void Control_Resync_ConflictDoesNotNotify(string conflict)
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            var runtime = manager.GetRuntime(room.Id);
            var originalState = conflict == "barrier" ? RoomState.Barrier : RoomState.Waiting;
            runtime.State = originalState;
            BarrierState originalBarrier = null;
            PendingCommand originalPending = null;
            if (conflict == "barrier")
            {
                originalBarrier = new BarrierState { Stage = BarrierStage.Seek, AnchorUserId = u1 };
                runtime.Barrier = originalBarrier;
            }
            else
            {
                originalPending = new PendingCommand { UserId = u1, Command = RemoteCommands.Pause };
                runtime.Pending[u1] = originalPending;
            }

            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(new[]
            {
                NewSession(sm, "s1", u1, new[] { "DisplayMessage" }),
                NewSession(sm, "s2", u2, new[] { "DisplayMessage" }),
            });
            sm.Setup(s => s.SendMessageCommand(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(u1, true);
            SetRuntimePlugin(service, plugin);

            var response = service.Post(new ControlRoomRequest { Id = room.Id, Action = "resync" });

            Assert.Equal("manual action conflicts with active synchronization", GetString(response, "Error"));
            Assert.Equal(originalState, runtime.State);
            if (originalBarrier != null)
            {
                Assert.Same(originalBarrier, runtime.Barrier);
            }
            else
            {
                Assert.Same(originalPending, runtime.Pending[u1]);
            }
            sm.Verify(s => s.SendMessageCommand(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public void Control_Resync_ServerUnavailableDoesNotNotify()
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            var runtime = manager.GetRuntime(room.Id);
            runtime.State = RoomState.Watching;
            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(new[]
            {
                NewSession(sm, "s1", u1, new[] { "DisplayMessage" }),
                NewSession(sm, "s2", u2, new[] { "DisplayMessage" }),
            });
            sm.Setup(s => s.SendMessageCommand(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-2");
            var service = NewService(u1, true);
            SetRuntimePlugin(service, plugin);

            var response = service.Post(new ControlRoomRequest { Id = room.Id, Action = "resync" });

            Assert.Equal("room server is unavailable", GetString(response, "Error"));
            Assert.Equal(RoomState.Watching, runtime.State);
            sm.Verify(s => s.SendMessageCommand(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public void ParticipantResync_ReturnsAcceptedThenBusyForRepeatedRequest()
        {
            var user1 = Guid.NewGuid().ToString("N");
            var user2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "http://emby", "room", "admin-1", new[] { user1, user2 }, user1);
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, null, "server-1");
            var service = NewService(user2);

            var accepted = WithPlugin(plugin, () =>
                service.Post(new ParticipantResyncRoomRequest { Id = room.Id }));
            Assert.Equal("accepted", GetString(accepted, "Status"));
            Assert.Equal("Waiting", GetString(accepted, "State"));

            var busy = WithPlugin(plugin, () =>
                service.Post(new ParticipantResyncRoomRequest { Id = room.Id }));
            Assert.Equal("busy", GetString(busy, "Status"));
            Assert.Equal("resync_cooldown", GetString(busy, "Reason"));
        }

        [Fact]
        public void ParticipantResync_ReturnsUnavailableForServerOrSnapshotProtection()
        {
            var user1 = Guid.NewGuid().ToString("N");
            var user2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "http://emby", "room", "admin-1", new[] { user1, user2 }, user1);
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var service = NewService(user2);

            var wrongServerPlugin = NewPlugin(manager, bridge, null, "server-2");
            var wrongServer = WithPlugin(wrongServerPlugin, () =>
                service.Post(new ParticipantResyncRoomRequest { Id = room.Id }));
            Assert.Equal("unavailable", GetString(wrongServer, "Status"));
            Assert.Equal("server_unavailable", GetString(wrongServer, "Reason"));

            SetSnapshotUnavailable(manager.GetRuntime(room.Id), true);
            var unavailablePlugin = NewPlugin(manager, bridge, null, "server-1");
            var unavailable = WithPlugin(unavailablePlugin, () =>
                service.Post(new ParticipantResyncRoomRequest { Id = room.Id }));
            Assert.Equal("unavailable", GetString(unavailable, "Status"));
            Assert.Equal("snapshot_unavailable", GetString(unavailable, "Reason"));
        }

        [Fact]
        public void ParticipantResync_RejectsParticipantWhoHasLeft()
        {
            var user1 = Guid.NewGuid().ToString("N");
            var user2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "http://emby", "room", "admin-1", new[] { user1, user2 }, user1);
            manager.SetParticipantJoined(room.Id, user2, false);
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, null, "server-1");
            var service = NewService(user2);

            Assert.Throws<UnauthorizedAccessException>(() => WithPlugin(plugin, () =>
                service.Post(new ParticipantResyncRoomRequest { Id = room.Id })));
        }

        [Fact]
        public void SyncNoticesDisabled_SuppressesMembershipAndControl_ButExplicitMessageStillSends()
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            manager.SetParticipantJoined(room.Id, u2, false);
            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(new[] { NewSession(sm, "s1", u1), NewSession(sm, "s2", u2) });
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            SetPluginConfiguration(plugin, new PluginConfiguration { NotifyOnSyncActions = false });
            var service = NewService(u2, true);
            WithPlugin(plugin, () => service.Post(new JoinRoomRequest { Id = room.Id }));
            WithPlugin(plugin, () => service.Post(new ControlRoomRequest { Id = room.Id, Action = "resync" }));
            sm.Verify(
                s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            sm.Invocations.Clear();
            WithPlugin(plugin, () => service.Post(new SendRoomMessageRequest { Id = room.Id, Text = "explicit" }));
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.Is<MessageCommand>(m => m.Text == "explicit"), It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [Theory]
        [InlineData("offline")]
        [InlineData("unsupported")]
        [InlineData("server")]
        public void SyncNotice_SkipsOfflineDisplayUnsupportedAndServerMismatch(string mode)
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            var sm = new Mock<ISessionManager>();
            var target = NewSession(sm, "s2", u2, mode == "unsupported" ? Array.Empty<string>() : new[] { "DisplayMessage" });
            sm.Setup(s => s.Sessions).Returns(mode == "offline" ? new[] { NewSession(sm, "s1", u1) } : new[] { NewSession(sm, "s1", u1), target });
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), mode == "server" ? "server-2" : "server-1");
            var service = NewService(u1, true);
            WithPlugin(plugin, () => service.Post(new ControlRoomRequest { Id = room.Id, Action = "resync" }));
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "s2", It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Control_DoesNotTransferTheSecondCommandOrTheFirstNoticeToAReplacement(bool replaceFirst)
        {
            var first = Guid.NewGuid().ToString("N");
            var second = Guid.NewGuid().ToString("N");
            var rooms = new RoomManager();
            var room = rooms.CreateRoom("server-1", "", "room", first, new[] { first, second }, first);
            var sm = new Mock<ISessionManager>();
            var a = NewSession(sm, "first", first);
            var b = NewSession(sm, "second", second);
            var replacement = NewSession(sm, "replacement", replaceFirst ? first : second);
            var reads = 0;
            sm.Setup(s => s.Sessions).Returns(() => ++reads == 1
                ? new[] { a, b } : replaceFirst ? new[] { replacement, b } : new[] { a, replacement });
            sm.Setup(s => s.SendPlaystateCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<PlaystateRequest>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(rooms, bridge, new SessionBridgeCommandIssuer(bridge), "server-1");
            SetPluginConfiguration(plugin, new PluginConfiguration { NotifyOnSyncActions = true });
            var service = NewService(first, administrator: true);
            SetRuntimePlugin(service, plugin);

            service.Post(new ControlRoomRequest { Id = room.Id, Action = "pause" });

            var commands = sm.Invocations.Where(i => i.Method.Name == nameof(ISessionManager.SendPlaystateCommand))
                .Select(i => (string)i.Arguments[1]).ToArray();
            Assert.Equal(replaceFirst ? new[] { "first", "second" } : new[] { "first" }, commands);
            var notification = Assert.Single(sm.Invocations, i => i.Method.Name == nameof(ISessionManager.SendMessageCommand));
            Assert.Equal(replaceFirst ? "second" : "first", notification.Arguments[1]);
        }

        [Fact]
        public void Control_SessionIdentityChangesAfterAction_DoesNotNotifyNewSession()
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            var sm = new Mock<ISessionManager>();
            var reads = 0;
            sm.Setup(s => s.Sessions).Returns(() =>
            {
                reads++;
                return new[] { NewSession(sm, "s1", u1), NewSession(sm, reads <= 3 ? "old" : "new", u2) };
            });
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(u1, true);
            WithPlugin(plugin, () => service.Post(new ControlRoomRequest { Id = room.Id, Action = "pause" }));
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "old", It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Never);
            sm.Verify(s => s.SendMessageCommand(It.IsAny<string>(), "new", It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public void Control_MemberLeavesDuringNotificationSnapshot_DoesNotNotifyOldOrNewSession()
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", u1, new[] { u1, u2 }, u1);
            var reads = 0;
            var memberLeft = false;
            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(() =>
            {
                reads++;
                // Read 1 captures action snapshots; read 2 refreshes the
                // per-target action snapshot; read 3 is the notification
                // snapshot immediately before SendDisplayMessageAsync.
                if (reads >= 3 && !memberLeft)
                {
                    memberLeft = true;
                    Assert.True(manager.SetParticipantJoined(room.Id, u1, false));
                    Assert.True(manager.SetParticipantJoined(room.Id, u2, false));
                }

                return new[] { NewSession(sm, "s1", u1), NewSession(sm, "s2", u2) };
            });
            sm.Setup(s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(u1, true);

            WithPlugin(plugin, () => service.Post(new ControlRoomRequest { Id = room.Id, Action = "pause" }));

            Assert.True(reads >= 3);
            sm.Verify(
                s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public void Control_RoomDeletedDuringNotificationSnapshot_DoesNotNotifyOldOrNewSession()
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", u1, new[] { u1, u2 }, u1);
            var reads = 0;
            var roomDeleted = false;
            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(() =>
            {
                reads++;
                // Read 1 captures action snapshots; read 2 refreshes the
                // per-target action snapshot; read 3 is the notification
                // snapshot immediately before SendDisplayMessageAsync.
                if (reads >= 3 && !roomDeleted)
                {
                    roomDeleted = true;
                    Assert.True(manager.DeleteRoom(room.Id));
                }

                return new[] { NewSession(sm, "s1", u1), NewSession(sm, "s2", u2) };
            });
            sm.Setup(s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(u1, true);

            WithPlugin(plugin, () => service.Post(new ControlRoomRequest { Id = room.Id, Action = "resume" }));

            // The room is invalidated during the first notification snapshot;
            // any additional target reads must still skip both sends.
            Assert.True(reads >= 3);
            sm.Verify(
                s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public void SyncNoticeDeliveryFailure_DoesNotChangeActionResponse()
        {
            var u1 = Guid.NewGuid().ToString("N");
            var u2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", "admin-1", new[] { u1, u2 }, u1);
            manager.SetParticipantJoined(room.Id, u2, false);
            var sm = new Mock<ISessionManager>();
            sm.Setup(s => s.Sessions).Returns(new[] { NewSession(sm, "s1", u1), NewSession(sm, "s2", u2) });
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Throws(new InvalidOperationException("send failed"));
            using var bridge = new SessionBridge(sm.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(u2);
            var response = WithPlugin(plugin, () => service.Post(new JoinRoomRequest { Id = room.Id }));
            Assert.Equal(room.Id, GetString(response, "RoomId"));
            Assert.Equal("Waiting", GetString(response, "State"));
            Assert.True(manager.GetRoom(room.Id).IsJoined(u2));
        }

        [Fact]
        public void Rooms_StatusReason_MapsRuntimeAndEligibilityReasons()
        {
            var user1 = Guid.NewGuid().ToString("N");
            var user2 = Guid.NewGuid().ToString("N");
            var user3 = Guid.NewGuid().ToString("N");
            var user4 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("other-server", "", "room", user1, new[] { user1, user2 }, user1);
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(user1, true);
            manager.GetRuntime(room.Id).Error = "command failed";
            var result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("server_unavailable", GetString(GetRoomResponse(result, room.Id), "StatusReason"));

            room = manager.CreateRoom("server-1", "", "room2", user3, new[] { user3, user4 }, user3);
            var runtime = manager.GetRuntime(room.Id);
            runtime.Error = "两位参与者打开了不同视频，暂不发送同步指令";
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("different_video", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            runtime.Error = "播放已停止，等待双方重新打开同一视频";
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("playback_stopped", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            runtime.Error = "停止后播放位置相差较大，请使用重新同步确认恢复";
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("stop_resume_confirmation_required", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            manager.SetParticipantJoined(room.Id, user4, false);
            runtime.Error = "command failed";
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("command_failed", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            runtime.Error = null;
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("member_left", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            manager.SetParticipantJoined(room.Id, user4, true);
            runtime.State = RoomState.Barrier;
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("aligning", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            runtime.State = RoomState.Handoff;
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("media_handoff", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            runtime.State = RoomState.Watching;
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("watching", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            runtime.State = RoomState.Waiting;
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("waiting_for_playback", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            runtime.Error = "media handoff timed out";
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("handoff_failed", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            runtime.Error = "participant resync timed out";
            result = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
            Assert.Equal("participant_resync_failed", GetString(GetRoomResponse(result, room.Id), "StatusReason"));
            runtime.Error = null;

            runtime.Error = "command failed";
            SetSnapshotUnavailable(runtime, true);
            Assert.Equal(
                "snapshot_unavailable",
                GetString(GetRoomResponse(WithPlugin(plugin, () => service.Get(new GetRoomsRequest())), room.Id), "StatusReason"));
            Assert.Equal(
                "snapshot_unavailable",
                GetString(WithPlugin(plugin, () => service.Get(new GetRoomStateRequest { Id = room.Id })), "StatusReason"));
            SetSnapshotUnavailable(runtime, false);
            Assert.Equal(
                "command_failed",
                GetString(GetRoomResponse(WithPlugin(plugin, () => service.Get(new GetRoomsRequest())), room.Id), "StatusReason"));
        }

        [Fact]
        public void StatusReason_ConcurrentErrorChangesDoNotThrowForRoomsOrState()
        {
            var user1 = Guid.NewGuid().ToString("N");
            var user2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", user1, new[] { user1, user2 }, user1);
            var runtime = manager.GetRuntime(room.Id);
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(user1, true);
            var errors = new[] { "media handoff timed out", "participant resync timed out", null };
            using var started = new ManualResetEventSlim(false);
            using var stop = new ManualResetEventSlim(false);
            Exception writerFailure = null;
            int errorWrites = 0;
            var writer = new Thread(() =>
            {
                try
                {
                    started.Set();
                    int index = 0;
                    while (!stop.IsSet)
                    {
                        runtime.Error = errors[index++ % errors.Length];
                        Interlocked.Increment(ref errorWrites);
                    }
                }
                catch (Exception exception)
                {
                    writerFailure = exception;
                }
            });
            writer.IsBackground = true;
            writer.Start();

            try
            {
                Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                for (int i = 0; i < 3000; i++)
                {
                    var rooms = WithPlugin(plugin, () => service.Get(new GetRoomsRequest()));
                    var roomList = ((System.Collections.IEnumerable)rooms).Cast<object>().ToList();
                    Assert.Equal(room.Id, GetString(GetRoomResponse(roomList, room.Id), "RoomId"));

                    var state = WithPlugin(plugin, () => service.Get(new GetRoomStateRequest { Id = room.Id }));
                    Assert.Equal(room.Id, GetString(state, "RoomId"));
                }
            }
            finally
            {
                stop.Set();
                Assert.True(writer.Join(TimeSpan.FromSeconds(5)));
            }

            Assert.Null(writerFailure);
            Assert.True(Volatile.Read(ref errorWrites) > 0);
        }

        [Fact]
        public void State_StatusReason_MapsEligibilityReasons()
        {
            var user1 = Guid.NewGuid().ToString("N");
            var user2 = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", user1, new[] { user1, user2 }, user1);
            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var runtime = manager.GetRuntime(room.Id);
            var service = NewService(user1, true);
            SetEligibilityFailure(runtime, "RemoteControlUnsupportedOrMismatch");
            Assert.Equal(
                "remote_control_unavailable",
                GetString(
                    WithPlugin(plugin, () => service.Get(new GetRoomStateRequest { Id = room.Id })),
                    "StatusReason"));
            SetEligibilityFailure(runtime, "InvalidOrDifferentRuntime");
            Assert.Equal(
                "media_mismatch",
                GetString(
                    WithPlugin(plugin, () => service.Get(new GetRoomStateRequest { Id = room.Id })),
                    "StatusReason"));
            SetEligibilityFailure(runtime, "PlaybackRateNotOne");
            Assert.Equal(
                "unsupported_playback_rate",
                GetString(
                    WithPlugin(plugin, () => service.Get(new GetRoomStateRequest { Id = room.Id })),
                    "StatusReason"));
            SetEligibilityFailure(runtime, null);
            Assert.Equal(
                "waiting_for_playback",
                GetString(
                    WithPlugin(plugin, () => service.Get(new GetRoomStateRequest { Id = room.Id })),
                    "StatusReason"));
        }

        [Fact]
        public void Leave_FromWaitingDoesNotPauseTheOtherParticipant()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);

            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(leavingUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Empty(issuer.Issued);
        }

        [Fact]
        public void Leave_FromAnotherServerDoesNotPauseTheOtherParticipant()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-2");
            var service = NewService(leavingUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Empty(issuer.Issued);
        }

        [Fact]
        public void Leave_FromUnavailableRoomDoesNotPauseTheOtherParticipant()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Unavailable;

            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(leavingUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Empty(issuer.Issued);
        }

        [Fact]
        public void Control_InGateSnapshotRevalidation_DoesNotIssueToFormerMember()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);

            int sessionReads = 0;
            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(() =>
            {
                Interlocked.Increment(ref sessionReads);
                manager.LeaveParticipant(room.Id, leavingUserId);
                return new List<SessionInfo>
                {
                    NewSession(sessionManager, "session-primary", primaryUserId),
                    NewSession(sessionManager, "session-leaving", leavingUserId),
                };
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(primaryUserId, administrator: true);

            object response = WithPlugin(plugin, () =>
                service.Post(new ControlRoomRequest { Id = room.Id, Action = "pause" }));

            Assert.Single(issuer.Issued);
            Assert.Equal(primaryUserId, issuer.Issued[0].userId);
            Assert.DoesNotContain(
                leavingUserId,
                (IEnumerable<string>)response.GetType().GetProperty("Users").GetValue(response));
            // Action selection, notice preparation, and immediate send revalidation.
            Assert.Equal(3, sessionReads);
        }

        [Fact]
        public void Control_ServerMismatchDoesNotIssueCommands()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, otherUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(() => new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-other", otherUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-2");
            var service = NewService(primaryUserId, administrator: true);

            object response = WithPlugin(plugin, () =>
                service.Post(new ControlRoomRequest { Id = room.Id, Action = "pause" }));

            Assert.Empty(issuer.Issued);
            Assert.Equal("room server is unavailable", GetString(response, "Error"));
        }

        [Fact]
        public void Message_ServerMismatchDoesNotSendMessages()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, otherUserId }, primaryUserId);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(() => new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-other", otherUserId),
            });
            sessionManager.Setup(s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-2");
            var service = NewService(primaryUserId, administrator: true);

            object response = WithPlugin(plugin, () =>
                service.Post(new SendRoomMessageRequest { Id = room.Id, Text = "hello" }));

            Assert.Equal(0, GetInt(response, "Sent"));
            sessionManager.Verify(s => s.SendMessageCommand(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<MessageCommand>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public void Message_SameServerSendsToCurrentJoinedSessions()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, otherUserId }, primaryUserId);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(() => new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-other", otherUserId),
            });
            sessionManager.Setup(s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(primaryUserId, administrator: true);

            object response = WithPlugin(plugin, () =>
                service.Post(new SendRoomMessageRequest { Id = room.Id, Text = "hello" }));

            Assert.Equal(2, GetInt(response, "Sent"));
            sessionManager.Verify(s => s.SendMessageCommand(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.Is<MessageCommand>(m => m.Header == "Watch Together" && m.Text == "hello"),
                It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [Fact]
        public void Message_BridgeFallback_UsesCancellableToken()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, otherUserId }, primaryUserId);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new[]
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-other", otherUserId),
            });
            var capturedToken = CancellationToken.None;
            sessionManager.Setup(s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()))
                .Returns((string _, string __, MessageCommand ___, CancellationToken token) =>
                {
                    capturedToken = token;
                    return Task.CompletedTask;
                });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(primaryUserId, administrator: true);
            SetRuntimePlugin(service, plugin);

            var response = service.Post(new SendRoomMessageRequest { Id = room.Id, Text = "hello" });

            Assert.Equal(2, GetInt(response, "Sent"));
            Assert.True(capturedToken.CanBeCanceled);
        }

        [Theory]
        [InlineData("member_left", "message")]
        [InlineData("room_deleted", "message")]
        [InlineData("room_replaced", "message")]
        [InlineData("server_changed", "message")]
        [InlineData("session_changed", "message")]
        [InlineData("item_changed", "message")]
        [InlineData("capability_lost", "message")]
        [InlineData("unchanged", "message")]
        [InlineData("member_left", "pause")]
        [InlineData("member_left", "resync")]
        [InlineData("notifications_disabled", "pause")]
        [InlineData("notifications_disabled", "resume")]
        [InlineData("notifications_disabled", "resync")]
        [InlineData("notifications_disabled", "message")]
        [InlineData("notifications_disabled_initial", "message")]
        public async Task Message_BlockingIssuerDoesNotHoldRoomGate_AndRevalidatesLaterTargets(
            string change, string action)
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, otherUserId }, primaryUserId);

            var sessionManager = new Mock<ISessionManager>();
            var sessions = new[]
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-other", otherUserId),
            };
            sessionManager.Setup(s => s.Sessions).Returns(() => sessions);
            using var bridge = new SessionBridge(sessionManager.Object);
            var issuer = new BlockingMessageIssuer();
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            if (change == "notifications_disabled_initial")
                SetPluginConfiguration(plugin, new PluginConfiguration { NotifyOnSyncActions = false });
            var service = NewService(primaryUserId, administrator: true);
            SetRuntimePlugin(service, plugin);

            var messageTask = Task.Run(() => action == "message"
                ? service.Post(new SendRoomMessageRequest { Id = room.Id, Text = "hello" })
                : service.Post(new ControlRoomRequest { Id = room.Id, Action = action }));

            try
            {
                await issuer.EnteredTask.WaitAsync(TimeSpan.FromSeconds(2));
                var changeTask = Task.Run(() =>
                {
                    // Entering this gate must remain possible while transport is blocked.
                    using (EnterRoomGate(manager, room.Id))
                    {
                        switch (change)
                        {
                            case "notifications_disabled":
                                SetPluginConfiguration(plugin, new PluginConfiguration { NotifyOnSyncActions = false });
                                break;
                            case "member_left":
                                Assert.True(manager.SetParticipantJoined(room.Id, otherUserId, false));
                                break;
                            case "room_deleted":
                            case "room_replaced":
                                Assert.True(manager.DeleteRoom(room.Id));
                                if (change == "room_replaced")
                                {
                                    manager.CreateRoom("server-1", "http://emby", "replacement", "admin-1",
                                        new[] { primaryUserId, otherUserId }, primaryUserId);
                                }
                                break;
                            case "server_changed":
                                SetPluginProperty(plugin, "ServerId", "server-2");
                                break;
                            case "session_changed":
                                sessions[1] = NewSession(sessionManager, "replacement-session", otherUserId);
                                break;
                            case "item_changed":
                                sessions[1] = NewSession(sessionManager, "session-other", otherUserId, "item-2");
                                break;
                            case "capability_lost":
                                sessions[1] = NewSession(sessionManager, "session-other", otherUserId,
                                    new[] { "Pause", "Unpause", "Seek" });
                                break;
                        }
                    }
                });
                await changeTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            finally
            {
                issuer.Release.Set();
            }
            var response = await messageTask.WaitAsync(TimeSpan.FromSeconds(2));
            var expectedSent = change == "unchanged" ||
                action == "message" && change.StartsWith("notifications_disabled", StringComparison.Ordinal) ? 2 : 1;
            Assert.Equal(expectedSent, issuer.TargetSessions.Count);
            Assert.Equal("session-primary", issuer.TargetSessions[0]);
            if (expectedSent == 2) Assert.Equal("session-other", issuer.TargetSessions[1]);
            if (action == "message")
            {
                Assert.Equal(expectedSent, GetInt(response, "Sent"));
                Assert.Equal(2 - expectedSent, GetInt(response, "Skipped"));
                Assert.Equal(0, GetInt(response, "Failed"));
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Message_IssuerFailureDoesNotMutateRuntime(bool throwOnIssue)
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, otherUserId }, primaryUserId);
            var runtime = manager.GetRuntime(room.Id);
            runtime.State = RoomState.Watching;
            runtime.Error = "existing runtime error";
            var barrier = new BarrierState { Stage = BarrierStage.Seek, AnchorUserId = primaryUserId };
            runtime.Barrier = barrier;
            var pending = new PendingCommand { UserId = primaryUserId, Command = RemoteCommands.Pause };
            runtime.Pending[primaryUserId] = pending;

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new[]
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-other", otherUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, new FailingMessageIssuer { ThrowOnIssue = throwOnIssue }, "server-1");
            var service = NewService(primaryUserId, administrator: true);
            SetRuntimePlugin(service, plugin);

            var response = service.Post(new SendRoomMessageRequest { Id = room.Id, Text = "hello" });

            Assert.Equal(0, GetInt(response, "Sent"));
            Assert.Equal(2, GetInt(response, "Failed"));
            Assert.Equal(RoomState.Watching, runtime.State);
            Assert.Equal("existing runtime error", runtime.Error);
            Assert.Same(barrier, runtime.Barrier);
            Assert.Same(pending, runtime.Pending[primaryUserId]);
        }

        [Fact]
        public void Message_FirstTargetFailureDoesNotBlockLaterTargets()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, otherUserId }, primaryUserId);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-other", otherUserId),
            });
            sessionManager.Setup(s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()))
                .Returns((string _, string sessionId, MessageCommand __, CancellationToken ___) =>
                    sessionId == "session-primary"
                        ? Task.FromException(new InvalidOperationException("private transport detail"))
                        : Task.CompletedTask);
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(primaryUserId, administrator: true);

            object response = WithPlugin(plugin, () =>
                service.Post(new SendRoomMessageRequest { Id = room.Id, Text = "hello" }));

            Assert.Equal(1, GetInt(response, "Sent"));
            Assert.Equal(1, GetInt(response, "Failed"));
            sessionManager.Verify(s => s.SendMessageCommand(
                It.IsAny<string>(), "session-primary", It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Once);
            sessionManager.Verify(s => s.SendMessageCommand(
                It.IsAny<string>(), "session-other", It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task Message_ParticipantLeavesWhileWaitingForGate_IsNotTargeted()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-leaving", leavingUserId),
            });
            sessionManager.Setup(s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(primaryUserId, administrator: true);

            IDisposable gate = EnterRoomGate(manager, room.Id);
            using var started = new ManualResetEventSlim(false);
            Task<object> messageTask = Task.Run(() =>
            {
                started.Set();
                return WithPlugin(plugin, () =>
                    service.Post(new SendRoomMessageRequest { Id = room.Id, Text = "hello" }));
            });

            try
            {
                Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                Assert.True(manager.LeaveParticipant(room.Id, leavingUserId));
            }
            finally
            {
                gate.Dispose();
            }

            object response = await messageTask;

            Assert.Equal(1, GetInt(response, "Sent"));
            sessionManager.Verify(s => s.SendMessageCommand(
                It.IsAny<string>(),
                "session-primary",
                It.IsAny<MessageCommand>(),
                It.IsAny<CancellationToken>()), Times.Once);
            sessionManager.Verify(s => s.SendMessageCommand(
                It.IsAny<string>(),
                "session-leaving",
                It.IsAny<MessageCommand>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public void Message_DeleteDuringInGateSnapshotRevalidationDoesNotSend()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, otherUserId }, primaryUserId);

            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(() =>
            {
                manager.DeleteRoom(room.Id);
                return new List<SessionInfo>
                {
                    NewSession(sessionManager, "session-primary", primaryUserId),
                    NewSession(sessionManager, "session-other", otherUserId),
                };
            });
            sessionManager.Setup(s => s.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(primaryUserId, administrator: true);

            object response = WithPlugin(plugin, () =>
                service.Post(new SendRoomMessageRequest { Id = room.Id, Text = "hello" }));

            Assert.Equal(0, GetInt(response, "Sent"));
            sessionManager.Verify(s => s.SendMessageCommand(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<MessageCommand>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }

        [Theory]
        [InlineData("resume", "same-playback")]
        [InlineData("pause", "same-playback")]
        [InlineData("resume", "no-start-evidence")]
        [InlineData("resume", "new-before-poll")]
        [InlineData("pause", "new-before-poll")]
        [InlineData("resume", "new-before-late-stop")]
        [InlineData("pause", "new-before-late-stop")]
        [InlineData("resume", "new-after-poll")]
        [InlineData("resume", "old-watching")]
        [InlineData("pause", "old-watching")]
        [InlineData("resume", "old-waiting-stop-first")]
        [InlineData("pause", "old-waiting-stop-first")]
        [InlineData("resume", "old-waiting-start-first")]
        [InlineData("pause", "old-waiting-start-first")]
        [InlineData("resume", "old-waiting-start-first", true)]
        [InlineData("pause", "old-waiting-start-first", true)]
        [InlineData("resume", "old-waiting-recycled-id")]
        [InlineData("pause", "old-waiting-recycled-id", true)]
        public void Control_ConfirmsAndRetriesOnlyTheOriginalPlayback(
            string action, string scenario, bool replacementMatchesCommand = false)
        {
            var primary = Guid.NewGuid().ToString("N");
            var follower = Guid.NewGuid().ToString("N");
            var rooms = new RoomManager();
            var room = rooms.CreateRoom("server-1", "", "room", primary, new[] { primary, follower }, primary);
            var sessions = new Mock<ISessionManager>();
            var a = NewRestartableSession(sessions, "primary", primary);
            var b = NewRestartableSession(sessions, "follower", follower);
            var controller = new Mock<ISessionController>();
            controller.SetupGet(c => c.SupportsMediaControl).Returns(true);
            a.SessionControllers = b.SessionControllers = new[] { controller.Object };
            a.LastActivityDate = b.LastActivityDate = DateTime.UtcNow;
            a.PlayState.IsPaused = b.PlayState.IsPaused = true;
            sessions.Setup(s => s.Sessions).Returns(new[] { a, b });
            sessions.Setup(s => s.SendPlaystateCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<PlaystateRequest>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

            using var bridge = new SessionBridge(sessions.Object);
            StartPlayback(sessions, a, a.GetPlaySessionInfo("play-primary"));
            if (scenario != "no-start-evidence")
                StartPlayback(sessions, b, b.GetPlaySessionInfo("play-follower"));
            var issuer = new SessionBridgeCommandIssuer(bridge);
            var plugin = NewPlugin(rooms, bridge, issuer, "server-1");
            SetPluginConfiguration(plugin, new PluginConfiguration { NotifyOnSyncActions = false });
            var service = NewService(primary, administrator: true);
            using var engine = new SyncEngine(rooms, new SessionBridgeSnapshotProvider(bridge), issuer,
                () => "server-1", notifyOnSyncActions: false);
            bool waiting = scenario.StartsWith("old-waiting", StringComparison.Ordinal);
            if (waiting) a.PlayState.PlaybackRate = 1.5;
            engine.PollOnce(DateTimeOffset.UtcNow);
            var runtime = rooms.GetRuntime(room.Id);
            Assert.Equal(waiting ? RoomState.Waiting : RoomState.Watching, runtime.State);

            bool staysCurrent = !scenario.StartsWith("old-", StringComparison.Ordinal);
            Action reportStop = null;
            if (scenario.StartsWith("new-", StringComparison.Ordinal))
            {
                reportStop = ReopenSameItem(sessions, b, stopBeforeStart: scenario != "new-before-late-stop");
                if (scenario == "new-after-poll")
                {
                    engine.PollOnce(DateTimeOffset.UtcNow);
                    engine.PollOnce(DateTimeOffset.UtcNow);
                    Assert.Equal(RoomState.Watching, runtime.State);
                }
            }

            a.PlayState.IsPaused = b.PlayState.IsPaused = action == "resume";
            if (scenario == "old-waiting-recycled-id")
                ReopenSameItem(sessions, b, reuseId: true);

            if (action == "pause" && scenario == "same-playback")
            {
                // Observe the normal player resume before the administrator requests Pause.
                engine.PollOnce(DateTimeOffset.UtcNow);
                engine.PollOnce(DateTimeOffset.UtcNow);
                Assert.Empty(runtime.Pending);
                sessions.Invocations.Clear();
            }
            WithPlugin(plugin, () => service.Post(new ControlRoomRequest { Id = room.Id, Action = action }));
            var issuedAt = runtime.Pending[follower].IssuedAtUtc;
            var command = action == "pause" ? PlaystateCommand.Pause : PlaystateCommand.Unpause;
            void VerifyCount(Times times) => sessions.Verify(s => s.SendPlaystateCommand(
                It.IsAny<string>(), b.Id, It.Is<PlaystateRequest>(request => request.Command == command),
                It.IsAny<CancellationToken>()), times);

            VerifyCount(Times.Once());
            if (!staysCurrent)
            {
                reportStop = ReopenSameItem(sessions, b, stopBeforeStart: scenario.EndsWith("stop-first", StringComparison.Ordinal) ||
                    scenario == "old-watching");
                if (replacementMatchesCommand) b.PlayState.IsPaused = action == "pause";
                if (waiting) a.PlayState.IsPaused = true;
            }

            engine.PollOnce(issuedAt.AddMilliseconds(250));
            if (staysCurrent) reportStop?.Invoke();
            if (scenario != "old-watching") engine.PollOnce(issuedAt.AddSeconds(4));
            VerifyCount(staysCurrent ? Times.Exactly(2) : Times.Once());
            if (!staysCurrent)
            {
                reportStop();
                var diagnostics = SyncDiagnostics.Build(room, runtime, "server-1", "test", "waiting",
                    issuedAt.AddSeconds(4));
                Assert.DoesNotContain(diagnostics.Events, evt =>
                    evt.Alias == SyncDiagnostics.AliasFor(room, follower) && evt.Type == "command_acknowledged" &&
                    evt.Command == command.ToString());
                return;
            }

            Assert.Equal(1, runtime.Pending[follower].Retries);
            Assert.All(sessions.Invocations.Where(call => call.Method.Name == "SendPlaystateCommand"),
                call => Assert.Equal(command, ((PlaystateRequest)call.Arguments[2]).Command));
            a.PlayState.IsPaused = b.PlayState.IsPaused = action == "pause";
            var acknowledgedAt = issuedAt.AddSeconds(4.25);
            engine.PollOnce(acknowledgedAt);
            var acknowledged = SyncDiagnostics.Build(room, runtime, "server-1", "test", "watching", acknowledgedAt);
            Assert.Contains(acknowledged.Events, evt =>
                evt.Alias == SyncDiagnostics.AliasFor(room, follower) && evt.Type == "command_acknowledged" &&
                evt.Command == command.ToString());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Leave_PausesOnlyTheOriginalPlayback(bool reopen)
        {
            var primary = Guid.NewGuid().ToString("N");
            var follower = Guid.NewGuid().ToString("N");
            var rooms = new RoomManager();
            var room = rooms.CreateRoom("server-1", "", "room", primary, new[] { primary, follower }, primary);
            rooms.GetRuntime(room.Id).State = RoomState.Watching;

            var sessions = new Mock<ISessionManager>();
            var a = NewRestartableSession(sessions, "primary", primary);
            var b = NewRestartableSession(sessions, "follower", follower);
            int reads = 0;
            sessions.Setup(s => s.Sessions).Returns(() =>
            {
                if (++reads == 2 && reopen) ReopenSameItem(sessions, a);
                return new[] { a, b };
            });

            using var bridge = new SessionBridge(sessions.Object);
            StartPlayback(sessions, a, a.GetPlaySessionInfo("play-primary"));
            var issuer = new RecordingIssuer();
            var plugin = NewPlugin(rooms, bridge, issuer, "server-1");
            SetPluginConfiguration(plugin, new PluginConfiguration { NotifyOnSyncActions = false });
            var service = NewService(follower);

            var response = WithPlugin(plugin, () => service.Post(new LeaveRoomRequest { Id = room.Id }));
            Assert.True(GetBoolean(response, "Changed"));
            Assert.Equal(reopen ? 0 : 1, issuer.Issued.Count);
        }

        private static SessionInfo NewRestartableSession(Mock<ISessionManager> sessions, string id, string userId)
        {
            var session = new SessionInfo(sessions.Object, Mock.Of<MediaBrowser.Model.Logging.ILogger>())
            {
                Id = id,
                UserId = userId,
                Capabilities = new ClientCapabilities
                {
                    SupportsMediaControl = true,
                    SupportedCommands = new[] { "Pause", "Unpause", "Seek" },
                },
            };
            session.GetOrAddPlaySessionInfo(new PlaybackProgressInfo
            {
                PlaySessionId = "play-" + id,
                Item = new BaseItemDto { Id = "item-1", RunTimeTicks = 100 * SessionSnapshot.TicksPerSecond },
                PositionTicks = 10 * SessionSnapshot.TicksPerSecond,
                PlaybackRate = 1,
            });
            return session;
        }

        private static Action ReopenSameItem(
            Mock<ISessionManager> sessions, SessionInfo session, bool stopBeforeStart = true, bool reuseId = false)
        {
            var old = session.GetPlaySessionInfo("play-" + session.Id);
            var item = old.NowPlayingItem;
            var state = old.PlayState;
            old.NowPlayingItem = null;
            old.PlayState = new PlayerStateInfo();
            bool reported = false;
            void ReportStop()
            {
                if (reported) return;
                reported = true;
                sessions.Raise(s => s.PlaybackStopped += null,
                    new PlaybackStopEventArgs { Session = session, PlaySession = old, PlaySessionId = old.Id });
            }

            if (stopBeforeStart) ReportStop();
            session.RemovePlaySession(old);
            var fresh = session.GetOrAddPlaySessionInfo(new PlaybackProgressInfo
            {
                PlaySessionId = reuseId ? old.Id : "new-playback", Item = item, PositionTicks = state.PositionTicks,
                PlaybackRate = 1, IsPaused = state.IsPaused,
            });
            StartPlayback(sessions, session, fresh);
            return ReportStop;
        }

        private static void StartPlayback(Mock<ISessionManager> sessions, SessionInfo session, PlaySessionInfo playback)
        {
            sessions.Raise(s => s.PlaybackStart += null,
                new PlaybackProgressEventArgs { Session = session, PlaySession = playback, PlaySessionId = playback.Id });
        }

        [Fact]
        public void Leave_TargetSessionChangesAfterLeave_DoesNotPauseNewSession()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            int sessionReads = 0;
            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(() =>
            {
                if (Interlocked.Increment(ref sessionReads) == 1)
                {
                    return new List<SessionInfo>
                    {
                        NewSession(sessionManager, "session-primary-old", primaryUserId, "item-1"),
                        NewSession(sessionManager, "session-leaving", leavingUserId, "item-1"),
                    };
                }

                return new List<SessionInfo>
                {
                    NewSession(sessionManager, "session-primary-new", primaryUserId, "item-2"),
                };
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(leavingUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Empty(issuer.Issued);
        }

        [Fact]
        public void Leave_RejoinDuringSecondSnapshotRead_CancelsOldPause()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var leavingUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, leavingUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            int sessionReads = 0;
            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(() =>
            {
                if (Interlocked.Increment(ref sessionReads) == 2)
                {
                    Assert.True(manager.SetParticipantJoined(room.Id, leavingUserId, true));
                }

                return new List<SessionInfo>
                {
                    NewSession(sessionManager, "session-primary", primaryUserId),
                    NewSession(sessionManager, "session-leaving", leavingUserId),
                };
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            var service = NewService(leavingUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Empty(issuer.Issued);
            // The second read rejoined the participant before pause validation.
            // The old leave notice is also stale and needs no further session read.
            Assert.Equal(2, sessionReads);
        }

        [Fact]
        public void Leave_ServerIdMismatch_DoesNotIssuePauseAfterPrimaryLeaves()
        {
            var primaryUserId = Guid.NewGuid().ToString("N");
            var otherUserId = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom(
                "server-1", "http://emby", "room", "admin-1",
                new[] { primaryUserId, otherUserId }, primaryUserId);
            manager.GetRuntime(room.Id).State = RoomState.Watching;

            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                NewSession(sessionManager, "session-primary", primaryUserId),
                NewSession(sessionManager, "session-other", otherUserId),
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-2");
            var service = NewService(primaryUserId);

            object response = WithPlugin(plugin, () =>
                service.Post(new LeaveRoomRequest { Id = room.Id }));

            Assert.True(GetBoolean(response, "Changed"));
            Assert.Empty(issuer.Issued);
        }


        [Fact]
        public void Leave_NotificationSnapshotFailurePreservesPauseAndItsResult()
        {
            var primary = Guid.NewGuid().ToString("N");
            var leaving = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", primary,
                new[] { primary, leaving }, primary);
            manager.GetRuntime(room.Id).State = RoomState.Watching;
            var issuer = new RecordingIssuer();
            var sessionManager = new Mock<ISessionManager>();
            var sessions = new List<SessionInfo>
            {
                NewSession(sessionManager, "primary", primary),
                NewSession(sessionManager, "leaving", leaving),
            };
            bool notificationReadFailed = false;
            sessionManager.Setup(s => s.Sessions).Returns(() =>
            {
                if (issuer.Issued.Count == 1 && !notificationReadFailed)
                {
                    notificationReadFailed = true;
                    throw new InvalidOperationException("notification snapshot unavailable");
                }
                return sessions;
            });
            using var bridge = new SessionBridge(sessionManager.Object);
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            SetPluginConfiguration(plugin, new PluginConfiguration { NotifyOnSyncActions = true });
            var service = NewService(leaving);
            SetRuntimePlugin(service, plugin);

            var result = service.Post(new LeaveRoomRequest { Id = room.Id });

            Assert.True(notificationReadFailed);
            Assert.False(room.IsJoined(leaving));
            Assert.True(GetBoolean(result, "Changed"));
            Assert.Equal(1, GetInt(result, "PauseAttempted"));
            Assert.Equal(1, GetInt(result, "PauseSucceeded"));
            Assert.Equal(0, GetInt(result, "PauseFailed"));
            Assert.Null(GetString(result, "PauseError"));
            var pause = Assert.Single(issuer.Issued);
            Assert.Equal(primary, pause.userId);
            Assert.Equal(RemoteCommands.Pause, pause.command);

            var retry = service.Post(new LeaveRoomRequest { Id = room.Id });
            Assert.False(GetBoolean(retry, "Changed"));
            Assert.Single(issuer.Issued);
        }

        [Theory]
        [InlineData("leave", 1, false, true)]
        [InlineData("leave", 0, false, true)]
        [InlineData("leave", -1, false, true)]
        [InlineData("leave", 1, true, true)]
        [InlineData("leave", 1, false, false)]
        [InlineData("message", 1, false, true)]
        [InlineData("message", 0, false, true)]
        [InlineData("message", 1, false, false)]
        [InlineData("pause", 1, false, true)]
        [InlineData("pause", 1, false, false)]
        public void RoomDelivery_UsesOnlyTheBoundDevice(
            string action, int otherActivityOffset, bool primaryLeaves, bool originalPresent)
        {
            var target = Guid.NewGuid().ToString("N");
            var peer = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", peer,
                new[] { target, peer }, primaryLeaves ? peer : target);
            var sm = new Mock<ISessionManager>();
            var bound = NewSession(sm, "bound", target);
            var other = NewSession(sm, "other", target);
            var partner = NewSession(sm, "peer", peer);
            var controller = new Mock<ISessionController>();
            controller.SetupGet(c => c.SupportsMediaControl).Returns(true);
            bound.SessionControllers = other.SessionControllers = partner.SessionControllers = new[] { controller.Object };
            bound.LastActivityDate = partner.LastActivityDate = DateTime.UtcNow.AddSeconds(-2);
            other.LastActivityDate = bound.LastActivityDate.AddSeconds(otherActivityOffset);
            sm.Setup(s => s.Sessions).Returns(originalPresent ? new[] { other, partner, bound } : new[] { other, partner });
            sm.Setup(s => s.SendPlaystateCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<PlaystateRequest>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            sm.Setup(s => s.SendMessageCommand(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<MessageCommand>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            using var bridge = new SessionBridge(sm.Object);
            var runtime = manager.GetRuntime(room.Id);
            runtime.State = RoomState.Watching;
            runtime.Previous[target] = SessionSnapshot.FromSessionInfo(bound);
            runtime.Previous[peer] = SessionSnapshot.FromSessionInfo(partner);
            var plugin = NewPlugin(manager, bridge, new SessionBridgeCommandIssuer(bridge), "server-1");
            SetPluginConfiguration(plugin, new PluginConfiguration { NotifyOnSyncActions = true });
            var service = NewService(peer, administrator: action != "leave");
            SetRuntimePlugin(service, plugin);

            if (action == "leave")
            {
                var result = service.Post(new LeaveRoomRequest { Id = room.Id });
                Assert.True(GetBoolean(result, "Changed"));
                Assert.Equal(originalPresent ? 1 : 0, GetInt(result, "PauseSucceeded"));
            }
            else if (action == "message")
            {
                var result = service.Post(new SendRoomMessageRequest { Id = room.Id, Text = "Test" });
                Assert.Equal(originalPresent ? 2 : 1, GetInt(result, "Sent"));
            }
            else
            {
                service.Post(new ControlRoomRequest { Id = room.Id, Action = action });
            }

            var controls = sm.Invocations.Where(i => i.Method.Name == nameof(ISessionManager.SendPlaystateCommand))
                .Select(i => (string)i.Arguments[1]).ToArray();
            var messages = sm.Invocations.Where(i => i.Method.Name == nameof(ISessionManager.SendMessageCommand))
                .Select(i => (string)i.Arguments[1]).ToArray();
            Assert.DoesNotContain("other", controls);
            Assert.DoesNotContain("other", messages);
            Assert.Equal(originalPresent && action != "message" ? 1 : 0, controls.Count(id => id == "bound"));
            Assert.Equal(originalPresent ? 1 : 0, messages.Count(id => id == "bound"));
        }

        [Theory]
        [InlineData("bound", "bound")]
        [InlineData("retired", null)]
        [InlineData(null, null)]
        public void StateAndControl_ResolveTiedClientsOnlyWithCurrentPreviousIdentity(
            string previousSessionId, string expectedSessionId)
        {
            var primary = Guid.NewGuid().ToString("N");
            var peer = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", primary,
                new[] { primary, peer }, primary);
            var sessionManager = new Mock<ISessionManager>();
            var bound = NewSession(sessionManager, "bound", primary);
            var other = NewSession(sessionManager, "other", primary);
            var peerSession = NewSession(sessionManager, "peer", peer);
            var controller = new Mock<ISessionController>();
            controller.SetupGet(c => c.SupportsMediaControl).Returns(true);
            bound.SessionControllers = other.SessionControllers = peerSession.SessionControllers = new[] { controller.Object };
            var stamp = DateTime.UtcNow;
            bound.LastActivityDate = stamp;
            other.LastActivityDate = stamp;
            peerSession.LastActivityDate = stamp;
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo> { other, peerSession, bound });

            using var bridge = new SessionBridge(sessionManager.Object);
            var runtime = manager.GetRuntime(room.Id);
            runtime.State = RoomState.Watching;
            if (previousSessionId != null)
            {
                var previous = previousSessionId == "bound" ? bound : NewSession(sessionManager, previousSessionId, primary);
                runtime.Previous[primary] = SessionSnapshot.FromSessionInfo(previous);
            }
            runtime.Previous[peer] = SessionSnapshot.FromSessionInfo(peerSession);
            var issuer = new RecordingIssuer();
            var plugin = NewPlugin(manager, bridge, issuer, "server-1");
            SetPluginConfiguration(plugin, new PluginConfiguration { NotifyOnSyncActions = false });
            var service = NewService(primary, administrator: true);
            SetRuntimePlugin(service, plugin);

            var state = service.Get(new GetRoomStateRequest { Id = room.Id });
            var displayedSessions = ((System.Collections.IEnumerable)state.GetType().GetProperty("Sessions")
                .GetValue(state)).Cast<object>();
            Assert.Equal(expectedSessionId != null, GetBoolean(state, "Eligible"));
            Assert.Equal(expectedSessionId, displayedSessions
                .Where(session => GetString(session, "UserId") == primary)
                .Select(session => GetString(session, "SessionId"))
                .SingleOrDefault());

            var result = service.Post(new ControlRoomRequest { Id = room.Id, Action = "pause" });

            Assert.Null(GetString(result, "Error"));
            Assert.Equal(expectedSessionId, runtime.Pending.TryGetValue(primary, out var selected)
                ? selected.SessionId : null);
            Assert.Equal("peer", runtime.Pending[peer].SessionId);
            Assert.Equal(expectedSessionId != null ? 2 : 1, issuer.Issued.Count);
        }

        [Fact]
        public void State_SamplesOnlyRoomMemberSessions_AndPreservesBoundSessionInWatchingRecoveryWindow()
        {
            var primary = Guid.NewGuid().ToString("N");
            var peer = Guid.NewGuid().ToString("N");
            var outsider = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", primary, new[] { primary, peer }, primary);
            var sessionManager = new Mock<ISessionManager>();

            var wantedController = new Mock<ISessionController>();
            wantedController.SetupGet(c => c.SupportsMediaControl).Returns(true);
            var unwantedController = new Mock<ISessionController>();
            unwantedController.SetupGet(c => c.SupportsMediaControl).Returns(true);

            var primaryBound = NewSession(sessionManager, "primary-bound", primary);
            primaryBound.Capabilities.SupportsMediaControl = false;
            primaryBound.SessionControllers = Array.Empty<ISessionController>();

            var primaryOther = NewSession(sessionManager, "primary-other", primary);
            primaryOther.SessionControllers = new[] { wantedController.Object };

            var peerSession = NewSession(sessionManager, "peer-session", peer);
            peerSession.SessionControllers = new[] { wantedController.Object };

            var outsiderSession = NewSession(sessionManager, "outsider-session", outsider);
            outsiderSession.SessionControllers = new[] { unwantedController.Object };

            var stamp = DateTime.UtcNow;
            primaryBound.LastActivityDate = stamp;
            primaryOther.LastActivityDate = stamp;
            peerSession.LastActivityDate = stamp;
            outsiderSession.LastActivityDate = stamp;
            sessionManager.Setup(s => s.Sessions).Returns(new List<SessionInfo>
            {
                outsiderSession,
                primaryBound,
                primaryOther,
                peerSession,
            });

            using var bridge = new SessionBridge(sessionManager.Object);
            var runtime = manager.GetRuntime(room.Id);
            runtime.State = RoomState.Watching;
            runtime.Previous[primary] = new SessionSnapshot(
                "primary-bound",
                primary,
                "item-1",
                "source-1",
                10 * SessionSnapshot.TicksPerSecond,
                100 * SessionSnapshot.TicksPerSecond,
                false,
                1.0,
                stopped: false,
                supportsRemoteControl: true,
                new SessionCapabilityReport(true, new[] { RemoteCommands.Pause, RemoteCommands.Unpause, RemoteCommands.Seek }),
                stamp);
            runtime.Previous[peer] = SessionSnapshot.FromSessionInfo(peerSession);

            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var service = NewService(primary);
            SetRuntimePlugin(service, plugin);

            var watchingState = service.Get(new GetRoomStateRequest { Id = room.Id });
            var watchingSessions = ((System.Collections.IEnumerable)watchingState.GetType().GetProperty("Sessions")
                .GetValue(watchingState)).Cast<object>().ToList();

            sessionManager.VerifyGet(m => m.Sessions, Times.Once);
            unwantedController.VerifyGet(c => c.SupportsMediaControl, Times.Never);
            wantedController.VerifyGet(c => c.SupportsMediaControl, Times.AtLeast(2));
            Assert.False(GetBoolean(watchingState, "Eligible"));
            Assert.Equal("primary-bound", watchingSessions
                .Where(session => GetString(session, "UserId") == primary)
                .Select(session => GetString(session, "SessionId"))
                .Single());

            runtime.State = RoomState.Waiting;
            var waitingState = service.Get(new GetRoomStateRequest { Id = room.Id });
            var waitingSessions = ((System.Collections.IEnumerable)waitingState.GetType().GetProperty("Sessions")
                .GetValue(waitingState)).Cast<object>().ToList();

            Assert.True(GetBoolean(waitingState, "Eligible"));
            Assert.Equal("primary-other", waitingSessions
                .Where(session => GetString(session, "UserId") == primary)
                .Select(session => GetString(session, "SessionId"))
                .Single());
            unwantedController.VerifyGet(c => c.SupportsMediaControl, Times.Never);
        }

        [Fact]
        public void Rooms_ReturnsConsistentStateErrorAndStatusReason()
        {
            var adminId = Guid.NewGuid().ToString("N");
            var a = Guid.NewGuid().ToString("N");
            var b = Guid.NewGuid().ToString("N");
            var manager = new RoomManager();
            var room = manager.CreateRoom("server-1", "", "room", adminId, new[] { a, b }, a);
            var runtime = manager.GetRuntime(room.Id);
            runtime.State = RoomState.Waiting;
            runtime.Error = "两位参与者打开了不同视频，暂不发送同步指令";

            using var bridge = new SessionBridge(new Mock<ISessionManager>().Object);
            var plugin = NewPlugin(manager, bridge, new RecordingIssuer(), "server-1");
            var admin = NewService(adminId, administrator: true);

            var response = WithPlugin(plugin, () => admin.Get(new GetRoomsRequest { Scope = "all", IncludePlayback = true }));
            var row = GetRoomResponse(response, room.Id);

            Assert.Equal("Waiting", GetString(row, "State"));
            Assert.Equal("两位参与者打开了不同视频，暂不发送同步指令", GetString(row, "Error"));
            Assert.Equal("different_video", GetString(row, "StatusReason"));
            Assert.Null(row.GetType().GetProperty("Playback").GetValue(row));
        }

        private static IDisposable EnterRoomGate(RoomManager manager, string roomId)
        {
            var method = typeof(RoomManager).GetMethod(
                "TryEnterRoom",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            var access = method.Invoke(manager, new object[] { roomId });
            Assert.NotNull(access);
            return (IDisposable)access;
        }

        private static SessionInfo NewSession(
            Mock<ISessionManager> sessionManager,
            string sessionId,
            string userId,
            string itemId = "item-1")
        {
            var session = new SessionInfo
            {
                Id = sessionId,
                UserId = userId,
                Capabilities = new ClientCapabilities
                {
                    SupportsMediaControl = true,
                    SupportedCommands = new[] { "Pause", "Unpause", "Seek", "DisplayMessage" },
                },
            };
            string playSessionId = "play-" + sessionId;
            var playSession = new PlaySessionInfo(sessionManager.Object, session, playSessionId, null)
            {
                NowPlayingItem = new BaseItemDto { Id = itemId, RunTimeTicks = 100 * SessionSnapshot.TicksPerSecond },
                PlayState = new PlayerStateInfo
                {
                    PositionTicks = 10 * SessionSnapshot.TicksPerSecond,
                    PlaybackRate = 1.0,
                    MediaSourceId = "source-1",
                    IsPaused = false,
                },
            };

            var playSessions = new ConcurrentDictionary<string, PlaySessionInfo>(StringComparer.OrdinalIgnoreCase)
            {
                [playSessionId] = playSession,
            };
            typeof(SessionInfo).GetField("_playSessions", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(session, playSessions);
            typeof(SessionInfo).GetField("_lastPlaySessionId", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(session, playSessionId);
            return session;
        }

        private static SessionInfo NewSession(
            Mock<ISessionManager> sessionManager,
            string sessionId,
            string userId,
            string[] supportedCommands)
        {
            var session = NewSession(sessionManager, sessionId, userId);
            session.Capabilities.SupportedCommands = supportedCommands;
            return session;
        }

        private static Plugin NewPlugin(
            RoomManager manager,
            SessionBridge bridge,
            ICommandIssuer issuer,
            string serverId)
        {
#pragma warning disable SYSLIB0050
            var plugin = (Plugin)FormatterServices.GetUninitializedObject(typeof(Plugin));
#pragma warning restore SYSLIB0050
            SetPluginProperty(plugin, "Rooms", manager);
            SetPluginProperty(plugin, "Bridge", bridge);
            SetPluginProperty(plugin, "Issuer", issuer);
            SetPluginProperty(plugin, "ServerId", serverId);
            return plugin;
        }

        private static WatchTogetherService NewService(string userId, bool administrator = false)
        {
#pragma warning disable SYSLIB0050 // Test-only construction avoids plugin/user service initialization.
            var user = (User)FormatterServices.GetUninitializedObject(typeof(User));
#pragma warning restore SYSLIB0050
            user.Id = Guid.Parse(userId);
            user.Policy = new UserPolicy { IsAdministrator = administrator };
            var auth = new Mock<IAuthorizationContext>();
            auth.Setup(c => c.GetAuthorizationInfo(It.IsAny<IRequest>()))
                .Returns(new AuthorizationInfo { User = user });

            return new WatchTogetherService
            {
                AuthorizationContext = auth.Object,
            };
        }

        private static User NewUser(string userId, string name)
        {
#pragma warning disable SYSLIB0050
            var user = (User)FormatterServices.GetUninitializedObject(typeof(User));
#pragma warning restore SYSLIB0050
            user.Id = Guid.Parse(userId);
            user.Name = name;
            return user;
        }

        private static object WithPlugin(Plugin plugin, Func<object> action)
        {
            var property = typeof(Plugin).GetProperty(
                "Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var previous = (Plugin)property.GetValue(null);
            property.SetValue(null, plugin);
            try
            {
                return action();
            }
            finally
            {
                property.SetValue(null, previous);
            }
        }

        private static void SetPluginProperty(Plugin plugin, string name, object value)
        {
            typeof(Plugin).GetProperty(
                name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .SetValue(plugin, value);
        }

        private static void SetRuntimePlugin(WatchTogetherService service, Plugin plugin)
        {
            var property = typeof(WatchTogetherService).GetProperty(
                "RuntimePlugin", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(property);
            property.SetValue(service, plugin);
        }

        private static void SetPluginConfiguration(Plugin plugin, PluginConfiguration configuration)
        {
            for (var type = typeof(Plugin); type != null; type = type.BaseType)
            {
                foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
                {
                    if (field.FieldType == typeof(PluginConfiguration))
                    {
                        field.SetValue(plugin, configuration);
                        return;
                    }
                }
            }
            throw new MissingFieldException("PluginConfiguration backing field not found");
        }

        private static bool GetBoolean(object response, string propertyName)
        {
            return (bool)response.GetType().GetProperty(propertyName).GetValue(response);
        }

        private static int GetInt(object response, string propertyName)
        {
            return (int)response.GetType().GetProperty(propertyName).GetValue(response);
        }

        private static long GetLong(object response, string propertyName)
        {
            return (long)response.GetType().GetProperty(propertyName).GetValue(response);
        }

        private static string GetString(object response, string propertyName)
        {
            return (string)response.GetType().GetProperty(propertyName).GetValue(response);
        }

        private static object GetRoomResponse(object response, string roomId)
        {
            return ((System.Collections.IEnumerable)response).Cast<object>()
                .Single(item => string.Equals(GetString(item, "RoomId"), roomId, StringComparison.Ordinal));
        }

        private static void SetEligibilityFailure(RoomRuntime runtime, string reasonName)
        {
            var property = typeof(RoomRuntime).GetProperty(
                "LastEligibilityFailureReason",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(property);

            object value = reasonName == null
                ? null
                : Enum.Parse(property.PropertyType.GetGenericArguments()[0], reasonName);
            property.SetValue(runtime, value);
        }

        private static void SetSnapshotUnavailable(RoomRuntime runtime, bool unavailable)
        {
            var method = typeof(RoomRuntime).GetMethod(
                unavailable ? "EnterSnapshotUnavailableProtection" : "ExitSnapshotUnavailableProtection",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            method.Invoke(runtime, null);
        }

        private sealed class RecordingIssuer : ICommandIssuer
        {
            public List<(string userId, string command, long? positionTicks)> Issued { get; } =
                new List<(string, string, long?)>();

            public bool Succeed { get; set; } = true;

            public string Error { get; set; }

            public bool ThrowOnTry { get; set; }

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
                Issued.Add((userId, command, positionTicks));
                if (ThrowOnTry)
                {
                    throw new InvalidOperationException("private transport detail");
                }
                error = Succeed ? null : Error;
                return Succeed;
            }
        }

        private sealed class BlockingMessageIssuer : ICommandIssuer, IMessageIssuer
        {
            private readonly TaskCompletionSource<bool> _entered =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            private int _calls;

            public Task EnteredTask => _entered.Task;

            public ManualResetEventSlim Release { get; } = new ManualResetEventSlim(false);

            public List<string> TargetSessions { get; } = new List<string>();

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
                error = null;
                return true;
            }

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
                TargetSessions.Add(snapshot.SessionId);
                if (Interlocked.Increment(ref _calls) == 1)
                {
                    _entered.TrySetResult(true);
                    if (!Release.Wait(TimeSpan.FromSeconds(5)))
                    {
                        error = "message release timed out";
                        return false;
                    }
                }

                error = null;
                return true;
            }
        }

        private sealed class FailingMessageIssuer : ICommandIssuer, IMessageIssuer
        {
            public bool ThrowOnIssue { get; set; }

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
                error = null;
                return true;
            }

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
                if (ThrowOnIssue)
                {
                    throw new InvalidOperationException("private transport detail");
                }

                error = "message_failed";
                return false;
            }
        }
    }
}
