using RePlays.Capture;
using System;
using Xunit;

namespace RePlays.Tests {
    // the measurement -> entry rule of the capability probe (the executor that measures needs the hardware)
    public class ProbeResultTests {
        private static ProbeMeasurement Run(long delivered = 3600, long dropped = 0, bool decodable = true, bool props = true, string error = null, bool ran = true, double seconds = 60) =>
            new("Hardware (NVENC)", "replay_buffer", "synthetic", 1080, 60, false, ran, seconds, delivered, dropped, decodable, props, error);

        [Fact]
        public void FullRateWithNoDropsIsVerifiedWithItsEvidence() {
            var e = ProbeResult.ToEntry(Run(), new DateTime(2026, 12, 15));
            Assert.Equal(CapabilityStatus.Verified, e.Status);
            Assert.Equal(60, e.Evidence.AchievedFps, 3);
            Assert.Null(e.Evidence.Error);
        }

        [Fact]
        public void SlowDroppingOrUnreadableRunsFailWithAReason() {
            Assert.Equal(CapabilityStatus.Failed, ProbeResult.ToEntry(Run(delivered: 2400), DateTime.UtcNow).Status);
            var dropped = ProbeResult.ToEntry(Run(delivered: 3600, dropped: 100), DateTime.UtcNow);
            Assert.Equal(CapabilityStatus.Failed, dropped.Status);
            Assert.Contains("dropped", dropped.Evidence.Error);
            Assert.Equal(CapabilityStatus.Failed, ProbeResult.ToEntry(Run(decodable: false), DateTime.UtcNow).Status);
            Assert.Equal(CapabilityStatus.Failed, ProbeResult.ToEntry(Run(props: false), DateTime.UtcNow).Status);
        }

        [Fact]
        public void ARunThatDeliveredNothingFailsAndOneThatNeverRanLeavesNoEntry() {
            var none = ProbeResult.ToEntry(Run(delivered: 0), DateTime.UtcNow);
            Assert.Equal(CapabilityStatus.Failed, none.Status);
            Assert.Equal("no frames were delivered", none.Evidence.Error);
            Assert.Null(ProbeResult.ToEntry(Run(ran: false), DateTime.UtcNow));
            Assert.Null(ProbeResult.ToEntry(Run(seconds: 0), DateTime.UtcNow));
            Assert.Null(ProbeResult.ToEntry(null, DateTime.UtcNow));
        }

        [Fact]
        public void AnEntryRecordedFromAProbeIsWhatTheGateReads() {
            var report = CapabilityReport.Empty("fp");
            report.Record(ProbeResult.ToEntry(Run(), DateTime.UtcNow));
            Assert.Equal(ExposureState.Verified, CapabilityGate.Evaluate(report, "Hardware (NVENC)", "replay_buffer", 1080, 60, false, 1440).State);
        }
    }
}