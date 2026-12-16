using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Capture {
    // how long the replay buffer can really hold. libobs bounds it by two things, max_time_sec and
    // max_size_mb, and whichever is hit first wins, so the duration alone is not the capacity
    public sealed record BufferCapacityInput(
        int DurationSec,
        int SizeMb,
        // null when the bitrate is not known before encoding (CQP, CRF, lossless)
        double? VideoKbps,
        double AudioKbps,
        // bytes per second measured on earlier saves of this session, when there are any
        double? ObservedBytesPerSec);

    public sealed record BufferCapacityResult(double CapacitySec, bool Uncertain, double? BytesPerSec, string Limit);

    public sealed record BufferSizing(int MaxTimeSec, int MaxSizeMb, double CapacitySec, bool Uncertain, bool PromisesLongestClip, IReadOnlyList<string> Warnings);

    public static class BufferCapacity {
        // the container and the muxer add to the encoded bitrate. A guess, not a measurement: the
        // saves of a session replace it with the observed rate as soon as there is one
        public const double ContainerOverhead = 1.05;
        // headroom when the size is computed for the user
        public const double SizeHeadroom = 1.25;
        public const int MinSizeMb = 100;
        // share of the free RAM above which the user is warned (D4)
        public const double RamWarnFraction = 0.25;

        public static BufferCapacityResult Estimate(BufferCapacityInput input) {
            double duration = Math.Max(0, input.DurationSec);
            double? bytesPerSec = null;
            if (input.ObservedBytesPerSec is > 0) bytesPerSec = input.ObservedBytesPerSec;
            else if (input.VideoKbps is > 0) bytesPerSec = (input.VideoKbps.Value + Math.Max(0, input.AudioKbps)) * 1000 / 8 * ContainerOverhead;

            if (bytesPerSec == null) {
                // nothing to divide the size by: only the duration is known, and it is an upper
                // bound that cannot be promised
                return new BufferCapacityResult(duration, true, null, "unknown");
            }
            double bySize = input.SizeMb * 1048576.0 / bytesPerSec.Value;
            return bySize < duration
                ? new BufferCapacityResult(bySize, false, bytesPerSec, "size")
                : new BufferCapacityResult(duration, false, bytesPerSec, "duration");
        }

        // the size that holds seconds at the given rate, with headroom
        public static int RequiredSizeMb(double seconds, double bytesPerSec) {
            return (int)Math.Max(MinSizeMb, Math.Ceiling(seconds * bytesPerSec * SizeHeadroom / 1048576.0));
        }

        // what the output is created with, given the longest clip any shortcut asks for.
        // autoSize grows max_size_mb until the buffer holds that long; with a fixed size the
        // capacity is reported as it is and the warnings say which shortcuts cannot be met
        public static BufferSizing Plan(int bufferDurationSec, int longestClipSec, int configuredSizeMb, bool autoSize, double? videoKbps, double audioKbps, double? observedBytesPerSec, IEnumerable<int> clipSeconds = null) {
            var warnings = new List<string>();
            int maxTime = Math.Max(bufferDurationSec, longestClipSec);
            int sizeMb = configuredSizeMb;

            var probe = new BufferCapacityInput(maxTime, sizeMb, videoKbps, audioKbps, observedBytesPerSec);
            var capacity = Estimate(probe);

            if (autoSize && capacity.BytesPerSec != null) {
                int needed = RequiredSizeMb(maxTime, capacity.BytesPerSec.Value);
                sizeMb = needed;
                capacity = Estimate(probe with { SizeMb = sizeMb });
            }

            bool promises = !capacity.Uncertain && capacity.CapacitySec + 0.5 >= longestClipSec;
            if (capacity.Uncertain) {
                warnings.Add("capacity_uncertain");
            }
            if (capacity.Limit == "size" && capacity.CapacitySec + 0.5 < longestClipSec) {
                warnings.Add("size_limits_buffer");
            }
            foreach (int s in (clipSeconds ?? []).Distinct().OrderBy(x => x)) {
                if (capacity.CapacitySec + 0.5 < s) warnings.Add("clip_" + s + "_exceeds_capacity");
            }
            return new BufferSizing(maxTime, sizeMb, capacity.CapacitySec, capacity.Uncertain, promises, warnings);
        }

        // true when the size asked for passes the fraction of the free RAM. The replay buffer lives in
        // memory, so a size larger than what is free ends in swapping or a failed allocation
        public static bool ExceedsRamBudget(long sizeMb, long freeRamMb) {
            return freeRamMb > 0 && sizeMb > freeRamMb * RamWarnFraction;
        }
    }
}