using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RePlays.Capture {
    // a press of a clip shortcut. Seconds <= 0 asks for the whole buffer. At is the moment of the
    // press, Game the game that was on at that moment (the clip goes to its folder)
    public sealed record ClipRequest(string Id, string ShortcutId, double Seconds, DateTime At, string Game) {
        public bool IsFull => Seconds <= 0;
    }

    public sealed record TrimPlan(
        bool Valid,
        string InvalidReason,
        // the saved file already is the clip: nothing to cut
        bool SkipTrim,
        double Start,
        double Length,
        bool Shortened,
        string Reason,
        double RequestedSeconds);

    // where, inside the saved file, the clip of a shortcut lies. All times are seconds
    public static class ClipTrimPlanner {
        public const double ToleranceSec = 1.0;
        // the duration of the published clip must be this close to the planned one
        public const double AcceptanceSec = 0.5;

        // requested: the seconds of the shortcut. atR / saveR: the press and the save request on the
        // recording's clock. fileLength: the duration measured on the saved file
        public static TrimPlan Plan(double requested, double atR, double saveR, double fileLength, double tolerance = ToleranceSec) {
            if (fileLength <= 0) return Invalid("empty_file", requested);
            if (requested <= 0) return new TrimPlan(true, null, true, 0, fileLength, false, null, requested);

            // the save happens a little after the press and the buffer keeps recording meanwhile, so
            // the end of the file is delta seconds past the moment of the press
            double delta = Math.Max(0, saveR - atR);
            double end = fileLength - delta;
            if (end < 0.5) return Invalid("moment_not_in_file", requested);

            double start = end - requested;
            if (start <= tolerance) {
                // the buffer holds what was asked for, or less
                bool shortened = start < -tolerance;
                bool whole = delta <= tolerance;
                return new TrimPlan(true, null, whole, 0, whole ? fileLength : end, shortened, shortened ? "buffer_short" : null, requested);
            }
            return new TrimPlan(true, null, false, start, requested, false, null, requested);
        }

        private static TrimPlan Invalid(string reason, double requested) => new(false, reason, false, 0, 0, false, null, requested);
    }

    public sealed record PacketInfo(double Pts, double Duration, bool Key);

    public sealed record MediaProbe(
        bool Ok,
        double FormatDuration,
        bool HasVideo,
        bool HasAudio,
        string VideoCodec,
        string PixFmt,
        // the presented span of the video packets: from the first pts to the end of the last
        double? VideoStart,
        double? VideoEnd,
        string Error) {
        public double? AudioStart { get; init; }
        public double? VideoStreamStart { get; init; }
        // every audio stream, in file order. Null when the probe did not list them (built by hand, or an older caller)
        public IReadOnlyList<AudioStreamInfo> AudioStreams { get; init; }
        public double VideoSpan => VideoStart != null && VideoEnd != null ? VideoEnd.Value - VideoStart.Value : 0;
    }

    public sealed record TrimVerdict(bool Accepted, string Reason, double ActualSeconds, double ErrorSeconds);

    public static class ClipTrimVerifier {
        // accepts a published clip only when what ffprobe measures matches the plan: the duration
        // (by the container and by the video packets) within the tolerance, the streams the
        // source had, and a start at zero. A GOP that is long does not count as success: a copy
        // that began on an earlier keyframe lengthens the clip and fails here
        public static TrimVerdict Verify(double plannedLength, MediaProbe probe, bool sourceHadAudio, double tolerance = ClipTrimPlanner.AcceptanceSec) {
            if (probe == null || !probe.Ok) return new TrimVerdict(false, "unreadable: " + probe?.Error, 0, double.NaN);
            if (!probe.HasVideo) return new TrimVerdict(false, "no_video", 0, double.NaN);
            if (sourceHadAudio && !probe.HasAudio) return new TrimVerdict(false, "audio_lost", probe.FormatDuration, double.NaN);

            double span = probe.VideoSpan;
            double byContainer = Math.Abs(probe.FormatDuration - plannedLength);
            double byPackets = span > 0 ? Math.Abs(span - plannedLength) : double.PositiveInfinity;
            double error = Math.Max(byContainer, byPackets);
            if (error > tolerance) {
                return new TrimVerdict(false, $"duration_off_by_{error.ToString("0.00", CultureInfo.InvariantCulture)}s", span > 0 ? span : probe.FormatDuration, error);
            }
            if (probe.VideoStart != null && Math.Abs(probe.VideoStart.Value) > tolerance) {
                return new TrimVerdict(false, "start_not_zero", span, Math.Abs(probe.VideoStart.Value));
            }
            return new TrimVerdict(true, null, span > 0 ? span : probe.FormatDuration, error);
        }
    }

    public static class KeyframeAnalyzer {
        // a stream copy begins on the last keyframe at or before the wanted start. This is how far
        // before it the clip would begin, which is how much longer than planned it would be
        public static double CopyLeadSeconds(IReadOnlyList<PacketInfo> packets, double start) {
            double best = double.NaN;
            foreach (var p in packets) {
                if (!p.Key) continue;
                if (p.Pts <= start + 1e-6 && (double.IsNaN(best) || p.Pts > best)) best = p.Pts;
            }
            if (double.IsNaN(best)) return double.PositiveInfinity;
            return Math.Max(0, start - best);
        }

        public static double LongestGop(IReadOnlyList<PacketInfo> packets) {
            var keys = packets.Where(p => p.Key).Select(p => p.Pts).OrderBy(x => x).ToList();
            double longest = 0;
            for (int i = 1; i < keys.Count; i++) longest = Math.Max(longest, keys[i] - keys[i - 1]);
            return longest;
        }
    }

    // the ffmpeg arguments, kept apart from running them so they are tested as text
    public static class TrimCommands {
        private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

        public static List<string> StreamCopy(string src, string dst, double start, double length) => [
            "-v", "error", "-y", "-ss", N(start), "-i", src, "-t", N(length),
            "-map", "0:v", "-map", "0:a?", "-c", "copy", "-avoid_negative_ts", "make_zero", dst,
        ];

        // output seeking (-ss after -i) decodes up to the start, so the cut lands on the frame
        // asked for, and only the video is encoded again; the audio packets are cut as they are
        public static List<string> Reencode(string src, string dst, double start, double length, string pixFmt, string videoCodec) {
            bool tenBit = pixFmt != null && (pixFmt.Contains("10") || pixFmt.Contains("12"));
            var args = new List<string> { "-v", "error", "-y", "-i", src, "-ss", N(start), "-t", N(length), "-map", "0:v", "-map", "0:a?" };
            if (tenBit) {
                args.AddRange(["-c:v", "libx265", "-preset", "veryfast", "-crf", "20", "-pix_fmt", pixFmt, "-tag:v", "hvc1"]);
            }
            else {
                args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p"]);
            }
            args.AddRange(["-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", dst]);
            return args;
        }

        public static List<string> ProbeStreams(string path) => ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path];

        public static List<string> ProbePackets(string path) => [
            "-v", "error", "-select_streams", "v:0", "-print_format", "json",
            "-show_entries", "packet=pts_time,duration_time,flags", path,
        ];

        // each interval begins on the last keyframe at or before its moment, which is where ffprobe seeks to, and ends right after it
        public static List<string> ProbeKeyframes(string path, IEnumerable<double> starts) => [
            "-v", "error", "-select_streams", "v:0", "-print_format", "json",
            "-read_intervals", string.Join(",", starts.Select(s => N(s) + "%+0.05")),
            "-show_entries", "packet=pts_time,duration_time,flags", path,
        ];
    }
}