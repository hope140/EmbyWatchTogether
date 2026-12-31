using System;

namespace Emby.Plugins.WatchTogether.Tests
{
    // Constructing a real plugin updates the host singleton. Only use this
    // scope inside the serialized "Plugin singleton" collection.
    internal sealed class PluginInstanceScope : IDisposable
    {
        private readonly Plugin _previous = Plugin.Instance;

        public void Dispose() =>
            typeof(Plugin).GetProperty(nameof(Plugin.Instance)).SetValue(null, _previous);
    }
}
