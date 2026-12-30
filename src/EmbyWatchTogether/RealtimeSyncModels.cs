using System;

namespace Emby.Plugins.WatchTogether
{
    public static class RealtimeSyncProtocol
    {
        public const int Version = 1;
        public const int MaxPayloadChars = 8192;
        public const int DefaultHeartbeatIntervalMs = 2500;
        public const int DefaultLeaseTimeoutMs = 15000;
        public const int MaxBufferWaitSeconds = 20;
        public const int StartupAckWindowSeconds = 25;

        public const string HelloMessageType = "WatchTogetherSyncHello";
        public const string WelcomeMessageType = "WatchTogetherSyncWelcome";
        public const string PingMessageType = "WatchTogetherSyncPing";
        public const string PongMessageType = "WatchTogetherSyncPong";
        public const string EventMessageType = "WatchTogetherSyncEvent";
        public const string BufferMessageType = "WatchTogetherSyncBuffer";
        public const string SwitchItemMessageType = "WatchTogetherSyncSwitchItem";
        public const string StateMessageType = "WatchTogetherSyncState";
        public const string AckMessageType = "WatchTogetherSyncAck";
        public const string LeaveMessageType = "WatchTogetherSyncLeave";
        public const string FallbackMessageType = "WatchTogetherSyncFallback";

        public const string ModeWaiting = "waiting";
        public const string ModeRealtime = "realtime";
        public const string ModeFallback = "fallback";
    }

    public sealed class RealtimeSyncHelloPayload
    {
        public int ProtocolVersion { get; set; }
        public string DeviceId { get; set; }
        public string SessionId { get; set; }
        public string ClientTag { get; set; }
        public string ItemId { get; set; }
        public string MediaSourceId { get; set; }
        public string PlaySessionId { get; set; }
        public long PositionMs { get; set; }
        public bool IsPaused { get; set; }
        public double? PlaybackRate { get; set; }
        public bool StartupPending { get; set; }
        public string[] Capabilities { get; set; }
        public long ClientSentUtcMs { get; set; }
    }

    public sealed class RealtimeSyncPingPayload
    {
        public int ProtocolVersion { get; set; }
        public long Seq { get; set; }
        public long ClientSentUtcMs { get; set; }
        public string ItemId { get; set; }
        public long? PositionMs { get; set; }
        public bool? IsPaused { get; set; }
        public double? PlaybackRate { get; set; }
        public bool? StartupPending { get; set; }
    }

    public sealed class RealtimeSyncEventPayload
    {
        public int ProtocolVersion { get; set; }
        public string EventId { get; set; }
        public long BaseRevision { get; set; }
        public string Action { get; set; }
        public string ItemId { get; set; }
        public long PositionMs { get; set; }
        public bool IsPaused { get; set; }
        public double? PlaybackRate { get; set; }
        public long ClientSentUtcMs { get; set; }
    }

    public sealed class RealtimeSyncAckPayload
    {
        public int ProtocolVersion { get; set; }
        public string EventId { get; set; }
        public long Revision { get; set; }
        public bool Applied { get; set; }
        public long ActualPositionMs { get; set; }
        public bool ActualPaused { get; set; }
        public string Error { get; set; }
        public long ClientSentUtcMs { get; set; }
    }

    public sealed class RealtimeSyncLeavePayload
    {
        public int ProtocolVersion { get; set; }
        public string Reason { get; set; }
        public long ClientSentUtcMs { get; set; }
    }

    public sealed class RealtimeSyncBufferPayload
    {
        public int ProtocolVersion { get; set; }
        public string State { get; set; }
        public string ItemId { get; set; }
        public long PositionMs { get; set; }
        public long ClientSentUtcMs { get; set; }
    }

    public sealed class RealtimeSyncSwitchItemPayload
    {
        public int ProtocolVersion { get; set; }
        public string EventId { get; set; }
        public string ItemId { get; set; }
        public string MediaSourceId { get; set; }
        public long StartPositionMs { get; set; }
        public bool IsPaused { get; set; }
        public long ClientSentUtcMs { get; set; }
    }

    public sealed class RealtimeSyncSwitchItemEventData
    {
        public int ProtocolVersion { get; set; } = RealtimeSyncProtocol.Version;
        public string RoomId { get; set; }
        public string EventId { get; set; }
        public string ActorUserId { get; set; }
        public string ItemId { get; set; }
        public string MediaSourceId { get; set; }
        public long StartPositionMs { get; set; }
        public bool IsPaused { get; set; }
        public long ServerUtcMs { get; set; }
    }

    public sealed class RealtimeSyncStateData
    {
        public int ProtocolVersion { get; set; } = RealtimeSyncProtocol.Version;
        public string RoomId { get; set; }
        public string Mode { get; set; } = RealtimeSyncProtocol.ModeRealtime;
        public long Revision { get; set; }
        public string EventId { get; set; }
        public string Action { get; set; }
        public string ActorUserId { get; set; }
        public string ItemId { get; set; }
        public long PositionMs { get; set; }
        public bool IsPaused { get; set; }
        public double PlaybackRate { get; set; } = 1.0;
        public bool WaitingForBuffer { get; set; }
        public string[] BufferingUserIds { get; set; }
        public long ServerUtcMs { get; set; }
    }

    public sealed class RealtimeSyncWelcomeData
    {
        public int ProtocolVersion { get; set; } = RealtimeSyncProtocol.Version;
        public bool Accepted { get; set; }
        public string Reason { get; set; }
        public string Mode { get; set; }
        public string RoomId { get; set; }
        public string UserId { get; set; }
        public string DeviceId { get; set; }
        public string MatchedSessionId { get; set; }
        public bool IsPrimary { get; set; }
        public bool PeerConnected { get; set; }
        public string PeerItemId { get; set; }
        public int HeartbeatIntervalMs { get; set; } = RealtimeSyncProtocol.DefaultHeartbeatIntervalMs;
        public int LeaseTimeoutMs { get; set; } = RealtimeSyncProtocol.DefaultLeaseTimeoutMs;
        public RealtimeSyncStateData State { get; set; }
        public long ServerUtcMs { get; set; }
    }

    public sealed class RealtimeSyncPongData
    {
        public int ProtocolVersion { get; set; } = RealtimeSyncProtocol.Version;
        public long Seq { get; set; }
        public long ClientSentUtcMs { get; set; }
        public bool RequiresHello { get; set; }
        public bool IsPrimary { get; set; }
        public long ServerReceivedUtcMs { get; set; }
        public long ServerSentUtcMs { get; set; }
        public string Mode { get; set; }
        public string RoomId { get; set; }
        public bool PeerConnected { get; set; }
        public string PeerItemId { get; set; }
        public RealtimeSyncStateData State { get; set; }
    }

    public sealed class RealtimeSyncServerAckData
    {
        public int ProtocolVersion { get; set; } = RealtimeSyncProtocol.Version;
        public string EventId { get; set; }
        public bool Accepted { get; set; }
        public string Reason { get; set; }
        public long Revision { get; set; }
        public long ServerUtcMs { get; set; }
    }

    public sealed class RealtimeSyncFallbackData
    {
        public int ProtocolVersion { get; set; } = RealtimeSyncProtocol.Version;
        public string RoomId { get; set; }
        public long Revision { get; set; }
        public string Reason { get; set; }
        public bool ResetPlaybackRate { get; set; } = true;
        public long ServerUtcMs { get; set; }
    }
}
