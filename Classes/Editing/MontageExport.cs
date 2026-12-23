using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RePlays.Capture;

namespace RePlays.Editing {
    // one excerpt as the host resolved it: the file of the media, in seconds of it
    public sealed record MontageSource(string Path, double Start, double End, IReadOnlyList<MontageVolume> Tracks = null, double Fade = 0, double? Crop = null);

    // an audio stream of a source and how loud it is heard
    public sealed record MontageVolume(int Index, double Volume);

    // what the host hands to a job that joins excerpts of several videos, in the order of the montage
    public sealed record MontageInput(IReadOnlyList<MontageSource> Clips, int Height, string MusicPath = null, double MusicVolume = 1, bool Vertical = false, byte[] Title = null, double TitleSec = 0);

    // the shape of what comes out. Height: the shorter side. TitlePath: a picture of that size put over the first TitleFrames frames
    public sealed record MontageLook(int Height, bool Vertical = false, string TitlePath = null, long TitleFrames = 0) {
        int Longer => Height * 16 / 9;
        public int FrameWidth => Vertical ? Height : Longer;
        public int FrameHeight => Vertical ? Longer : Height;
    }

    // an excerpt measured against its file, in frames of the output. Tracks: what is heard of it (null: the first stream, as it is).
    // Mono: which streams have one channel.
    // Into: this piece dissolves, for all of its length, into that one
    public sealed record MontagePiece(string Path, double Start, int Frames, bool HasAudio, IReadOnlyList<MontageVolume> Tracks = null, MontagePiece Into = null, double? Crop = null, IReadOnlyList<int> Mono = null);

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
                // a stream the file does not have is not heard
                var tracks = clip.Tracks?.Where(t => probe.AudioStreams == null ? probe.HasAudio && t.Index == 0 : t.Index < probe.AudioStreams.Count).Where(t => t.Volume > 0).ToList();
                pieces.Add(new MontagePiece(clip.Path, clip.Start, frames, probe.HasAudio && tracks is not { Count: 0 }, tracks, Crop: clip.Crop, Mono: probe.AudioStreams?.Where(a => a.Channels == 1).Select(a => a.Index).ToList()));
            }
            return new MontagePlan(true, null, -1, Dissolve(pieces, clips.Select(c => c.Fade).ToList()));
        }

        // an excerpt that dissolves into the next gives up its end, and the next its beginning, to a piece of its own made of both.
        // A dissolve takes no more than half of either excerpt
        static List<MontagePiece> Dissolve(List<MontagePiece> whole, List<double> fades) {
            var pieces = new List<MontagePiece>(whole.Count);
            int head = 0;
            for (int i = 0; i < whole.Count; i++) {
                var piece = whole[i];
                int tail = i + 1 == whole.Count ? 0 : Math.Min((int)Math.Round(fades[i] * MontageArgs.Fps), Math.Min(piece.Frames, whole[i + 1].Frames) / 2);
                MontagePiece Part(int from, int frames) => piece with { Start = piece.Start + (double)from / MontageArgs.Fps, Frames = frames };
                if (piece.Frames - head - tail > 0) pieces.Add(Part(head, piece.Frames - head - tail));
                if (tail > 0) pieces.Add(Part(piece.Frames - tail, tail) with { Into = whole[i + 1] with { Frames = tail } });
                head = tail;
            }
            return pieces;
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
        const double MusicFadeSec = 2;

        static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
        static List<string> Head() => ["-v", "error", "-hide_banner", "-nostdin", "-n", "-progress", "pipe:1", "-nostats"];

        public static ExportCommands Build(IReadOnlyList<MontagePiece> pieces, MontageLook look, EncoderSettings encoder, string output, Func<string, string> tempPath, bool? windowsPaths = null, string musicPath = null, double musicVolume = 1, bool musicMono = false) {
            if (pieces == null || pieces.Count == 0) return ExportCommands.Fail(ExportArgErrors.NoSegments);
            var steps = new List<ExportStep>();
            var files = new List<string>();
            if (look.TitlePath != null && !ExportArgs.SafePath(look.TitlePath)) return ExportCommands.Fail(ExportArgErrors.UnsafePath);
            long before = 0;
            for (int i = 0; i < pieces.Count; i++) {
                string file = tempPath($"piece{i:D3}.mov");
                if (!ExportArgs.SafePath(pieces[i].Path) || pieces[i].Into != null && !ExportArgs.SafePath(pieces[i].Into.Path) || !ExportArgs.SafePath(file)) return ExportCommands.Fail(ExportArgErrors.UnsafePath);
                files.Add(file);
                steps.Add(Piece($"piece{i}", pieces[i], look, look.TitlePath == null ? 0 : look.TitleFrames - before, encoder, file));
                before += pieces[i].Frames;
            }
            if (musicPath != null && !ExportArgs.SafePath(musicPath)) return ExportCommands.Fail(ExportArgErrors.UnsafePath);
            string list = tempPath("concat.txt");
            if (!ExportArgs.SafePath(list) || !ExportArgs.SafePath(output)) return ExportCommands.Fail(ExportArgErrors.UnsafePath);
            double total = steps.Sum(s => s.ExpectedSec);
            var args = Head();
            args.AddRange(["-f", "concat", "-safe", "0", "-i", list]);
            if (musicPath != null) {
                // again from its beginning for as long as the montage lasts, and gone by the end of it
                double fade = Math.Min(MusicFadeSec, total / 2);
                args.AddRange(["-stream_loop", "-1", "-i", musicPath, "-filter_complex",
                    $"[1:a:0]{Both(musicMono)}aresample={SampleRate},aformat=sample_fmts=fltp:channel_layouts=stereo,volume={N(musicVolume)},atrim=end_sample={pieces.Sum(p => (long)p.Frames) * SamplesPerFrame},afade=t=out:st={N(total - fade)}:d={N(fade)},apad[m];" +
                    $"[0:a:0]aformat=sample_fmts=fltp:channel_layouts=stereo[o];[o][m]{Mix(2, "first")}[a]"]);
            }
            args.AddRange(["-map", "0:v:0", "-map", musicPath == null ? "0:a:0" : "[a]", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", output]);
            steps.Add(new ExportStep("join", args, output, total * JoinWeight));
            return new ExportCommands(true, null, steps, list, ExportArgs.ConcatList(files, windowsPaths ?? OperatingSystem.IsWindows()), total * (1 + JoinWeight));
        }

        // titled: how many frames of the piece, from its first one, are under the title
        static ExportStep Piece(string name, MontagePiece piece, MontageLook look, long titled, EncoderSettings encoder, string output) {
            var args = Head();
            // -ss before -i goes to the keyframe and decodes from there up to the moment asked for; the clock starts at 0 on it
            args.AddRange(["-ss", N(piece.Start), "-i", piece.Path]);
            if (piece.Into != null) args.AddRange(["-ss", N(piece.Into.Start), "-i", piece.Into.Path]);
            string graph;
            if (piece.Into == null) graph = Picture(0, piece, look, "v") + ";" + Sound(0, piece, "s") + $";[s]{Exact(piece)}[a]";
            else {
                string length = N((double)piece.Frames / Fps), samples = ((long)piece.Frames * SamplesPerFrame).ToString(CultureInfo.InvariantCulture);
                graph = Picture(0, piece, look, "v0") + ";" + Picture(1, piece.Into, look, "v1") + ";" +
                    $"[v0][v1]xfade=transition=fade:duration={length}:offset=0,format=yuv420p,tpad=stop=-1:stop_mode=clone,trim=end_frame={piece.Frames}[v];" +
                    Sound(0, piece, "s0") + ";" + Sound(1, piece.Into, "s1") + ";" +
                    // curves that keep the loudness of two sounds that have nothing to do with each other
                    $"[s0]{Exact(piece)},aformat=sample_fmts=fltp,afade=t=out:ss=0:ns={samples}:curve=qsin[f0];[s1]{Exact(piece)},aformat=sample_fmts=fltp,afade=t=in:ss=0:ns={samples}:curve=qsin[f1];" +
                    $"[f0][f1]{Mix(2, "longest")},{Exact(piece)}[a]";
            }
            if (titled > 0) {
                int input = piece.Into == null ? 1 : 2;
                args.AddRange(["-i", look.TitlePath]);
                graph += $";[{input}:v:0]scale={look.FrameWidth}:{look.FrameHeight}:out_color_matrix=bt709:out_range=tv,format=yuva420p[t];[v][t]overlay=0:0:enable='lt(n,{titled})',format=yuv420p[vt]";
            }
            args.AddRange(["-filter_complex", graph, "-map", titled > 0 ? "[vt]" : "[v]", "-map", "[a]"]);
            args.AddRange(VideoCodec(encoder));
            args.AddRange(["-pix_fmt", "yuv420p", "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709", "-color_range", "tv",
                "-video_track_timescale", (Fps * 1000).ToString(CultureInfo.InvariantCulture), "-c:a", "pcm_s16le", output]);
            return new ExportStep(name, args, output, (double)piece.Frames / Fps);
        }

        // what starts late or ends early is filled (the nearest frame, silence) up to the exact length
        // the part of a crop that stays is counted as object-position does in the preview: a share of what does not fit
        static string Picture(int input, MontagePiece piece, MontageLook look, string label) =>
            $"[{input}:v:0]scale=trunc(iw*sar/2)*2:ih,fps={Fps}:start_time=0," +
                $"scale={look.FrameWidth}:{look.FrameHeight}:force_original_aspect_ratio={(piece.Crop == null ? "decrease" : "increase")}:force_divisible_by=2:out_color_matrix=bt709:out_range=tv," +
                (piece.Crop is double kept ? $"crop={look.FrameWidth}:{look.FrameHeight}:(iw-ow)*{N(kept)}:(ih-oh)*{N(kept)}" : $"pad={look.FrameWidth}:{look.FrameHeight}:(ow-iw)/2:(oh-ih)/2") + $",setsar=1,format=yuv420p,tpad=stop=-1:stop_mode=clone,trim=end_frame={piece.Frames}[{label}]";

        static string Exact(MontagePiece piece) => $"aformat=sample_fmts=s16:channel_layouts=stereo,apad,atrim=end_sample={(long)piece.Frames * SamplesPerFrame}";

        // one channel goes to both sides as loud as it is, which is how the preview plays it. Left to itself ffmpeg lowers it by 3 dB
        static string Both(bool mono) => mono ? "pan=stereo|c0=c0|c1=c0," : "";

        // the streams that are heard, each at its volume, as one stereo sound
        static string Sound(int input, MontagePiece piece, string label) {
            if (!piece.HasAudio) return $"anullsrc=r={SampleRate}:cl=stereo[{label}]";
            var tracks = piece.Tracks ?? [new MontageVolume(0, 1)];
            string One(MontageVolume t, string to) => $"[{input}:a:{t.Index}]{Both(piece.Mono?.Contains(t.Index) == true)}aresample={SampleRate}:async=1:first_pts=0,aformat=sample_fmts=fltp:channel_layouts=stereo,volume={N(t.Volume)}{(tracks.Count > 1 ? ",apad" : "")}[{to}]";
            if (tracks.Count == 1) return One(tracks[0], label);
            return string.Join(";", tracks.Select((t, i) => One(t, $"{label}t{i}"))) + ";" +
                string.Concat(tracks.Select((_, i) => $"[{label}t{i}]")) + $"{Mix(tracks.Count, "longest")}[{label}]";
        }

        // amix divides each sound by how many there are, and by fewer once one ends: they are given back what they lose, and the
        // sounds that go in never end before the mix does. (It has an option for this, that older versions of ffmpeg do not know)
        static string Mix(int count, string duration) => $"amix=inputs={count}:duration={duration},volume={count}";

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
