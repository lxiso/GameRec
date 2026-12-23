using RePlays.Capture;
using RePlays.Editing;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    static class Waits {
        // every wait of these tests has a limit: a hang is a failure with a name, never a stuck run
        public static readonly TimeSpan Long = TimeSpan.FromSeconds(60);

        public static bool Gone(int pid) {
            try {
                using var p = Process.GetProcessById(pid);
                return p.HasExited;
            }
            catch (ArgumentException) {
                return true;
            }
        }

        public static async Task<bool> UntilAsync(Func<bool> condition, int seconds = 15) {
            var end = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < end) {
                if (condition()) return true;
                await Task.Delay(25);
            }
            return condition();
        }
    }

    // A tool that does nothing for two minutes and has a child that does the same: what a cancel or a timeout has to take
    // down whole. No ffmpeg needed
    sealed class LongTool {
        public string Path { get; }
        public string ChildName { get; }

        public LongTool(string dir) {
            if (OperatingSystem.IsWindows()) {
                Path = System.IO.Path.Combine(dir, "long tool.cmd");
                File.WriteAllText(Path, "@echo off\r\nping -n 120 127.0.0.1 >nul\r\n");
                ChildName = "ping";
            }
            else {
                Path = System.IO.Path.Combine(dir, "long-tool.sh");
                File.WriteAllText(Path, "#!/bin/sh\nsleep 120 &\nwait\n");
                File.SetUnixFileMode(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                ChildName = "sleep";
            }
        }

        public HashSet<int> Children() => Process.GetProcessesByName(ChildName).Select(p => { using (p) return p.Id; }).ToHashSet();
    }

    [Collection("Real FFmpeg")]
    public class BoundedProcessTests : IDisposable {
        readonly string dir = Directory.CreateDirectory(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "gr-e42-proc-" + Guid.NewGuid().ToString("N"))).FullName;
        readonly FfmpegTools tools = TestFfmpeg.Find();

        public void Dispose() {
            try { Directory.Delete(dir, true); } catch { }
        }

        [Fact]
        public async Task A_cancel_kills_the_process_and_its_children_and_throws() {
            var tool = new LongTool(dir);
            var before = tool.Children();
            using var cts = new CancellationTokenSource();
            var pid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new FfmpegProcessRunner(tool.Path, new ProcessLimits { KillGrace = TimeSpan.FromSeconds(10) }, p => pid.TrySetResult(p));
            var run = runner.RunAsync(["ignored"], _ => { }, cts.Token);
            int parent = await pid.Task.WaitAsync(Waits.Long);

            // the child exists before the cancel: the tree has two levels
            int child = 0;
            Assert.True(await Waits.UntilAsync(() => (child = tool.Children().Except(before).FirstOrDefault()) != 0), "the child of the tool never appeared");

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Waits.Long));
            Assert.True(Waits.Gone(parent), "the process is still alive");
            Assert.True(await Waits.UntilAsync(() => Waits.Gone(child)), "the child of the process is still alive");
        }

        [Fact]
        public async Task The_timeout_kills_the_tree_and_says_so() {
            var tool = new LongTool(dir);
            var before = tool.Children();
            var pid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var runner = new FfmpegProcessRunner(tool.Path, new ProcessLimits { Timeout = TimeSpan.FromSeconds(1) }, p => pid.TrySetResult(p));
            var result = await runner.RunAsync(["ignored"], null, CancellationToken.None).WaitAsync(Waits.Long);
            Assert.True(result.TimedOut);
            Assert.True(Waits.Gone(await pid.Task));
            Assert.True(await Waits.UntilAsync(() => !tool.Children().Except(before).Any()), "a child of the tool outlived the timeout");
        }

        [Fact]
        public async Task A_token_that_is_already_cancelled_starts_nothing() {
            var started = false;
            var runner = new FfmpegProcessRunner(new LongTool(dir).Path, null, _ => started = true);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync([], null, cts.Token));
            Assert.False(started);
        }

        [Fact]
        public async Task A_tool_that_does_not_exist_is_a_failed_run_not_an_exception() {
            var runner = new FfmpegProcessRunner(System.IO.Path.Combine(dir, "no such ffmpeg"));
            var result = await runner.RunAsync(["-version"], null, CancellationToken.None);
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("could not start", result.StdErr);
        }

        [Fact]
        public async Task An_argument_with_a_NUL_is_refused_before_anything_starts() {
            var runner = new FfmpegProcessRunner(new LongTool(dir).Path);
            await Assert.ThrowsAsync<ArgumentException>(() => runner.RunAsync(["a\0b"], null, CancellationToken.None));
        }

        // ffmpeg's own log at trace level is megabytes on stderr: more than any pipe, which blocks a tool nobody reads
        [Fact]
        public async Task A_noisy_stderr_is_drained_and_only_its_end_is_kept() {
            if (tools == null) return;
            var runner = new FfmpegProcessRunner(tools, new ProcessLimits { StdErrChars = 1000 });
            var result = await runner.RunAsync(["-v", "trace", "-nostdin", "-f", "lavfi", "-i", "testsrc=s=64x64:r=25:d=2", "-f", "null", "-"], null, CancellationToken.None).WaitAsync(Waits.Long);
            Assert.Equal(0, result.ExitCode);
            Assert.False(result.TimedOut);
            Assert.InRange(result.StdErr.Length, 1, 1000);
        }

        // 100 raw frames on stdout (tens of MB) with a listener: all of it is read, nothing is kept
        [Fact]
        public async Task A_flood_on_stdout_is_drained_to_the_callback() {
            if (tools == null) return;
            var runner = new FfmpegProcessRunner(tools);
            long chars = 0;
            var result = await runner.RunAsync(["-v", "error", "-nostdin", "-f", "lavfi", "-i", "color=c=red:s=320x240:r=25:d=4", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"],
                chunk => Interlocked.Add(ref chars, chunk.Length), CancellationToken.None).WaitAsync(Waits.Long);
            Assert.Equal(0, result.ExitCode);
            Assert.InRange(Interlocked.Read(ref chars), 1_000_000, long.MaxValue);
        }

        [Fact]
        public async Task A_listener_that_throws_does_not_stop_the_drain() {
            if (tools == null) return;
            var runner = new FfmpegProcessRunner(tools);
            int calls = 0;
            var result = await runner.RunAsync(["-v", "error", "-nostdin", "-f", "lavfi", "-i", "color=c=red:s=320x240:r=25:d=2", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"],
                _ => {
                    Interlocked.Increment(ref calls);
                    throw new InvalidOperationException("listener");
                }, CancellationToken.None).WaitAsync(Waits.Long);
            Assert.Equal(0, result.ExitCode);
            Assert.True(calls > 1);
        }

        [Fact]
        public async Task Progress_arrives_on_stdout_while_ffmpeg_runs() {
            if (tools == null) return;
            string source = await TestFfmpeg.MakeSourceAsync(tools, dir, "p source.mp4", 6, 30);
            var runner = new FfmpegProcessRunner(tools);
            var text = new System.Text.StringBuilder();
            var result = await runner.RunAsync(["-v", "error", "-hide_banner", "-nostdin", "-n", "-progress", "pipe:1", "-nostats", "-i", source, "-c", "copy", System.IO.Path.Combine(dir, "p out.mp4")],
                chunk => { lock (text) text.Append(chunk); }, CancellationToken.None).WaitAsync(Waits.Long);
            Assert.Equal(0, result.ExitCode);
            lock (text) Assert.Contains("progress=end", text.ToString());
        }

        // a probe that cannot be stopped would hold a cancelled export
        [Fact]
        public async Task The_probe_stops_on_cancel_and_takes_its_children_with_it() {
            var tool = new LongTool(dir);
            var before = tool.Children();
            var pid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var probe = new FfmpegExportProbe(tool.Path, p => pid.TrySetResult(p));
            using var cts = new CancellationTokenSource();
            var run = probe.ProbeAsync(System.IO.Path.Combine(dir, "x.mp4"), cts.Token);
            int parent = await pid.Task.WaitAsync(Waits.Long);
            Assert.True(await Waits.UntilAsync(() => tool.Children().Except(before).Any()));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(Waits.Long));
            Assert.True(Waits.Gone(parent));
            Assert.True(await Waits.UntilAsync(() => !tool.Children().Except(before).Any()), "a child of the probe outlived the cancel");
        }

        [Fact]
        public async Task A_probe_that_takes_too_long_is_a_failed_probe_and_is_killed() {
            var tool = new LongTool(dir);
            var before = tool.Children();
            var pid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var probe = new FfmpegExportProbe(tool.Path, p => pid.TrySetResult(p), streamsTimeout: TimeSpan.FromSeconds(1), packetsTimeout: TimeSpan.FromSeconds(1));
            var result = await probe.ProbeAsync(System.IO.Path.Combine(dir, "x.mp4"), CancellationToken.None).WaitAsync(Waits.Long);
            Assert.False(result.Ok);
            Assert.Contains("timed out", result.Error);
            Assert.True(Waits.Gone(await pid.Task));
            Assert.True(await Waits.UntilAsync(() => !tool.Children().Except(before).Any()));
            var packets = await probe.ProbePacketsAsync(System.IO.Path.Combine(dir, "x.mp4"), CancellationToken.None).WaitAsync(Waits.Long);
            Assert.Empty(packets);
        }

        [Fact]
        public async Task A_relative_or_option_like_path_is_refused_without_starting_ffprobe() {
            bool started = false;
            var probe = new FfmpegExportProbe(new LongTool(dir).Path, _ => started = true);
            Assert.False((await probe.ProbeAsync("-i", CancellationToken.None)).Ok);
            Assert.False((await probe.ProbeAsync("relative.mp4", CancellationToken.None)).Ok);
            Assert.Empty(await probe.ProbePacketsAsync("-show_streams", CancellationToken.None));
            Assert.False(started);
        }

        [Fact]
        public async Task The_probe_reads_what_FfmpegTools_reads() {
            if (tools == null) return;
            string source = await TestFfmpeg.MakeSourceAsync(tools, dir, "it's a 'source' ü.mp4", 8, 30);
            var mine = await new FfmpegExportProbe(tools).ProbeAsync(source, CancellationToken.None);
            var theirs = await tools.ProbeAsync(source);
            Assert.True(mine.Ok, mine.Error);
            Assert.Equal(theirs.FormatDuration, mine.FormatDuration);
            Assert.Equal(theirs.VideoStart, mine.VideoStart);
            Assert.Equal(theirs.VideoEnd, mine.VideoEnd);
            Assert.Equal(theirs.AudioStreams.Count, mine.AudioStreams.Count);
            Assert.True(mine.HasVideo && mine.HasAudio);
            var packets = await new FfmpegExportProbe(tools).ProbePacketsAsync(source, CancellationToken.None);
            Assert.Equal((await tools.ProbePacketsAsync(source)).Count, packets.Count);
            Assert.Contains(packets, p => p.Key);
        }

        // a recording is gigabytes: what a copy depends on is read around each cut, and says the same as reading all of it
        [Fact]
        public async Task The_keyframes_of_the_cuts_are_the_ones_a_reading_of_the_whole_file_finds() {
            if (tools == null) return;
            string source = await TestFfmpeg.MakeSourceAsync(tools, dir, "keys.mp4", 20, 30);
            var probe = new FfmpegExportProbe(tools);
            var all = await probe.ProbePacketsAsync(source, CancellationToken.None);
            double[] starts = [0, 0.4, 5, 7.1, 13.95, 19.5];
            var some = await probe.ProbeKeyframesAsync(source, starts, CancellationToken.None);
            Assert.InRange(some.Count, 1, all.Count / 5);
            foreach (double start in starts) {
                Assert.Equal(KeyframeAnalyzer.CopyLeadSeconds(all, start), KeyframeAnalyzer.CopyLeadSeconds(some, start), 3);
            }
            Assert.Empty(await probe.ProbeKeyframesAsync(source, [], CancellationToken.None));
            Assert.Empty(await probe.ProbeKeyframesAsync("keys.mp4", starts, CancellationToken.None));
        }

        [Fact]
        public async Task A_missing_media_is_a_failed_probe_with_the_reason() {
            if (tools == null) return;
            var result = await new FfmpegExportProbe(tools).ProbeAsync(System.IO.Path.Combine(dir, "nothing here.mp4"), CancellationToken.None);
            Assert.False(result.Ok);
            Assert.False(string.IsNullOrWhiteSpace(result.Error));
        }

        // stdout past the limit is refused, not cut: a half JSON would read as a shorter media
        [Fact]
        public async Task Output_past_the_capture_limit_kills_the_process_and_is_flagged() {
            if (tools == null) return;
            var run = await BoundedProcess.RunAsync(tools.Ffmpeg, ["-v", "error", "-nostdin", "-f", "lavfi", "-i", "color=c=red:s=320x240:r=25:d=60", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"],
                new ProcessLimits(), null, captureLimit: 100_000, null, CancellationToken.None).WaitAsync(Waits.Long);
            Assert.True(run.Overflow);
            Assert.True(run.StdOut.Length <= 100_000);
        }
    }

    // wraps the real runner for the tests: changes the arguments, and tells when the first progress arrived
    sealed class TunedRunner(IProcessRunner inner, Func<IReadOnlyList<string>, IReadOnlyList<string>> tune = null, Action onFirstProgress = null) : IProcessRunner {
        int fired;

        public Task<ExportProcessResult> RunAsync(IReadOnlyList<string> args, Action<string> onStdout, CancellationToken cancel) =>
            inner.RunAsync(tune?.Invoke(args) ?? args, chunk => {
                if (onFirstProgress != null && chunk.Contains("progress=") && Interlocked.Exchange(ref fired, 1) == 0) onFirstProgress();
                onStdout?.Invoke(chunk);
            }, cancel);

        // -re reads the input at its own speed: a 20 s source takes 20 s to export, so the process is certainly still alive
        // when a cancel or a timeout comes ~0.5 s after the start
        public static IReadOnlyList<string> Paced(IReadOnlyList<string> args) {
            var list = args.ToList();
            list.Insert(list.IndexOf("-i"), "-re");
            return list;
        }

        // one more output option before the output file: what an export that stopped early looks like
        public static IReadOnlyList<string> StopAfter(IReadOnlyList<string> args, double seconds) {
            var list = args.ToList();
            list.InsertRange(list.Count - 1, ["-t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            return list;
        }
    }

    // The real ExportJob with the real runner and probe, from a source in an external (read-only) root to a managed destination
    [Collection("Real FFmpeg")]
    public class ExportJobRealFfmpegTests : IDisposable {
        readonly ExportEnv env = new();
        readonly FfmpegTools tools = TestFfmpeg.Find();
        readonly List<int> pids = [];
        readonly List<ExportJobProgress> reports = [];

        public void Dispose() => env.Dispose();

        // 20 s, a keyframe every second, two audio streams, among the siblings the read-only root of the test has
        async Task<string> ExternalSourceAsync() {
            string games = Path.Combine(env.External, "Games");
            Directory.CreateDirectory(games);
            string one = await TestFfmpeg.MakeSourceAsync(tools, env.Base, "one.mp4", 20, 30);
            string media = Path.Combine(games, "match.mp4");
            var r = await tools.RunAsync(tools.Ffmpeg, ["-v", "error", "-i", one, "-i", one, "-map", "0", "-map", "1:a", "-c", "copy", media], TimeSpan.FromMinutes(1));
            Assert.Equal(0, r.ExitCode);
            File.Delete(one);
            File.WriteAllText(media + ".metadata", "{}");
            File.WriteAllText(Path.Combine(env.External, "notes.txt"), "n");
            string readOnly = Path.Combine(env.External, "locked.mp4");
            File.WriteAllText(readOnly, "ro");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            string hidden = Path.Combine(env.External, ".hidden");
            File.WriteAllText(hidden, "h");
            File.SetAttributes(hidden, FileAttributes.Hidden);
            Directory.CreateDirectory(Path.Combine(env.External, "empty"));
            return media;
        }

        string DestinationId(string which) {
            if (which == "library") return null;
            Directory.CreateDirectory(Path.Combine(env.Other, "out"));
            env.Registered.Add(new RegisteredDestination("registered", "r", Path.Combine(env.Other, "out")));
            return "registered";
        }

        string DestinationPath(string which) => which == "library" ? Path.Combine(env.Library, "Exports") : Path.Combine(env.Other, "out");

        ExportJob Job(string source, ExportRequest request, string destinationId, Func<IProcessRunner, IProcessRunner> wrap = null, ProcessLimits limits = null) {
            IProcessRunner runner = new FfmpegProcessRunner(tools, limits, pid => { lock (pids) pids.Add(pid); });
            if (wrap != null) runner = wrap(runner);
            // own gate: the shared one of the process may be held by an unrelated test for as long as it likes
            var services = new ExportJobServices {
                Destinations = env.Policy(),
                Probe = new FfmpegExportProbe(tools, pid => { lock (pids) pids.Add(pid); }),
                Runner = runner,
                Gate = new ReencodeGate(),
            };
            return new ExportJob(new ExportJobInput(source, request, destinationId), services, r => {
                lock (reports) reports.Add(r);
            });
        }

        static ExportRequest Video(VideoMode mode, string name, int[] tracks = null, params (double s, double e)[] cuts) =>
            new(ExportKind.Video, ExportTestData.Cuts(cuts), mode, tracks, "mp4", name);

        async Task<MediaProbe> ProbeAsync(string path) => await new FfmpegExportProbe(tools).ProbeAsync(path, CancellationToken.None);

        void AssertNothingLeft(string which, int published) {
            string dest = DestinationPath(which);
            var entries = Directory.Exists(dest) ? Directory.GetFileSystemEntries(dest).Select(Path.GetFileName).ToList() : [];
            Assert.Equal(published, entries.Count);
            Assert.DoesNotContain(entries, n => n.StartsWith(".gamerec-export", StringComparison.Ordinal));
        }

        void AssertAllGone() {
            int[] all;
            lock (pids) all = pids.ToArray();
            Assert.NotEmpty(all);
            Assert.All(all, pid => Assert.True(Waits.Gone(pid), $"process {pid} is still alive"));
        }

        [Theory]
        [InlineData("library")]
        [InlineData("registered")]
        public async Task One_copied_cut_is_published_and_the_external_source_is_untouched(string which) {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            string dest = DestinationId(which);
            var before = ExportEnv.Snapshot(env.External);

            var result = await Job(source, Video(VideoMode.Copy, "one cut", null, (5, 11)), dest).RunAsync().WaitAsync(Waits.Long);

            Assert.True(result.Ok, result.Code + " " + result.Detail);
            Assert.False(result.WorkspaceLeftover);
            Assert.Equal(Path.Combine(DestinationPath(which), "one cut.mp4"), result.FinalPath);
            AssertNothingLeft(which, published: 1);
            var output = await ProbeAsync(result.FinalPath);
            Assert.True(output.Ok, output.Error);
            Assert.InRange(output.FormatDuration, 5.5, 6.6);
            Assert.Equal(2, output.AudioStreams.Count);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            // the progress only went up and ended at 1
            lock (reports) {
                Assert.Equal(1, reports[^1].Fraction);
                Assert.Equal(ExportState.Done, reports[^1].State);
                Assert.Equal(reports.OrderBy(r => r.Fraction).Select(r => r.Fraction), reports.Select(r => r.Fraction));
            }
            AssertAllGone();
        }

        // notes the files that are read from end to end
        sealed class NotingProbe(FfmpegExportProbe inner) : IExportProbe {
            public System.Collections.Concurrent.ConcurrentBag<string> Whole { get; } = [];

            public Task<MediaProbe> ProbeAsync(string path, CancellationToken cancel) {
                Whole.Add(path);
                return inner.ProbeAsync(path, cancel);
            }

            public Task<IReadOnlyList<PacketInfo>> ProbePacketsAsync(string path, CancellationToken cancel) {
                Whole.Add(path);
                return inner.ProbePacketsAsync(path, cancel);
            }

            public Task<IReadOnlyList<PacketInfo>> ProbeKeyframesAsync(string path, IReadOnlyList<double> startsSec, CancellationToken cancel) => inner.ProbeKeyframesAsync(path, startsSec, cancel);
        }

        [Fact]
        public async Task The_source_of_an_export_is_never_read_from_end_to_end() {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            var probe = new NotingProbe(new FfmpegExportProbe(tools));
            var services = new ExportJobServices {
                Destinations = env.Policy(),
                Probe = probe,
                SourceProbe = new FfmpegExportProbe(tools, measureVideoSpan: false),
                Runner = new FfmpegProcessRunner(tools),
                Gate = new ReencodeGate(),
            };
            var result = await new ExportJob(new ExportJobInput(source, Video(VideoMode.Auto, "auto", null, (2.5, 6), (12, 15)), null), services, _ => { }).RunAsync().WaitAsync(Waits.Long);

            Assert.True(result.Ok, result.Code + " " + result.Detail);
            Assert.DoesNotContain(source, probe.Whole);
            Assert.InRange((await ProbeAsync(result.FinalPath)).FormatDuration, 6.3, 6.8);
        }

        [Theory]
        [InlineData("library", VideoMode.Copy)]
        [InlineData("registered", VideoMode.Reencode)]
        public async Task Several_cuts_are_joined_and_the_external_source_is_untouched(string which, VideoMode mode) {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            string dest = DestinationId(which);
            var before = ExportEnv.Snapshot(env.External);

            // out of order on purpose: the plan is normalized, the output is in the order of the source
            var result = await Job(source, Video(mode, "three cuts", null, (12, 15), (2, 6), (8, 10)), dest).RunAsync().WaitAsync(Waits.Long);

            Assert.True(result.Ok, result.Code + " " + result.Detail);
            AssertNothingLeft(which, published: 1);
            var output = await ProbeAsync(result.FinalPath);
            Assert.InRange(output.FormatDuration, 8.4, 9.8);
            Assert.Equal(2, output.AudioStreams.Count);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            AssertAllGone();
        }

        [Theory]
        [InlineData("m4a")]
        [InlineData("flac")]
        [InlineData("wav")]
        public async Task An_extra_audio_track_is_extracted_and_the_external_source_is_untouched(string format) {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            var before = ExportEnv.Snapshot(env.External);

            var request = new ExportRequest(ExportKind.AudioTracks, ExportTestData.Cuts((3, 9)), AudioTracks: [1], Format: format, DesiredName: "track two");
            var result = await Job(source, request, null).RunAsync().WaitAsync(Waits.Long);

            Assert.True(result.Ok, result.Code + " " + result.Detail);
            Assert.Equal(Path.Combine(DestinationPath("library"), "track two." + format), result.FinalPath);
            AssertNothingLeft("library", published: 1);
            var output = await ProbeAsync(result.FinalPath);
            Assert.True(output.Ok, output.Error);
            Assert.False(output.HasVideo);
            Assert.Single(output.AudioStreams);
            Assert.InRange(output.FormatDuration, 5.5, 6.6);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            AssertAllGone();
        }

        [Theory]
        [InlineData("library")]
        [InlineData("registered")]
        public async Task A_cancel_while_ffmpeg_runs_kills_it_and_leaves_nothing(string which) {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            string dest = DestinationId(which);
            var before = ExportEnv.Snapshot(env.External);
            using var cts = new CancellationTokenSource();
            var progress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // paced, so ffmpeg has ~19 s to go when its first progress arrives
            var job = Job(source, Video(VideoMode.Copy, "never", null, (0, 19)), dest,
                inner => new TunedRunner(inner, TunedRunner.Paced, () => progress.TrySetResult()));
            var run = job.RunAsync(cts.Token);
            await progress.Task.WaitAsync(Waits.Long);
            Assert.Equal(ExportState.Running, job.State);
            cts.Cancel();
            var result = await run.WaitAsync(Waits.Long);

            Assert.Equal(ExportState.Cancelled, result.State);
            Assert.Null(result.FinalPath);
            Assert.False(result.WorkspaceLeftover);
            AssertNothingLeft(which, published: 0);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            lock (reports) Assert.True(reports.All(r => r.Fraction < 1));
            AssertAllGone();
        }

        [Fact]
        public async Task A_job_cancelled_before_it_starts_runs_nothing() {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            var before = ExportEnv.Snapshot(env.External);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var result = await Job(source, Video(VideoMode.Copy, "never", null, (1, 4)), null).RunAsync(cts.Token).WaitAsync(Waits.Long);
            Assert.Equal(ExportState.Cancelled, result.State);
            Assert.False(Directory.Exists(DestinationPath("library")));
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
        }

        [Theory]
        [InlineData("library")]
        [InlineData("registered")]
        public async Task A_truncated_output_is_rejected_and_nothing_is_published(string which) {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            string dest = DestinationId(which);
            var before = ExportEnv.Snapshot(env.External);

            // ffmpeg ends cleanly at 3 s of a 10 s cut, as if it had been interrupted: exit 0, a valid but short file
            var job = Job(source, Video(VideoMode.Copy, "short", null, (2, 12)), dest, inner => new TunedRunner(inner, a => TunedRunner.StopAfter(a, 3)));
            var result = await job.RunAsync().WaitAsync(Waits.Long);

            Assert.Equal(ExportState.Failed, result.State);
            Assert.Equal("verification_rejected", result.Code);
            Assert.StartsWith("duration_off_by_", result.Detail);
            Assert.Null(result.FinalPath);
            Assert.False(result.WorkspaceLeftover);
            AssertNothingLeft(which, published: 0);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            lock (reports) Assert.True(reports.All(r => r.Fraction < 1));
            AssertAllGone();
        }

        [Fact]
        public async Task A_failing_ffmpeg_fails_the_job_with_its_message_and_the_external_source_is_untouched() {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            var before = ExportEnv.Snapshot(env.External);

            var job = Job(source, Video(VideoMode.Copy, "bad", null, (2, 5)), null, inner => new TunedRunner(inner, a => [.. a.Take(a.Count - 1), "-no_such_option_gamerec", a[^1]]));
            var result = await job.RunAsync().WaitAsync(Waits.Long);

            Assert.Equal(ExportState.Failed, result.State);
            Assert.Equal("process_failed", result.Code);
            Assert.Contains("no_such_option_gamerec", result.Detail);
            AssertNothingLeft("library", published: 0);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            AssertAllGone();
        }

        [Fact]
        public async Task A_timeout_kills_ffmpeg_and_fails_the_job_and_the_external_source_is_untouched() {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            var before = ExportEnv.Snapshot(env.External);

            var job = Job(source, Video(VideoMode.Copy, "slow", null, (0, 19)), null,
                inner => new TunedRunner(inner, TunedRunner.Paced), new ProcessLimits { Timeout = TimeSpan.FromSeconds(1) });
            var result = await job.RunAsync().WaitAsync(Waits.Long);

            Assert.Equal(ExportState.Failed, result.State);
            Assert.Equal("process_timed_out", result.Code);
            AssertNothingLeft("library", published: 0);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            AssertAllGone();
        }

        [Fact]
        public async Task A_name_that_is_taken_is_not_overwritten_by_the_real_ffmpeg() {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            string dest = DestinationPath("library");
            Directory.CreateDirectory(dest);
            string taken = Path.Combine(dest, "same.mp4");
            File.WriteAllText(taken, "not a video");
            string hash = ExportEnv.Sha(taken);

            var result = await Job(source, Video(VideoMode.Copy, "same", null, (1, 4)), null).RunAsync().WaitAsync(Waits.Long);

            Assert.True(result.Ok, result.Code + " " + result.Detail);
            Assert.Equal(Path.Combine(dest, "same (2).mp4"), result.FinalPath);
            Assert.Equal(hash, ExportEnv.Sha(taken));
            AssertAllGone();
        }
    }
}
