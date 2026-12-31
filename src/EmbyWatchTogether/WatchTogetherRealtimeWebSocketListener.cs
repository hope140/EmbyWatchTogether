using System.Threading.Tasks;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Logging;

namespace Emby.Plugins.WatchTogether
{
    /// <summary>
    /// Emby auto-discovered WebSocket listener for Watch Together V2 real-time
    /// sync messages. Emby constructs IWebSocketListener instances before
    /// IServerEntryPoint.Run(), so this listener delegates lazily to
    /// Plugin.Instance?.RealtimeSync once startup completes.
    /// </summary>
    public sealed class WatchTogetherRealtimeWebSocketListener : IWebSocketListener
    {
        private readonly ILogger _logger;

        public WatchTogetherRealtimeWebSocketListener(ILogManager logManager = null)
        {
            _logger = logManager?.GetLogger("WatchTogether.RealtimeWebSocket");
            _logger?.Info("WatchTogether realtime WebSocket listener registered (v{0}).", RealtimeSyncProtocol.Version);
        }

        public Task ProcessMessage(WebSocketMessageInfo message)
        {
            var coordinator = Plugin.Instance?.RealtimeSync;
            if (coordinator == null)
            {
                return Task.CompletedTask;
            }

            return coordinator.ProcessMessageAsync(message);
        }
    }
}
