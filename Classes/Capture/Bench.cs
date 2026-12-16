using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RePlays.Capture {
    // §9.3, the thresholds an approved backend has to meet. They are proposals of the design
    // document that the user decides on, and are kept in one place so they can be changed
    public sealed record BenchCriteria(
        // no gap between packets longer than this many frames
        double MaxGapFrames,
        double MaxAvOffsetSec,
        int FrameCountTolerance,
        double MaxSaveP95Sec,
        // peak private memory over the configured buffer size
        double MaxRamOverBuffer,
        // bytes per minute in steady state over the bitrate, for a backend that always writes
        double MaxDiskWriteOverBitrate) {
        public static readonly BenchCriteria Proposed = new(1.5, 0.100, 1, 3.0, 1.15, 1.2);
    }

    public sealed record ContinuityReport(
        int Frames,
        double ExpectedFrames,
        double MaxGapSec,
        int GapsOverThreshold,
        bool PtsMonotonic,
        double? AvOffsetSec,
        bool Passed,
        IReadOnlyList<string> Failures);

    public static class ContinuityAnalyzer {
        // video packets of a saved file against the frame rate and the time it should cover. The
        // gap of a timestamp is the distance to the next one: a drop shows as a long gap, a
        // duplicated or reordered timestamp as a non monotonic list
        public static ContinuityReport Analyze(IReadOnlyList<PacketInfo> packets, double fps, double coveredSec, double? avOffsetSec, BenchCriteria criteria = null) {
            criteria ??= BenchCriteria.Proposed;
            var failures = new List<string>();
            var pts = packets.Select(p => p.Pts).OrderBy(x => x).ToList();
            double threshold = criteria.MaxGapFrames / fps;
            double maxGap = 0;
            int over = 0;
            for (int i = 1; i < pts.Count; i++) {
                double gap = pts[i] - pts[i - 1];
                maxGap = Math.Max(maxGap, gap);
                if (gap > threshold + 1e-6) over++;
            }
            bool monotonic = true;
            for (int i = 1; i < pts.Count; i++) {
                if (pts[i] <= pts[i - 1]) { monotonic = false; break; }
            }
            double expected = fps * coveredSec;

            if (over > 0) failures.Add($"{over} gap(s) longer than {criteria.MaxGapFrames} frames (max {maxGap:0.000}s)");
            if (!monotonic) failures.Add("timestamps are not strictly increasing");
            if (Math.Abs(pts.Count - expected) > criteria.FrameCountTolerance) failures.Add($"{pts.Count} frames, expected {expected:0.#} +-{criteria.FrameCountTolerance}");
            if (avOffsetSec != null && Math.Abs(avOffsetSec.Value) > criteria.MaxAvOffsetSec) failures.Add($"audio/video offset {avOffsetSec:0.000}s");
            return new ContinuityReport(pts.Count, expected, maxGap, over, monotonic, avOffsetSec, failures.Count == 0, failures);
        }
    }

    public sealed record LatencyStats(int Count, double P50, double P95, double Max);

    public static class Stats {
        public static LatencyStats Latency(IEnumerable<double> samples) {
            var s = samples.OrderBy(x => x).ToList();
            if (s.Count == 0) return new LatencyStats(0, 0, 0, 0);
            return new LatencyStats(s.Count, Percentile(s, 0.50), Percentile(s, 0.95), s[^1]);
        }

        // nearest rank
        public static double Percentile(IReadOnlyList<double> sorted, double p) {
            if (sorted.Count == 0) return 0;
            int rank = (int)Math.Ceiling(p * sorted.Count);
            return sorted[Math.Clamp(rank - 1, 0, sorted.Count - 1)];
        }

        // least squares slope, to see a leak (bytes per second) over a long run
        public static double Slope(IReadOnlyList<(double X, double Y)> points) {
            if (points.Count < 2) return 0;
            double mx = points.Average(p => p.X), my = points.Average(p => p.Y);
            double num = points.Sum(p => (p.X - mx) * (p.Y - my));
            double den = points.Sum(p => (p.X - mx) * (p.X - mx));
            return den == 0 ? 0 : num / den;
        }
    }

    public sealed record BenchRun(
        string Backend,
        int BufferSec,
        double Fps,
        double BitrateKbps,
        LatencyStats SaveLatency,
        ContinuityReport Continuity,
        double? PeakPrivateBytes,
        double? BytesWrittenPerMinute,
        double? FootprintBytes,
        bool Measured,
        string Note) {
        // the private memory of the process before the buffer filled: what the process costs by itself, which the
        // buffer is not to be charged with
        public double? BaselinePrivateBytes { get; init; }
    }

    public static class BenchVerdict {
        public static IReadOnlyList<string> Evaluate(BenchRun run, int bufferSizeMb, BenchCriteria criteria = null) {
            criteria ??= BenchCriteria.Proposed;
            var failures = new List<string>();
            if (!run.Measured) return ["not measured: " + run.Note];
            if (run.Continuity != null && !run.Continuity.Passed) failures.AddRange(run.Continuity.Failures.Select(f => "continuity: " + f));
            if (run.SaveLatency.Count > 0 && run.SaveLatency.P95 > criteria.MaxSaveP95Sec) failures.Add($"save p95 {run.SaveLatency.P95:0.00}s > {criteria.MaxSaveP95Sec}s");
            if (run.PeakPrivateBytes != null && run.PeakPrivateBytes - (run.BaselinePrivateBytes ?? 0) > bufferSizeMb * 1048576.0 * criteria.MaxRamOverBuffer) failures.Add("peak memory above the buffer size plus the allowed margin");
            if (run.BytesWrittenPerMinute != null && run.BitrateKbps > 0) {
                double bitrateBytesPerMin = run.BitrateKbps * 1000 / 8 * 60;
                if (run.BytesWrittenPerMinute > bitrateBytesPerMin * criteria.MaxDiskWriteOverBitrate) failures.Add("steady state writes above the bitrate with the allowed margin");
            }
            return failures;
        }

        public static string ToCsv(IEnumerable<BenchRun> runs) {
            var sb = new StringBuilder("backend,bufferSec,fps,bitrateKbps,saves,saveP50,saveP95,saveMax,frames,maxGapSec,continuity,peakPrivateBytes,bytesPerMinute,footprintBytes,measured,note\n");
            string F(double? v) => v?.ToString("0.###", CultureInfo.InvariantCulture) ?? "";
            foreach (var r in runs) {
                sb.Append(string.Join(',', r.Backend, r.BufferSec, F(r.Fps), F(r.BitrateKbps), r.SaveLatency.Count, F(r.SaveLatency.P50), F(r.SaveLatency.P95), F(r.SaveLatency.Max),
                    r.Continuity?.Frames, F(r.Continuity?.MaxGapSec), r.Continuity == null ? "" : r.Continuity.Passed ? "pass" : "fail",
                    F(r.PeakPrivateBytes), F(r.BytesWrittenPerMinute), F(r.FootprintBytes), r.Measured, "\"" + (r.Note ?? "").Replace("\"", "'") + "\""));
                sb.Append('\n');
            }
            return sb.ToString();
        }
    }

    // §9.4. The profile can only select the backend when both were measured and approved; until a
    // change flips this constant (with the reports attached) a profile that asks for disk gets ram
    public static class ReplayBackendGate {
        public const bool SelectionEnabled = false;
    }
}