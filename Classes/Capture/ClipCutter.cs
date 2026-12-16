using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Capture {
    public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

    // runs ffmpeg and ffprobe as separate processes (they are not linked into the app)
    public sealed class FfmpegTools {
        public string Ffmpeg { get; }
        public string Ffprobe { get; }

        public FfmpegTools(string ffmpeg, string ffprobe) {
            Ffmpeg = ffmpeg;
            Ffprobe = ffprobe;
        }

        public async Task<ProcessResult> RunAsync(string exe, IEnumerable<string> args, TimeSpan timeout) {
            var info = new ProcessStartInfo {
                FileName = exe,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var process = new Process { StartInfo = info };
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(timeout);
            try {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException) {
                try { process.Kill(true); } catch { }
                return new ProcessResult(-1, "", "timed out", true);
            }
            return new ProcessResult(process.ExitCode, await stdout, await stderr, false);
        }

        public async Task<IReadOnlyList<PacketInfo>> ProbePacketsAsync(string path) {
            var r = await RunAsync(Ffprobe, TrimCommands.ProbePackets(path), TimeSpan.FromSeconds(60));
            if (r.ExitCode != 0) return [];
            return ParsePackets(r.StdOut);
        }

        public static IReadOnlyList<PacketInfo> ParsePackets(string json) {
            var list = new List<PacketInfo>();
            try {
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("packets", out var packets)) return list;
                foreach (var p in packets.EnumerateArray()) {
                    double pts = Num(p, "pts_time");
                    if (double.IsNaN(pts)) continue;
                    double dur = Num(p, "duration_time");
                    string flags = p.TryGetProperty("flags", out var f) ? f.GetString() ?? "" : "";
                    list.Add(new PacketInfo(pts, double.IsNaN(dur) ? 0 : dur, flags.Contains('K')));
                }
            }
            catch (JsonException) { }
            return list;
        }

        private static double Num(JsonElement e, string name) {
            if (!e.TryGetProperty(name, out var v)) return double.NaN;
            string s = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : double.NaN;
        }

        public async Task<MediaProbe> ProbeAsync(string path) {
            var streams = await RunAsync(Ffprobe, TrimCommands.ProbeStreams(path), TimeSpan.FromSeconds(30));
            if (streams.ExitCode != 0) return new MediaProbe(false, 0, false, false, null, null, null, null, (streams.StdErr + streams.StdOut).Trim());
            double formatDuration = 0;
            bool video = false, audio = false;
            string vcodec = null, pix = null;
            double? audioStart = null, videoStreamStart = null;
            try {
                using var doc = JsonDocument.Parse(streams.StdOut);
                if (doc.RootElement.TryGetProperty("format", out var fmt)) formatDuration = Num(fmt, "duration");
                if (double.IsNaN(formatDuration)) formatDuration = 0;
                if (doc.RootElement.TryGetProperty("streams", out var ss)) {
                    foreach (var s in ss.EnumerateArray()) {
                        string type = s.TryGetProperty("codec_type", out var t) ? t.GetString() : null;
                        if (type == "video" && !video) {
                            // a cover image of an mp4 is a video stream with one frame: not what is played
                            video = true;
                            vcodec = s.TryGetProperty("codec_name", out var c) ? c.GetString() : null;
                            pix = s.TryGetProperty("pix_fmt", out var px) ? px.GetString() : null;
                            double vs = Num(s, "start_time");
                            if (!double.IsNaN(vs)) videoStreamStart = vs;
                        }
                        else if (type == "audio") {
                            if (!audio) {
                                double a = Num(s, "start_time");
                                if (!double.IsNaN(a)) audioStart = a;
                            }
                            audio = true;
                        }
                    }
                }
            }
            catch (JsonException e) {
                return new MediaProbe(false, 0, false, false, null, null, null, null, e.Message);
            }

            double? start = null, end = null;
            if (video) {
                var packets = await ProbePacketsAsync(path);
                if (packets.Count > 0) {
                    start = packets.Min(p => p.Pts);
                    var last = packets.OrderBy(p => p.Pts).Last();
                    end = last.Pts + (last.Duration > 0 ? last.Duration : 0);
                }
            }
            return new MediaProbe(true, formatDuration, video, audio, vcodec, pix, start, end, null) { AudioStart = audioStart, VideoStreamStart = videoStreamStart };
        }
    }

    public sealed record CutResult(bool Success, string Method, MediaProbe Probe, TrimVerdict Verdict, string Error);

    // cuts a clip out of a saved replay and checks the result with ffprobe before anything is
    // published. A stream copy is tried only when the keyframes make it precise, and its result is
    // measured; when it is not within the tolerance the segment is encoded again. The re-encodes
    // go one at a time: they run after the replay was saved, never beside the capture encoder
    public sealed class ClipCutter {
        private readonly FfmpegTools tools;
        private readonly SemaphoreSlim reencodeQueue = new(1, 1);
        private readonly Action<string> log;

        public ClipCutter(FfmpegTools tools, Action<string> log = null) {
            this.tools = tools;
            this.log = log ?? (_ => { });
        }

        // when false the stream copy is never tried (tests and the setting that forces encoding)
        public bool AllowStreamCopy { get; set; } = true;

        // keepSource: the saved file is needed again (another shortcut of the same save). Only the last
        // cut of a save may take the file itself when no cutting is needed
        public async Task<CutResult> CutAsync(string source, string destination, TrimPlan plan, bool keepSource = true) {
            if (!plan.Valid) return new CutResult(false, null, null, null, plan.InvalidReason);
            string partial = destination + ".part.mp4";
            try {
                if (File.Exists(partial)) File.Delete(partial);

                if (plan.SkipTrim) {
                    // nothing to cut: the saved file is the clip, and it still has to measure right
                    var whole = await tools.ProbeAsync(source);
                    var wholeVerdict = ClipTrimVerifier.Verify(plan.Length, whole, whole.HasAudio, tolerance: 1.0);
                    if (!wholeVerdict.Accepted) return new CutResult(false, "as_is", whole, wholeVerdict, wholeVerdict.Reason);
                    if (keepSource) File.Copy(source, destination, overwrite: true);
                    else File.Move(source, destination, overwrite: true);
                    return new CutResult(true, "as_is", whole, wholeVerdict, null);
                }

                var packets = await tools.ProbePacketsAsync(source);
                var sourceProbe = await tools.ProbeAsync(source);
                if (!sourceProbe.Ok) return new CutResult(false, null, sourceProbe, null, "source_unreadable: " + sourceProbe.Error);

                // a copy begins on a keyframe at or before the start: when that is further back than
                // the tolerance the result would be longer than planned, so it is not even tried
                double lead = KeyframeAnalyzer.CopyLeadSeconds(packets, plan.Start);
                if (AllowStreamCopy && lead <= ClipTrimPlanner.AcceptanceSec / 2) {
                    var copy = await tools.RunAsync(tools.Ffmpeg, TrimCommands.StreamCopy(source, partial, plan.Start, plan.Length), TimeSpan.FromMinutes(2));
                    if (copy.ExitCode == 0 && File.Exists(partial)) {
                        var probe = await tools.ProbeAsync(partial);
                        var verdict = ClipTrimVerifier.Verify(plan.Length, probe, sourceProbe.HasAudio);
                        if (verdict.Accepted) {
                            File.Move(partial, destination, overwrite: true);
                            return new CutResult(true, "copy", probe, verdict, null);
                        }
                        log($"stream copy rejected ({verdict.Reason}), encoding the segment again");
                    }
                    else {
                        log("stream copy failed: " + copy.StdErr.Trim());
                    }
                    if (File.Exists(partial)) File.Delete(partial);
                }
                else {
                    log($"stream copy skipped, the nearest keyframe is {lead:0.00}s before the start");
                }

                await reencodeQueue.WaitAsync();
                try {
                    var enc = await tools.RunAsync(tools.Ffmpeg, TrimCommands.Reencode(source, partial, plan.Start, plan.Length, sourceProbe.PixFmt, sourceProbe.VideoCodec), TimeSpan.FromMinutes(10));
                    if (enc.ExitCode != 0 || !File.Exists(partial)) {
                        return new CutResult(false, "reencode", null, null, "reencode_failed: " + (enc.TimedOut ? "timed out" : enc.StdErr.Trim()));
                    }
                }
                finally {
                    reencodeQueue.Release();
                }
                var outProbe = await tools.ProbeAsync(partial);
                var outVerdict = ClipTrimVerifier.Verify(plan.Length, outProbe, sourceProbe.HasAudio);
                if (!outVerdict.Accepted) {
                    return new CutResult(false, "reencode", outProbe, outVerdict, outVerdict.Reason);
                }
                File.Move(partial, destination, overwrite: true);
                return new CutResult(true, "reencode", outProbe, outVerdict, null);
            }
            catch (Exception e) {
                return new CutResult(false, null, null, null, e.Message);
            }
            finally {
                try { if (File.Exists(partial)) File.Delete(partial); } catch { }
            }
        }
    }
}