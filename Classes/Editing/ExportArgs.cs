using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using RePlays.Capture;

namespace RePlays.Editing {
    // where the files of one export are. Output is the temporary the muxer writes (the publish step moves it later);
    // TempPath names a file inside the exclusive working directory of the job, from a plain name. Nothing here is created
    public sealed record ExportPaths(string Source, string Output, Func<string, string> TempPath);

    // one run of ffmpeg. ExpectedSec is how much output time it will report, which weights the progress of the job
    public sealed record ExportStep(string Name, IReadOnlyList<string> Args, string OutputPath, double ExpectedSec);

    // the steps in order, and the text of the list file the concat step reads (null when there is none). The caller writes
    // ListContent to ListPath before running the step that names it, with CreateNew: this record only says what it holds
    public sealed record ExportCommands(bool Ok, string Error, IReadOnlyList<ExportStep> Steps, string ListPath, string ListContent, double ExpectedSec) {
        public static ExportCommands Fail(string error) => new(false, error, [], null, null, 0);
    }

    public static class ExportArgErrors {
        public const string ModeUnresolved = "mode_unresolved";
        public const string UnsafePath = "unsafe_path";
        public const string SameFile = "output_is_source";
        public const string NoSegments = "no_segments";
        public const string NoStreams = "no_streams";
    }

    // The ffmpeg arguments of an export, as a list: every element is one argument, so a name with a quote, a space or
    // letters from any script is one argument on every platform and no shell is involved. Nothing here runs ffmpeg.
    //
    // Rules of every command: -n (never replace a file; there is no -y anywhere), -nostdin (ffmpeg never waits for a key),
    // -progress pipe:1 -nostats (the progress is key=value lines on stdout, see ExportProgress)
    public static class ExportArgs {
        private static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

        public static ExportCommands Build(ExportPlan plan, ExportPaths paths, bool? windowsPaths = null) {
            if (plan == null || !plan.Plan.Valid || plan.Plan.Segments.Count == 0) return ExportCommands.Fail(ExportArgErrors.NoSegments);
            if (paths == null || paths.TempPath == null || !SafePath(paths.Source) || !SafePath(paths.Output)) return ExportCommands.Fail(ExportArgErrors.UnsafePath);
            if (string.Equals(paths.Source, paths.Output, StringComparison.OrdinalIgnoreCase)) return ExportCommands.Fail(ExportArgErrors.SameFile);

            if (plan.Kind == ExportKind.AudioTracks) return AudioTrack(plan, paths);
            if (plan.VideoMode == VideoMode.Auto) return ExportCommands.Fail(ExportArgErrors.ModeUnresolved);
            if (plan.VideoMode == VideoMode.Copy) return plan.Plan.Segments.Count == 1 ? CopyOne(plan, paths) : CopyMany(plan, paths, windowsPaths ?? OperatingSystem.IsWindows());
            return plan.Plan.Segments.Count == 1 ? ReencodeOne(plan, paths) : ReencodeMany(plan, paths);
        }

        // An absolute path cannot begin with '-' (so ffmpeg never reads it as an option) and cannot carry a protocol
        // prefix such as concat: or http:. Control characters would break the list file and the logs
        public static bool SafePath(string path) {
            if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return false;
            return !path.Any(char.IsControl);
        }

        private static List<string> Head() => ["-v", "error", "-hide_banner", "-nostdin", "-n", "-progress", "pipe:1", "-nostats"];

        // 1. one segment, stream copy. -ss before -i seeks to the keyframe at or before the start (the lead is
        //    ExportModeResolver's concern) and -avoid_negative_ts make_zero puts the first timestamp at zero
        private static ExportCommands CopyOne(ExportPlan plan, ExportPaths paths) {
            var seg = plan.Plan.Segments[0];
            var step = CopyStep("cut", plan, paths.Source, paths.Output, seg);
            return new ExportCommands(true, null, [step], null, null, seg.Length);
        }

        private static ExportStep CopyStep(string name, ExportPlan plan, string source, string output, EditSegment seg) {
            var args = Head();
            args.AddRange(["-ss", N(seg.StartSec), "-i", source, "-t", N(seg.Length)]);
            args.AddRange(VideoMaps(plan));
            args.AddRange(["-c", "copy", "-avoid_negative_ts", "make_zero", output]);
            return new ExportStep(name, args, output, seg.Length);
        }

        // 2. several segments, stream copy: each is cut to a file of the working directory, then the concat demuxer joins
        //    them without encoding. The pieces are named seg000, seg001... by TempPath
        private static ExportCommands CopyMany(ExportPlan plan, ExportPaths paths, bool windowsPaths) {
            var steps = new List<ExportStep>();
            var pieces = new List<string>();
            for (int i = 0; i < plan.Plan.Segments.Count; i++) {
                string piece = paths.TempPath($"seg{i:D3}{plan.Extension}");
                if (!SafePath(piece)) return ExportCommands.Fail(ExportArgErrors.UnsafePath);
                pieces.Add(piece);
                steps.Add(CopyStep($"cut{i}", plan, paths.Source, piece, plan.Plan.Segments[i]));
            }
            string list = paths.TempPath("concat.txt");
            if (!SafePath(list)) return ExportCommands.Fail(ExportArgErrors.UnsafePath);
            var args = Head();
            args.AddRange(["-f", "concat", "-safe", "0", "-i", list, "-map", "0", "-c", "copy", paths.Output]);
            steps.Add(new ExportStep("join", args, paths.Output, plan.Plan.TotalSec));
            return new ExportCommands(true, null, steps, list, ConcatList(pieces, windowsPaths), plan.Plan.TotalSec * 2);
        }

        // 3. one segment, re-encoded. -ss before -i goes to the keyframe before the start and decodes from there,
        //    so the cut lands on the frame asked for without going through everything that comes before it
        private static ExportCommands ReencodeOne(ExportPlan plan, ExportPaths paths) {
            var seg = plan.Plan.Segments[0];
            var args = Head();
            args.AddRange(["-ss", N(seg.StartSec), "-i", paths.Source, "-t", N(seg.Length)]);
            args.AddRange(VideoMaps(plan));
            args.AddRange(EncodeArgs(plan));
            args.Add(paths.Output);
            return new ExportCommands(true, null, [new ExportStep("encode", args, paths.Output, seg.Length)], null, null, seg.Length);
        }

        // each segment is an input of its own, open only on its part of the source: the rest of the recording is not read
        private static void SegmentInputs(List<string> args, string source, IReadOnlyList<EditSegment> segs) {
            foreach (var s in segs) args.AddRange(["-ss", N(s.StartSec), "-t", N(s.Length), "-i", source]);
        }

        // 4. several segments, re-encoded in one run: concat joins the inputs, so the audio stays on the same clock as the
        //    video
        private static ExportCommands ReencodeMany(ExportPlan plan, ExportPaths paths) {
            var segs = plan.Plan.Segments;
            var tracks = plan.AudioTracks ?? [];
            var graph = new StringBuilder();
            var joined = new StringBuilder();
            for (int i = 0; i < segs.Count; i++) {
                graph.Append($"[{i}:v:0]setpts=PTS-STARTPTS[v{i}];");
                joined.Append($"[v{i}]");
                for (int j = 0; j < tracks.Count; j++) {
                    graph.Append($"[{i}:a:{tracks[j]}]asetpts=PTS-STARTPTS[a{j}_{i}];");
                    joined.Append($"[a{j}_{i}]");
                }
            }
            graph.Append(joined).Append($"concat=n={segs.Count}:v=1:a={tracks.Count}[vout]");
            for (int j = 0; j < tracks.Count; j++) graph.Append($"[aout{j}]");

            var args = Head();
            SegmentInputs(args, paths.Source, segs);
            args.AddRange(["-filter_complex", graph.ToString(), "-map", "[vout]"]);
            for (int j = 0; j < tracks.Count; j++) args.AddRange(["-map", $"[aout{j}]"]);
            args.AddRange(EncodeArgs(plan));
            args.Add(paths.Output);
            return new ExportCommands(true, null, [new ExportStep("encode", args, paths.Output, plan.Plan.TotalSec)], null, null, plan.Plan.TotalSec);
        }

        // 5. one audio stream as a file of its own (-vn: no picture). m4a keeps an AAC stream as it is when the cut is a
        //    single segment; any other source codec, and any join of segments, is encoded
        private static ExportCommands AudioTrack(ExportPlan plan, ExportPaths paths) {
            if (plan.AudioTracks == null || plan.AudioTracks.Count != 1) return ExportCommands.Fail(ExportArgErrors.NoStreams);
            int track = plan.AudioTracks[0];
            var info = plan.Source?.AudioStreams?.FirstOrDefault(a => a.Index == track);
            if (info == null) return ExportCommands.Fail(ExportArgErrors.NoStreams);
            var segs = plan.Plan.Segments;
            bool copy = plan.Format == "m4a" && segs.Count == 1 && string.Equals(info.Codec, "aac", StringComparison.OrdinalIgnoreCase);

            var args = Head();
            if (segs.Count == 1) {
                args.AddRange(["-ss", N(segs[0].StartSec), "-i", paths.Source, "-t", N(segs[0].Length), "-map", $"0:a:{track}", "-vn"]);
            }
            else {
                var graph = new StringBuilder();
                for (int i = 0; i < segs.Count; i++) {
                    graph.Append($"[{i}:a:{track}]asetpts=PTS-STARTPTS[a{i}];");
                }
                for (int i = 0; i < segs.Count; i++) graph.Append($"[a{i}]");
                graph.Append($"concat=n={segs.Count}:v=0:a=1[aout]");
                SegmentInputs(args, paths.Source, segs);
                args.AddRange(["-filter_complex", graph.ToString(), "-map", "[aout]", "-vn"]);
            }
            args.AddRange(copy ? ["-c:a", "copy"] : AudioCodec(plan.Format));
            args.Add(paths.Output);
            return new ExportCommands(true, null, [new ExportStep("extract", args, paths.Output, plan.Plan.TotalSec)], null, null, plan.Plan.TotalSec);
        }

        private static IEnumerable<string> AudioCodec(string format) => format switch {
            "flac" => ["-c:a", "flac"],
            "wav" => ["-c:a", "pcm_s16le"],
            _ => ["-c:a", "aac", "-b:a", "192k"],
        };

        // the first video stream (a cover picture, if any, is not what is played) and the audio streams that were chosen
        private static IEnumerable<string> VideoMaps(ExportPlan plan) {
            var maps = new List<string> { "-map", "0:v:0" };
            var tracks = plan.AudioTracks ?? [];
            foreach (int t in tracks) maps.AddRange(["-map", $"0:a:{t}"]);
            if (tracks.Count == 0) maps.Add("-an");
            return maps;
        }

        // the video of an encoded export follows TrimCommands.Reencode (x265 for 10-bit sources, x264 otherwise); the
        // audio is AAC 192k as there
        private static IEnumerable<string> EncodeArgs(ExportPlan plan) {
            string pix = plan.Source?.PixFmt;
            bool tenBit = pix != null && (pix.Contains("10") || pix.Contains("12"));
            var args = new List<string>();
            if (plan.Encoder != null) {
                // the user's preference, as CreateClips applied it: codec, -cq:v on the GPU and -crf on the CPU, an optional
                // frame rate. No preset and no pix_fmt, which is what it never set. Validated before it gets here
                var e = plan.Encoder;
                args.AddRange(["-c:v", e.Codec, e.Hardware == "GPU" ? "-cq:v" : "-crf", e.Quality.ToString(CultureInfo.InvariantCulture)]);
                if (e.Fps.HasValue) args.AddRange(["-r", e.Fps.Value.ToString(CultureInfo.InvariantCulture)]);
            }
            else if (tenBit) args.AddRange(["-c:v", "libx265", "-preset", "veryfast", "-crf", "20", "-pix_fmt", pix, "-tag:v", "hvc1"]);
            else args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p"]);
            if ((plan.AudioTracks?.Count ?? 0) > 0) args.AddRange(["-c:a", "aac", "-b:a", "192k"]);
            if (plan.Format == "mp4") args.AddRange(["-movflags", "+faststart"]);
            return args;
        }

        // the text of a list file for the concat demuxer: one `file '<path>'` line per piece. Inside single quotes the
        // only character that needs care is the quote itself (closed, escaped, opened again). Windows paths take forward
        // slashes, which the demuxer reads the same and which keep the backslash from looking like an escape
        public static string ConcatList(IEnumerable<string> files, bool windowsPaths) {
            var sb = new StringBuilder();
            foreach (string f in files) {
                string p = windowsPaths ? f.Replace('\\', '/') : f;
                sb.Append("file '").Append(p.Replace("'", "'\\''")).Append("'\n");
            }
            return sb.ToString();
        }
    }

    // Auto becomes Copy only when a copy is exact for every segment: the keyframe it begins on is at most 0.25 s before
    // the start (the rule of ClipCutter). Deviation from the design: the choice is one for the whole export, not per
    // segment, because pieces that were copied and pieces that were encoded cannot be joined without encoding
    public static class ExportModeResolver {
        public static VideoMode Resolve(VideoMode requested, IReadOnlyList<EditSegment> segments, IReadOnlyList<PacketInfo> packets) {
            if (requested != VideoMode.Auto) return requested;
            if (segments == null || segments.Count == 0 || packets == null || packets.Count == 0) return VideoMode.Reencode;
            double limit = ClipTrimPlanner.AcceptanceSec / 2;
            foreach (var s in segments) {
                if (KeyframeAnalyzer.CopyLeadSeconds(packets, s.StartSec) > limit) return VideoMode.Reencode;
            }
            return VideoMode.Copy;
        }
    }
}
