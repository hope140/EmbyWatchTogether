using System;
using System.Collections.Generic;
using System.Reflection;
using Xunit;

namespace Emby.Plugins.WatchTogether.Tests
{
    public class CapabilityProbeTests
    {
        [Fact]
        public void Probe_NoFlagAndNoCommands_IsNotRemotelyControllable()
        {
            var report = CapabilityProbe.Probe(false, null, null);

            Assert.False(report.SupportsRemoteControl);
            Assert.False(report.CanControlPlayback);
            Assert.False(report.CanDisplayMessage);
        }

        [Fact]
        public void Probe_NoRemoteControlAndNoValidCommands_ReusesSharedNoneReport()
        {
            var empty = CapabilityProbe.Probe(false, null, null);
            var whitespace = CapabilityProbe.Probe(false, new[] { "", "   ", null }, Array.Empty<string>());
            var nullSession = CapabilityProbe.Probe(session: null);

            Assert.Same(empty, whitespace);
            Assert.Same(empty, nullSession);
            Assert.False(empty.SupportsRemoteControl);
            Assert.Empty(empty.SupportedCommands);
            Assert.False(empty.CanPlayItem);
            Assert.False(empty.CanControlPlayback);
        }

        [Fact]
        public void Probe_RemoteControlFlagWithoutCommands_PreservesRemoteControlWithoutSharingNone()
        {
            var none = CapabilityProbe.Probe(false, null, null);
            var flagOnly = CapabilityProbe.Probe(true, new[] { " ", "" }, Array.Empty<string>());

            Assert.NotSame(none, flagOnly);
            Assert.True(flagOnly.SupportsRemoteControl);
            Assert.Empty(flagOnly.SupportedCommands);
            Assert.True(flagOnly.CanPlayItem);
            Assert.False(flagOnly.CanControlPlayback);
        }

        [Fact]
        public void PublicConstructor_DefensivelyCopiesAndDeduplicatesCommandsCaseInsensitively()
        {
            var mutable = new List<string> { "Pause", "pause", "Seek" };
            var report = new SessionCapabilityReport(true, mutable);
            mutable.Add("Unpause");

            Assert.Equal(2, report.SupportedCommands.Count);
            Assert.True(report.CanPause);
            Assert.True(report.CanSeek);
            Assert.False(report.CanUnpause);
            Assert.False(report.CanControlPlayback);
        }

        [Fact]
        public void RoomRuntime_CopySnapshot_ReusesImmutableCapabilitiesAndFreezesScalars()
        {
            var capabilities = CapabilityProbe.Probe(false, new[] { " pause ", "SEEK" }, new[] { "unpause", "DisplayMessage" });
            var observedAt = DateTimeOffset.UtcNow.AddSeconds(-3);
            var source = new SessionSnapshot(
                "s1", "u1", "42", "ms1", 15_000_000, 120_000_000,
                isPaused: true, playbackRate: 1.0, stopped: false, supportsRemoteControl: true,
                capabilities: capabilities, lastActivityDateUtc: observedAt);

            var copyMethod = typeof(RoomRuntime).GetMethod("CopySnapshot", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(copyMethod);
            var copied = (SessionSnapshot)copyMethod.Invoke(null, new object[] { source });

            Assert.NotNull(copied);
            Assert.NotSame(source, copied);
            Assert.Same(source.Capabilities, copied.Capabilities);
            Assert.Equal(source.SessionId, copied.SessionId);
            Assert.Equal(source.UserId, copied.UserId);
            Assert.Equal(source.ItemId, copied.ItemId);
            Assert.Equal(source.PositionTicks, copied.PositionTicks);
            Assert.Equal(source.IsPaused, copied.IsPaused);
            Assert.Equal(source.Stopped, copied.Stopped);
            Assert.Equal(source.LastActivityDateUtc, copied.LastActivityDateUtc);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Probe_NonEmptyCommandList_EnablesRemoteControl(bool flag)
        {
            var report = CapabilityProbe.Probe(flag, new[] { "Pause", "Unpause", "Seek" }, null);

            Assert.True(report.SupportsRemoteControl);
            Assert.True(report.CanControlPlayback);
        }

        [Fact]
        public void Probe_FullCommandSet_SupportsPauseUnpauseSeekStopAndMessage()
        {
            var report = CapabilityProbe.Probe(
                true,
                new[] { "Pause", "Unpause", "PlayPause", "Seek", "Stop", "DisplayMessage" },
                null);

            Assert.True(report.CanPause);
            Assert.True(report.CanUnpause);
            Assert.True(report.CanPlayPause);
            Assert.True(report.CanSeek);
            Assert.True(report.CanStop);
            Assert.True(report.CanDisplayMessage);
            Assert.True(report.CanControlPlayback);
        }

        [Fact]
        public void Probe_PlayItemUsesExistingRemoteControlEvidence()
        {
            Assert.True(CapabilityProbe.Probe(true, new[] { RemoteCommands.PlayItem }, null).CanPlayItem);
            Assert.True(CapabilityProbe.Probe(false, new[] { RemoteCommands.PlayItem }, null).CanPlayItem);
            Assert.True(CapabilityProbe.Probe(true, new[] { RemoteCommands.Pause }, null).CanPlayItem);
            Assert.True(CapabilityProbe.Probe(false, new[] { RemoteCommands.Pause }, null).CanPlayItem);
            Assert.False(CapabilityProbe.Probe(false, null, null).CanPlayItem);
        }

        [Fact]
        public void Probe_MissingSeek_FailsPlaybackGate()
        {
            var report = CapabilityProbe.Probe(true, new[] { "Pause", "Unpause" }, null);

            Assert.True(report.CanPause);
            Assert.True(report.CanUnpause);
            Assert.False(report.CanSeek);
            Assert.False(report.CanControlPlayback);
        }

        [Fact]
        public void Probe_MissingPause_FailsPlaybackGate()
        {
            var report = CapabilityProbe.Probe(true, new[] { "Unpause", "Seek" }, null);

            Assert.False(report.CanControlPlayback);
        }

        [Fact]
        public void Probe_CommandNames_AreCaseInsensitive()
        {
            var report = CapabilityProbe.Probe(true, new[] { "pause", "UNPAUSE", "seek" }, null);

            Assert.True(report.CanPause);
            Assert.True(report.CanUnpause);
            Assert.True(report.CanSeek);
            Assert.True(report.CanControlPlayback);
        }

        [Fact]
        public void Probe_MergesSessionAndCapabilityCommandLists()
        {
            var report = CapabilityProbe.Probe(
                true,
                new[] { "Pause", "Unpause" },
                new[] { "Seek", "DisplayMessage" });

            Assert.True(report.CanPause);
            Assert.True(report.CanUnpause);
            Assert.True(report.CanSeek);
            Assert.True(report.CanDisplayMessage);
            Assert.True(report.CanControlPlayback);
        }

        [Fact]
        public void Probe_IgnoresWhitespaceEntries()
        {
            var report = CapabilityProbe.Probe(true, new[] { " ", "Pause" }, null);

            Assert.True(report.CanPause);
            Assert.Single(report.SupportedCommands);
        }

        [Fact]
        public void Probe_NullSession_ReportsNotControllable()
        {
            var report = CapabilityProbe.Probe(session: null);

            Assert.False(report.SupportsRemoteControl);
            Assert.False(report.CanControlPlayback);
        }
    }
}
