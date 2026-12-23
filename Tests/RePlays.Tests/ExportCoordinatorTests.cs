using RePlays.Capture;
using RePlays.Editing;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    sealed class FakeMediaResolver : IExportMediaResolver {
        public Dictionary<string, ExportMedia> Items { get; } = [];
        public ExportMedia Resolve(string mediaId) => mediaId != null && Items.TryGetValue(mediaId, out var m) ? m : null;
    }

    // answers for any of its sources like ffprobe would, and for anything else as an output
    sealed class MultiProbe : IExportProbe {
        public HashSet<string> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
        public MediaProbe SourceProbe = Probes.Media(30);
        public Func<string, MediaProbe> Output = _ => Probes.Media(10);
        public Func<string, CancellationToken, Task<MediaProbe>> Script;
        public int Probed;

        public async Task<MediaProbe> ProbeAsync(string path, CancellationToken cancel) {
            Interlocked.Increment(ref Probed);
            if (Script != null) return await Script(path, cancel);
            return Sources.Contains(path) ? SourceProbe : Output(path);
        }

        public Task<IReadOnlyList<PacketInfo>> ProbePacketsAsync(string path, CancellationToken cancel) => Task.FromResult<IReadOnlyList<PacketInfo>>([]);
    }

    // the coordinator with fakes for the media, the tools and the destinations, in a real temporary folder
    sealed class CoordRig : IDisposable {
        public ExportEnv Env { get; } = new();
        public FakeMediaResolver Resolver { get; } = new();
        public MultiProbe Probe { get; } = new();
        public FakeExportRunner Runner { get; }
        public ReencodeGate Gate { get; } = new();
        public List<string> RunnerLog { get; } = [];
        public List<string> Logs { get; } = [];
        public List<ExportProgressEvent> Progress { get; } = [];
        public List<ExportResultEvent> Results { get; } = [];
        // everything the listeners saw, in order: "reply", "progress:<job>", "result:<job>"
        public List<string> Order { get; } = [];
        public List<(string FinalPath, ExportMedia Media)> Annotated { get; } = [];
        public ClipEncoderPreference Preference { get; set; } = new(false, "libx264", "CPU", 23, null);
        public DateTime Now { get; set; } = new(2026, 12, 21, 10, 0, 0);
        public Action<string, ExportMedia> OnAnnotate { get; set; }
        public Func<ExportMedia, IReadOnlyList<RePlays.Capture.AudioTrackInfo>> TrackMap { get; set; }
        public ExportCoordinator Coordinator { get; }
        public string External { get; }
        public string LibraryMediaPath { get; }
        public ExportMedia ExternalMedia { get; }
        public ExportMedia LibraryMedia { get; }

        public CoordRig() {
            Runner = new FakeExportRunner(RunnerLog);
            External = ExportExternalSourceTests.BuildExternal(Env);
            LibraryMediaPath = Path.Combine(Env.Library, "Games", "clip.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(LibraryMediaPath));
            File.WriteAllText(LibraryMediaPath, "the library media");
            ExternalMedia = new ExportMedia("ext1", External, "match.mp4", "Games", true);
            LibraryMedia = new ExportMedia("lib1", LibraryMediaPath, "clip.mp4", "Games", false);
            Resolver.Items["ext1"] = ExternalMedia;
            Resolver.Items["lib1"] = LibraryMedia;
            Probe.Sources.Add(External);
            Probe.Sources.Add(LibraryMediaPath);
            Coordinator = new ExportCoordinator(Resolver, Services, () => Preference,
                (path, media) => {
                    OnAnnotate?.Invoke(path, media);
                    lock (Annotated) Annotated.Add((path, media));
                },
                p => { lock (Order) { Progress.Add(p); Order.Add("progress:" + p.JobId); } },
                r => { lock (Order) { Results.Add(r); Order.Add("result:" + r.JobId); } },
                () => Now, line => { lock (Logs) Logs.Add(line); }, media => TrackMap?.Invoke(media));
        }

        public ExportJobServices Services() => new() {
            Destinations = Env.Policy(),
            Probe = Probe,
            Runner = Runner,
            Gate = Gate,
            Workspace = new ExportWorkspaceOptions { Wait = _ => { } },
        };

        public string Exports => Path.Combine(Env.Library, "Exports");

        public static ExportStartRequest Video(string mediaId = "ext1", string destinationId = null, VideoMode mode = VideoMode.Copy, double start = 10, double end = 20, string name = null) =>
            new(mediaId, destinationId, ExportKind.Video, [new EditSegment(start, end)], mode, null, null, name);

        public ExportStartOutcome Start(ExportStartRequest request, Action<ExportResultEvent> after = null) =>
            Coordinator.Start(request, _ => { lock (Order) Order.Add("reply"); }, after);

        public async Task<ExportResultEvent> Finish(ExportStartOutcome started) {
            Assert.True(started.Ok, started.Code);
            Assert.True(await Coordinator.WhenIdleAsync(TimeSpan.FromSeconds(30)), "the jobs did not end");
            return Coordinator.Snapshot(started.JobId).Result;
        }

        public List<string> ExportsEntries() => Directory.Exists(Exports) ? Directory.GetFileSystemEntries(Exports).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList() : [];

        // a runner that holds each job until Release (or its cancel): "started" counts the jobs that reached the tool
        public SemaphoreSlim Started { get; } = new(0);
        public TaskCompletionSource<bool> Hold { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void HoldRunner() {
            Runner.Script = async (args, onStdout, cancel) => {
                Started.Release();
                await Hold.Task.WaitAsync(cancel);
                return FakeExportRunner.Default(args, onStdout);
            };
        }

        public async Task WaitStarted(int count = 1) {
            for (int i = 0; i < count; i++) Assert.True(await Started.WaitAsync(TimeSpan.FromSeconds(30)), "a job did not reach the tool");
        }

        public void Dispose() {
            Hold.TrySetResult(true);
            Coordinator.CancelAll();
            Coordinator.WhenIdleAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            Env.Dispose();
        }
    }

    public class ExportCoordinatorTests {
        // ---- the happy paths ---------------------------------------------------------------------------------------

        [Fact]
        public async Task A_media_id_becomes_a_published_clip_with_its_origin_noted_and_the_answer_before_the_first_report() {
            using var rig = new CoordRig();
            var started = rig.Start(CoordRig.Video());
            var result = await rig.Finish(started);

            Assert.True(started.Ok);
            Assert.NotNull(started.JobId);
            Assert.True(result.Ok, result.Code);
            Assert.Null(result.Code);
            Assert.Equal("done", result.State);
            Assert.Equal("ext1", result.MediaId);
            // a clip of the library: -clp at the end is what lists it, and it is the host that names it
            Assert.Equal(["2026_12_21_10_00_00-clp.mp4"], rig.ExportsEntries());
            // the answer shows the name of the file and nothing else of where it is
            Assert.Equal("2026_12_21_10_00_00-clp.mp4", result.Path);
            Assert.Equal("library", result.DestinationId);
            var annotated = Assert.Single(rig.Annotated);
            Assert.Equal(Path.Combine(rig.Exports, "2026_12_21_10_00_00-clp.mp4"), annotated.FinalPath);
            Assert.Equal("match.mp4", annotated.Media.FileName);
            Assert.Equal("Games", annotated.Media.Game);
            Assert.True(annotated.Media.External);
            // the interface learns the job id before anything is reported about it
            Assert.Equal("reply", rig.Order[0]);
            Assert.Equal("result:" + started.JobId, rig.Order[^1]);
            Assert.All(rig.Progress, p => Assert.Equal(started.JobId, p.JobId));
        }

        [Fact]
        public async Task A_recording_of_the_library_is_exported_the_same_way() {
            using var rig = new CoordRig();
            var result = await rig.Finish(rig.Start(CoordRig.Video("lib1")));
            Assert.True(result.Ok, result.Code);
            Assert.Single(rig.ExportsEntries());
            Assert.False(rig.Annotated[0].Media.External);
        }

        [Fact]
        public async Task A_registered_destination_is_chosen_by_its_id() {
            using var rig = new CoordRig();
            string folder = Path.Combine(rig.Env.Other, "out");
            Directory.CreateDirectory(folder);
            rig.Env.Registered.Add(new RegisteredDestination("mine", "My folder", folder));

            var result = await rig.Finish(rig.Start(CoordRig.Video(destinationId: "mine")));

            Assert.True(result.Ok, result.Code);
            Assert.Equal("mine", result.DestinationId);
            Assert.Single(Directory.GetFiles(folder));
            Assert.False(Directory.Exists(rig.Exports));
        }

        [Fact]
        public async Task A_video_name_comes_from_the_host_and_is_free_of_the_message() {
            using var rig = new CoordRig();
            var result = await rig.Finish(rig.Start(CoordRig.Video(name: @"..\..\evil")));
            Assert.True(result.Ok, result.Code);
            // a name without the -clp would not be listed by the library: it is not the interface's to choose
            Assert.Equal(["2026_12_21_10_00_00-clp.mp4"], rig.ExportsEntries());
        }

        [Fact]
        public async Task A_name_that_is_taken_gets_the_next_one_and_nothing_is_overwritten() {
            using var rig = new CoordRig();
            Directory.CreateDirectory(rig.Exports);
            string taken = Path.Combine(rig.Exports, "2026_12_21_10_00_00-clp.mp4");
            File.WriteAllText(taken, "mine");

            var result = await rig.Finish(rig.Start(CoordRig.Video()));

            Assert.True(result.Ok, result.Code);
            Assert.Equal("mine", File.ReadAllText(taken));
            Assert.Equal(["2026_12_21_10_00_00-clp.mp4", "2026_12_21_10_00_00_2-clp.mp4"], rig.ExportsEntries());
        }

        [Fact]
        public async Task An_audio_track_is_exported_with_a_sanitized_name_and_no_metadata_of_a_clip() {
            using var rig = new CoordRig();
            rig.Probe.SourceProbe = Probes.Media(30, audio: 2);
            rig.Probe.Output = _ => new MediaProbe(true, 10, false, true, null, null, null, null, null) { AudioStreams = [new AudioStreamInfo(0, 0, "aac", 2, null, 10, 0)] };
            var request = new ExportStartRequest("ext1", null, ExportKind.AudioTracks, [new EditSegment(10, 20)], VideoMode.Auto, [1], "m4a", @"..\..\voice:track");

            var result = await rig.Finish(rig.Start(request));

            Assert.True(result.Ok, result.Code + " " + string.Join("|", rig.Logs));
            Assert.Equal(ExportKind.AudioTracks, result.Kind);
            Assert.Empty(rig.Annotated);
            // one component: the separators became underscores, nothing left the Exports folder
            string file = Assert.Single(rig.ExportsEntries());
            Assert.EndsWith(".m4a", file);
            Assert.DoesNotContain("\\", file);
            Assert.DoesNotContain("/", file);
            Assert.DoesNotContain(":", file);
        }

        [Fact]
        public async Task The_clip_settings_choose_the_encoder_and_a_message_has_no_say_in_it() {
            using var rig = new CoordRig();
            rig.Preference = new ClipEncoderPreference(true, "libx265", "CPU", 28, 30);
            var result = await rig.Finish(rig.Start(CoordRig.Video(mode: VideoMode.Reencode)));
            Assert.True(result.Ok, result.Code);
            var args = Assert.Single(rig.Runner.Calls);
            Assert.Contains("libx265", args);
            Assert.Contains("28", args);
        }

        [Fact]
        public async Task A_preference_the_validator_would_refuse_does_not_stop_a_copy() {
            using var rig = new CoordRig();
            rig.Preference = new ClipEncoderPreference(true, "libx264; rm -rf /", "CPU", 23, null);
            var result = await rig.Finish(rig.Start(CoordRig.Video(mode: VideoMode.Copy)));
            Assert.True(result.Ok, result.Code);
            Assert.DoesNotContain(rig.Runner.Calls.Single(), a => a.Contains("rm -rf"));
        }

        [Fact]
        public async Task A_failure_to_note_the_origin_is_logged_and_the_clip_stays_published() {
            using var rig = new CoordRig();
            rig.OnAnnotate = (_, _) => throw new IOException("sidecar is locked");
            var result = await rig.Finish(rig.Start(CoordRig.Video()));
            Assert.True(result.Ok, result.Code);
            Assert.Single(rig.ExportsEntries());
            Assert.Contains(rig.Logs, l => l.Contains("sidecar is locked"));
        }

        [Fact]
        public async Task The_listener_after_success_runs_once_after_the_result_and_never_after_a_failure() {
            using var rig = new CoordRig();
            var after = new List<string>();
            var ok = rig.Start(CoordRig.Video(), r => { lock (rig.Order) rig.Order.Add("after:" + r.JobId); after.Add(r.JobId); });
            await rig.Finish(ok);
            Assert.Equal([ok.JobId], after);
            Assert.True(rig.Order.IndexOf("after:" + ok.JobId) > rig.Order.IndexOf("result:" + ok.JobId));

            rig.Runner.Script = (_, _, _) => Task.FromResult(new ExportProcessResult(1, false, "bad"));
            var failed = rig.Start(CoordRig.Video(), r => after.Add("failed:" + r.JobId));
            var result = await rig.Finish(failed);
            Assert.False(result.Ok);
            Assert.Equal([ok.JobId], after);
        }

        // ---- what is refused, and when -----------------------------------------------------------------------------

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("nope")]
        [InlineData(@"C:\Windows\System32\video.mp4")]
        [InlineData("/etc/passwd")]
        [InlineData("../../x.mp4")]
        public void A_media_that_is_not_in_the_library_is_refused_before_any_job_exists(string mediaId) {
            using var rig = new CoordRig();
            var outcome = rig.Start(CoordRig.Video(mediaId));
            Assert.False(outcome.Ok);
            Assert.Equal("unknown_media", outcome.Code);
            Assert.Null(outcome.JobId);
            Assert.Equal(0, rig.Coordinator.Active);
            Assert.False(Directory.Exists(rig.Exports));
            Assert.Empty(rig.Runner.Calls);
            Assert.Equal("reply", Assert.Single(rig.Order));
        }

        [Theory]
        [InlineData(@"C:\Users\someone\Videos")]
        [InlineData("/home/someone")]
        [InlineData("..")]
        [InlineData("Exports")]
        [InlineData("registered")]
        public void A_destination_that_is_not_one_the_host_lists_is_refused_and_nothing_is_created(string destination) {
            using var rig = new CoordRig();
            var outcome = rig.Start(CoordRig.Video(destinationId: destination));
            Assert.False(outcome.Ok);
            Assert.Equal("unknown_destination", outcome.Code);
            Assert.False(Directory.Exists(rig.Exports));
            Assert.False(Directory.Exists(Path.Combine(rig.Env.Other, "out")));
            Assert.Empty(rig.Runner.Calls);
        }

        [Fact]
        public void A_request_that_is_not_one_is_refused() {
            using var rig = new CoordRig();
            Assert.Equal("invalid_request", rig.Start(null).Code);
            Assert.Equal("invalid_request", rig.Start(CoordRig.Video() with { Segments = null }).Code);
            Assert.Equal("invalid_request", rig.Start(CoordRig.Video() with { Segments = [] }).Code);
            Assert.Equal("invalid_request", rig.Start(CoordRig.Video() with { Segments = [null] }).Code);
            Assert.Equal("invalid_request", rig.Start(CoordRig.Video() with { Segments = Enumerable.Repeat(new EditSegment(1, 2), ExportCoordinator.MaxSegments + 1).ToList() }).Code);
            Assert.Equal("invalid_request", rig.Start(CoordRig.Video() with { Kind = (ExportKind)9 }).Code);
            Assert.Equal("invalid_request", rig.Start(CoordRig.Video() with { Mode = (VideoMode)9 }).Code);
            Assert.Equal("invalid_request", rig.Start(CoordRig.Video() with { AudioTracks = Enumerable.Range(0, ExportCoordinator.MaxTracks + 1).ToList() }).Code);
            Assert.Equal(0, rig.Coordinator.Active);
            Assert.Empty(rig.Runner.Calls);
        }

        [Fact]
        public async Task A_plan_the_source_does_not_allow_fails_in_the_job_with_a_stable_code_and_reason() {
            using var rig = new CoordRig();
            // past the end of a 30 s media: the planner clamps what sticks out and refuses what is left of nothing
            var result = await rig.Finish(rig.Start(CoordRig.Video(start: 100, end: 110)));
            Assert.False(result.Ok);
            Assert.Equal("failed", result.State);
            Assert.Equal("invalid_request", result.Code);
            Assert.Matches("^[a-z_]+$", result.Reason);
            Assert.Empty(rig.ExportsEntries());
            Assert.Empty(rig.Runner.Calls);
        }

        [Fact]
        public async Task A_track_that_does_not_exist_is_refused_by_the_job() {
            using var rig = new CoordRig();
            var request = new ExportStartRequest("ext1", null, ExportKind.AudioTracks, [new EditSegment(1, 5)], VideoMode.Auto, [7], "m4a", null);
            var result = await rig.Finish(rig.Start(request));
            Assert.Equal("invalid_request", result.Code);
            Assert.Equal("track_out_of_range", result.Reason);
        }

        // ---- the interface never sees what a tool or an exception said ----------------------------------------------

        [Fact]
        public async Task The_text_of_a_tool_and_the_path_of_a_file_stay_out_of_what_the_interface_gets() {
            using var rig = new CoordRig();
            rig.Runner.Script = (_, onStdout, _) => {
                onStdout("out_time_us=1000000\n");
                return Task.FromResult(new ExportProcessResult(1, false, @"SECRET-STDERR C:\Users\private\match.mp4: Invalid data"));
            };
            var result = await rig.Finish(rig.Start(CoordRig.Video()));

            Assert.Equal("process_failed", result.Code);
            Assert.Null(result.Path);
            Assert.Null(result.Reason);
            string everything = JsonSerializer.Serialize(new { rig.Progress, rig.Results });
            Assert.DoesNotContain("SECRET", everything);
            Assert.DoesNotContain("private", everything);
            Assert.DoesNotContain(rig.Env.Base, everything);
            // the log has it
            Assert.Contains(rig.Logs, l => l.Contains("SECRET-STDERR"));
        }

        [Fact]
        public async Task A_job_that_throws_ends_as_unexpected_and_the_message_stays_in_the_log() {
            using var rig = new CoordRig();
            rig.Runner.Script = (_, _, _) => throw new InvalidOperationException("boom with C:\\secret");
            var result = await rig.Finish(rig.Start(CoordRig.Video()));
            Assert.Equal("unexpected", result.Code);
            Assert.DoesNotContain("boom", JsonSerializer.Serialize(rig.Results));
            Assert.Contains(rig.Logs, l => l.Contains("boom"));
            Assert.Equal(0, rig.Coordinator.Active);
        }

        // ---- cancelling --------------------------------------------------------------------------------------------

        [Fact]
        public async Task A_cancel_while_the_tool_runs_ends_the_job_as_cancelled_and_leaves_nothing() {
            using var rig = new CoordRig();
            rig.HoldRunner();
            var before = ExportEnv.Snapshot(rig.Env.External);
            var started = rig.Start(CoordRig.Video());
            await rig.WaitStarted();

            var cancel = rig.Coordinator.Cancel(started.JobId);
            var result = await rig.Finish(started);

            Assert.True(cancel.Ok);
            Assert.False(result.Ok);
            Assert.Equal("cancelled", result.State);
            Assert.Equal("cancelled", result.Code);
            Assert.Null(result.Path);
            Assert.Empty(rig.ExportsEntries());
            Assert.Empty(rig.Annotated);
            Assert.Equal(0, rig.Coordinator.Active);
            Assert.Equal(before, ExportEnv.Snapshot(rig.Env.External));
            // the interface was told it is being cancelled, and nothing was reported after the end
            Assert.Contains(rig.Progress, p => p.Stage == "cancelling");
            Assert.Equal("result:" + started.JobId, rig.Order[^1]);
            Assert.Single(rig.Results);
        }

        [Fact]
        public async Task A_cancel_that_comes_before_the_job_starts_stops_it_before_the_tool() {
            using var rig = new CoordRig();
            // the answer comes before the job is a task: a cancel sent from it is the earliest one there can be
            ExportStartOutcome inner = null;
            var started = rig.Coordinator.Start(CoordRig.Video(), outcome => inner = rig.Coordinator.Cancel(outcome.JobId));
            var result = await rig.Finish(started);

            Assert.True(inner.Ok);
            Assert.Equal("cancelled", result.Code);
            Assert.Empty(rig.Runner.Calls);
            Assert.Empty(rig.ExportsEntries());
        }

        [Fact]
        public async Task A_cancel_is_answered_by_what_the_job_is() {
            using var rig = new CoordRig();
            Assert.Equal("unknown_job", rig.Coordinator.Cancel("0123456789abcdef0123456789abcdef").Code);
            Assert.Equal("unknown_job", rig.Coordinator.Cancel(null).Code);
            Assert.Equal("unknown_job", rig.Coordinator.Cancel(@"C:\x").Code);
            Assert.Equal("unknown_job", rig.Coordinator.Cancel(new string('a', 500)).Code);

            var started = rig.Start(CoordRig.Video());
            await rig.Finish(started);
            var late = rig.Coordinator.Cancel(started.JobId);
            Assert.False(late.Ok);
            Assert.Equal("not_running", late.Code);
            // a published clip stays published
            Assert.Single(rig.ExportsEntries());
            Assert.Equal("done", rig.Coordinator.Snapshot(started.JobId).Result.State);
        }

        [Fact]
        public async Task Cancelling_twice_tells_the_job_once() {
            using var rig = new CoordRig();
            // a tool that is slow to obey: the job is still running when the second cancel comes
            rig.Runner.Script = async (args, onStdout, cancel) => {
                rig.Started.Release();
                await rig.Hold.Task;
                return FakeExportRunner.Default(args, onStdout);
            };
            var started = rig.Start(CoordRig.Video());
            await rig.WaitStarted();
            Assert.True(rig.Coordinator.Cancel(started.JobId).Ok);
            Assert.True(rig.Coordinator.Cancel(started.JobId).Ok);
            rig.Hold.SetResult(true);
            var result = await rig.Finish(started);
            Assert.Equal("cancelled", result.State);
            // told once; whatever the tool still reports afterwards keeps saying it is being cancelled
            int first = rig.Progress.FindIndex(p => p.Stage == "cancelling");
            Assert.True(first >= 0);
            Assert.All(rig.Progress.Skip(first), p => Assert.Equal("cancelling", p.Stage));
            Assert.Equal(1, rig.Progress.Count(p => p.Stage == "cancelling" && p.Fraction == rig.Progress[first].Fraction));
        }

        [Fact]
        public async Task A_cancel_of_one_job_does_not_touch_another() {
            using var rig = new CoordRig();
            rig.HoldRunner();
            var a = rig.Start(CoordRig.Video());
            var b = rig.Start(CoordRig.Video("lib1"));
            await rig.WaitStarted(2);

            rig.Coordinator.Cancel(a.JobId);
            Assert.True(await WaitUntil(() => rig.Coordinator.Snapshot(a.JobId).Finished));
            Assert.False(rig.Coordinator.Snapshot(b.JobId).Finished);
            rig.Hold.SetResult(true);
            await rig.Finish(b);

            Assert.Equal("cancelled", rig.Coordinator.Snapshot(a.JobId).Result.State);
            Assert.Equal("done", rig.Coordinator.Snapshot(b.JobId).Result.State);
            Assert.Single(rig.ExportsEntries());
        }

        static async Task<bool> WaitUntil(Func<bool> condition) {
            var end = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < end) {
                if (condition()) return true;
                await Task.Delay(10);
            }
            return false;
        }

        // ---- concurrency -------------------------------------------------------------------------------------------

        [Fact]
        public async Task Starts_from_many_threads_never_pass_the_limit_of_active_jobs() {
            using var rig = new CoordRig();
            rig.HoldRunner();
            var outcomes = new ExportStartOutcome[24];
            Threads.Race(outcomes.Length, i => outcomes[i] = rig.Start(CoordRig.Video(i % 2 == 0 ? "ext1" : "lib1")));

            Assert.Equal(ExportCoordinator.MaxActive, outcomes.Count(o => o.Ok));
            Assert.Equal(outcomes.Length - ExportCoordinator.MaxActive, outcomes.Count(o => o.Code == "too_many_exports"));
            Assert.Equal(ExportCoordinator.MaxActive, outcomes.Where(o => o.Ok).Select(o => o.JobId).Distinct().Count());
            Assert.Equal(ExportCoordinator.MaxActive, rig.Coordinator.Active);
            await rig.WaitStarted(ExportCoordinator.MaxActive);

            rig.Hold.SetResult(true);
            Assert.True(await rig.Coordinator.WhenIdleAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(0, rig.Coordinator.Active);
            Assert.Equal(ExportCoordinator.MaxActive, rig.ExportsEntries().Count);
            // room again
            Assert.True(rig.Start(CoordRig.Video()).Ok);
        }

        [Fact]
        public async Task Jobs_that_ended_free_their_place_and_the_finished_ones_are_kept_only_up_to_a_limit() {
            using var rig = new CoordRig();
            var ids = new List<string>();
            for (int i = 0; i < ExportCoordinator.MaxKept + 6; i++) {
                var started = rig.Start(CoordRig.Video());
                Assert.True(started.Ok, started.Code);
                ids.Add(started.JobId);
                Assert.True(await rig.Coordinator.WhenIdleAsync(TimeSpan.FromSeconds(30)));
            }
            Assert.Null(rig.Coordinator.Snapshot(ids[0]));
            Assert.NotNull(rig.Coordinator.Snapshot(ids[^1]));
        }

        [Fact]
        public async Task Re_encodes_wait_for_each_other_at_the_gate_while_copies_do_not() {
            using var rig = new CoordRig();
            rig.HoldRunner();
            var a = rig.Start(CoordRig.Video(mode: VideoMode.Reencode));
            // a holds the gate before b exists, so b is the one that must queue
            await rig.WaitStarted();
            var b = rig.Start(CoordRig.Video("lib1", mode: VideoMode.Reencode));
            // the second is queued, not running: only one reached the tool
            Assert.False(await rig.Started.WaitAsync(TimeSpan.FromMilliseconds(300)));
            Assert.Equal("queued", rig.Coordinator.Snapshot(b.JobId).Progress?.State ?? "queued");

            // a copy does not wait for either
            var c = rig.Start(CoordRig.Video(mode: VideoMode.Copy));
            await rig.WaitStarted();

            rig.Hold.SetResult(true);
            Assert.True(await rig.Coordinator.WhenIdleAsync(TimeSpan.FromSeconds(30)));
            Assert.All(new[] { a, b, c }, o => Assert.Equal("done", rig.Coordinator.Snapshot(o.JobId).Result.State));
            Assert.True(rig.Runner.MaxActive >= 2);
        }

        [Fact]
        public async Task A_queued_re_encode_can_be_cancelled_and_never_reaches_the_tool() {
            using var rig = new CoordRig();
            rig.HoldRunner();
            var first = rig.Start(CoordRig.Video(mode: VideoMode.Reencode));
            var second = rig.Start(CoordRig.Video("lib1", mode: VideoMode.Reencode));
            await rig.WaitStarted();

            rig.Coordinator.Cancel(second.JobId);
            Assert.True(await WaitUntil(() => rig.Coordinator.Snapshot(second.JobId).Finished));
            Assert.Equal("cancelled", rig.Coordinator.Snapshot(second.JobId).Result.State);
            Assert.Single(rig.Runner.Calls);

            rig.Hold.SetResult(true);
            await rig.Finish(first);
            Assert.Single(rig.ExportsEntries());
        }

        [Fact]
        public async Task A_re_encode_waiting_for_the_gate_does_not_hold_a_place_beyond_the_limit_of_jobs() {
            using var rig = new CoordRig();
            rig.HoldRunner();
            for (int i = 0; i < ExportCoordinator.MaxActive; i++) Assert.True(rig.Start(CoordRig.Video(mode: VideoMode.Reencode)).Ok);
            Assert.Equal("too_many_exports", rig.Start(CoordRig.Video(mode: VideoMode.Reencode)).Code);
            await rig.WaitStarted();
            rig.Coordinator.CancelAll();
            Assert.True(await rig.Coordinator.WhenIdleAsync(TimeSpan.FromSeconds(30)));
            Assert.Equal(0, rig.Coordinator.Active);
        }

        // ---- progress ----------------------------------------------------------------------------------------------

        [Fact]
        public async Task Progress_only_goes_forward_is_thinned_and_ends_before_the_result() {
            using var rig = new CoordRig();
            rig.Runner.Script = (args, onStdout, _) => {
                // 1000 reports of 0.001 s each over a 10 s cut
                for (int i = 1; i <= 1000; i++) onStdout($"out_time_us={i * 5000}\nprogress=continue\n");
                return Task.FromResult(FakeExportRunner.Default(args, _ => { }));
            };
            var started = rig.Start(CoordRig.Video());
            var result = await rig.Finish(started);

            Assert.True(result.Ok, result.Code);
            Assert.True(rig.Progress.Count < 200, $"{rig.Progress.Count} reports of progress");
            Assert.NotEmpty(rig.Progress);
            for (int i = 1; i < rig.Progress.Count; i++) Assert.True(rig.Progress[i].Fraction >= rig.Progress[i - 1].Fraction);
            Assert.All(rig.Progress, p => {
                Assert.InRange(p.Fraction, 0, 0.999);
                Assert.Matches("^[a-z0-9_]+$", p.Stage);
                Assert.DoesNotContain(p.State, new[] { "done", "failed", "cancelled" });
            });
            Assert.Equal("result:" + started.JobId, rig.Order[^1]);
            Assert.Equal(1, rig.Order.Count(o => o.StartsWith("result:")));
        }

        // ---- shutting down -----------------------------------------------------------------------------------------

        [Fact]
        public async Task Closing_cancels_the_jobs_in_hand_and_refuses_new_ones() {
            using var rig = new CoordRig();
            rig.HoldRunner();
            var started = rig.Start(CoordRig.Video());
            await rig.WaitStarted();

            rig.Coordinator.CancelAll();
            Assert.True(await rig.Coordinator.WhenIdleAsync(TimeSpan.FromSeconds(30)));

            Assert.Equal("cancelled", rig.Coordinator.Snapshot(started.JobId).Result.State);
            Assert.Equal("shutting_down", rig.Start(CoordRig.Video()).Code);
            Assert.Empty(rig.ExportsEntries());
        }

        // ---- the origin stays as it was ----------------------------------------------------------------------------

        [Theory]
        [InlineData("success")]
        [InlineData("failure")]
        [InlineData("cancel")]
        [InlineData("bad_destination")]
        public async Task The_external_root_is_the_same_after_every_kind_of_end(string how) {
            using var rig = new CoordRig();
            var before = ExportEnv.Snapshot(rig.Env.External);
            switch (how) {
                case "failure":
                    rig.Runner.Script = (_, _, _) => Task.FromResult(new ExportProcessResult(1, false, "x"));
                    await rig.Finish(rig.Start(CoordRig.Video()));
                    break;
                case "cancel": {
                        rig.HoldRunner();
                        var started = rig.Start(CoordRig.Video());
                        await rig.WaitStarted();
                        rig.Coordinator.Cancel(started.JobId);
                        await rig.Finish(started);
                        break;
                    }
                case "bad_destination":
                    // a registered folder inside the external root is refused by the policy when the job resolves it
                    Directory.CreateDirectory(Path.Combine(rig.Env.External, "inside"));
                    rig.Env.Registered.Add(new RegisteredDestination("inside", "inside", Path.Combine(rig.Env.External, "inside")));
                    before = ExportEnv.Snapshot(rig.Env.External);
                    var result = await rig.Finish(rig.Start(CoordRig.Video(destinationId: "inside")));
                    Assert.Equal("destination_rejected", result.Code);
                    break;
                default:
                    await rig.Finish(rig.Start(CoordRig.Video()));
                    break;
            }
            Assert.Equal(before, ExportEnv.Snapshot(rig.Env.External));
        }

        // ---- the streams of a media and the destinations ------------------------------------------------------------

        [Fact]
        public async Task The_streams_of_a_media_are_listed_by_id_with_clean_titles() {
            using var rig = new CoordRig();
            rig.Probe.SourceProbe = new MediaProbe(true, 42.5, true, true, "h264", "yuv420p", 0, 42.5, null) {
                AudioStreams = [
                    new AudioStreamInfo(0, 1, "aac", 2, "Game\u0007 audio\nline", 42.5, 0),
                    new AudioStreamInfo(1, 2, "aac; DROP", 1, new string('x', 500), null, 0),
                ],
            };
            var result = await rig.Coordinator.StreamsAsync("ext1");

            Assert.True(result.Ok);
            Assert.Equal("ext1", result.MediaId);
            Assert.Equal(42.5, result.DurationSec);
            Assert.True(result.HasVideo);
            Assert.Equal(2, result.Streams.Count);
            Assert.Equal("Game  audio line", result.Streams[0].Title);
            Assert.Equal("aac", result.Streams[0].Codec);
            Assert.Null(result.Streams[1].Codec);
            Assert.Equal(ExportCoordinator.MaxTitleLength, result.Streams[1].Title.Length);
        }

        [Fact]
        public async Task The_streams_carry_what_the_recorder_wrote_of_them_only_when_it_fits() {
            using var rig = new CoordRig();
            rig.Probe.SourceProbe = Probes.Media(30, audio: 2);
            rig.TrackMap = media => media.Id == "lib1"
                ? [new() { index = 0, kind = "combined" }, new() { index = 1, kind = "input", label = "Mic\u0007" }]
                : [new() { index = 0, kind = "combined" }];
            var named = await rig.Coordinator.StreamsAsync("lib1");
            Assert.Equal(["combined", "input"], named.Streams.Select(s => s.Kind));
            Assert.Null(named.Streams[0].Label);
            Assert.Equal("Mic", named.Streams[1].Label);
            // a map of one track for a file of two
            Assert.All((await rig.Coordinator.StreamsAsync("ext1")).Streams, s => Assert.Null(s.Kind));
            // a metadata that cannot be read does not take the list away
            rig.TrackMap = _ => throw new IOException("no");
            var plain = await rig.Coordinator.StreamsAsync("lib1");
            Assert.True(plain.Ok);
            Assert.Equal(2, plain.Streams.Count);
        }

        [Fact]
        public async Task The_streams_of_an_unknown_or_unreadable_media_are_one_code_each() {
            using var rig = new CoordRig();
            Assert.Equal("unknown_media", (await rig.Coordinator.StreamsAsync(@"C:\x.mp4")).Code);
            Assert.Equal("unknown_media", (await rig.Coordinator.StreamsAsync(null)).Code);
            Assert.Equal(0, rig.Probe.Probed);

            rig.Probe.SourceProbe = new MediaProbe(false, 0, false, false, null, null, null, null, "C:\\private\\file.mp4: bad");
            var unreadable = await rig.Coordinator.StreamsAsync("ext1");
            Assert.Equal("unreadable_source", unreadable.Code);
            Assert.Empty(unreadable.Streams);
        }

        [Fact]
        public async Task A_probe_of_the_streams_can_be_cancelled_and_never_runs_more_than_the_limit_together() {
            using var rig = new CoordRig();
            int running = 0, most = 0;
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Probe.Script = async (_, cancel) => {
                int now = Interlocked.Increment(ref running);
                int seen;
                while ((seen = most) < now && Interlocked.CompareExchange(ref most, now, seen) != seen) { }
                try {
                    await gate.Task.WaitAsync(cancel);
                }
                finally {
                    Interlocked.Decrement(ref running);
                }
                return Probes.Media(5);
            };
            var tasks = Enumerable.Range(0, 6).Select(_ => rig.Coordinator.StreamsAsync("ext1")).ToList();
            Assert.True(await WaitUntil(() => Volatile.Read(ref running) == ExportCoordinator.MaxProbes));
            await Task.Delay(100);
            Assert.Equal(ExportCoordinator.MaxProbes, Volatile.Read(ref most));
            gate.SetResult(true);
            var all = await Task.WhenAll(tasks);
            Assert.All(all, r => Assert.True(r.Ok));
            Assert.Equal(ExportCoordinator.MaxProbes, most);

            using var cancel = new CancellationTokenSource();
            var never = new TaskCompletionSource<bool>();
            rig.Probe.Script = async (_, token) => {
                await never.Task.WaitAsync(token);
                return Probes.Media(5);
            };
            var pending = rig.Coordinator.StreamsAsync("ext1", cancel.Token);
            cancel.Cancel();
            Assert.Equal("cancelled", (await pending).Code);
        }

        [Fact]
        public void The_library_is_always_listed_first_as_the_default_and_registered_ones_follow() {
            using var rig = new CoordRig();
            var list = rig.Coordinator.Destinations();
            var library = Assert.Single(list);
            Assert.Equal("library", library.Id);
            Assert.True(library.IsDefault);
            // the Exports folder does not exist yet: it is made by the first export, and listing it must not make it
            Assert.True(library.Writable);
            Assert.False(Directory.Exists(rig.Exports));

            Directory.CreateDirectory(Path.Combine(rig.Env.Other, "out"));
            rig.Env.Registered.Add(new RegisteredDestination("mine", "My folder", Path.Combine(rig.Env.Other, "out")));
            rig.Env.Registered.Add(new RegisteredDestination("gone", "Gone", Path.Combine(rig.Env.Other, "missing")));
            rig.Env.Registered.Add(new RegisteredDestination("library", "impostor", Path.Combine(rig.Env.Other, "out")));
            list = rig.Coordinator.Destinations();
            Assert.Equal(["library", "mine", "gone"], list.Select(d => d.Id));
            Assert.Equal([true, false, false], list.Select(d => d.IsDefault));
            Assert.Equal([true, true, false], list.Select(d => d.Writable));
            Assert.Equal("My folder", list[1].Label);
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // the messages: the JSON the interface sends and gets, with the coordinator behind it
    public class ExportMessagesTests {
        sealed class Wire : IDisposable {
            public CoordRig Rig { get; } = new();
            public List<(string Name, string Json)> Sent { get; } = [];
            public ExportMessages Messages { get; private set; }
            public List<string> Refreshed { get; } = [];

            public Wire() {
                ExportMessages messages = null;
                // the coordinator of the rig reports through its own listeners; the wire is built over a second one that sends
                Coordinator = new ExportCoordinator(Rig.Resolver, Rig.Services, () => Rig.Preference,
                    (path, media) => { },
                    p => messages?.SendProgress(p),
                    r => messages?.SendResult(r),
                    () => Rig.Now, line => Rig.Logs.Add(line));
                messages = Messages = new ExportMessages(Coordinator, (name, json) => { lock (Sent) Sent.Add((name, json)); }, line => Rig.Logs.Add(line));
            }

            public ExportCoordinator Coordinator { get; }

            public Task Send(string message, object data) => Messages.HandleAsync(message, JsonSerializer.Serialize(data), r => Refreshed.Add(r.JobId));

            public Task SendRaw(string message, string data) => Messages.HandleAsync(message, data, r => Refreshed.Add(r.JobId));

            public JsonElement Last(string name) {
                lock (Sent) return JsonDocument.Parse(Sent.Last(s => s.Name == name).Json).RootElement.Clone();
            }

            public List<JsonElement> All(string name) {
                lock (Sent) return Sent.Where(s => s.Name == name).Select(s => JsonDocument.Parse(s.Json).RootElement.Clone()).ToList();
            }

            public async Task Idle() => Assert.True(await Coordinator.WhenIdleAsync(TimeSpan.FromSeconds(30)));

            public void Dispose() {
                Coordinator.CancelAll();
                Coordinator.WhenIdleAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                Rig.Dispose();
            }
        }

        static object Start(string mediaId = "ext1", object destinationId = null, string requestId = "r1", string kind = "video", string mode = "copy") => new Dictionary<string, object> {
            ["requestId"] = requestId,
            ["mediaId"] = mediaId,
            ["destinationId"] = destinationId,
            ["request"] = new { kind, mode, segments = new[] { new { start = 10.0, end = 20.0 } } },
        };

        [Fact]
        public void The_messages_are_the_ones_the_host_handles() {
            Assert.Equal(["ExportDestinations", "ExportStart", "ExportCancel", "ExportProgress", "ExportResult", "MediaStreams"], ExportMessages.Names);
            foreach (string name in ExportMessages.Names) Assert.True(ExportMessages.Handles(name));
            Assert.False(ExportMessages.Handles("CreateClips"));
            Assert.False(ExportMessages.Handles(null));
        }

        [Fact]
        public async Task A_start_by_media_id_is_answered_with_the_job_and_ends_with_a_result_by_that_job() {
            using var wire = new Wire();
            await wire.Send("ExportStart", Start());
            var started = wire.Last("ExportStarted");
            Assert.True(started.GetProperty("ok").GetBoolean());
            Assert.Equal("r1", started.GetProperty("requestId").GetString());
            string jobId = started.GetProperty("jobId").GetString();
            Assert.Matches("^[0-9a-f]{32}$", jobId);
            Assert.False(started.TryGetProperty("code", out _));

            await wire.Idle();
            var result = wire.Last("ExportResult");
            Assert.Equal(jobId, result.GetProperty("jobId").GetString());
            Assert.True(result.GetProperty("ok").GetBoolean());
            Assert.Equal("done", result.GetProperty("state").GetString());
            Assert.Equal("video", result.GetProperty("kind").GetString());
            Assert.Equal("library", result.GetProperty("destinationId").GetString());
            Assert.Equal("2026_12_21_10_00_00-clp.mp4", result.GetProperty("path").GetString());
            Assert.False(result.TryGetProperty("code", out _));
            Assert.Equal([jobId], wire.Refreshed);
            // the first thing sent was the answer
            Assert.Equal("ExportStarted", wire.Sent[0].Name);
            Assert.All(wire.All("ExportProgress"), p => Assert.Equal(jobId, p.GetProperty("jobId").GetString()));
        }

        [Fact]
        public async Task The_message_has_no_way_to_name_a_file_and_every_path_in_it_is_ignored_or_refused() {
            using var wire = new Wire();
            string evilSource = Path.Combine(wire.Rig.Env.Other, "stolen.mp4");
            string evilOut = Path.Combine(wire.Rig.Env.Other, "chosen-output.mp4");
            string evilTemp = Path.Combine(wire.Rig.Env.Other, "temp");
            File.WriteAllText(evilSource, "not the media");

            // a path where the media id goes, where the destination id goes
            await wire.Send("ExportStart", Start(mediaId: evilSource));
            Assert.Equal("unknown_media", wire.Last("ExportStarted").GetProperty("code").GetString());
            await wire.Send("ExportStart", Start(destinationId: wire.Rig.Env.Other));
            Assert.Equal("unknown_destination", wire.Last("ExportStarted").GetProperty("code").GetString());
            Assert.Empty(wire.Rig.Runner.Calls);

            // paths in fields that do not exist: not read, and not used
            string json = JsonSerializer.Serialize(new {
                mediaId = "ext1", sourcePath = evilSource, path = evilSource, outputPath = evilOut, output = evilOut, tempDir = evilTemp, temp = evilTemp, destination = wire.Rig.Env.Other,
                request = new { kind = "video", mode = "copy", segments = new[] { new { start = 10.0, end = 20.0 } }, outputPath = evilOut, source = evilSource, name = evilOut, destinationPath = wire.Rig.Env.Other },
            });
            await wire.SendRaw("ExportStart", json);
            await wire.Idle();

            Assert.True(wire.Last("ExportResult").GetProperty("ok").GetBoolean());
            Assert.False(File.Exists(evilOut));
            Assert.False(Directory.Exists(evilTemp));
            Assert.Equal("not the media", File.ReadAllText(evilSource));
            Assert.Equal(["2026_12_21_10_00_00-clp.mp4"], wire.Rig.ExportsEntries());
            Assert.Equal(wire.Rig.External, wire.Rig.Runner.Calls.Single()[wire.Rig.Runner.Calls.Single().ToList().IndexOf("-i") + 1]);
            Assert.Equal(["match.mp4", "match.mp4.metadata"], Directory.GetFiles(Path.Combine(wire.Rig.Env.External, "Games")).Select(Path.GetFileName).OrderBy(n => n).ToArray());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("{")]
        [InlineData("[]")]
        [InlineData("null")]
        [InlineData("{\"mediaId\":\"ext1\"}")]
        [InlineData("{\"mediaId\":\"ext1\",\"request\":{\"kind\":\"film\",\"segments\":[{\"start\":1,\"end\":2}]}}")]
        [InlineData("{\"mediaId\":\"ext1\",\"request\":{\"kind\":\"video\",\"mode\":\"fast\",\"segments\":[{\"start\":1,\"end\":2}]}}")]
        [InlineData("{\"mediaId\":\"ext1\",\"request\":{\"kind\":\"video\",\"segments\":[{\"start\":\"x\",\"end\":2}]}}")]
        [InlineData("{\"mediaId\":\"ext1\",\"request\":{\"kind\":\"video\",\"segments\":[null]}}")]
        [InlineData("{\"mediaId\":\"ext1\",\"request\":{\"kind\":\"video\",\"segments\":[]}}")]
        [InlineData("{\"mediaId\":\"ext1\",\"request\":{\"kind\":\"video\",\"segments\":[{\"start\":1,\"end\":2}],\"audioTracks\":\"all\"}}")]
        public async Task A_message_that_is_not_an_export_is_answered_as_invalid_and_starts_nothing(string data) {
            using var wire = new Wire();
            await wire.SendRaw("ExportStart", data);
            var answer = wire.Last("ExportStarted");
            Assert.False(answer.GetProperty("ok").GetBoolean());
            Assert.Equal("invalid_request", answer.GetProperty("code").GetString());
            Assert.Equal(0, wire.Coordinator.Active);
            Assert.Empty(wire.Rig.Runner.Calls);
            Assert.Empty(wire.Rig.ExportsEntries());
        }

        [Fact]
        public async Task A_message_that_is_too_big_is_not_read() {
            using var wire = new Wire();
            string big = "{\"mediaId\":\"ext1\",\"pad\":\"" + new string('x', ExportMessages.MaxDataLength) + "\"}";
            await wire.SendRaw("ExportStart", big);
            Assert.Equal("invalid_request", wire.Last("ExportStarted").GetProperty("code").GetString());
        }

        [Fact]
        public async Task A_request_id_that_does_not_fit_is_not_echoed() {
            using var wire = new Wire();
            await wire.Send("ExportStart", Start(requestId: "<script>alert(1)</script>"));
            var answer = wire.Last("ExportStarted");
            Assert.True(answer.GetProperty("ok").GetBoolean());
            Assert.False(answer.TryGetProperty("requestId", out _));
            await wire.Idle();
        }

        [Fact]
        public async Task A_cancel_by_job_id_ends_the_job_and_both_answers_are_codes() {
            using var wire = new Wire();
            wire.Rig.HoldRunner();
            await wire.Send("ExportStart", Start());
            string jobId = wire.Last("ExportStarted").GetProperty("jobId").GetString();
            await wire.Rig.WaitStarted();

            await wire.Send("ExportCancel", new { jobId });
            var ack = wire.Last("ExportCancelAck");
            Assert.True(ack.GetProperty("ok").GetBoolean());
            Assert.Equal(jobId, ack.GetProperty("jobId").GetString());
            await wire.Idle();

            var result = wire.Last("ExportResult");
            Assert.False(result.GetProperty("ok").GetBoolean());
            Assert.Equal("cancelled", result.GetProperty("state").GetString());
            Assert.Equal("cancelled", result.GetProperty("code").GetString());
            Assert.Empty(wire.Refreshed);
            Assert.Contains(wire.All("ExportProgress"), p => p.GetProperty("stage").GetString() == "cancelling");

            await wire.Send("ExportCancel", new { jobId });
            Assert.Equal("not_running", wire.Last("ExportCancelAck").GetProperty("code").GetString());
            await wire.Send("ExportCancel", new { jobId = "nope" });
            Assert.Equal("unknown_job", wire.Last("ExportCancelAck").GetProperty("code").GetString());
            await wire.SendRaw("ExportCancel", "{}");
            Assert.Equal("unknown_job", wire.Last("ExportCancelAck").GetProperty("code").GetString());
            await wire.SendRaw("ExportCancel", null);
            Assert.Equal("unknown_job", wire.Last("ExportCancelAck").GetProperty("code").GetString());
        }

        [Fact]
        public async Task Asking_for_a_job_again_gives_its_progress_or_its_result_and_an_unknown_one_is_a_code() {
            using var wire = new Wire();
            wire.Rig.HoldRunner();
            await wire.Send("ExportStart", Start());
            string jobId = wire.Last("ExportStarted").GetProperty("jobId").GetString();
            await wire.Rig.WaitStarted();

            int before = wire.All("ExportProgress").Count;
            await wire.Send("ExportProgress", new { jobId });
            Assert.Equal(before + 1, wire.All("ExportProgress").Count);
            Assert.Equal(jobId, wire.Last("ExportProgress").GetProperty("jobId").GetString());
            // a job still running has no result: asking for it gives its progress
            await wire.Send("ExportResult", new { jobId });
            Assert.Equal(before + 2, wire.All("ExportProgress").Count);

            wire.Rig.Hold.SetResult(true);
            await wire.Idle();
            int results = wire.All("ExportResult").Count;
            await wire.Send("ExportResult", new { jobId });
            Assert.Equal(results + 1, wire.All("ExportResult").Count);
            Assert.True(wire.Last("ExportResult").GetProperty("ok").GetBoolean());

            await wire.Send("ExportProgress", new { jobId = "ffffffffffffffffffffffffffffffff" });
            var unknown = wire.Last("ExportResult");
            Assert.False(unknown.GetProperty("ok").GetBoolean());
            Assert.Equal("unknown_job", unknown.GetProperty("code").GetString());
            Assert.Equal("unknown", unknown.GetProperty("state").GetString());
        }

        [Fact]
        public async Task A_failed_export_sends_a_code_and_no_text_of_the_tool() {
            using var wire = new Wire();
            wire.Rig.Runner.Script = (_, _, _) => Task.FromResult(new ExportProcessResult(1, false, @"SECRET C:\Users\private\x.mp4"));
            await wire.Send("ExportStart", Start());
            await wire.Idle();

            var result = wire.Last("ExportResult");
            Assert.False(result.GetProperty("ok").GetBoolean());
            Assert.Equal("failed", result.GetProperty("state").GetString());
            Assert.Equal("process_failed", result.GetProperty("code").GetString());
            Assert.False(result.TryGetProperty("path", out _));
            lock (wire.Sent) {
                foreach (var (_, json) in wire.Sent) {
                    Assert.DoesNotContain("SECRET", json);
                    Assert.DoesNotContain("private", json);
                    Assert.DoesNotContain(wire.Rig.Env.Base.Replace("\\", "\\\\"), json);
                }
            }
            Assert.Empty(wire.Refreshed);
        }

        [Fact]
        public async Task The_destinations_message_lists_ids_and_labels_and_never_a_folder() {
            using var wire = new Wire();
            Directory.CreateDirectory(Path.Combine(wire.Rig.Env.Other, "out"));
            wire.Rig.Env.Registered.Add(new RegisteredDestination("mine", "My folder", Path.Combine(wire.Rig.Env.Other, "out")));
            await wire.SendRaw("ExportDestinations", "{}");

            var message = wire.Last("ExportDestinations");
            var list = message.GetProperty("destinations").EnumerateArray().ToList();
            Assert.Equal(2, list.Count);
            Assert.Equal("library", list[0].GetProperty("destinationId").GetString());
            Assert.True(list[0].GetProperty("isDefault").GetBoolean());
            Assert.True(list[0].GetProperty("writable").GetBoolean());
            Assert.Equal("mine", list[1].GetProperty("destinationId").GetString());
            Assert.Equal("My folder", list[1].GetProperty("label").GetString());
            string raw = message.GetRawText();
            Assert.DoesNotContain(wire.Rig.Env.Base.Replace("\\", "\\\\"), raw);
            Assert.DoesNotContain("path", raw, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task The_streams_message_answers_by_media_id() {
            using var wire = new Wire();
            wire.Rig.Probe.SourceProbe = Probes.Media(30, audio: 2);
            await wire.Send("MediaStreams", new { requestId = "s1", mediaId = "ext1" });
            var answer = wire.Last("MediaStreams");
            Assert.True(answer.GetProperty("ok").GetBoolean());
            Assert.Equal("s1", answer.GetProperty("requestId").GetString());
            Assert.Equal("ext1", answer.GetProperty("mediaId").GetString());
            Assert.True(answer.GetProperty("hasVideo").GetBoolean());
            Assert.Equal(30, answer.GetProperty("durationSec").GetDouble());
            var streams = answer.GetProperty("streams").EnumerateArray().ToList();
            Assert.Equal(2, streams.Count);
            Assert.Equal(1, streams[1].GetProperty("index").GetInt32());
            Assert.Equal("aac", streams[1].GetProperty("codec").GetString());
            Assert.Equal(2, streams[1].GetProperty("channels").GetInt32());

            await wire.Send("MediaStreams", new { mediaId = @"C:\Windows\x.mp4" });
            var refused = wire.Last("MediaStreams");
            Assert.False(refused.GetProperty("ok").GetBoolean());
            Assert.Equal("unknown_media", refused.GetProperty("code").GetString());
            Assert.Empty(refused.GetProperty("streams").EnumerateArray());
        }

        [Fact]
        public async Task The_streams_message_says_where_the_media_is_served_from_only_with_an_answer() {
            using var wire = new Wire();
            wire.Rig.Probe.SourceProbe = Probes.Media(30, audio: 2);
            var sent = new List<string>();
            var messages = new ExportMessages(wire.Coordinator, (_, json) => sent.Add(json), null, () => "http://localhost:3001/media/tok");
            await messages.HandleAsync("MediaStreams", JsonSerializer.Serialize(new { requestId = "s1", mediaId = "ext1" }));
            await messages.HandleAsync("MediaStreams", JsonSerializer.Serialize(new { requestId = "s2", mediaId = "nope" }));
            Assert.Equal("http://localhost:3001/media/tok", JsonDocument.Parse(sent[0]).RootElement.GetProperty("mediaBase").GetString());
            Assert.DoesNotContain("media/tok", sent[1]);
        }

        [Fact]
        public async Task A_listener_that_throws_does_not_stop_the_export() {
            using var wire = new Wire();
            var throwing = new ExportMessages(wire.Coordinator, (_, _) => throw new InvalidOperationException("socket closed"), line => wire.Rig.Logs.Add(line));
            await throwing.HandleAsync("ExportStart", JsonSerializer.Serialize(Start()));
            await wire.Idle();
            Assert.Single(wire.Rig.ExportsEntries());
            Assert.Contains(wire.Rig.Logs, l => l.Contains("socket closed"));
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // media id -> file, with the real guards and a real store
    public class LibraryExportMediaResolverTests : IDisposable {
        readonly ExportEnv env = new();
        readonly JsonJournalStore store;
        readonly string plays;
        readonly string cfg;
        readonly string thumbs;

        public LibraryExportMediaResolverTests() {
            plays = env.Library;
            cfg = Path.Combine(env.Base, "cfg");
            thumbs = Path.Combine(env.Base, "thumbs");
            store = new JsonJournalStore(cfg);
            store.Load();
            store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "main", Kind = RootKind.Library, Path = plays }));
            store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "ext", Kind = RootKind.External, Path = env.External, State = RootState.Online }));
        }

        LibraryExportMediaResolver Resolver() => new(store, () => plays, id => new ExternalMediaResolver(store, () => thumbs).ResolveVideo(id));

        MediaRecord Add(string id, string root, string rel, string game = null, ItemState state = ItemState.Ok) {
            var record = new MediaRecord { Id = id, RootId = root, Rel = rel, Kind = MediaKind.Clip, Game = game, State = state };
            store.Apply(JournalOp.Upsert(record));
            return record;
        }

        string Put(string folder, string rel) {
            string path = Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, "media");
            return path;
        }

        [Fact]
        public void A_recording_of_the_library_is_found_through_the_guard_with_its_game() {
            string path = Put(plays, "Valorant/2026_01_01_00_00_00-ses.mp4");
            Add("aaaa1111", "main", "Valorant/2026_01_01_00_00_00-ses.mp4", game: "Valorant Ranked");
            var media = Resolver().Resolve("aaaa1111");
            Assert.NotNull(media);
            Assert.Equal(path, media.Path);
            Assert.Equal("2026_01_01_00_00_00-ses.mp4", media.FileName);
            Assert.Equal("Valorant Ranked", media.Game);
            Assert.False(media.External);
        }

        [Fact]
        public void A_recording_without_a_game_takes_the_one_of_its_folder() {
            Put(plays, "Doom/a-ses.mp4");
            Assert.Equal("Doom", Resolver().Resolve(AddId("b1", "main", "Doom/a-ses.mp4")).Game);
        }

        string AddId(string id, string root, string rel) {
            Add(id, root, rel);
            return id;
        }

        [Fact]
        public void A_reference_is_found_through_the_external_resolver() {
            string path = Put(env.External, "Games/ref.mp4");
            Add("cccc2222", "ext", "Games/ref.mp4", game: "Games");
            var media = Resolver().Resolve("cccc2222");
            Assert.NotNull(media);
            Assert.Equal(path, media.Path);
            Assert.True(media.External);
        }

        [Theory]
        [InlineData("")]
        [InlineData("a b")]
        [InlineData(@"C:\x.mp4")]
        [InlineData("../x")]
        [InlineData("a/b")]
        [InlineData("%2e%2e")]
        public void An_id_of_the_wrong_shape_is_not_looked_up(string id) {
            Assert.Null(Resolver().Resolve(id));
            Assert.Null(Resolver().Resolve(null));
            Assert.Null(Resolver().Resolve(new string('a', LibraryExportMediaResolver.MaxIdLength + 1)));
        }

        [Fact]
        public void What_the_index_does_not_vouch_for_is_not_found() {
            Put(plays, "G/missing-ses.mp4");
            Add("m1", "main", "G/missing-ses.mp4", state: ItemState.Missing);
            Assert.Null(Resolver().Resolve("m1"));
            Add("m2", "main", "G/not-there-ses.mp4");
            Assert.Null(Resolver().Resolve("m2"));
            Put(plays, "G/notes.txt");
            Add("m3", "main", "G/notes.txt");
            Assert.Null(Resolver().Resolve("m3"));
            Assert.Null(Resolver().Resolve("unknown"));

            Put(env.External, "off.mp4");
            Add("m4", "ext", "off.mp4");
            Assert.NotNull(Resolver().Resolve("m4"));
            var root = store.FindRoot("ext");
            root.State = RootState.Offline;
            store.Apply(JournalOp.ForRoot(root));
            Assert.Null(Resolver().Resolve("m4"));
        }

        [Theory]
        [InlineData("../outside.mp4")]
        [InlineData("G/../../outside.mp4")]
        [InlineData("/outside.mp4")]
        [InlineData("G/..\\outside.mp4")]
        public void A_record_whose_path_leaves_its_root_is_not_followed(string rel) {
            File.WriteAllText(Path.Combine(env.Base, "outside.mp4"), "x");
            Add("esc1", "main", rel);
            Add("esc2", "ext", rel);
            Assert.Null(Resolver().Resolve("esc1"));
            Assert.Null(Resolver().Resolve("esc2"));
        }

        [Fact]
        public void A_link_on_the_way_is_not_followed_in_the_library_or_in_a_reference() {
            string target = Path.Combine(env.Other, "elsewhere");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "x-ses.mp4"), "x");

            string libraryLink = Path.Combine(plays, "Linked");
            if (!ExportEnv.TryLink(libraryLink, target)) return;
            string externalLink = Path.Combine(env.External, "Linked");
            Assert.True(ExportEnv.TryLink(externalLink, target));
            try {
                Add("l1", "main", "Linked/x-ses.mp4");
                Add("l2", "ext", "Linked/x-ses.mp4");
                Assert.Null(Resolver().Resolve("l1"));
                Assert.Null(Resolver().Resolve("l2"));
            }
            finally {
                ExportEnv.RemoveLink(libraryLink);
                ExportEnv.RemoveLink(externalLink);
            }
        }

        [Fact]
        public void A_recording_whose_root_is_not_in_the_index_is_not_read_from_the_plays_folder() {
            Put(plays, "G/a-ses.mp4");
            var bare = new JsonJournalStore(Path.Combine(env.Base, "cfg-bare"));
            bare.Load();
            bare.Apply(JournalOp.Upsert(new MediaRecord { Id = "r1", RootId = "main", Rel = "G/a-ses.mp4", Kind = MediaKind.Clip, State = ItemState.Ok }));
            bare.Apply(JournalOp.Upsert(new MediaRecord { Id = "r2", RootId = "nowhere", Rel = "G/a-ses.mp4", Kind = MediaKind.Clip, State = ItemState.Ok }));
            var resolver = new LibraryExportMediaResolver(bare, () => plays, _ => null);
            Assert.Null(resolver.Resolve("r1"));
            Assert.Null(resolver.Resolve("r2"));
        }

        [Fact]
        public void A_recording_of_another_library_root_is_not_read_from_the_plays_folder() {
            Put(plays, "G/b-ses.mp4");
            store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "second", Kind = RootKind.Library, Path = plays, State = RootState.Online }));
            Add("o1", "second", "G/b-ses.mp4");
            Add("o2", "main", "G/b-ses.mp4");
            Assert.Null(Resolver().Resolve("o1"));
            Assert.NotNull(Resolver().Resolve("o2"));
        }

        [Fact]
        public void A_recording_of_an_offline_main_root_is_not_found() {
            Put(plays, "G/c-ses.mp4");
            Add("f1", "main", "G/c-ses.mp4");
            Assert.NotNull(Resolver().Resolve("f1"));
            var main = store.FindRoot("main");
            main.State = RootState.Offline;
            store.Apply(JournalOp.ForRoot(main));
            Assert.Null(Resolver().Resolve("f1"));
        }

        [Fact]
        public void A_recording_of_a_main_root_that_is_not_the_current_plays_folder_is_not_found() {
            string other = Path.Combine(env.Base, "OtherPlays");
            Put(plays, "G/d-ses.mp4");
            Put(other, "G/d-ses.mp4");
            Add("s1", "main", "G/d-ses.mp4");
            // the settings now name another folder, the index still says the old one: the file of the new folder is not offered as the record's
            var resolver = new LibraryExportMediaResolver(store, () => other, id => null);
            Assert.Null(resolver.Resolve("s1"));
            // and the reverse: the root is moved, the folder of the settings is the old one
            var main = store.FindRoot("main");
            main.Path = other;
            store.Apply(JournalOp.ForRoot(main));
            Assert.Null(Resolver().Resolve("s1"));
            Assert.NotNull(new LibraryExportMediaResolver(store, () => other, id => null).Resolve("s1"));
        }

        [Fact]
        public void The_same_folder_written_another_way_is_still_the_plays_folder() {
            Put(plays, "G/e-ses.mp4");
            Add("t1", "main", "G/e-ses.mp4");
            string spelled = plays + Path.DirectorySeparatorChar;
            Assert.NotNull(new LibraryExportMediaResolver(store, () => spelled, id => null).Resolve("t1"));
            if (OperatingSystem.IsWindows()) Assert.NotNull(new LibraryExportMediaResolver(store, () => plays.ToUpperInvariant(), id => null).Resolve("t1"));
        }

        [Fact]
        public void An_index_not_loaded_yet_finds_nothing_until_the_facade_loads_it() {
            using var h = new ListingHarness();
            string rel = "G/f-ses.mp4";
            string path = Path.Combine(h.Root, "G", "f-ses.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, "media");
            var seed = new JsonJournalStore(h.StoreDir);
            seed.Load();
            seed.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "main", Kind = RootKind.Library, Path = h.Root, State = RootState.Online }));
            seed.Apply(JournalOp.Upsert(new MediaRecord { Id = "z1", RootId = "main", Rel = rel, Kind = MediaKind.Clip, State = ItemState.Ok }));

            var resolver = new LibraryExportMediaResolver(h.Facade.Store, () => h.Root, _ => null);
            Assert.Null(resolver.Resolve("z1"));
            h.Facade.EnsureStoreLoaded();
            h.Facade.EnsureStoreLoaded();
            Assert.NotNull(resolver.Resolve("z1"));
        }

        public void Dispose() => env.Dispose();
    }

    // ------------------------------------------------------------------------------------------------------------------
    public class ExportMessagesWiringTests {
        static string Source(string name) {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "RePlays.csproj"))) dir = Path.GetDirectoryName(dir);
            Assert.NotNull(dir);
            return File.ReadAllText(Path.Combine(dir, name));
        }

        [Fact]
        public void The_host_switch_hands_the_export_messages_to_the_handler_and_nothing_else() {
            string messages = Source(Path.Combine("Classes", "Utils", "Messages.cs"));
            foreach (string name in ExportMessages.Names) Assert.Contains($"case \"{name}\":", messages);
            Assert.Contains("GetExportMessages().HandleAsync", messages);
        }

        [Fact]
        public void The_host_loads_the_index_before_it_builds_the_export_messages() {
            string helpers = Source(Path.Combine("Classes", "Utils", "Helpers.cs"));
            int start = helpers.IndexOf("public static ExportMessages GetExportMessages()", StringComparison.Ordinal);
            Assert.True(start >= 0);
            int load = helpers.IndexOf("facade.EnsureStoreLoaded();", start, StringComparison.Ordinal);
            int resolver = helpers.IndexOf("new LibraryExportMediaResolver(", start, StringComparison.Ordinal);
            Assert.True(load > 0 && resolver > load);
        }

        [Fact]
        public void The_editing_code_of_the_messages_has_no_input_that_is_a_path() {
            string dtos = Source(Path.Combine("Classes", "Editing", "ExportMessages.cs"));
            // no field of the messages the interface sends is named like a place on the disk
            foreach (string field in new[] { "path", "Path", "folder", "dir", "file", "output", "temp", "source", "destination " }) {
                Assert.DoesNotMatch($@"public \w+(<[^>]+>)? {field}\w* \{{ get; set; \}}", dtos);
            }
            Assert.Contains("public string destinationId { get; set; }", dtos);
            Assert.Contains("public string mediaId { get; set; }", dtos);
        }
    }
}
