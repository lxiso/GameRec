using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RePlays.Capture;

namespace RePlays.Editing {
    // one excerpt as the host resolved it: the file of the media, in seconds of it
    public sealed record MontageSource(string Path, double Start, double End);

    // what the host hands to a job that joins excerpts of several videos, in the order of the montage
    public sealed record MontageInput(IReadOnlyList<MontageSource> Clips, int Height);

    // an excerpt measured against its file, in frames of the output
    public sealed record MontagePiece(string Path, double Start, int Frames, bool HasAudio);

    public sealed record MontagePlan(bool Valid, string Reason, int BadIndex, IReadOnlyList<MontagePiece> Pieces) {
        public double TotalSec => (double)Pieces.Sum(p => (long)p.Frames) / MontageArgs.Fps;
    }

    public static class MontageReasons {
        public const string NoClips = "no_segments";
        public const string OutOfRange = "segment_out_of_range";
        public const string Unreadable = "unreadable_source";
        public const string NoVideo = "no_video";
    }

    public static class MontagePlanner {
        // the probes are by path. An excerpt that ends past its file is cut at the end of it; one that begins past it is refused
        public static MontagePlan Plan(IReadOnlyList<MontageSource> clips, IReadOnlyDictionary<string, MediaProbe> probes) {
            if (clips == null || clips.Count == 0) return new MontagePlan(false, MontageReasons.NoClips, -1, []);
            var pieces = new List<MontagePiece>(clips.Count);
            for (int i = 0; i < clips.Count; i++) {
                MontagePlan Bad(string reason) => new(false, reason, i, []);
                var clip = clips[i];
                if (!probes.TryGetValue(clip.Path, out var probe) || probe == null || !probe.Ok || !(probe.FormatDuration > 0)) return Bad(MontageReasons.Unreadable);
                if (!probe.HasVideo) return Bad(MontageReasons.NoVideo);
                double end = Math.Min(clip.End, probe.FormatDuration);
                int frames = (int)Math.Round((end - clip.Start) * MontageArgs.Fps, MidpointRounding.AwayFromZero);
                if (!(clip.Start >= 0) || frames < 1) return Bad(MontageReasons.OutOfRange);
                pieces.Add(new MontagePiece(clip.Path, clip.Start, frames, probe.HasAudio));
            }
            return new MontagePlan(true, null, -1, pieces);
        }
    }

    // The ffmpeg arguments of a montage. Every excerpt is encoded to a file of its own, all with the same size, frame rate and
    // audio; then the files are joined, copying the video. One excerpt is open at a time, so the memory does not grow with the
    // montage. Each piece has a whole number of frames and exactly the samples those frames last (the sound of a piece is
    // uncompressed, and encoded once at the end), so picture and sound cannot drift apart however many pieces there are
    public static class MontageArgs {
        public const int Fps = 60;
        public const int SampleRate = 48000;
        const int SamplesPerFrame = SampleRate / Fps;
        // what the join weighs in the progress: it copies, so it takes far less than the encoding
        const double JoinWeight = 0.05;

        static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
        static List<string> Head() => ["-v", "error", "-hide_banner", "-nostdin", "-n", "-progress", "pipe:1", "-nostats"];

        public static ExportCommands Build(IReadOnlyList<MontagePiece> pieces, int height, EncoderSettings encoder, string output, Func<string, string> tempPath, bool? windowsPaths = null) {
            if (pieces == null || pieces.Count == 0) return ExportCommands.Fail(ExportArgErrors.NoSegments);
            var steps = new List<ExportStep>();
            var files = new List<string>();
            for (int i = 0; i < pieces.Count; i++) {
                string file = tempPath($"piece{i:D3}.mov");
                if (!ExportArgs.SafePath(pieces[i].Path) || !ExportArgs.SafePath(file)) return ExportCommands.Fail(ExportArgErrors.UnsafePath);
                files.Add(file);
                steps.Add(Piece($"piece{i}", pieces[i], height, encoder, file));
            }
            string list = tempPath("concat.txt");
            if (!ExportArgs.SafePath(list) || !ExportArgs.SafePath(output)) return ExportCommands.Fail(ExportArgErrors.UnsafePath);
            double total = steps.Sum(s => s.ExpectedSec);
            var args = Head();
            args.AddRange(["-f", "concat", "-safe", "0", "-i", list, "-map", "0:v:0", "-map", "0:a:0", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", output]);
            steps.Add(new ExportStep("join", args, output, total * JoinWeight));
            return new ExportCommands(true, null, steps, list, ExportArgs.ConcatList(files, windowsPaths ?? OperatingSystem.IsWindows()), total * (1 + JoinWeight));
        }

        static ExportStep Piece(string name, MontagePiece piece, int height, EncoderSettings encoder, string output) {
            int width = height * 16 / 9;
            var args = Head();
            // -ss before -i goes to the keyframe and decodes from there up to the moment asked for; the clock starts at 0 on it
            args.AddRange(["-ss", N(piece.Start), "-i", piece.Path]);
            if (!piece.HasAudio) args.AddRange(["-f", "lavfi", "-i", $"anullsrc=r={SampleRate}:cl=stereo"]);
            // what starts late or ends early is filled (the nearest frame, silence) up to the exact length
            string video = $"[0:v:0]scale=trunc(iw*sar/2)*2:ih,fps={Fps}:start_time=0," +
                $"scale={width}:{height}:force_original_aspect_ratio=decrease:force_divisible_by=2:out_color_matrix=bt709:out_range=tv," +
                $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p,tpad=stop=-1:stop_mode=clone,trim=end_frame={piece.Frames}[v]";
            string audio = (piece.HasAudio ? $"[0:a:0]aresample={SampleRate}:async=1:first_pts=0," : "[1:a:0]") +
                $"aformat=sample_fmts=s16:channel_layouts=stereo,apad,atrim=end_sample={(long)piece.Frames * SamplesPerFrame}[a]";
            args.AddRange(["-filter_complex", video + ";" + audio, "-map", "[v]", "-map", "[a]"]);
            args.AddRange(VideoCodec(encoder));
            args.AddRange(["-pix_fmt", "yuv420p", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv",
                "-video_track_timescale", (Fps * 1000).ToString(CultureInfo.InvariantCulture), "-c:a", "pcm_s16le", output]);
            return new ExportStep(name, args, output, (double)piece.Frames / Fps);
        }

        // the user's choice of Settings > Clip when it is the CPU H.264 or the encoder of an NVIDIA card. For any other one, the
        // CPU H.264: it is in every ffmpeg the application ships with (libx265 is not) and takes the quality as written here
        static IEnumerable<string> VideoCodec(EncoderSettings e) {
            string quality = e?.Quality.ToString(CultureInfo.InvariantCulture);
            return e?.Codec switch {
                "h264_nvenc" => ["-c:v", "h264_nvenc", "-cq:v", quality, "-b:v", "0"],
                "hevc_nvenc" => ["-c:v", "hevc_nvenc", "-cq:v", quality, "-b:v", "0", "-tag:v", "hvc1"],
                "libx264" => ["-c:v", "libx264", "-preset", "veryfast", "-crf", quality],
                _ => ["-c:v", "libx264", "-preset", "veryfast", "-crf", "18"],
            };
        }
    }
}
