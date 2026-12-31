namespace Emby.Plugins.WatchTogether
{
    public static class RealtimeSyncProtocol
    {
        public const int Version = 2;
        public const string Prefix = "WatchTogetherV2";
        public const string ModeRealtime = "realtime";
        public const int MaxPayloadChars = 8192;
    }

    // The authenticated socket supplies the user. A payload never grants room membership.
    public sealed class SyncInput
    {
        public int Version { get; set; }
        public string DeviceId { get; set; }
        public string SessionId { get; set; }
        public string RoomId { get; set; }
        public string InviteId { get; set; }
        public string Epoch { get; set; }
        public long Seq { get; set; }
        public long BaseRev { get; set; }
        public long MediaRev { get; set; }
        public long ReceivedRev { get; set; }
        public long AppliedRev { get; set; }
        public string PlaybackId { get; set; }
        public string PlaySessionId { get; set; }
        public string ItemId { get; set; }
        public string MediaSourceId { get; set; }
        public string Phase { get; set; }
        public string Action { get; set; }
        public string Reason { get; set; }
        public long? PositionMs { get; set; }
        public bool Paused { get; set; }
        public bool Buffering { get; set; }
        public double BaseRate { get; set; } = 1;
        public bool CanSetRate { get; set; }
        public long? ClientSendMs { get; set; }
        public long SampleAgeMs { get; set; }
    }

    // Internal join keys for the admin preview. Never serialize this object.
    internal sealed class RealtimeCardSample
    {
        public string ItemId, MediaSourceId, DeviceId, SessionId;
        public bool PrimaryPaused, OtherPaused;
        public long PositionMs;
        public int ValidForMs;
    }

    public sealed class RealtimeSummary
    {
        public long Rev { get; set; }
        public long MediaRev { get; set; }
        public long PositionMs { get; set; }
        public string Intent { get; set; }
        public string Hold { get; set; }
        public double BaseRate { get; set; }
        public RealtimeObservation[] Members { get; set; }
    }

    public sealed class RealtimeObservation
    {
        public bool Primary { get; set; }
        public long ReceivedRev { get; set; }
        public long AppliedRev { get; set; }
        public string Phase { get; set; }
        public bool Buffering { get; set; }
        public long SampleAgeMs { get; set; }
        public long? DriftMs { get; set; }
    }

    public sealed class SyncOrigin
    {
        public string Member { get; set; }
        public long Seq { get; set; }
    }

    // Flat DTOs also work with the serializer used by the Emby host.
    public sealed class SyncOutput
    {
        public int Version { get; set; } = RealtimeSyncProtocol.Version;
        public string RoomId { get; set; }
        public string InviteId { get; set; }
        public string Epoch { get; set; }
        public string Mode { get; set; }
        public bool IsPrimary { get; set; }
        public string Reason { get; set; }
        public bool Pause { get; set; }
        public long Rev { get; set; }
        public long MediaRev { get; set; }
        public string ItemId { get; set; }
        public string MediaSourceId { get; set; }
        public long AnchorMs { get; set; }
        public long AnchorServerMs { get; set; }
        public string Intent { get; set; }
        public double BaseRate { get; set; }
        public string Hold { get; set; }
        public SyncOrigin Origin { get; set; }
        public long AcceptedSeq { get; set; }
        public long EchoReportSeq { get; set; }
        public long ServerReceiveMs { get; set; }
        public long ServerSendMs { get; set; }
    }
}
