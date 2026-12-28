using System;
using System.Collections.Generic;
using System.Threading;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Emby.Plugins.WatchTogether
{
    /// <summary>
    /// Emby plugin entry class. Emby discovers it through automatic type discovery
    /// (IPlugin) and constructs it with dependency injection.
    /// </summary>
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages, IHasThumbImage
    {
        public static readonly Guid PluginId = Guid.Parse("0f8d1c2e-3b4a-4c5d-8e6f-7a8b9c0d1e2f");
        private const string ThumbImageResourceName = "Emby.Plugins.WatchTogether.Resources.watch-together-thumb.png";

        /// <summary>
        /// Plugin singleton used by API services and the entry point to reach
        /// shared components. Set in the constructor after DI instantiation.
        /// </summary>
        public static Plugin Instance { get; private set; }

        private GitHubTokenStore _githubTokenStore;
        private readonly IServerConfigurationManager _serverConfiguration;
        private readonly object _configurationLock = new object();

        /// <summary>
        /// Raised only after BasePlugin has accepted the persisted
        /// configuration. Subscribers receive an immutable normalized snapshot
        /// and do not depend on a BasePlugin configuration event.
        /// </summary>
        public event EventHandler<PluginConfigurationChangedEventArgs> ConfigurationChanged;

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer,
            IServerConfigurationManager serverConfiguration = null)
            : base(applicationPaths, xmlSerializer)
        {
            _serverConfiguration = serverConfiguration;
            Instance = this;
        }

        internal NotificationLanguageStore NotificationLanguages { get; set; }

        internal string GetNotificationLanguage(string userId)
        {
            try { return NotificationLanguages?.GetLanguage(userId) ?? "zh"; }
            catch { return "zh"; }
        }

        public RoomStore Store { get; internal set; }

        public RoomManager Rooms { get; internal set; }

        public RoomInvitationManager Invitations { get; internal set; }

        public SessionBridge Bridge { get; internal set; }

        public ICommandIssuer Issuer { get; internal set; }

        public RealtimeSyncCoordinator RealtimeSync { get; internal set; }

        public string ServerId { get; internal set; }

        public IServerApplicationHost ApplicationHost { get; internal set; }

        /// <summary>
        /// The token store is created only after Emby has assigned the plugin
        /// data directory. Keeping it separate from PluginConfiguration also
        /// prevents the token from being returned by the generic settings API.
        /// </summary>
        public GitHubTokenStore GitHubTokens
        {
            get
            {
                if (_githubTokenStore == null && !string.IsNullOrWhiteSpace(DataFolderPath))
                {
                    _githubTokenStore = new GitHubTokenStore(DataFolderPath);
                }

                return _githubTokenStore;
            }
        }

        public override void UpdateConfiguration(BasePluginConfiguration configuration)
        {
            var pluginConfiguration = configuration as PluginConfiguration;
            if (pluginConfiguration == null)
            {
                throw new ArgumentException("invalid Watch Together plugin configuration", nameof(configuration));
            }

            SyncEngineOptions options;
            lock (_configurationLock)
            {
                // Settings may have been read before an installation completed.
                // Pending update state belongs only to the installer.
                pluginConfiguration.PendingUpdateVersion = Configuration?.PendingUpdateVersion;
                base.UpdateConfiguration(pluginConfiguration);
                options = SyncEngineOptions.From(pluginConfiguration);
            }

            ConfigurationChanged?.Invoke(
                this,
                new PluginConfigurationChangedEventArgs(options));
        }

        internal void SavePendingUpdateVersion(string version)
        {
            lock (_configurationLock)
            {
                var configuration = Configuration;
                if (configuration == null)
                {
                    base.UpdateConfiguration(new PluginConfiguration { PendingUpdateVersion = version });
                }
                else
                {
                    configuration.PendingUpdateVersion = version;
                    SaveConfiguration();
                }
            }
        }

        /// <summary>
        /// Lazily resolves and caches the server id. Called at startup and
        /// retried by room creation / the sync engine until it succeeds.
        /// </summary>
        public string ResolveServerId()
        {
            if (!string.IsNullOrEmpty(ServerId))
            {
                return ServerId;
            }

            try
            {
                var info = ApplicationHost?
                    .GetPublicSystemInfo(CancellationToken.None)
                    .GetAwaiter().GetResult();
                if (!string.IsNullOrEmpty(info?.Id))
                {
                    ServerId = info.Id;
                }
            }
            catch
            {
                // Kept empty; callers retry lazily.
            }

            return ServerId;
        }

        public override string Name => "Watch Together";

        public override string Description =>
            "Two-person synchronized watching on the same Emby server (pause/play/seek sync).";

        public override Guid Id => PluginId;

        public ImageFormat ThumbImageFormat => ImageFormat.Png;

        public System.IO.Stream GetThumbImage()
        {
            var stream = typeof(Plugin).Assembly.GetManifestResourceStream(ThumbImageResourceName);
            if (stream == null)
            {
                throw new InvalidOperationException(
                    $"Embedded plugin thumbnail resource '{ThumbImageResourceName}' was not found.");
            }

            return stream;
        }

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    // Change the page key together with the controller key so
                    // Emby Web refreshes the embedded HTML cache as well.
                    Name = "WatchTogetherRoomsV48",
                    DisplayName = GetMenuDisplayName(),
                    EmbeddedResourcePath = "Emby.Plugins.WatchTogether.Configuration.watchtogether.html",
                    EnableInMainMenu = false,
                    EnableInUserMenu = true,
                    MenuSection = "server",
                    MenuIcon = "people",
                },
                new PluginPageInfo
                {
                    Name = "WatchTogetherInviteV48",
                    DisplayName = "Watch Together",
                    EmbeddedResourcePath = "Emby.Plugins.WatchTogether.Configuration.watchtogether.html",
                },
                new PluginPageInfo
                {
                    Name = "WatchTogetherSettingsV48",
                    DisplayName = "Watch Together",
                    EmbeddedResourcePath = "Emby.Plugins.WatchTogether.Configuration.watchtogether.html",
                },
                new PluginPageInfo
                {
                    Name = "WatchTogetherAdminV48",
                    DisplayName = "Watch Together",
                    EmbeddedResourcePath = "Emby.Plugins.WatchTogether.Configuration.watchtogether.html",
                },
                // Controller module for the page above. Emby serves embedded
                // resources by page Name, so the .js resource must be declared
                // as its own page entry (same convention as ChapterApi pages).
                new PluginPageInfo
                {
                    // Use a new controller name so Emby Web does not reuse a
                    // cached copy of the previous embedded module.
                    Name = "WatchTogetherNativeV48.js",
                    EmbeddedResourcePath = "Emby.Plugins.WatchTogether.Configuration.WatchTogether.js",
                },
            };
        }

        private string GetMenuDisplayName()
        {
            try
            {
                var culture = _serverConfiguration?.Configuration?.UICulture?.Trim();
                if (string.Equals(culture, "zh", StringComparison.OrdinalIgnoreCase) ||
                    (culture != null && culture.StartsWith("zh-", StringComparison.OrdinalIgnoreCase)))
                {
                    return "同映";
                }
            }
            catch
            {
                // A missing or unavailable server configuration must not prevent plugin loading.
            }

            return "Watch Together";
        }
    }
}
