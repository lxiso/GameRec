using RePlays.Capture;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class BufferCapacityTests {
        [Fact]
        public void SizeLimitsTheBufferBelowItsDuration() {
            // 50 Mbps video + 320 kbps audio is about 6.5 MB/s: 500 MB holds about 75 s, not 120
            var r = BufferCapacity.Estimate(new BufferCapacityInput(120, 500, 50_000, 320, null));
            Assert.Equal("size", r.Limit);
            Assert.InRange(r.CapacitySec, 60, 90);
            Assert.False(r.Uncertain);
        }

        [Fact]
        public void DurationLimitsWhenTheSizeIsAmple() {
            var r = BufferCapacity.Estimate(new BufferCapacityInput(30, 2000, 20_000, 320, null));
            Assert.Equal("duration", r.Limit);
            Assert.Equal(30, r.CapacitySec);
        }

        [Fact]
        public void UnknownRateIsUncertainUntilSomethingIsObserved() {
            var unknown = BufferCapacity.Estimate(new BufferCapacityInput(60, 500, null, 320, null));
            Assert.True(unknown.Uncertain);
            Assert.Equal("unknown", unknown.Limit);

            var observed = BufferCapacity.Estimate(new BufferCapacityInput(60, 500, null, 320, 10_000_000));
            Assert.False(observed.Uncertain);
            Assert.Equal("size", observed.Limit);
            Assert.InRange(observed.CapacitySec, 50, 53);
        }

        [Fact]
        public void BufferTakesTheLongestShortcut() {
            var plan = BufferCapacity.Plan(30, 120, 4000, false, 20_000, 320, null, [15, 60, 120]);
            Assert.Equal(120, plan.MaxTimeSec);
            Assert.True(plan.PromisesLongestClip);
            Assert.Empty(plan.Warnings);
        }

        [Fact]
        public void FixedSizeThatCannotHoldTheLongestClipWarnsAndDoesNotPromise() {
            var plan = BufferCapacity.Plan(30, 120, 500, false, 50_000, 320, null, [30, 120]);
            Assert.False(plan.PromisesLongestClip);
            Assert.Contains("size_limits_buffer", plan.Warnings);
            Assert.Contains("clip_120_exceeds_capacity", plan.Warnings);
            Assert.DoesNotContain("clip_30_exceeds_capacity", plan.Warnings);
            Assert.Equal(500, plan.MaxSizeMb);
        }

        [Fact]
        public void AutoSizeGrowsTheSizeToHoldTheLongestClip() {
            var plan = BufferCapacity.Plan(30, 120, 500, true, 50_000, 320, null, [120]);
            Assert.True(plan.PromisesLongestClip);
            Assert.True(plan.MaxSizeMb > 500);
            // size is rate * duration with the headroom, nothing more
            double bytesPerSec = (50_000 + 320) * 1000 / 8 * BufferCapacity.ContainerOverhead;
            Assert.Equal(BufferCapacity.RequiredSizeMb(120, bytesPerSec), plan.MaxSizeMb);
        }

        [Fact]
        public void UncertainRateNeverPromises() {
            var plan = BufferCapacity.Plan(30, 60, 500, true, null, 320, null, [60]);
            Assert.True(plan.Uncertain);
            Assert.False(plan.PromisesLongestClip);
            Assert.Contains("capacity_uncertain", plan.Warnings);
        }

        [Fact]
        public void RamBudgetWarnsOverAQuarterOfWhatIsFree() {
            Assert.False(BufferCapacity.ExceedsRamBudget(1000, 8000));
            Assert.True(BufferCapacity.ExceedsRamBudget(3000, 8000));
            // unreadable free memory never warns
            Assert.False(BufferCapacity.ExceedsRamBudget(3000, 0));
        }
    }
}
