using RePlays.Capture;
using RePlays.Editing;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    static class Probes {
        public static MediaProbe Media(double duration, int audio = 1) => new(true, duration, true, audio > 0, "h264", "yuv420p", 0, duration, null) {
            AudioStart = 0,
            AudioStreams = Enumerable.Range(0, audio).Select(i => new AudioStreamInfo(i, i + 1, "aac", 2, null, duration, 0)).ToList(),
        };
    }

    // answers what ffprobe would: the source by its path, anything else is an output
    sealed class FakeExportProbe(List<string> log) : IExportProbe {
        public string Source;
        public MediaProbe SourceProbe = Probes.Media(30);
        public Func<string, MediaProbe> Output = _ => Probes.Media(10);
        // runs when an output is probed (a swap of the destination, a cancel)
        public Action<string> OnOutput;
        public IReadOnlyList<PacketInfo> Packets = [];

        public Task<MediaProbe> ProbeAsync(string path, CancellationToken cancel) {
            if (path == Source) {
                lock (log) log.Add("probe-source");
                return Task.FromResult(SourceProbe);
            }
            lock (log) log.Add("probe-output");
            OnOutput?.Invoke(path);
            return Task.FromResult(Output(path));
        }

        public Task<IReadOnlyList<PacketInfo>> ProbePacketsAsync(string path, CancellationToken cancel) {
            lock (log) log.Add("probe-packets");
            return Task.FromResult(Packets);
        }
    }

    // stands for ffmpeg: by default it reads the file after -i, creates the last argument (the way -n would: never over an
    // existing file) and prints a block of progress
    sealed class FakeExportRunner(List<string> log) : IProcessRunner {
        public List<IReadOnlyList<string>> Calls { get; } = [];
        public Func<IReadOnlyList<string>, Action<string>, CancellationToken, Task<ExportProcessResult>> Script;
        int active;
        int maxActive;
        public int MaxActive => maxActive;

        public async Task<ExportProcessResult> RunAsync(IReadOnlyList<string> args, Action<string> onStdout, CancellationToken cancel) {
            int now = Interlocked.Increment(ref active);
            int seen;
            while ((seen = maxActive) < now && Interlocked.CompareExchange(ref maxActive, now, seen) != seen) { }
            try {
                lock (Calls) {
                    Calls.Add(args);
                    lock (log) log.Add("run");
                }
                if (Script != null) return await Script(args, onStdout, cancel);
                return Default(args, onStdout);
            }
            finally {
                Interlocked.Decrement(ref active);
            }
        }

        public static ExportProcessResult Default(IReadOnlyList<string> args, Action<string> onStdout) {
            int i = args.ToList().IndexOf("-i");
            File.ReadAllBytes(args[i + 1]);
            using (var file = new FileStream(args[^1], FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write([1, 2, 3], 0, 3);
            onStdout("out_time_us=5000000\nprogress=end\n");
            return new ExportProcessResult(0);
        }
    }

    // a path inspector that calls a hook for each path it is asked about
    sealed class HookInspector(Action<string> hook) : IPathInspector {
        public PathEntryKind Inspect(string fullPath) {
            hook(fullPath);
            return DiskPathInspector.Instance.Inspect(fullPath);
        }
    }

    // a source in an external root, the fakes, and everything a job needs, in one real temporary folder
    sealed class JobRig : IDisposable {
        public ExportEnv Env { get; } = new();
        public string Media { get; }
        public List<string> Log { get; } = [];
        public FakeExportProbe Probe { get; }
        public FakeExportRunner Runner { get; }
        public ReencodeGate Gate { get; } = new();
        public List<ExportJobProgress> Reports { get; } = [];
        public ExportWorkspaceOptions Workspace { get; set; } = new() { Wait = _ => { } };
        public INoReplaceMover Mover { get; set; }
        // true: every Job() builds its own ExportJobServices without a Gate, so only the default can make them share a queue
        public bool UseProcessGate { get; set; }

        public JobRig(bool inLibrary = false) {
            if (inLibrary) {
                Media = Path.Combine(Env.Library, "Games", "clip.mp4");
                Directory.CreateDirectory(Path.GetDirectoryName(Media));
                File.WriteAllText(Media, "the library media");
                File.WriteAllText(Media + ".metadata", "{}");
            }
            else {
                Media = ExportExternalSourceTests.BuildExternal(Env);
            }
            Probe = new FakeExportProbe(Log) { Source = Media };
            Runner = new FakeExportRunner(Log);
        }

        // where a destination is: the Exports folder of the library, or a folder the host registered
        public string DestPath(string which) => which == "library" ? Path.Combine(Env.Library, "Exports") : Path.Combine(Env.Other, "out");

        public string Destination(string which) {
            if (which == "registered") {
                Directory.CreateDirectory(DestPath(which));
                Env.Registered.Add(new RegisteredDestination("registered", "r", DestPath(which)));
                return "registered";
            }
            Env.Dest(null, Media);
            return null;
        }

        public static ExportRequest Cut(double start = 10, double end = 20, VideoMode mode = VideoMode.Copy, string name = "match") =>
            new(ExportKind.Video, new EditPlan("m", [new EditSegment(start, end)]), mode, null, "mp4", name);

        public ExportJob Job(ExportRequest request = null, string destinationId = null, string source = null, string jobId = null) {
            var workspace = new ExportWorkspaceOptions {
                Wait = Workspace.Wait, Inspector = Workspace.Inspector, Ids = Workspace.Ids, Mover = Mover ?? Workspace.Mover,
            };
            var services = UseProcessGate
                ? new ExportJobServices { Destinations = Env.Policy(), Probe = Probe, Runner = Runner, Workspace = workspace }
                : new ExportJobServices { Destinations = Env.Policy(), Probe = Probe, Runner = Runner, Gate = Gate, Workspace = workspace };
            return new ExportJob(new ExportJobInput(source ?? Media, request ?? Cut(), destinationId, jobId), services, r => {
                lock (Reports) Reports.Add(r);
            });
        }

        public void Dispose() => Env.Dispose();
    }

    public class ExportJobTests {
        static string[] Entries(string folder) => Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        [Fact]
        public async Task A_job_goes_through_the_states_in_order_and_publishes_one_file() {
            using var rig = new JobRig();
            var job = rig.Job();
            Assert.Equal(ExportState.Queued, job.State);

            var result = await job.RunAsync();

            Assert.True(result.Ok, result.Code + " " + result.Detail);
            Assert.Null(result.Code);
            Assert.Equal(Path.Combine(rig.DestPath("library"), "match.mp4"), result.FinalPath);
            Assert.Equal(["match.mp4"], Entries(rig.DestPath("library")));
            Assert.False(result.WorkspaceLeftover);
            // each stage in its place: the source and the plan, the process, the output, and only then the file
            Assert.Equal(["probe-source", "run", "probe-output"], rig.Log);
            var states = rig.Reports.Select(r => r.State).Distinct().ToList();
            Assert.Equal([ExportState.Queued, ExportState.Running, ExportState.Verifying, ExportState.Publishing, ExportState.Done], states);
            Assert.Equal(ExportState.Done, job.State);
        }

        [Fact]
        public async Task A_job_runs_once() {
            using var rig = new JobRig();
            var job = rig.Job();
            await job.RunAsync();
            await Assert.ThrowsAsync<InvalidOperationException>(() => job.RunAsync());
        }

        [Fact]
        public void Failure_codes_are_stable_and_distinct() {
            string[] expected = [
                null, "invalid_source", "invalid_request", "destination_rejected", "unknown_destination", "destination_not_writable",
                "destination_changed", "workspace_unavailable", "arguments_rejected", "list_failed", "process_failed", "process_timed_out",
                "output_missing", "verification_rejected", "invalid_name", "name_exhausted", "publish_failed", "publish_not_supported",
                "encoder_in_use", "unexpected",
            ];
            var all = Enum.GetValues<ExportFailure>();
            Assert.Equal(expected, all.Select(ExportFailureCodes.Of).ToArray());
            Assert.Equal(all.Length - 1, expected.Where(c => c != null).Distinct().Count());
        }

        // ---- what the job accepts ----------------------------------------------------------------------------------

        [Theory]
        [InlineData("relative/match.mp4")]
        [InlineData("-i")]
        [InlineData("")]
        public async Task A_source_that_is_not_an_absolute_path_is_refused_before_anything_runs(string source) {
            using var rig = new JobRig();
            var result = await rig.Job(source: source).RunAsync();
            Assert.Equal(ExportFailure.InvalidSource, result.Failure);
            Assert.Empty(rig.Log);
            Assert.Empty(rig.Runner.Calls);
        }

        [Fact]
        public async Task A_missing_file_a_folder_a_parent_segment_and_a_path_in_a_working_folder_are_not_a_source() {
            using var rig = new JobRig();
            string folder = Path.GetDirectoryName(rig.Media);
            string inside = Path.Combine(rig.Env.Other, ExportWorkspace.FolderPrefix + "abc", "x.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(inside));
            File.WriteAllText(inside, "x");
            foreach (string source in new[] { Path.Combine(folder, "gone.mp4"), folder, Path.Combine(folder, "..", "Games", "match.mp4"), inside }) {
                var result = await rig.Job(source: source).RunAsync();
                Assert.Equal(ExportFailure.InvalidSource, result.Failure);
            }
            Assert.Empty(rig.Log);
        }

        [Fact]
        public async Task A_request_the_validator_refuses_fails_with_its_reason_and_creates_nothing() {
            using var rig = new JobRig();
            var result = await rig.Job(JobRig.Cut(40, 50)).RunAsync();
            Assert.Equal(ExportState.Failed, result.State);
            Assert.Equal(ExportFailure.InvalidRequest, result.Failure);
            Assert.Equal(EditReasons.OutOfRange, result.Detail);
            Assert.Equal(["probe-source"], rig.Log);
            // not even the Exports folder of the library: the destination is resolved after the request is accepted
            Assert.False(Directory.Exists(rig.DestPath("library")));
        }

        [Fact]
        public async Task A_destination_is_an_id_and_a_path_in_its_place_is_unknown() {
            using var rig = new JobRig();
            string other = Path.Combine(rig.Env.Other, "chosen");
            Directory.CreateDirectory(other);
            var result = await rig.Job(destinationId: other).RunAsync();
            Assert.Equal(ExportFailure.UnknownDestination, result.Failure);
            Assert.Equal(DestinationFailure.UnknownDestination, result.DestinationFailure);
            Assert.Empty(Entries(other));
            Assert.Empty(rig.Runner.Calls);
        }

        [Fact]
        public async Task A_destination_beside_the_media_is_refused_and_the_external_root_is_untouched() {
            using var rig = new JobRig();
            var before = ExportEnv.Snapshot(rig.Env.External);
            rig.Env.Registered.Add(new RegisteredDestination("beside", "b", Path.GetDirectoryName(rig.Media)));
            var result = await rig.Job(destinationId: "beside").RunAsync();
            Assert.Equal(ExportFailure.DestinationRejected, result.Failure);
            Assert.Equal(DestinationFailure.DestinationInsideExternalRoot, result.DestinationFailure);
            Assert.Equal(before, ExportEnv.Snapshot(rig.Env.External));
            Assert.Empty(rig.Runner.Calls);
        }

        // ---- the process and the output ----------------------------------------------------------------------------

        [Fact]
        public async Task A_process_that_fails_publishes_nothing_and_leaves_no_working_folder() {
            using var rig = new JobRig();
            rig.Runner.Script = (args, _, _) => {
                File.WriteAllText(args[^1], "half");
                return Task.FromResult(new ExportProcessResult(1, false, "Invalid data found"));
            };
            var result = await rig.Job().RunAsync();
            Assert.Equal(ExportState.Failed, result.State);
            Assert.Equal(ExportFailure.ProcessFailed, result.Failure);
            Assert.Contains("Invalid data found", result.Detail);
            Assert.Empty(Entries(rig.DestPath("library")));
            Assert.DoesNotContain("probe-output", rig.Log);
        }

        [Fact]
        public async Task A_timeout_is_its_own_failure() {
            using var rig = new JobRig();
            rig.Runner.Script = (_, _, _) => Task.FromResult(new ExportProcessResult(-1, TimedOut: true));
            var result = await rig.Job().RunAsync();
            Assert.Equal(ExportFailure.ProcessTimedOut, result.Failure);
            Assert.Empty(Entries(rig.DestPath("library")));
        }

        [Fact]
        public async Task A_process_that_ends_well_without_an_output_is_a_failure() {
            using var rig = new JobRig();
            rig.Runner.Script = (_, _, _) => Task.FromResult(new ExportProcessResult(0));
            var result = await rig.Job().RunAsync();
            Assert.Equal(ExportFailure.OutputMissing, result.Failure);
            Assert.Empty(Entries(rig.DestPath("library")));
        }

        [Fact]
        public async Task An_output_the_verifier_rejects_is_never_published() {
            using var rig = new JobRig();
            rig.Probe.Output = _ => Probes.Media(3);
            var result = await rig.Job().RunAsync();
            Assert.Equal(ExportFailure.VerificationRejected, result.Failure);
            Assert.StartsWith("duration_off_by_", result.Detail);
            Assert.Empty(Entries(rig.DestPath("library")));
        }

        [Fact]
        public async Task An_exception_of_the_runner_is_a_failure_with_a_stable_code_and_the_folder_is_cleaned() {
            using var rig = new JobRig();
            rig.Runner.Script = (args, _, _) => {
                File.WriteAllText(args[^1], "half");
                throw new InvalidOperationException("boom");
            };
            var result = await rig.Job().RunAsync();
            Assert.Equal(ExportState.Failed, result.State);
            Assert.Equal(ExportFailure.Unexpected, result.Failure);
            Assert.Equal("unexpected", result.Code);
            Assert.Contains("boom", result.Detail);
            Assert.Empty(Entries(rig.DestPath("library")));
        }

        // ---- cancellation, state by state --------------------------------------------------------------------------

        [Fact]
        public async Task A_token_that_is_already_cancelled_ends_the_job_before_anything_is_read() {
            using var rig = new JobRig();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var result = await rig.Job().RunAsync(cts.Token);
            Assert.Equal(ExportState.Cancelled, result.State);
            Assert.Equal(ExportFailure.None, result.Failure);
            Assert.Empty(rig.Log);
            Assert.False(Directory.Exists(rig.DestPath("library")));
        }

        [Fact]
        public async Task Cancelling_while_the_process_runs_stops_it_and_removes_the_partial_output() {
            using var rig = new JobRig();
            using var cts = new CancellationTokenSource();
            var started = new TaskCompletionSource();
            rig.Runner.Script = async (args, _, ct) => {
                File.WriteAllText(args[^1], "partial");
                started.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return new ExportProcessResult(0);
            };
            var run = rig.Job().RunAsync(cts.Token);
            await started.Task;
            cts.Cancel();
            var result = await run;
            Assert.Equal(ExportState.Cancelled, result.State);
            Assert.Empty(Entries(rig.DestPath("library")));
            Assert.DoesNotContain("probe-output", rig.Log);
        }

        [Fact]
        public async Task Cancelling_while_the_output_is_verified_publishes_nothing() {
            using var rig = new JobRig();
            using var cts = new CancellationTokenSource();
            // the probe does not look at the token: the job does, before it publishes
            rig.Probe.OnOutput = _ => cts.Cancel();
            var result = await rig.Job().RunAsync(cts.Token);
            Assert.Equal(ExportState.Cancelled, result.State);
            Assert.Equal(ExportState.Verifying, rig.Reports[^2].State);
            Assert.Empty(Entries(rig.DestPath("library")));
        }

        [Fact]
        public async Task Cancelling_while_publishing_but_before_the_move_publishes_nothing() {
            using var rig = new JobRig();
            using var cts = new CancellationTokenSource();
            string target = Path.Combine(rig.DestPath("library"), "match.mp4");
            rig.Workspace = new ExportWorkspaceOptions { Wait = _ => { }, Inspector = new HookInspector(p => { if (p == target) cts.Cancel(); }) };
            var result = await rig.Job().RunAsync(cts.Token);
            Assert.Equal(ExportState.Cancelled, result.State);
            Assert.Equal(ExportState.Publishing, rig.Reports[^2].State);
            Assert.Empty(Entries(rig.DestPath("library")));
        }

        [Fact]
        public async Task A_cancel_after_the_move_does_not_undo_it() {
            using var rig = new JobRig();
            using var cts = new CancellationTokenSource();
            rig.Mover = new HookedMover(_ => cts.Cancel());
            var result = await rig.Job().RunAsync(cts.Token);
            Assert.Equal(ExportState.Done, result.State);
            Assert.Equal(["match.mp4"], Entries(rig.DestPath("library")));
        }

        // ---- the gate: one re-encode at a time ---------------------------------------------------------------------

        [Fact]
        public async Task Reencodes_run_one_at_a_time_and_a_copy_does_not_wait_for_them() {
            using var rig = new JobRig();
            var release = new TaskCompletionSource();
            var first = new TaskCompletionSource();
            int encoding = 0, maxEncoding = 0;
            bool taken = false;
            rig.Runner.Script = async (args, on, ct) => {
                if (!args.Contains("libx264")) return FakeExportRunner.Default(args, on);
                int now = Interlocked.Increment(ref encoding);
                maxEncoding = Math.Max(maxEncoding, now);
                // only the first re-encode waits: it holds the gate until the test lets it go
                if (!taken) {
                    taken = true;
                    first.SetResult();
                    await release.Task;
                }
                Interlocked.Decrement(ref encoding);
                return FakeExportRunner.Default(args, on);
            };
            var a = rig.Job(JobRig.Cut(mode: VideoMode.Reencode, name: "a")).RunAsync();
            await first.Task;
            Assert.True(rig.Gate.Busy);
            var b = rig.Job(JobRig.Cut(mode: VideoMode.Reencode, name: "b")).RunAsync();
            var copy = await rig.Job(JobRig.Cut(mode: VideoMode.Copy, name: "c")).RunAsync();
            Assert.Equal(ExportState.Done, copy.State);
            Assert.False(b.IsCompleted);
            release.SetResult();
            Assert.True((await a).Ok);
            Assert.True((await b).Ok);
            Assert.Equal(1, maxEncoding);
            Assert.False(rig.Gate.Busy);
            Assert.Equal(["a.mp4", "b.mp4", "c.mp4"], Entries(rig.DestPath("library")));
        }

        [Fact]
        public async Task A_job_waiting_for_the_gate_is_cancelled_while_queued_and_the_gate_stays_usable() {
            using var rig = new JobRig();
            var release = new TaskCompletionSource();
            var first = new TaskCompletionSource();
            rig.Runner.Script = async (args, on, ct) => {
                if (!first.Task.IsCompleted) {
                    first.SetResult();
                    await release.Task;
                }
                return FakeExportRunner.Default(args, on);
            };
            var a = rig.Job(JobRig.Cut(mode: VideoMode.Reencode, name: "a")).RunAsync();
            await first.Task;
            using var cts = new CancellationTokenSource();
            var queued = rig.Job(JobRig.Cut(mode: VideoMode.Reencode, name: "b"));
            var b = queued.RunAsync(cts.Token);
            cts.Cancel();
            var result = await b;
            Assert.Equal(ExportState.Cancelled, result.State);
            Assert.Equal(1, rig.Runner.Calls.Count);
            release.SetResult();
            Assert.True((await a).Ok);
            Assert.True((await rig.Job(JobRig.Cut(mode: VideoMode.Reencode, name: "c")).RunAsync()).Ok);
            Assert.Equal(["a.mp4", "c.mp4"], Entries(rig.DestPath("library")));
        }

        [Fact]
        public async Task Services_built_apart_without_a_gate_share_the_process_queue() {
            using var rig = new JobRig { UseProcessGate = true };
            Assert.Same(ReencodeGate.Shared, new ExportJobServices { Destinations = rig.Env.Policy(), Probe = rig.Probe, Runner = rig.Runner }.Gate);
            var release = new TaskCompletionSource();
            var first = new TaskCompletionSource();
            int encoding = 0, maxEncoding = 0;
            bool taken = false;
            rig.Runner.Script = async (args, on, ct) => {
                if (!args.Contains("libx264")) return FakeExportRunner.Default(args, on);
                int now = Interlocked.Increment(ref encoding);
                maxEncoding = Math.Max(maxEncoding, now);
                if (!taken) {
                    taken = true;
                    first.SetResult();
                    await release.Task;
                }
                Interlocked.Decrement(ref encoding);
                return FakeExportRunner.Default(args, on);
            };
            try {
                var a = rig.Job(JobRig.Cut(mode: VideoMode.Reencode, name: "a")).RunAsync();
                await first.Task;
                Assert.True(ReencodeGate.Shared.Busy);
                var queued = rig.Job(JobRig.Cut(mode: VideoMode.Reencode, name: "b"));
                var b = queued.RunAsync();
                var copy = await rig.Job(JobRig.Cut(mode: VideoMode.Copy, name: "c")).RunAsync();
                Assert.Equal(ExportState.Done, copy.State);
                Assert.Equal(ExportState.Queued, queued.State);
                Assert.False(b.IsCompleted);
                release.SetResult();
                Assert.True((await a).Ok);
                Assert.True((await b).Ok);
                Assert.Equal(1, maxEncoding);
            }
            finally {
                release.TrySetResult();
            }
            Assert.False(ReencodeGate.Shared.Busy);
        }

        [Fact]
        public async Task A_job_cancelled_in_the_process_queue_does_not_leak_the_lease() {
            using var rig = new JobRig { UseProcessGate = true };
            var release = new TaskCompletionSource();
            var first = new TaskCompletionSource();
            rig.Runner.Script = async (args, on, ct) => {
                if (!first.Task.IsCompleted) {
                    first.SetResult();
                    await release.Task;
                }
                return FakeExportRunner.Default(args, on);
            };
            try {
                var a = rig.Job(JobRig.Cut(mode: VideoMode.Reencode, name: "a")).RunAsync();
                await first.Task;
                using var cts = new CancellationTokenSource();
                var b = rig.Job(JobRig.Cut(mode: VideoMode.Reencode, name: "b")).RunAsync(cts.Token);
                cts.Cancel();
                Assert.Equal(ExportState.Cancelled, (await b).State);
                Assert.True(ReencodeGate.Shared.Busy);
                release.SetResult();
                Assert.True((await a).Ok);
                Assert.False(ReencodeGate.Shared.Busy);
                Assert.True((await rig.Job(JobRig.Cut(mode: VideoMode.Reencode, name: "c")).RunAsync()).Ok);
            }
            finally {
                release.TrySetResult();
            }
            Assert.False(ReencodeGate.Shared.Busy);
            Assert.Equal(["a.mp4", "c.mp4"], Entries(rig.DestPath("library")));
        }

        [Fact]
        public async Task Auto_becomes_a_copy_when_the_keyframe_is_at_the_start_and_a_reencode_when_it_is_far() {
            using var rig = new JobRig();
            bool busy = false;
            string[] seen = null;
            rig.Runner.Script = (args, on, ct) => {
                busy = rig.Gate.Busy;
                seen = args.ToArray();
                return Task.FromResult(FakeExportRunner.Default(args, on));
            };
            rig.Probe.Packets = [new PacketInfo(0, 0.03, true), new PacketInfo(10, 0.03, true)];
            Assert.True((await rig.Job(JobRig.Cut(mode: VideoMode.Auto, name: "near")).RunAsync()).Ok);
            Assert.False(busy);
            Assert.Contains("copy", seen);

            rig.Probe.Packets = [new PacketInfo(0, 0.03, true), new PacketInfo(5, 0.03, false)];
            Assert.True((await rig.Job(JobRig.Cut(mode: VideoMode.Auto, name: "far")).RunAsync()).Ok);
            Assert.True(busy);
            Assert.Contains("libx264", seen);
            Assert.Contains("probe-packets", rig.Log);
        }

        // ---- publish -----------------------------------------------------------------------------------------------

        [Fact]
        public async Task A_name_already_in_the_destination_gets_a_suffix_and_the_old_file_is_not_touched() {
            using var rig = new JobRig();
            string old = Path.Combine(rig.Env.Dest(null, rig.Media).Path, "match.mp4");
            File.WriteAllText(old, "already there");
            string hash = ExportEnv.Sha(old);
            var result = await rig.Job().RunAsync();
            Assert.True(result.Ok);
            Assert.Equal(Path.Combine(rig.DestPath("library"), "match (2).mp4"), result.FinalPath);
            Assert.Equal(hash, ExportEnv.Sha(old));
            Assert.Equal(["match (2).mp4", "match.mp4"], Entries(rig.DestPath("library")));
        }

        [Theory]
        [InlineData(MoveFailure.Other, ExportFailure.PublishFailed)]
        [InlineData(MoveFailure.CrossDevice, ExportFailure.PublishFailed)]
        [InlineData(MoveFailure.NotSupported, ExportFailure.PublishNotSupported)]
        public async Task A_publish_that_fails_leaves_nothing_in_the_destination(MoveFailure failure, ExportFailure expected) {
            using var rig = new JobRig();
            rig.Mover = new ScriptedMover((_, _, _) => MoveOutcome.Failed(failure, 5));
            var result = await rig.Job().RunAsync();
            Assert.Equal(ExportState.Failed, result.State);
            Assert.Equal(expected, result.Failure);
            Assert.Null(result.FinalPath);
            Assert.Empty(Entries(rig.DestPath("library")));
            Assert.False(result.WorkspaceLeftover);
        }

        [Fact]
        public async Task Ninety_nine_names_taken_is_a_failure_and_nothing_is_replaced() {
            using var rig = new JobRig();
            var dest = rig.Env.Dest(null, rig.Media).Path;
            File.WriteAllText(Path.Combine(dest, "match.mp4"), "0");
            for (int n = 2; n <= 99; n++) File.WriteAllText(Path.Combine(dest, $"match ({n}).mp4"), n.ToString());
            var result = await rig.Job().RunAsync();
            Assert.Equal(ExportFailure.NameExhausted, result.Failure);
            Assert.Equal(99, Entries(dest).Length);
        }

        [Theory]
        [InlineData("library")]
        [InlineData("registered")]
        public async Task A_destination_that_changes_between_the_verification_and_the_publish_gets_nothing(string which) {
            using var rig = new JobRig();
            string id = rig.Destination(which);
            LibraryRoot late = null;
            // the verification is the last thing that happens before the publish: the folder becomes a root the library only reads
            rig.Probe.OnOutput = _ => {
                late = new LibraryRoot { Id = "late", Kind = RootKind.External, Path = rig.DestPath(which) };
                rig.Env.Roots.Add(late);
            };
            var result = await rig.Job(destinationId: id).RunAsync();
            rig.Env.Roots.Remove(late);
            Assert.Equal(ExportState.Failed, result.State);
            Assert.Equal(ExportFailure.DestinationChanged, result.Failure);
            Assert.Equal(DestinationFailure.DestinationChanged, result.DestinationFailure);
            Assert.Null(result.FinalPath);
            Assert.Empty(Entries(rig.DestPath(which)));
        }

        // ---- the working folder ------------------------------------------------------------------------------------

        [Fact]
        public async Task A_stranger_in_the_working_folder_is_reported_and_the_published_file_stays_published() {
            using var rig = new JobRig();
            rig.Runner.Script = (args, on, ct) => {
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(args[^1]), "stranger.txt"), "not ours");
                return Task.FromResult(FakeExportRunner.Default(args, on));
            };
            var result = await rig.Job().RunAsync();
            Assert.Equal(ExportState.Done, result.State);
            Assert.True(result.WorkspaceLeftover);
            Assert.True(File.Exists(result.FinalPath));
            string folder = Directory.GetDirectories(rig.DestPath("library"), ExportWorkspace.FolderPrefix + "*").Single();
            Assert.Equal("not ours", File.ReadAllText(Path.Combine(folder, "stranger.txt")));
        }

        [Fact]
        public async Task A_job_that_fails_with_a_stranger_in_the_folder_reports_the_failure_and_the_leftover() {
            using var rig = new JobRig();
            rig.Runner.Script = (args, on, ct) => {
                File.WriteAllText(Path.Combine(Path.GetDirectoryName(args[^1]), "stranger.txt"), "not ours");
                return Task.FromResult(new ExportProcessResult(2));
            };
            var result = await rig.Job().RunAsync();
            Assert.Equal(ExportFailure.ProcessFailed, result.Failure);
            Assert.True(result.WorkspaceLeftover);
        }

        [Fact]
        public async Task The_list_of_the_concat_is_written_once_at_the_registered_path_and_the_steps_run_in_order() {
            using var rig = new JobRig();
            var request = new ExportRequest(ExportKind.Video, new EditPlan("m", [new EditSegment(0, 5), new EditSegment(10, 15)]), VideoMode.Copy, null, "mp4", "joined");
            string listText = null;
            string listPath = null;
            rig.Runner.Script = (args, on, ct) => {
                if (args.Contains("concat")) {
                    listPath = args[args.ToList().IndexOf("-i") + 1];
                    listText = File.ReadAllText(listPath);
                    // the list is closed before the step reads it, and the pieces exist
                    File.WriteAllBytes(args[^1], [1]);
                    on("out_time_us=10000000\nprogress=end\n");
                    return Task.FromResult(new ExportProcessResult(0));
                }
                return Task.FromResult(FakeExportRunner.Default(args, on));
            };
            var result = await rig.Job(request).RunAsync();
            Assert.True(result.Ok, result.Code + " " + result.Detail);
            Assert.Equal(3, rig.Runner.Calls.Count);
            var pieces = rig.Runner.Calls.Take(2).Select(c => c[^1]).ToList();
            Assert.Equal(["seg000.mp4", "seg001.mp4"], pieces.Select(Path.GetFileName));
            Assert.Equal(ExportArgs.ConcatList(pieces, OperatingSystem.IsWindows()), listText);
            Assert.Equal("concat.txt", Path.GetFileName(listPath));
            Assert.Equal(["joined.mp4"], Entries(rig.DestPath("library")));
        }

        [Fact]
        public async Task A_list_that_already_exists_is_never_overwritten() {
            using var rig = new JobRig();
            var request = new ExportRequest(ExportKind.Video, new EditPlan("m", [new EditSegment(0, 5), new EditSegment(10, 15)]), VideoMode.Copy, null, "mp4", "joined");
            rig.Runner.Script = (args, on, ct) => {
                // something takes the name of the list while the pieces are cut
                string list = Path.Combine(Path.GetDirectoryName(args[^1]), "concat.txt");
                if (!File.Exists(list)) File.WriteAllText(list, "stray");
                return Task.FromResult(FakeExportRunner.Default(args, on));
            };
            var result = await rig.Job(request).RunAsync();
            Assert.Equal(ExportFailure.ListFailed, result.Failure);
            // the join never ran
            Assert.Equal(2, rig.Runner.Calls.Count);
            Assert.Empty(Entries(rig.DestPath("library")));
        }

        // ---- progress ----------------------------------------------------------------------------------------------

        [Fact]
        public async Task Progress_never_goes_back_stays_below_one_until_done_and_crosses_the_steps_of_a_job() {
            using var rig = new JobRig();
            var request = new ExportRequest(ExportKind.Video, new EditPlan("m", [new EditSegment(0, 5), new EditSegment(10, 15)]), VideoMode.Copy, null, "mp4", "joined");
            rig.Runner.Script = (args, on, ct) => {
                // out of order, N/A, a line cut in two, a regression and the end
                on("out_time_us=3000000\nout_time_us=N/A\nout_ti");
                on("me_us=1000000\nout_time_us=4000000\n");
                File.WriteAllBytes(args[^1], [1]);
                on("progress=end\n");
                return Task.FromResult(new ExportProcessResult(0));
            };
            var result = await rig.Job(request).RunAsync();
            Assert.True(result.Ok, result.Code + " " + result.Detail);
            var fractions = rig.Reports.Select(r => r.Fraction).ToList();
            Assert.Equal(fractions.OrderBy(f => f), fractions);
            var last = rig.Reports[^1];
            Assert.Equal(ExportState.Done, last.State);
            Assert.Equal(1, last.Fraction);
            Assert.All(rig.Reports.SkipLast(1), r => Assert.True(r.Fraction < 1));
            Assert.Contains(rig.Reports, r => r.Fraction > 0 && r.State == ExportState.Running);
            Assert.Equal(["cut0", "cut1", "join"], rig.Reports.Where(r => r.State == ExportState.Running && r.Stage.StartsWith("cut") || r.Stage == "join").Select(r => r.Stage).Distinct());
        }

        [Fact]
        public async Task A_failed_or_cancelled_job_never_reports_one() {
            using var rig = new JobRig();
            rig.Runner.Script = (_, on, _) => {
                on("out_time_us=9000000\nprogress=end\n");
                return Task.FromResult(new ExportProcessResult(1));
            };
            var result = await rig.Job().RunAsync();
            Assert.Equal(ExportState.Failed, result.State);
            Assert.All(rig.Reports, r => Assert.True(r.Fraction < 1));
            Assert.Equal(ExportState.Failed, rig.Reports[^1].State);
        }

        [Fact]
        public async Task A_listener_that_throws_does_not_stop_the_export() {
            using var rig = new JobRig();
            var services = new ExportJobServices { Destinations = rig.Env.Policy(), Probe = rig.Probe, Runner = rig.Runner, Workspace = new ExportWorkspaceOptions { Wait = _ => { } } };
            var job = new ExportJob(new ExportJobInput(rig.Media, JobRig.Cut()), services, _ => throw new InvalidOperationException("listener"));
            var result = await job.RunAsync();
            Assert.True(result.Ok);
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // the media of an external root is read and nothing else: the whole job, with fakes, from an external root and from the library
    public class ExportJobExternalSourceTests {
        public static IEnumerable<object[]> Cases() {
            foreach (string dest in new[] { "library", "registered" }) {
                foreach (string scenario in new[] { "success", "process", "rejected", "cancel", "throw", "swap" }) yield return [dest, scenario];
            }
        }

        static async Task<ExportJobResult> Run(JobRig rig, string scenario, string id) {
            using var cts = new CancellationTokenSource();
            switch (scenario) {
                case "process":
                    rig.Runner.Script = (args, _, _) => {
                        File.WriteAllText(args[^1], "half");
                        return Task.FromResult(new ExportProcessResult(1));
                    };
                    break;
                case "rejected":
                    rig.Probe.Output = _ => Probes.Media(2);
                    break;
                case "cancel":
                    rig.Runner.Script = async (args, _, ct) => {
                        File.WriteAllText(args[^1], "partial");
                        cts.Cancel();
                        await Task.Delay(Timeout.Infinite, ct);
                        return new ExportProcessResult(0);
                    };
                    break;
                case "throw":
                    rig.Runner.Script = (args, _, _) => {
                        FakeExportRunner.Default(args, _ => { });
                        throw new InvalidOperationException("boom");
                    };
                    break;
                case "swap":
                    rig.Probe.OnOutput = _ => rig.Env.Roots.Add(new LibraryRoot { Id = "late", Kind = RootKind.External, Path = rig.DestPath(id == null ? "library" : "registered") });
                    break;
            }
            return await rig.Job(destinationId: id).RunAsync(cts.Token);
        }

        [Theory]
        [MemberData(nameof(Cases))]
        public async Task The_external_root_is_identical_after_every_end_and_the_destination_holds_only_what_was_published(string which, string scenario) {
            using var rig = new JobRig();
            string id = rig.Destination(which);
            var before = ExportEnv.Snapshot(rig.Env.External);
            var destBefore = ExportEnv.Snapshot(rig.DestPath(which));

            var result = await Run(rig, scenario, id);

            Assert.Equal(before, ExportEnv.Snapshot(rig.Env.External));
            Assert.Empty(Directory.EnumerateFileSystemEntries(rig.Env.External, ExportWorkspace.FolderPrefix + "*", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFileSystemEntries(rig.Env.External, "*.part*", SearchOption.AllDirectories));
            Assert.False(result.WorkspaceLeftover);
            string[] entries = Directory.GetFileSystemEntries(rig.DestPath(which)).Select(Path.GetFileName).ToArray();
            if (scenario == "success") {
                Assert.True(result.Ok);
                Assert.Equal(["match.mp4"], entries);
            }
            else {
                Assert.False(result.Ok);
                // nothing published and no folder of the job left in the destination
                Assert.Equal(destBefore, ExportEnv.Snapshot(rig.DestPath(which)));
            }
            Assert.Equal(scenario == "cancel" ? ExportState.Cancelled : scenario == "success" ? ExportState.Done : ExportState.Failed, result.State);
        }

        [Fact]
        public async Task A_media_of_the_library_is_read_only_too() {
            using var rig = new JobRig(inLibrary: true);
            string folder = Path.GetDirectoryName(rig.Media);
            var before = ExportEnv.Snapshot(folder);
            string hash = ExportEnv.Sha(rig.Media);
            foreach (string which in new[] { "library", "registered" }) {
                var result = await rig.Job(destinationId: rig.Destination(which)).RunAsync();
                Assert.True(result.Ok, result.Code + " " + result.Detail);
            }
            Assert.Equal(before, ExportEnv.Snapshot(folder));
            Assert.Equal(hash, ExportEnv.Sha(rig.Media));
        }
    }
}
