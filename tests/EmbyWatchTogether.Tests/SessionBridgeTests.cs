using System;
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
    public class SessionBridgeTests
    {
        [Fact]
        public void Ctor_NullSessionManager_Throws()
        {
            Assert.Throws<ArgumentNullException>(() => new SessionBridge(null));
        }

        [Fact]
        public async Task SendSeekAsync_IssuesSeekCommandWithTicks()
        {
            var manager = NewManager();
            using var bridge = new SessionBridge(manager.Object);

            await bridge.SendSeekAsync("admin-1", "session-1", 123_000_000, CancellationToken.None);

            manager.Verify(m => m.SendPlaystateCommand(
                It.IsAny<string>(),
                "session-1",
                It.Is<PlaystateRequest>(r => r.Command == PlaystateCommand.Seek && r.SeekPositionTicks == 123_000_000),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task SendPauseAsync_IssuesPauseCommand()
        {
            var manager = NewManager();
            using var bridge = new SessionBridge(manager.Object);

            await bridge.SendPauseAsync("admin-1", "session-1", CancellationToken.None);

            manager.Verify(m => m.SendPlaystateCommand(
                It.IsAny<string>(),
                "session-1",
                It.Is<PlaystateRequest>(r => r.Command == PlaystateCommand.Pause),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task SendDisplayMessageAsync_IssuesMessageCommand()
        {
            var manager = NewManager();
            using var bridge = new SessionBridge(manager.Object);

            await bridge.SendDisplayMessageAsync("admin-1", "session-1", "h", "t", 3000, CancellationToken.None);

            manager.Verify(m => m.SendMessageCommand(
                It.IsAny<string>(),
                "session-1",
                It.Is<MessageCommand>(c => c.Header == "h" && c.Text == "t" && c.TimeoutMs == 3000),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task SendPlayItemAsync_IssuesPlayNowCommand()
        {
            var manager = NewManager();
            using var bridge = new SessionBridge(manager.Object);

            await bridge.SendPlayItemAsync("admin-1", "session-1", "42", CancellationToken.None);

            manager.Verify(m => m.SendPlayCommand(
                It.IsAny<string>(),
                "session-1",
                It.Is<PlayRequest>(r => r.PlayCommand == PlayCommand.PlayNow &&
                    r.ItemIds.Length == 1 && r.ItemIds[0] == 42 &&
                    r.ControllingUserId == "admin-1"),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public void FindSessionsForUsers_FiltersByUserId()
        {
            var manager = NewManager();
            var sessions = new List<SessionInfo>
            {
                NewSession("s1", "u1"),
                NewSession("s2", "u2"),
                NewSession("s3", "u1"),
            };
            manager.Setup(m => m.Sessions).Returns(sessions);
            using var bridge = new SessionBridge(manager.Object);

            var result = bridge.FindSessionsForUsers(new[] { "u1" });

            Assert.Equal(2, result.Count);
            Assert.All(result, s => Assert.Equal("u1", s.UserId));
        }

        [Fact]
        public void FindSession_ReturnsNullWhenMissing()
        {
            var manager = NewManager();
            manager.Setup(m => m.Sessions).Returns(new List<SessionInfo> { NewSession("s1", "u1") });
            using var bridge = new SessionBridge(manager.Object);

            Assert.Null(bridge.FindSession("nope"));
            Assert.NotNull(bridge.FindSession("s1"));
        }

        [Fact]
        public void Dispose_UnsubscribesWithoutThrowing()
        {
            var manager = NewManager();
            var bridge = new SessionBridge(manager.Object);

            bridge.Dispose();
            bridge.Dispose();
        }

        [Fact]
        public void SnapshotProvider_GetSessionSnapshotsForUsers_NullOrEmpty_SkipsSessionEnumeration()
        {
            var manager = new Mock<ISessionManager>();
            manager.SetupGet(m => m.Sessions).Returns(new List<SessionInfo> { NewSession("s1", "u1") });
            using var bridge = new SessionBridge(manager.Object);
            var provider = new SessionBridgeSnapshotProvider(bridge);

            Assert.Empty(provider.GetSessionSnapshots(null));
            Assert.Empty(provider.GetSessionSnapshots(Array.Empty<string>()));
            Assert.Empty(provider.GetSessionSnapshots(new[] { null, string.Empty, "   " }));

            manager.VerifyGet(m => m.Sessions, Times.Never);
        }

        [Fact]
        public void SnapshotProvider_GetSessionSnapshotsForUsers_SnapshotsOnlyMatchingUsers()
        {
            var manager = NewManager();
            var wantedController = new Mock<ISessionController>();
            wantedController.SetupGet(c => c.SupportsMediaControl).Returns(true);
            var unwantedController = new Mock<ISessionController>();
            unwantedController.SetupGet(c => c.SupportsMediaControl).Returns(true);
            var anonymousController = new Mock<ISessionController>();
            anonymousController.SetupGet(c => c.SupportsMediaControl).Returns(true);

            var s1 = NewControllableSession("s1", "u1", wantedController.Object);
            var s2 = NewControllableSession("s2", "u2", unwantedController.Object);
            var s3 = NewControllableSession("s3", "U1", wantedController.Object);
            var s4 = NewControllableSession("s4", null, anonymousController.Object);
            manager.Setup(m => m.Sessions).Returns(new List<SessionInfo> { s1, s2, s3, s4 });

            using var bridge = new SessionBridge(manager.Object);
            var provider = new SessionBridgeSnapshotProvider(bridge);

            var filtered = provider.GetSessionSnapshots(new[] { "u1", "U1", " ", "missing-user" });

            Assert.Equal(2, filtered.Count);
            Assert.Equal(new[] { "s1", "s3" }, filtered.Select(s => s.SessionId).ToArray());
            Assert.All(filtered, s => Assert.True(s.SupportsRemoteControl));
            wantedController.VerifyGet(c => c.SupportsMediaControl, Times.AtLeast(2));
            unwantedController.VerifyGet(c => c.SupportsMediaControl, Times.Never);
            anonymousController.VerifyGet(c => c.SupportsMediaControl, Times.Never);

            var all = provider.GetSessionSnapshots();
            Assert.Equal(4, all.Count);
            unwantedController.VerifyGet(c => c.SupportsMediaControl, Times.AtLeastOnce);
        }

        private static Mock<ISessionManager> NewManager()
        {
            var mock = new Mock<ISessionManager>();
            mock.Setup(m => m.Sessions).Returns(new List<SessionInfo>());
            mock.Setup(m => m.SendPlaystateCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<PlaystateRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            mock.Setup(m => m.SendMessageCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageCommand>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            mock.Setup(m => m.SendPlayCommand(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<PlayRequest>(),
                    It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            return mock;
        }

        private static SessionInfo NewSession(string id, string userId)
        {
            return new SessionInfo
            {
                Id = id,
                UserId = userId,
            };
        }

        private static SessionInfo NewControllableSession(string id, string userId, ISessionController controller)
        {
            return new SessionInfo
            {
                Id = id,
                UserId = userId,
                Capabilities = new ClientCapabilities
                {
                    SupportsMediaControl = true,
                    SupportedCommands = new[] { "Pause", "Unpause", "Seek" },
                },
                SessionControllers = new[] { controller },
            };
        }
    }
}
