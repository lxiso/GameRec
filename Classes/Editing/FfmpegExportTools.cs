using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RePlays.Capture;

namespace RePlays.Editing {
    // The real IProcessRunner: runs ffmpeg with the arguments ExportArgs chose (no shell, one element per argument) and hands
    // the stdout of -progress pipe:1 to the job in pieces. A cancel, the timeout or an overflow kills ffmpeg and its children
    public sealed class FfmpegProcessRunner : IProcessRunner {
        readonly string ffmpeg;
        readonly ProcessLimits limits;
        readonly Action<int> started;

        // started: told the pid of each process right after it begins (logs, and the tests that prove it is gone)
        public FfmpegProcessRunner(string ffmpeg, ProcessLimits limits = null, Action<int> started = null) {
            if (string.IsNullOrWhiteSpace(ffmpeg)) throw new ArgumentException("no ffmpeg", nameof(ffmpeg));
            this.ffmpeg = ffmpeg;
            this.limits = limits ?? new ProcessLimits();
            this.started = started;
        }

        public FfmpegProcessRunner(FfmpegTools tools, ProcessLimits limits = null, Action<int> started = null)
            : this(tools?.Ffmpeg, limits, started) { }

        public async Task<ExportProcessResult> RunAsync(IReadOnlyList<string> args, Action<string> onStdout, CancellationToken cancel) {
            args = await EncoderFallback.AdaptAsync(ffmpeg, args, async question => {
                var asked = await BoundedProcess.RunAsync(ffmpeg, question, new ProcessLimits { Timeout = TimeSpan.FromSeconds(20) }, null, captureLimit: 1024 * 1024, null, cancel).ConfigureAwait(false);
                return (asked.StartError == null ? asked.ExitCode : -1, asked.StdOut);
            }).ConfigureAwait(false);
            var run = await BoundedProcess.RunAsync(ffmpeg, args, limits, onStdout, captureLimit: 0, started, cancel).ConfigureAwait(false);
            if (run.StartError != null) return new ExportProcessResult(-1, false, "could not start ffmpeg: " + run.StartError);
            return new ExportProcessResult(run.ExitCode, run.TimedOut, run.StdErr);
        }
    }

    // The real IExportProbe, on ffprobe: what FfmpegTools.ProbeAsync measures, with the two things the job needs and it does
    // not have: a token (the probe stops, and its children with it, when the job is cancelled) and bounds (a time limit, and
    // a limit on what is read of stdout). The commands and the parsers are the ones of FfmpegTools
    public sealed class FfmpegExportProbe : IExportProbe {
        // the JSON of the streams is a few KB; the packets of a video, a hundred bytes each. Past these the answer is refused
        // (not cut: a half JSON would be read as a shorter media)
        public const int MaxStreamsChars = 4 * 1024 * 1024;
        public const int MaxPacketsChars = 64 * 1024 * 1024;

        readonly string ffprobe;
        readonly ProcessLimits streamsLimits;
        readonly ProcessLimits packetsLimits;
        readonly Action<int> started;
        // false: the span of the video packets is not measured (it reads every packet of a recording; a caller that only needs
        // the streams, like the preview of a track, does not wait for it)
        readonly bool measureVideoSpan;

        public FfmpegExportProbe(string ffprobe, Action<int> started = null, TimeSpan? streamsTimeout = null, TimeSpan? packetsTimeout = null, bool measureVideoSpan = true) {
            if (string.IsNullOrWhiteSpace(ffprobe)) throw new ArgumentException("no ffprobe", nameof(ffprobe));
            this.ffprobe = ffprobe;
            this.started = started;
            this.measureVideoSpan = measureVideoSpan;
            streamsLimits = new ProcessLimits { Timeout = streamsTimeout ?? TimeSpan.FromSeconds(30) };
            packetsLimits = new ProcessLimits { Timeout = packetsTimeout ?? TimeSpan.FromSeconds(120) };
        }

        public FfmpegExportProbe(FfmpegTools tools, Action<int> started = null, TimeSpan? streamsTimeout = null, TimeSpan? packetsTimeout = null, bool measureVideoSpan = true)
            : this(tools?.Ffprobe, started, streamsTimeout, packetsTimeout, measureVideoSpan) { }

        static MediaProbe Failed(string error) => new(false, 0, false, false, null, null, null, null, error);

        public async Task<MediaProbe> ProbeAsync(string path, CancellationToken cancel) {
            if (!ExportArgs.SafePath(path)) return Failed("not an absolute path");
            var streams = await BoundedProcess.RunAsync(ffprobe, TrimCommands.ProbeStreams(path), streamsLimits, null, MaxStreamsChars, started, cancel).ConfigureAwait(false);
            if (streams.StartError != null) return Failed("could not start ffprobe: " + streams.StartError);
            if (streams.TimedOut) return Failed("ffprobe timed out");
            if (streams.Overflow) return Failed("ffprobe printed too much");
            if (streams.ExitCode != 0) return Failed((streams.StdErr + streams.StdOut).Trim());

            var parsed = MediaProbeParser.ParseStreams(streams.StdOut);
            if (!parsed.Ok || !parsed.HasVideo || !measureVideoSpan) return parsed;
            var packets = await PacketsAsync(path, cancel).ConfigureAwait(false);
            var (start, end) = FfmpegTools.PacketSpan(packets);
            return parsed with { VideoStart = start, VideoEnd = end };
        }

        // empty when the packets could not be read (failure, time, size): ExportModeResolver then re-encodes, the safe side
        public async Task<IReadOnlyList<PacketInfo>> ProbePacketsAsync(string path, CancellationToken cancel) =>
            ExportArgs.SafePath(path) ? await PacketsAsync(path, cancel).ConfigureAwait(false) : [];

        public async Task<IReadOnlyList<PacketInfo>> ProbeKeyframesAsync(string path, IReadOnlyList<double> startsSec, CancellationToken cancel) =>
            ExportArgs.SafePath(path) && startsSec is { Count: > 0 } ? await PacketsAsync(path, cancel, startsSec).ConfigureAwait(false) : [];

        async Task<IReadOnlyList<PacketInfo>> PacketsAsync(string path, CancellationToken cancel, IReadOnlyList<double> around = null) {
            var args = around == null ? TrimCommands.ProbePackets(path) : TrimCommands.ProbeKeyframes(path, around);
            var run = await BoundedProcess.RunAsync(ffprobe, args, packetsLimits, null, MaxPacketsChars, started, cancel).ConfigureAwait(false);
            if (run.StartError != null || run.TimedOut || run.Overflow || run.ExitCode != 0) return [];
            return FfmpegTools.ParsePackets(run.StdOut);
        }
    }
}
