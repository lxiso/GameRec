using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Capture {
    public sealed record SegmentInfo(int Index, string Path, long Bytes);

    // the rolling set of segment files of the disk prototype. Pure: it only decides which files
    // are kept and which make up a save
    public sealed class SegmentRing {
        private readonly List<SegmentInfo> segments = [];
        private readonly int segmentSec;
        private readonly int capacitySec;
        private readonly int spare;

        public SegmentRing(int segmentSec, int capacitySec, int spare = 2) {
            this.segmentSec = Math.Max(1, segmentSec);
            this.capacitySec = Math.Max(this.segmentSec, capacitySec);
            this.spare = spare;
        }

        public int Count => segments.Count;
        public long FootprintBytes => segments.Sum(s => s.Bytes);
        public int MaxSegments => (int)Math.Ceiling(capacitySec / (double)segmentSec) + spare;

        public void Add(SegmentInfo s) {
            segments.RemoveAll(x => x.Index == s.Index);
            segments.Add(s);
            segments.Sort((a, b) => a.Index.CompareTo(b.Index));
        }

        // what has to be deleted so that the footprint stays at the capacity and the spare segments
        public IReadOnlyList<SegmentInfo> TakeExpired() {
            var expired = new List<SegmentInfo>();
            while (segments.Count > MaxSegments) {
                expired.Add(segments[0]);
                segments.RemoveAt(0);
            }
            return expired;
        }

        // the closed segments that cover the last seconds. The newest segment is still being written
        // and is left out, which is a cost of the backend: up to one segment of the most recent
        // footage is not in the save (reported as TailLossSec by the harness)
        public IReadOnlyList<SegmentInfo> ForSave(double lastSeconds) {
            var closed = segments.Count > 0 ? segments.Take(segments.Count - 1).ToList() : [];
            int need = (int)Math.Ceiling(lastSeconds / segmentSec);
            return closed.Skip(Math.Max(0, closed.Count - need)).ToList();
        }
    }

    // spike S1, option (c): an ffmpeg process writing rotating segments. It stands in for a backend
    // that would receive the encoded stream of libobs; here the source is synthetic, so what it
    // can show is the disk side (writes, footprint, save by concatenation, continuity), not the
    // behaviour with a real capture
    public sealed class FfmpegSegmentRecorder : IAsyncDisposable {
        private readonly FfmpegTools tools;
        private readonly string dir;
        private readonly int segmentSec;
        private readonly SegmentRing ring;
        private Process process;
        private CancellationTokenSource cts;
        private Task watcher;
        private long bytesWritten;
        private readonly List<(double T, double Bytes)> memory = [];
        private readonly Stopwatch clock = new();

        public FfmpegSegmentRecorder(FfmpegTools tools, string dir, int segmentSec, int capacitySec) {
            this.tools = tools;
            this.dir = dir;
            this.segmentSec = segmentSec;
            ring = new SegmentRing(segmentSec, capacitySec);
        }

        public long BytesWritten => Interlocked.Read(ref bytesWritten);
        public long FootprintBytes => ring.FootprintBytes;
        public double ElapsedSec => clock.Elapsed.TotalSeconds;
        public IReadOnlyList<(double T, double Bytes)> MemorySamples => memory;

        public void Start(int fps, int widthPx, int heightPx, int videoKbps) {
            Directory.CreateDirectory(dir);
            foreach (string f in Directory.GetFiles(dir, "seg_*.ts")) File.Delete(f);
            var info = new ProcessStartInfo { FileName = tools.Ffmpeg, UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (string a in new[] {
                "-v", "error", "-y", "-re",
                "-f", "lavfi", "-i", $"testsrc2=size={widthPx}x{heightPx}:rate={fps}",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
                "-c:v", "libx264", "-preset", "ultrafast", "-b:v", videoKbps + "k", "-maxrate", videoKbps + "k", "-bufsize", (videoKbps * 2) + "k",
                "-g", (fps * segmentSec).ToString(), "-keyint_min", (fps * segmentSec).ToString(), "-sc_threshold", "0", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "128k",
                "-f", "segment", "-segment_time", segmentSec.ToString(), "-segment_format", "mpegts", "-reset_timestamps", "1",
                Path.Combine(dir, "seg_%05d.ts"),
            }) info.ArgumentList.Add(a);
            process = Process.Start(info);
            // the error pipe is drained so ffmpeg never blocks on it
            _ = process.StandardError.ReadToEndAsync();
            clock.Start();
            cts = new CancellationTokenSource();
            watcher = Task.Run(() => WatchAsync(cts.Token));
        }

        private async Task WatchAsync(CancellationToken token) {
            var seen = new Dictionary<int, long>();
            while (!token.IsCancellationRequested) {
                try {
                    foreach (string path in Directory.GetFiles(dir, "seg_*.ts")) {
                        if (!int.TryParse(Path.GetFileNameWithoutExtension(path)[4..], out int index)) continue;
                        long size = new FileInfo(path).Length;
                        // a segment counts as written once it is closed, i.e. when a newer one exists
                        lock (ring) {
                            ring.Add(new SegmentInfo(index, path, size));
                            seen[index] = size;
                        }
                    }
                    lock (ring) {
                        foreach (var expired in ring.TakeExpired()) {
                            try { File.Delete(expired.Path); } catch { }
                        }
                    }
                    Interlocked.Exchange(ref bytesWritten, seen.Values.Sum());
                    try {
                        process.Refresh();
                        lock (memory) memory.Add((clock.Elapsed.TotalSeconds, process.PrivateMemorySize64));
                    }
                    catch { }
                    await Task.Delay(250, token);
                }
                catch (OperationCanceledException) { break; }
                catch (IOException) { }
            }
        }

        // the save: the last closed segments are joined by copy into one file and measured. Returns the
        // path, how long it took, and how much footage the save is short of what was asked
        public async Task<(string Path, double LatencySec, double CoveredSec)> SaveAsync(double lastSeconds, string destination) {
            var watch = Stopwatch.StartNew();
            IReadOnlyList<SegmentInfo> parts;
            lock (ring) parts = ring.ForSave(lastSeconds);
            if (parts.Count == 0) throw new InvalidOperationException("no closed segment yet");

            string list = destination + ".txt";
            await File.WriteAllLinesAsync(list, parts.Select(p => "file '" + p.Path.Replace("\\", "/") + "'"));
            var r = await tools.RunAsync(tools.Ffmpeg, [
                "-v", "error", "-y", "-f", "concat", "-safe", "0", "-i", list, "-c", "copy", "-bsf:a", "aac_adtstoasc", destination,
            ], TimeSpan.FromMinutes(2));
            File.Delete(list);
            if (r.ExitCode != 0) throw new InvalidOperationException("concat failed: " + r.StdErr);
            return (destination, watch.Elapsed.TotalSeconds, parts.Count * (double)segmentSec);
        }

        public async ValueTask DisposeAsync() {
            cts?.Cancel();
            if (watcher != null) await watcher;
            try {
                if (process != null && !process.HasExited) {
                    process.Kill(true);
                    await process.WaitForExitAsync();
                }
            }
            catch { }
            process?.Dispose();
            lock (ring) {
                foreach (string f in Directory.Exists(dir) ? Directory.GetFiles(dir, "seg_*.ts") : []) {
                    try { File.Delete(f); } catch { }
                }
            }
        }
    }

    public static class ReplayBench {
        // runs the disk prototype for a while, saves a few times and measures. The RAM backend is
        // the libobs replay buffer and cannot be run without libobs, so it is reported as not measured
        public static async Task<IReadOnlyList<BenchRun>> RunAsync(FfmpegTools tools, string workDir, int bufferSec, int runSec, int saves, int fps = 30, int videoKbps = 4000, int segmentSec = 2) {
            var runs = new List<BenchRun> {
                new("ram", bufferSec, fps, videoKbps, new LatencyStats(0, 0, 0, 0), null, null, null, null, false,
                    "the replay_buffer output of libobs is not available in this harness (no libobs headless wiring); run the app build with libobs to measure it"),
            };

            await using var recorder = new FfmpegSegmentRecorder(tools, Path.Combine(workDir, "segments"), segmentSec, bufferSec);
            recorder.Start(fps, 1280, 720, videoKbps);
            var latencies = new List<double>();
            string last = null;
            double lastCovered = 0;
            double steadyStart = -1;
            long steadyBytesAtStart = 0;

            double interval = Math.Max(1, (runSec - bufferSec) / (double)Math.Max(1, saves));
            while (recorder.ElapsedSec < bufferSec + segmentSec) await Task.Delay(250);
            steadyStart = recorder.ElapsedSec;
            steadyBytesAtStart = recorder.BytesWritten;

            for (int i = 0; i < saves; i++) {
                string dst = Path.Combine(workDir, $"save{i}.mp4");
                var (path, latency, covered) = await recorder.SaveAsync(bufferSec, dst);
                latencies.Add(latency);
                if (last != null) File.Delete(last);
                last = path;
                lastCovered = covered;
                await Task.Delay(TimeSpan.FromSeconds(interval));
            }
            double steadySec = recorder.ElapsedSec - steadyStart;
            // the segments are deleted as they expire, so the written total is the sum of what was seen;
            // the harness counts every closed segment once through the watcher's last observation
            long written = recorder.BytesWritten - steadyBytesAtStart;
            double perMinute = steadySec > 5 ? written / steadySec * 60 : double.NaN;

            ContinuityReport continuity = null;
            if (last != null) {
                var packets = await tools.ProbePacketsAsync(last);
                var probe = await tools.ProbeAsync(last);
                double? av = probe.AudioStart != null && probe.VideoStreamStart != null ? probe.AudioStart - probe.VideoStreamStart : null;
                continuity = ContinuityAnalyzer.Analyze(packets, fps, lastCovered, av);
            }
            double peak, baseline;
            lock (recorder.MemorySamples) {
                peak = recorder.MemorySamples.Count == 0 ? 0 : recorder.MemorySamples.Max(m => m.Bytes);
                // what the process held in its first seconds, before the buffer had anything in it
                var early = recorder.MemorySamples.Where(m => m.T <= 2).Select(m => m.Bytes).ToList();
                baseline = early.Count == 0 ? 0 : early.Min();
            }
            runs.Add(new BenchRun("disk-ffmpeg-segments", bufferSec, fps, videoKbps, Stats.Latency(latencies), continuity,
                peak, double.IsNaN(perMinute) ? null : perMinute, recorder.FootprintBytes, true,
                $"synthetic source, {segmentSec}s segments, the newest open segment is not part of a save (tail up to {segmentSec}s); steady window {steadySec:0.#}s") { BaselinePrivateBytes = baseline });
            if (last != null) File.Delete(last);
            return runs;
        }
    }
}