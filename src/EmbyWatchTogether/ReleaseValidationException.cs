using System;

namespace Emby.Plugins.WatchTogether
{
    public sealed class ReleaseValidationException : Exception
    {
        public ReleaseValidationException(string userMessage)
            : base(userMessage)
        {
            UserMessage = userMessage;
        }

        public ReleaseValidationException(string userMessage, Exception innerException)
            : base(userMessage, innerException)
        {
            UserMessage = userMessage;
        }

        public string UserMessage { get; }
    }
}
