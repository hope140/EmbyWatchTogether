using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Serialization;
using Moq;
using Xunit;

namespace Emby.Plugins.WatchTogether.Tests
{
    [Collection("Plugin singleton")]
    public class PluginPagesTests
    {
        [Theory]
        [InlineData("zh-CN", "同映")]
        [InlineData("zh-Hant", "同映")]
        [InlineData("zh-TW", "同映")]
        [InlineData(" ZH-hk ", "同映")]
        [InlineData("zh", "同映")]
        [InlineData("en-US", "Watch Together")]
        [InlineData("ja-JP", "Watch Together")]
        [InlineData("zhfake", "Watch Together")]
        [InlineData("", "Watch Together")]
        [InlineData(null, "Watch Together")]
        public void UserMenu_UsesServerCultureOnFirstRegistration(string culture, string expected)
        {
            using var instance = new PluginInstanceScope();
            var manager = new Mock<IServerConfigurationManager>();
            manager.SetupGet(x => x.Configuration).Returns(new ServerConfiguration { UICulture = culture });
            var plugin = new Plugin(Mock.Of<IApplicationPaths>(), Mock.Of<IXmlSerializer>(), manager.Object);
            var pages = plugin.GetPages().ToList();

            Assert.Equal(expected, pages.Single(p => p.EnableInUserMenu).DisplayName);
            Assert.Equal("Watch Together", plugin.Name);
            Assert.Equal(Plugin.PluginId, plugin.Id);
            Assert.Equal("Watch Together", pages.Single(p => p.Name == "WatchTogetherInviteV49").DisplayName);
            Assert.Equal("Watch Together", pages.Single(p => p.Name == "WatchTogetherSettingsV49").DisplayName);
        }

        [Fact]
        public void UserMenu_RereadsServerCultureAndFallsBackWhenUnavailable()
        {
            using var instance = new PluginInstanceScope();
            var configuration = new ServerConfiguration { UICulture = "zh-CN" };
            var manager = new Mock<IServerConfigurationManager>();
            manager.SetupGet(x => x.Configuration).Returns(configuration);
            var plugin = new Plugin(Mock.Of<IApplicationPaths>(), Mock.Of<IXmlSerializer>(), manager.Object);
            Assert.Equal("同映", plugin.GetPages().Single(p => p.EnableInUserMenu).DisplayName);
            configuration.UICulture = "en-US";
            Assert.Equal("Watch Together", plugin.GetPages().Single(p => p.EnableInUserMenu).DisplayName);
            manager.SetupGet(x => x.Configuration).Throws<System.InvalidOperationException>();
            Assert.Equal("Watch Together", plugin.GetPages().Single(p => p.EnableInUserMenu).DisplayName);
            var withoutManager = new Plugin(Mock.Of<IApplicationPaths>(), Mock.Of<IXmlSerializer>());
            Assert.Equal("Watch Together", withoutManager.GetPages().Single(p => p.EnableInUserMenu).DisplayName);
        }

        [Fact]
        public void PluginAssembly_EmbedsWatchTogetherPageAndController()
        {
            var names = typeof(Plugin).Assembly.GetManifestResourceNames();

            Assert.Contains("Emby.Plugins.WatchTogether.Configuration.watchtogether.html", names);
            Assert.Contains("Emby.Plugins.WatchTogether.Configuration.WatchTogether.js", names);
            Assert.Contains("Emby.Plugins.WatchTogether.Resources.watch-together-thumb.png", names);
#pragma warning disable SYSLIB0050
            var pages = ((Plugin)FormatterServices.GetUninitializedObject(typeof(Plugin))).GetPages().ToList();
#pragma warning restore SYSLIB0050
            Assert.Contains(pages, page => page.Name == "WatchTogetherRoomsV49");
            Assert.Contains(pages, page => page.Name == "WatchTogetherInviteV49");
            Assert.Contains(pages, page => page.Name == "WatchTogetherSettingsV49");
            Assert.Equal(5, pages.Count);
            Assert.Single(pages, page => page.EnableInUserMenu);
            Assert.All(pages.Where(page => !page.Name.EndsWith(".js")), page =>
                Assert.Equal("Emby.Plugins.WatchTogether.Configuration.watchtogether.html", page.EmbeddedResourcePath));
            Assert.DoesNotContain(pages, page => page.Name == "WatchTogetherSettingsV7");
            Assert.DoesNotContain(pages, page => page.Name == "WatchTogetherSettingsV3");
            Assert.DoesNotContain(pages, page => page.Name == "WatchTogether");
            Assert.Contains(pages, page => page.Name == "WatchTogetherNativeV49.js");
            Assert.DoesNotContain(pages, page => page.Name == "WatchTogetherSettingsV3.js");
        }

        [Fact]
        public void Plugin_ExposesValidPngThumbnailAndPeopleMenuIcon()
        {
#pragma warning disable SYSLIB0050
            var plugin = (Plugin)FormatterServices.GetUninitializedObject(typeof(Plugin));
#pragma warning restore SYSLIB0050
            var thumbImage = (IHasThumbImage)plugin;

            Assert.Equal(ImageFormat.Png, thumbImage.ThumbImageFormat);
            using (var stream = thumbImage.GetThumbImage())
            {
                Assert.NotNull(stream);
                Assert.True(stream.Length >= 24);
                using (var reader = new BinaryReader(stream))
                {
                    Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, reader.ReadBytes(8));
                    Assert.Equal(13, ReadBigEndianInt32(reader.ReadBytes(4)));
                    Assert.Equal(new byte[] { 73, 72, 68, 82 }, reader.ReadBytes(4));
                    Assert.Equal(640, ReadBigEndianInt32(reader.ReadBytes(4)));
                    Assert.Equal(360, ReadBigEndianInt32(reader.ReadBytes(4)));
                }
            }

            var page = plugin.GetPages().Single(item => item.Name == "WatchTogetherRoomsV49");
            Assert.Equal("people", page.MenuIcon);
            Assert.False(page.EnableInMainMenu);
            Assert.True(page.EnableInUserMenu);
        }

        [Fact]
        public void SettingsCopy_RetiresPreviousPageAndControllerKeysTogether()
        {
#pragma warning disable SYSLIB0050
            var plugin = (Plugin)FormatterServices.GetUninitializedObject(typeof(Plugin));
#pragma warning restore SYSLIB0050
            var names = plugin.GetPages().Select(page => page.Name).ToArray();
            var html = ReadResource(typeof(Plugin).Assembly, "Emby.Plugins.WatchTogether.Configuration.watchtogether.html");
            var script = ReadResource(typeof(Plugin).Assembly, "Emby.Plugins.WatchTogether.Configuration.WatchTogether.js");
            foreach (var route in new[] { "Rooms", "Invite", "Settings", "Admin", "Native" })
            {
                var name = "WatchTogether" + route + "V49" + (route == "Native" ? ".js" : "");
                Assert.Contains(name, names);
                foreach (var version in new[] { "V44", "V45", "V46", "V47", "V48" })
                {
                    var previousKey = "WatchTogether" + route + version;
                    Assert.DoesNotContain(previousKey + (route == "Native" ? ".js" : ""), names);
                    Assert.DoesNotContain(previousKey, html);
                    Assert.DoesNotContain(previousKey, script);
                }
                Assert.DoesNotContain("WatchTogether" + route + "V22", html);
                Assert.DoesNotContain("WatchTogether" + route + "V22", script);
                Assert.Contains(name, route == "Native" ? html : script);
            }
            Assert.DoesNotContain(names, name => name.Contains("V22") || name.Contains("V23") || name.Contains("V24") || name.Contains("V25"));
            Assert.DoesNotContain("V25", html);
            Assert.DoesNotContain("V25", script);
        }

        [Fact]
        public void EmbeddedController_ContainsTheExactLocaleTableAndControllerCode()
        {
            var scripts = Path.GetFullPath(Path.Combine(System.AppContext.BaseDirectory,
                "..", "..", "..", "..", "..", "src", "EmbyWatchTogether", "Web", "Configuration"));
            var controller = File.ReadAllText(Path.Combine(scripts, "watchtogether.js"));
            var locales = File.ReadAllText(Path.Combine(scripts, "translations.json")).Trim();
            const string marker = "/* translations.json */{}";
            Assert.Contains(marker, controller);
            var script = ReadResource(typeof(Plugin).Assembly, "Emby.Plugins.WatchTogether.Configuration.WatchTogether.js");
            Assert.DoesNotContain(marker, script);
            Assert.Equal(controller.Replace(marker, locales).Trim(), script.Trim());
        }

        private static int ReadBigEndianInt32(byte[] bytes)
        {
            Assert.Equal(4, bytes.Length);
            return (bytes[0] << 24) | (bytes[1] << 16) | (bytes[2] << 8) | bytes[3];
        }

        [Fact]
        public void ConfigurationPage_UsesEmbyPluginConfigurationApi()
        {
            var assembly = typeof(Plugin).Assembly;
            var html = ReadResource(assembly, "Emby.Plugins.WatchTogether.Configuration.watchtogether.html");
            var javascript = ReadResource(assembly, "Emby.Plugins.WatchTogether.Configuration.WatchTogether.js");

            Assert.Contains("data-bindheader=\"true\"", html);
            Assert.Contains("data-controller=\"__plugin/WatchTogetherNativeV49.js\"", html);
            Assert.DoesNotContain("WatchTogetherSettingsV6", html);
            Assert.DoesNotContain("WatchTogetherSettingsV6", javascript);
            Assert.DoesNotContain("WatchTogetherSettingsV5", html);
            Assert.DoesNotContain("WatchTogetherSettingsV5", javascript);
            Assert.DoesNotMatch(@"WatchTogetherSettingsV4(?![0-9])", html);
            Assert.DoesNotMatch(@"WatchTogetherSettingsV4(?![0-9])", javascript);
            Assert.DoesNotContain("<h1>一起看</h1>", html);
            Assert.Contains("wtPauseOtherOnPlaybackStop", html);
            Assert.Contains("wtNotifyOtherOnPlaybackStop", html);
            Assert.Contains("wtNotifyOnSyncActions", html);
            Assert.Contains("同步操作时发送文字提示", html);
            Assert.Contains("显示房间操作与同步结果提示；停止提示单独设置。", html);
            Assert.Contains("安装后重启 Emby 生效。", html);
            Assert.DoesNotContain("这些设置对整台服务器生效。", html);
            Assert.DoesNotContain("仅管理员可修改。", html);
            Assert.Contains("wtUpdateChannel", html);
            Assert.Contains("value=\"stable\"", html);
            Assert.Contains("value=\"beta\"", html);
            Assert.Contains("自动检查并安装所选通道的新版本；测试版通道也接收正式版。", html);
            Assert.Contains("aria-live=\"polite\"", html);
            Assert.Contains("wtSaveConfig", html);
            Assert.Contains("wtGitHubToken", html);
            Assert.Contains("type=\"password\"", html);
            Assert.Contains("autocomplete=\"new-password\"", html);
            Assert.Contains("placeholder=\"粘贴需要保存的 Token\"", html);
            Assert.Contains("wtSaveGitHubToken", html);
            Assert.Contains("wtClearGitHubToken", html);
            Assert.Contains("aria-describedby=\"wtGitHubTokenHelp wtGitHubTokenStatus\"", html);
            Assert.Contains("id=\"wtGitHubTokenSection\"", html);
            Assert.Contains("如何获取 Token", html);
            Assert.Contains("https://github.com/settings/personal-access-tokens/new", html);
            Assert.Contains("id=\"wtSaveConfig\" type=\"button\" class=\"raised button-submit\"", html);
            Assert.Contains("id=\"wtSaveGitHubToken\" type=\"button\" class=\"raised button-submit\"", html);
            Assert.Contains("id=\"wtClearGitHubToken\" type=\"button\" class=\"raised raised-outline\"", html);
            Assert.Contains("is=\"emby-checkbox\"", html);
            Assert.Contains("min-height: 44px", html);
            Assert.Contains(".selectContainer.wt-updateSetting", html);
            Assert.Contains(".wt-tokenStatus", html);
            Assert.Contains(".wt-optional", html);
            Assert.Contains("max-width: 40em", html);
            Assert.Contains("wtPluginVersion", html);
            Assert.Contains("wtRepositoryLink", html);
            Assert.Contains("--wt-text: var(--theme-text-color, hsla(var(--theme-text-color-hue, 204), var(--theme-text-color-saturation, 20%), var(--theme-text-color-lightness, 20%), var(--theme-text-color-alpha, 1)));", html);
            Assert.Contains("--theme-secondary-text-color-alpha", html);
            Assert.Contains("--theme-primary-color-hue", html);
            Assert.Contains("--card-background-lightness", html);
            Assert.Contains("--wt-card: hsla(var(--card-background-hue", html);
            Assert.Contains("--card-background-alpha, 1", html);
            Assert.DoesNotContain("--wt-card: var(--theme-background", html);
            Assert.Contains("--button-background-lightness", html);
            Assert.Contains("--line-background", html);
            Assert.DoesNotContain("wt-settingsButton", html);
            Assert.DoesNotContain(".wt-page input::placeholder", html);
            Assert.DoesNotContain("#wtCreate:hover:not(:disabled)", html);
            Assert.DoesNotContain(".wt-roomActions button.wt-action--danger", html);
            Assert.DoesNotContain(".wt-diagnosticTools button:hover:not(:disabled)", html);
            Assert.Contains("background: var(--wt-card);", html);
            Assert.DoesNotContain("background: var(--wt-button) !important;", html);
            Assert.DoesNotContain("background: var(--wt-hover) !important;", html);
            Assert.DoesNotContain("background: #f1f4f6 !important;", html);
            Assert.DoesNotContain("background: #fff0f1 !important;", html);
            Assert.DoesNotContain("background: var(--theme-background-color, #fff)", html);
            Assert.DoesNotContain("background: #fff !important;", html);
            Assert.DoesNotContain("@media (prefers-color-scheme: dark)", html);
            Assert.DoesNotContain("wtUpdateSection", html);
            Assert.DoesNotContain("wtCheckUpdate", html);
            Assert.DoesNotContain("wtAutoUpdateEnabled", html);
            Assert.DoesNotContain("wtInstallUpdate", html);
            Assert.DoesNotContain("wtSaveUpdateConfig", html);
            Assert.Contains("PauseOtherOnPlaybackStop", javascript);
            Assert.Contains("NotifyOtherOnPlaybackStop", javascript);
            Assert.Contains("NotifyOnSyncActions", javascript);
            Assert.Contains("UpdateChannel", javascript);
            Assert.Contains("statusReasonMessages", javascript);
            Assert.Contains("server_unavailable", javascript);
            Assert.Contains("snapshot_unavailable", javascript);
            Assert.Contains("正在同步视频", javascript);
            Assert.Contains("正在让另一位参与者打开主用户当前视频", javascript);
            Assert.Contains("Recovering", javascript);
            Assert.Contains("正在等待临时掉线的参与者恢复", javascript);
            Assert.Contains(".wt-roomState-recovering", html);
            Assert.Contains("media_handoff", javascript);
            Assert.Contains("PlayItem", javascript);
            Assert.Contains("handoff_started", javascript);
            Assert.Contains("raw.Handoff", javascript);
            Assert.Contains("暂时无法读取播放会话，自动同步已进入保护状态；恢复后会重新对齐。", javascript);
            Assert.Contains("different_video", javascript);
            Assert.Contains("remote_control_unavailable", javascript);
            Assert.Contains("_wtRoomFeedback", javascript);
            Assert.Contains("_wtRoomBusy", javascript);
            Assert.Contains("可重新加入，并尝试暂停对方。", javascript);
            Assert.Contains("已暂离，对方暂停失败，请检查客户端。", javascript);
            Assert.Contains("已暂离，已向对方发送暂停请求。", javascript);
            Assert.Contains("已暂离，自动同步已停止；对方暂停未确认。", javascript);
            Assert.Contains("暂离房间", javascript);
            Assert.Contains("暂离可重新加入", javascript);
            Assert.Contains("解除双方成员关系", javascript);
            Assert.DoesNotContain("仍在房间的一方会暂停", javascript);
            Assert.Contains("仅移除同播关系，不删除媒体", javascript);
            Assert.Contains("暂时暂停双方并重新对齐，继续吗", javascript);
            Assert.Contains("重新同步已开始，可能暂停播放，请稍候", javascript);
            Assert.Contains("clearAllRoomFeedback", javascript);
            Assert.Contains("_wtStatusTimer", javascript);
            Assert.DoesNotContain("正在处理此房间，请稍候", javascript);
            Assert.Contains("ending ? t('房间已结束')", javascript);
            var deleteFunctionIndex = javascript.IndexOf("function deleteRoom", System.StringComparison.Ordinal);
            var deleteFeedbackIndex = javascript.IndexOf("clearRoomFeedback(page, room.RoomId)", deleteFunctionIndex, System.StringComparison.Ordinal);
            var deleteStatusIndex = javascript.IndexOf("notifyToast(page, ending", deleteFunctionIndex, System.StringComparison.Ordinal);
            Assert.True(deleteFeedbackIndex >= 0 && deleteStatusIndex > deleteFeedbackIndex);
            Assert.DoesNotContain("room.Error", javascript);
            Assert.Contains("getPluginConfiguration", javascript);
            Assert.Contains("updatePluginConfiguration", javascript);
            Assert.Contains("WatchTogether/Info", javascript);
            Assert.Contains("wtPluginVersion", javascript);
            Assert.DoesNotContain("loadUpdateStatus", javascript);
            Assert.DoesNotContain("saveUpdateConfiguration", javascript);
            Assert.DoesNotContain("_wtUpdateBusy", javascript);
            Assert.Contains("dataType: 'json'", javascript);
            Assert.Contains("setAdminVisibility", javascript);
            Assert.Contains("WatchTogether/GitHubToken", javascript);
            Assert.Contains("loadGitHubTokenStatus", javascript);
            Assert.Contains("clearGitHubTokenInput", javascript);
            Assert.Contains("function setGitHubTokenBusy(page, isBusy, operation)", javascript);
            Assert.Contains("setGitHubTokenBusy(page, true, 'save')", javascript);
            Assert.Contains("setGitHubTokenBusy(page, true, 'clear')", javascript);
            Assert.Contains("只有管理员可以查看和修改 Token", javascript);
            Assert.Contains("_wtGitHubTokenCanClear", javascript);
            Assert.Contains("page._wtGitHubTokenReady = true", javascript);
            Assert.Contains("Token 状态读取失败，可尝试清除后重新配置", javascript);
            Assert.DoesNotContain("_wtPluginConfiguration.GitHubToken", javascript);
            Assert.Contains("wtRoomsHeading", html);
            Assert.Contains(">直接创建房间</h2>", html);
            Assert.DoesNotContain(">1. 创建房间</h2>", html);
            Assert.DoesNotContain("'2. 房间'", javascript);
            Assert.Contains("我的房间", javascript);
            Assert.Contains("暂无参与的房间", javascript);
            Assert.Contains("请求重新同步", javascript);
            Assert.Contains("roomUserName", javascript);
            Assert.Contains("查看诊断", javascript);
            Assert.Contains("participantResync", javascript);
            Assert.Contains("请求重新同步", javascript);
            Assert.Contains("WatchTogether/Rooms/' + encodeURIComponent(roomId) + '/Resync", javascript);
            Assert.Contains("status === 'accepted'", javascript);
            Assert.Contains("status === 'busy'", javascript);
            Assert.Contains("status === 'unavailable'", javascript);
            Assert.Contains("room.CurrentUserJoined && !room.IsAdmin", javascript);
            Assert.Contains("WatchTogether/Rooms/' + encodeURIComponent(roomId) + '/Diagnostics", javascript);
            Assert.Contains("function sanitizeDiagnostic", javascript);
            Assert.Contains("SnapshotHealth", javascript);
            Assert.Contains("AckLatencySeconds", javascript);
            Assert.Contains("barrier_retry_exhausted", javascript);
            Assert.Contains("waiting_pause_retry_limit", javascript);
            Assert.Contains("reportedRemoteControl", javascript);
            Assert.Contains("session.ReportedSupportsRemoteControl", javascript);
            Assert.Contains("session.online ? (session.paused ? t('已暂停') : t('播放中')) : t('状态未知')", javascript);
            Assert.Contains("上报远控", javascript);
            Assert.Contains("raw.Pending", javascript);
            Assert.Contains("raw.Barrier", javascript);
            Assert.Contains("raw.RecoveryWindow", javascript);
            Assert.Contains("raw.TransientRecovery", javascript);
            Assert.Contains("raw.Drift", javascript);
            Assert.Contains("document.createElement('button', { is: 'emby-button' })", javascript);
            Assert.Contains("exportButton.classList.add('raised', 'raised-outline')", javascript);
            Assert.Contains("classList.add('raised', 'wt-action'", javascript);
            Assert.Contains("else button.classList.add('raised-outline')", javascript);
            Assert.Contains("播放漂移", javascript);
            Assert.Contains("预期 Session 标识", javascript);
            Assert.Contains("drift_auto_repair_started", javascript);
            Assert.Contains("raw.LastAction", javascript);
            Assert.Contains("raw.Events", javascript);
            Assert.Contains("导出诊断", javascript);
            Assert.Contains("maxDiagnosticEvents = 50", javascript);
            Assert.Contains("slice(-maxDiagnosticEvents)", javascript);
            Assert.Contains(".reverse()", javascript);
            Assert.Contains("function toggleRoomDiagnostics", javascript);
            Assert.Contains("page._wtDiagnosticOpen", javascript);
            Assert.Contains("aria-expanded", javascript);
            Assert.Contains("page._wtDiagnosticRequests[roomId] !== requestToken", javascript);
            Assert.Contains("Blob", javascript);
            Assert.Contains("createObjectURL", javascript);
            Assert.Contains("textContent", javascript);
            Assert.DoesNotContain("raw.RoomHash", javascript);
            Assert.DoesNotContain("raw.ServerHash", javascript);
            Assert.DoesNotContain("session.SessionHash", javascript);
            Assert.DoesNotContain("session.ItemHash", javascript);
            Assert.DoesNotContain("innerHTML", javascript);
            Assert.Contains("wtInvitationSection", html);
            Assert.Contains("wtInvitationName", html);
            Assert.Contains("wtInvitationAcceptCode", html);
            Assert.Contains("wtInvitationCodePanel", html);
            Assert.Contains("wtCopyInvitationCode", html);
            Assert.Contains("wtInvitations", html);
            Assert.Contains("wtInvitationListStatus", html);
            Assert.Contains("WatchTogether/Invitations", javascript);
            Assert.Contains("WatchTogether/Invitations/' + encodeURIComponent(code) + '/Accept", javascript);
            Assert.Contains("WatchTogether/Invitations/' + encodeURIComponent(invitation.InvitationId)", javascript);
            Assert.Contains("accepted", javascript);
            Assert.Contains("invalid_or_expired", javascript);
            Assert.Contains("creator_cannot_accept", javascript);
            Assert.Contains("rate_limited", javascript);
            Assert.Contains("room_unavailable", javascript);
            Assert.Contains("复制失败，请选中邀请码手动复制。", javascript);
            Assert.DoesNotContain("room.IsSelfService && room.CanEnd", javascript);
            Assert.Contains("else if (room.CanEnd)", javascript);
            Assert.Contains("CanEnd", javascript);
            Assert.Contains("creator_already_in_room", javascript);
            Assert.Contains("你已属于一个房间，请先结束当前房间后再创建邀请码。", javascript);
            Assert.Contains("当前邀请码数量已达上限，请稍后再试。", javascript);
            Assert.Contains("result.Created !== true", javascript);
            Assert.Contains("result.Status !== 'created'", javascript);
            Assert.DoesNotContain("邀请码创建失败：' + errorMessage(error)", javascript);
            Assert.DoesNotContain("AdminUserId", javascript);
            Assert.Contains("mainTabsManager.setTabs(page", javascript);
            Assert.Contains("'configurationpage?name='", javascript);
            Assert.DoesNotContain("#!/configurationpage?name=", javascript);
            Assert.DoesNotContain("Dashboard.getConfigurationPageUrl", javascript);
            Assert.Contains("wtNavigation", html);
            Assert.Contains("wtRoomsSection", html);
            Assert.Contains("wtHelpSection", html);
            Assert.Contains("function mediaItemId(state)", javascript);
            Assert.Contains("state.Eligible !== true", javascript);
            Assert.Contains("state.RoomId !== roomId", javascript);
            Assert.Contains("ApiClient.getItem(identity.user, itemId", javascript);
            Assert.Contains("state.SyncItemId", javascript);
            Assert.Contains("function pageActionAllowed(page)", javascript);
            Assert.Contains("current.client === owner.client", javascript);
            Assert.Contains("page._wtGeneration !== generation", javascript);
            Assert.Contains("正在一起观看", javascript);
            Assert.Contains("媒体信息暂不可用", javascript);
            Assert.Contains("max-width: 1180px", html);
            Assert.Contains("wt-settingsGrid", html);
            Assert.Contains("wtInviteLayout", html);
            Assert.Contains("wt-roomBackdrop", javascript);
            Assert.Contains("ApiClient.getImageUrl(imageId", javascript);
            Assert.Contains("url.origin === server.origin", javascript);
            Assert.Contains("!url.username && !url.password", javascript);
            Assert.Contains("page._wtRoomViews[room.RoomId] === view", javascript);
            Assert.Contains("view.backdrop.removeAttribute('src')", javascript);
            Assert.Contains("wt-participantAvatarImage", html);
            Assert.Contains("wt-participantAvatarFallback", javascript);
            Assert.Contains("ApiClient.getUserImageUrl(userId, { type: 'Primary', maxWidth: 96 })", javascript);
            Assert.Contains("roomAvatarUserId(currentRoom, record.userId)", javascript);
            Assert.Contains("record.image.removeAttribute('src')", javascript);
            Assert.DoesNotContain("ApiClient.getUser(", javascript);
            Assert.DoesNotContain("/Sessions", javascript);

            var roomsIndex = html.IndexOf("id=\"wtRooms\"", System.StringComparison.Ordinal);
            var configIndex = html.IndexOf("id=\"wtConfigSection\"", System.StringComparison.Ordinal);
            var helpIndex = html.IndexOf("class=\"verticalSection wt-section wt-help\"", System.StringComparison.Ordinal);
            var settingsIndex = html.IndexOf("id=\"wtSettingsSection\"", System.StringComparison.Ordinal);

            Assert.True(roomsIndex >= 0);
            Assert.True(settingsIndex >= 0);
            Assert.True(configIndex > roomsIndex);
            Assert.True(helpIndex < settingsIndex);
            Assert.True(configIndex > helpIndex);
        }

        private static string ReadResource(Assembly assembly, string resourceName)
        {
            using var stream = assembly.GetManifestResourceStream(resourceName);
            Assert.NotNull(stream);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
