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
    // CreateClips on top of ExportJob: the request built from the old message and the clip settings, the encoder of the
    // settings in the arguments, the name that makes the library list the clip, and the job under it (fakes here; the real
    // ffmpeg in ClipExporterRealFfmpegTests)
    public class ClipExporterTests {
        static ClipCut Seg(float start, float duration) => new(start, duration);
        static ClipEncoderPreference Copy() => new(false, "libx264", "CPU", 23, null);
        static ClipEncoderPreference Reenc(string codec = "libx264", string hardware = "CPU", uint quality = 23, uint? fps = null) => new(true, codec, hardware, quality, fps);

        // Messages.cs and Helpers.cs are not part of this test assembly (they need the whole application), so the host's
        // side is checked on its text: CreateClips still takes the same message, resolves the media with TryResolveMedia,
        // hands the export only the resolved file and the segments, and nothing of the old command is left
        static string HostSource(string relative) {
            for (string dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir)) {
                string path = Path.Combine(dir, "Classes", "Utils", relative);
                if (File.Exists(path)) return File.ReadAllText(path);
            }
            return null;
        }

        [Fact]
        public void The_host_still_takes_the_same_message_and_runs_the_job_on_the_resolved_file() {
            string messages = HostSource("Messages.cs");
            string helpers = HostSource("Helpers.cs");
            if (messages == null || helpers == null) return;
            int at = messages.IndexOf("case \"CreateClips\"", StringComparison.Ordinal);
            string handler = messages.Substring(at, messages.IndexOf("case \"UpdateBookmarks\"", at, StringComparison.Ordinal) - at);
            Assert.Contains("JsonSerializer.Deserialize<CreateClips>(webMessage.data)", handler);
            Assert.Contains("TryResolveMedia(data.videoPath, \"CreateClips\", out var media)", handler);
            Assert.Contains("GetClipExporter().ExportAsync(media.FullPath, data.clipSegments", handler);
            // the feedback the interface already knew
            Assert.Contains("\"Failed to create clip\"", handler);
            Assert.Contains("\"Successfully created clip\"", handler);
            Assert.Contains("SendMessage(t)", handler);
            // the class of the message has no path of a destination, a temporary or an output
            string message = messages.Substring(messages.IndexOf("public class CreateClips", StringComparison.Ordinal), 400);
            Assert.DoesNotContain("dest", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("output", message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("temp", message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void The_recursive_CreateClip_and_its_temporaries_are_gone() {
            string helpers = HostSource("Helpers.cs");
            if (helpers != null) {
                Assert.DoesNotContain("CreateClip(", helpers);
                Assert.DoesNotContain("list.txt", helpers);
                Assert.DoesNotContain("GetTempFolder(), \"temp\"", helpers);
                Assert.DoesNotContain("Path.Join(GetTempFolder(), \"temp", helpers);
            }
            Assert.Null(typeof(FfmpegArgs).GetMethod("CutClip"));
            Assert.Null(typeof(FfmpegArgs).GetMethod("ConcatClips"));
        }

        [Fact]
        public void The_host_reads_the_clip_settings_the_encoder_and_the_recording_policy_from_where_they_live() {
            string helpers = HostSource("Helpers.cs");
            if (helpers == null) return;
            Assert.Contains("new ClipEncoderPreference(clip.reEncode, clip.renderCodec, clip.renderHardware, clip.renderQuality, clip.renderCustomFps)", helpers);
            Assert.Contains("ReencodeBlocked = () => (SettingsService.Settings.storageSettings.library?.import?.pauseWhileRecording ?? true) && RecordingService.IsRecording", helpers);
            // the library's Exports folder, never a path of the interface
            Assert.Contains("new ExportDestinations(GetPlaysFolder()", helpers);
            // one place writes what a clip says of its origin, and both CreateClips and the export messages go through it
            Assert.Contains("metadata.source = ClipExporter.SourceKind", helpers);
            Assert.Contains("metadata.parentFile = parentFileName", helpers);
            Assert.Contains("metadata.game = GameNames.Sanitize(game)", helpers);
            Assert.Contains("AnnotateEditedClip(finalPath, Path.GetFileName(sourcePath), game)", helpers);
            Assert.Contains("AnnotateEditedClip(finalPath, source.FileName, source.Game, source.Title)", helpers);
        }

        [Fact]
        public void Floats_become_clean_seconds_and_a_stream_copy_is_what_no_reencode_means() {
            var request = ClipExporter.BuildRequest([Seg(0.1f, 0.2f), Seg(12.3f, 4.7f)], Copy(), "n-clp");
            Assert.Equal(VideoMode.Copy, request.VideoMode);
            Assert.Null(request.Encoder);
            Assert.Equal("mp4", request.Format);
            Assert.Null(request.AudioTracks);
            // 0.1f is 0.100000001490116...: the plan holds 0.1
            Assert.Equal(0.1, request.Plan.Segments[0].StartSec);
            Assert.Equal(0.3, request.Plan.Segments[0].EndSec, 9);
            Assert.Equal(12.3, request.Plan.Segments[1].StartSec);
            Assert.Equal(17, request.Plan.Segments[1].EndSec, 9);
        }

        [Fact]
        public void The_clip_settings_travel_with_the_request() {
            var settings = Reenc("h264_nvenc", "GPU", 19, 60);
            var request = ClipExporter.BuildRequest([Seg(1, 2)], settings, "n-clp");
            Assert.Equal(VideoMode.Reencode, request.VideoMode);
            Assert.Equal(new EncoderSettings("h264_nvenc", "GPU", 19, 60), request.Encoder);
            Assert.Null(ClipExporter.BuildRequest([Seg(1, 2)], Reenc(), "n").Encoder.Fps);
        }

        [Fact]
        public void A_quality_or_frame_rate_too_big_for_an_int_is_refused_not_wrapped() {
            var settings = Reenc(quality: uint.MaxValue, fps: uint.MaxValue);
            var request = ClipExporter.BuildRequest([Seg(1, 2)], settings, "n");
            var v = ExportRequestValidator.Validate(request, ExportTestData.Probe(60, ExportTestData.Aac(0)));
            Assert.False(v.Valid);
            Assert.Equal(ExportReasons.InvalidEncoder, v.Reason);
        }

        [Fact]
        public void No_segments_is_refused_by_the_plan() {
            foreach (var segments in new ClipCut[][] { null, [] }) {
                var request = ClipExporter.BuildRequest(segments, Copy(), "n");
                var v = ExportRequestValidator.Validate(request, ExportTestData.Probe(60, ExportTestData.Aac(0)));
                Assert.False(v.Valid);
                Assert.Equal(EditReasons.NoSegments, v.Reason);
            }
        }

        [Theory]
        [InlineData(float.NaN, 5f, EditReasons.NotFinite)]
        [InlineData(5f, 0f, EditReasons.NotIncreasing)]
        [InlineData(5f, -3f, EditReasons.NotIncreasing)]
        [InlineData(500f, 5f, EditReasons.OutOfRange)]
        [InlineData(1f, 0.05f, EditReasons.TooShort)]
        public void A_segment_that_cannot_be_cut_is_refused_with_a_reason_and_nothing_is_guessed(float start, float duration, string reason) {
            var request = ClipExporter.BuildRequest([Seg(start, duration)], Copy(), "n");
            var v = ExportRequestValidator.Validate(request, ExportTestData.Probe(60, ExportTestData.Aac(0)));
            Assert.False(v.Valid);
            Assert.Equal(reason, v.Reason);
        }

        [Fact]
        public void A_null_segment_is_refused_and_one_past_the_end_is_clamped() {
            var probe = ExportTestData.Probe(60, ExportTestData.Aac(0));
            Assert.Equal(EditReasons.NotFinite, ExportRequestValidator.Validate(ClipExporter.BuildRequest([null], Copy(), "n"), probe).Reason);
            var clamped = ExportRequestValidator.Validate(ClipExporter.BuildRequest([Seg(55, 20)], Copy(), "n"), probe);
            Assert.True(clamped.Valid);
            Assert.Equal(60, clamped.Plan.Plan.Segments[0].EndSec);
        }

        [Theory]
        [InlineData("libx264; rm -rf /", "CPU", 23, null)]
        [InlineData("-i", "CPU", 23, null)]
        [InlineData("copy", "CPU", 23, null)]
        [InlineData("libx264", "TPU", 23, null)]
        [InlineData("libx264", "CPU", 52, null)]
        [InlineData("libx264", "CPU", -1, null)]
        [InlineData("libx264", "CPU", 23, 0)]
        [InlineData("libx264", "CPU", 23, 100000)]
        [InlineData(null, "CPU", 23, null)]
        public void An_encoder_outside_what_the_settings_offer_is_refused(string codec, string hardware, int quality, int? fps) {
            var request = new ExportRequest(ExportKind.Video, ExportTestData.Cuts((1, 5)), VideoMode.Reencode, null, "mp4", "n", new EncoderSettings(codec, hardware, quality, fps));
            var v = ExportRequestValidator.Validate(request, ExportTestData.Probe(60, ExportTestData.Aac(0)));
            Assert.False(v.Valid);
            Assert.Equal(ExportReasons.InvalidEncoder, v.Reason);
        }

        [Theory]
        [InlineData("libx264", "CPU", "-crf")]
        [InlineData("libx265", "CPU", "-crf")]
        [InlineData("h264_nvenc", "GPU", "-cq:v")]
        [InlineData("hevc_amf", "GPU", "-cq:v")]
        [InlineData("h264_qsv", "GPU", "-cq:v")]
        public void The_settings_encoder_is_what_the_arguments_use_for_one_cut_and_for_several(string codec, string hardware, string qualityOption) {
            foreach (var cuts in new[] { new[] { (10.0, 20.0) }, new[] { (10.0, 20.0), (30.0, 35.0) } }) {
                var request = new ExportRequest(ExportKind.Video, ExportTestData.Cuts(cuts), VideoMode.Reencode, null, "mp4", "n", new EncoderSettings(codec, hardware, 21, 60));
                var plan = ExportTestData.Plan(request, ExportTestData.Probe(60, ExportTestData.Aac(0)));
                var commands = ExportArgs.Build(plan, new ExportPaths(Path.GetFullPath("src.mp4"), Path.GetFullPath("out.mp4"), n => Path.GetFullPath(n)));
                Assert.True(commands.Ok, commands.Error);
                var args = commands.Steps[^1].Args.ToList();
                int c = args.IndexOf("-c:v");
                Assert.Equal([codec, qualityOption, "21", "-r", "60"], args.GetRange(c + 1, 5));
                // what the old command never set is not set now
                Assert.DoesNotContain("-preset", args);
                Assert.DoesNotContain("-pix_fmt", args);
                Assert.DoesNotContain("-y", args);
                Assert.Contains("-n", args);
            }
        }

        [Fact]
        public void Without_an_encoder_the_defaults_of_the_export_are_unchanged() {
            var request = new ExportRequest(ExportKind.Video, ExportTestData.Cuts((10, 20)), VideoMode.Reencode, null, "mp4", "n");
            var plan = ExportTestData.Plan(request, ExportTestData.Probe(60, ExportTestData.Aac(0)));
            var args = ExportArgs.Build(plan, new ExportPaths(Path.GetFullPath("src.mp4"), Path.GetFullPath("out.mp4"), n => Path.GetFullPath(n))).Steps[0].Args;
            Assert.Contains("libx264", args);
            Assert.Contains("veryfast", args);
        }

        [Fact]
        public void The_name_ends_in_clp_and_a_taken_name_takes_a_number_before_it() {
            var at = new DateTime(2026, 12, 21, 9, 8, 7);
            Assert.Equal("2026_12_21_09_08_07-clp", ClipExporter.ClipName(at, _ => false));
            var taken = new HashSet<string> { "2026_12_21_09_08_07-clp", "2026_12_21_09_08_07_2-clp" };
            Assert.Equal("2026_12_21_09_08_07_3-clp", ClipExporter.ClipName(at, taken.Contains));
            Assert.True(MediaKinds.IsListed("2026_12_21_09_08_07_3-clp.mp4"));
            Assert.False(MediaKinds.IsListed("2026_12_21_09_08_07-clp (2).mp4"));
        }

        // ---- the job under it, with fakes ----

        sealed class Rig : IDisposable {
            public JobRig Job { get; } = new();
            public ClipEncoderPreference Settings { get; set; } = Copy();
            public volatile bool Blocked;
            public INoReplaceMover Mover { get; set; }
            public List<(string path, string parent)> Annotated { get; } = [];
            public DateTime Now { get; set; } = new(2026, 12, 21, 9, 8, 7);

            public Rig() {
                // every clip of these tests is 5 s long
                Job.Probe.Output = _ => Probes.Media(5);
            }

            public ClipExporter Exporter(Action<string, string> note = null) => new(() => new ExportJobServices {
                Destinations = Job.Env.Policy(), Probe = Job.Probe, Runner = Job.Runner, Gate = Job.Gate,
                Workspace = new ExportWorkspaceOptions { Wait = _ => { }, Mover = Mover ?? NoReplaceMover.Default },
                ReencodeBlocked = () => Blocked,
            }, () => Settings, note ?? ((p, s) => Annotated.Add((p, s))), () => Now);

            public void Dispose() => Job.Dispose();
        }

        [Fact]
        public async Task A_clip_is_published_in_Exports_with_the_clp_name_and_noted_after_it() {
            using var rig = new Rig();
            var before = ExportEnv.Snapshot(rig.Job.Env.External);
            var outcome = await rig.Exporter().ExportAsync(rig.Job.Media, [Seg(10, 5)]);

            Assert.True(outcome.Ok, outcome.Code + " " + outcome.Detail);
            string expected = Path.Combine(rig.Job.Env.Library, "Exports", "2026_12_21_09_08_07-clp.mp4");
            Assert.Equal(expected, outcome.FinalPath);
            Assert.True(File.Exists(expected));
            Assert.Equal([(expected, rig.Job.Media)], rig.Annotated);
            Assert.Equal(before, ExportEnv.Snapshot(rig.Job.Env.External));
            Assert.True(MediaKinds.IsListed(Path.GetFileName(expected)));
        }

        [Fact]
        public async Task A_name_that_exists_is_never_replaced() {
            using var rig = new Rig();
            string exports = Path.Combine(rig.Job.Env.Library, "Exports");
            Directory.CreateDirectory(exports);
            string taken = Path.Combine(exports, "2026_12_21_09_08_07-clp.mp4");
            File.WriteAllText(taken, "already here");
            string hash = ExportEnv.Sha(taken);

            var outcome = await rig.Exporter().ExportAsync(rig.Job.Media, [Seg(10, 5)]);

            Assert.True(outcome.Ok, outcome.Code + " " + outcome.Detail);
            Assert.Equal(Path.Combine(exports, "2026_12_21_09_08_07_2-clp.mp4"), outcome.FinalPath);
            Assert.Equal(hash, ExportEnv.Sha(taken));
        }

        [Fact]
        public async Task A_name_taken_during_publish_still_produces_a_listed_clip() {
            using var rig = new Rig();
            string rival = null;
            rig.Mover = new HookedMover(target => {
                if (rival != null) return;
                rival = target;
                File.WriteAllText(target, "another clip");
            });

            var outcome = await rig.Exporter().ExportAsync(rig.Job.Media, [Seg(10, 5)]);

            Assert.True(outcome.Ok, outcome.Code + " " + outcome.Detail);
            Assert.Equal("another clip", File.ReadAllText(rival));
            Assert.Equal("2026_12_21_09_08_07 (2)-clp.mp4", Path.GetFileName(outcome.FinalPath));
            Assert.True(MediaKinds.IsListed(Path.GetFileName(outcome.FinalPath)));
        }

        [Fact]
        public async Task A_reencode_does_not_start_while_a_recording_holds_the_encoder_and_says_why() {
            using var rig = new Rig { Blocked = true };
            rig.Settings = Reenc();
            var outcome = await rig.Exporter().ExportAsync(rig.Job.Media, [Seg(10, 5)]);

            Assert.False(outcome.Ok);
            Assert.Equal("encoder_in_use", outcome.Code);
            Assert.Empty(rig.Job.Runner.Calls);
            Assert.Empty(rig.Annotated);
            string exports = Path.Combine(rig.Job.Env.Library, "Exports");
            Assert.True(!Directory.Exists(exports) || Directory.GetFileSystemEntries(exports).Length == 0);
        }

        [Fact]
        public async Task A_stream_copy_does_not_use_the_encoder_so_a_recording_does_not_stop_it() {
            using var rig = new Rig { Blocked = true };
            var outcome = await rig.Exporter().ExportAsync(rig.Job.Media, [Seg(10, 5)]);
            Assert.True(outcome.Ok, outcome.Code);
        }

        [Fact]
        public async Task A_recording_that_starts_while_the_job_waits_its_turn_stops_it_before_it_encodes() {
            using var rig = new Rig();
            rig.Settings = Reenc();
            var lease = await rig.Job.Gate.EnterAsync(CancellationToken.None);
            var waiting = rig.Exporter().ExportAsync(rig.Job.Media, [Seg(10, 5)]);
            await Task.Delay(150);
            Assert.False(waiting.IsCompleted);
            rig.Blocked = true;
            lease.Dispose();
            var outcome = await waiting.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal("encoder_in_use", outcome.Code);
            Assert.Empty(rig.Job.Runner.Calls);
        }

        [Fact]
        public async Task A_failed_job_is_a_failed_outcome_with_the_code_and_nothing_is_noted() {
            using var rig = new Rig();
            rig.Job.Runner.Script = (_, _, _) => Task.FromResult(new ExportProcessResult(1, false, "boom"));
            var outcome = await rig.Exporter().ExportAsync(rig.Job.Media, [Seg(10, 5)]);
            Assert.False(outcome.Ok);
            Assert.Equal("process_failed", outcome.Code);
            Assert.Empty(rig.Annotated);
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(rig.Job.Env.Library, "Exports")));
        }

        [Fact]
        public async Task Missing_export_tools_are_reported_as_a_failure() {
            var exporter = new ClipExporter(
                () => throw new FileNotFoundException("ffmpeg"),
                Copy,
                (_, _) => throw new Exception("must not annotate"));

            var outcome = await exporter.ExportAsync(Path.GetFullPath("source.mp4"), [Seg(10, 5)]);

            Assert.False(outcome.Ok);
            Assert.Equal("unexpected", outcome.Code);
        }

        [Fact]
        public async Task A_segment_that_cannot_be_cut_fails_before_any_process_starts() {
            using var rig = new Rig();
            var outcome = await rig.Exporter().ExportAsync(rig.Job.Media, [Seg(10, 0)]);
            Assert.False(outcome.Ok);
            Assert.Equal("invalid_request", outcome.Code);
            Assert.Empty(rig.Job.Runner.Calls);
        }

        [Fact]
        public async Task A_note_that_throws_does_not_undo_a_published_clip() {
            using var rig = new Rig();
            var outcome = await rig.Exporter((_, _) => throw new IOException("sidecar")).ExportAsync(rig.Job.Media, [Seg(10, 5)]);
            Assert.True(outcome.Ok);
            Assert.True(File.Exists(outcome.FinalPath));
        }

        [Fact]
        public void ClipCutter_takes_the_gate_it_is_given_and_the_process_gate_by_default() {
            var field = typeof(ClipCutter).GetField("reencodeQueue", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.Same(ReencodeGate.Shared, field.GetValue(new ClipCutter(null)));
            var own = new ReencodeGate();
            Assert.Same(own, field.GetValue(new ClipCutter(null, gate: own)));
        }
    }

    // the real ffmpeg: one cut, several, the encoder of the settings, the listing, an external read-only source
    [Collection("Real FFmpeg")]
    public class ClipExporterRealFfmpegTests : IDisposable {
        readonly ExportEnv env = new();
        readonly FfmpegTools tools = TestFfmpeg.Find();
        readonly List<string> annotated = [];

        public void Dispose() => env.Dispose();

        static ClipCut Seg(float start, float duration) => new(start, duration);
        static ClipEncoderPreference Copy() => new(false, "libx264", "CPU", 23, null);
        static ClipEncoderPreference Reenc(string codec = "libx264", string hardware = "CPU", uint quality = 23, uint? fps = null) => new(true, codec, hardware, quality, fps);

        ClipExporter Exporter(ClipEncoderPreference settings, Func<bool> blocked = null) =>
            new(() => new ExportJobServices {
                Destinations = env.Policy(), Probe = new FfmpegExportProbe(tools), Runner = new FfmpegProcessRunner(tools),
                Gate = new ReencodeGate(), ReencodeBlocked = blocked,
            }, () => settings, (p, s) => { lock (annotated) annotated.Add(p + "|" + s); }, () => new DateTime(2026, 12, 21, 9, 8, 7));

        // 20 s, two audio streams, in the read-only external root with its siblings
        async Task<string> ExternalSourceAsync() {
            string one = await TestFfmpeg.MakeSourceAsync(tools, env.Base, "one.mp4", 20, 30);
            string media = ExportExternalSourceTests.BuildExternal(env);
            File.Delete(media);
            var r = await tools.RunAsync(tools.Ffmpeg, ["-v", "error", "-i", one, "-i", one, "-map", "0", "-map", "1:a", "-c", "copy", media], TimeSpan.FromMinutes(1));
            Assert.Equal(0, r.ExitCode);
            File.Delete(one);
            return media;
        }

        async Task<MediaProbe> ProbeAsync(string path) => await new FfmpegExportProbe(tools).ProbeAsync(path, CancellationToken.None);

        static string[] Exports(string library) {
            string dir = Path.Combine(library, "Exports");
            return Directory.Exists(dir) ? Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray() : [];
        }

        // the old command left temp{i}.mp4 and list.txt behind; the job leaves nothing but what it published
        static void AssertNoLegacyFiles(params string[] roots) {
            foreach (string root in roots.Where(Directory.Exists)) {
                var names = Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToList();
                Assert.DoesNotContain("list.txt", names);
                Assert.DoesNotContain(names, n => n.StartsWith("temp", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(names, n => n.StartsWith(".gamerec-export", StringComparison.Ordinal));
                Assert.DoesNotContain(names, n => n.EndsWith(".part.mp4", StringComparison.Ordinal));
            }
        }

        [Fact]
        public async Task One_cut_by_stream_copy_from_an_external_source_leaves_the_source_alone() {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            var before = ExportEnv.Snapshot(env.External);

            var outcome = await Exporter(Copy()).ExportAsync(source, [Seg(5, 6)]).WaitAsync(Waits.Long);

            Assert.True(outcome.Ok, outcome.Code + " " + outcome.Detail);
            Assert.Equal(["2026_12_21_09_08_07-clp.mp4"], Exports(env.Library));
            var output = await ProbeAsync(outcome.FinalPath);
            Assert.InRange(output.FormatDuration, 5.5, 6.6);
            Assert.Equal(2, output.AudioStreams.Count);
            Assert.Equal([outcome.FinalPath + "|" + source], annotated);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            AssertNoLegacyFiles(env.Library, env.External, env.Other);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Several_cuts_are_one_file_in_time_order_without_list_or_temp_files(bool reEncode) {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            var before = ExportEnv.Snapshot(env.External);

            var outcome = await Exporter(reEncode ? Reenc() : Copy()).ExportAsync(source, [Seg(12, 3), Seg(2, 4), Seg(8, 2)]).WaitAsync(Waits.Long);

            Assert.True(outcome.Ok, outcome.Code + " " + outcome.Detail);
            Assert.Single(Exports(env.Library));
            var output = await ProbeAsync(outcome.FinalPath);
            Assert.InRange(output.FormatDuration, 8.4, 9.8);
            Assert.Equal(2, output.AudioStreams.Count);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            AssertNoLegacyFiles(env.Library, env.External, env.Other);
        }

        [Fact]
        public async Task The_settings_encoder_and_frame_rate_reach_the_file() {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            var settings = Reenc("libx265", "CPU", 30, 15);

            var outcome = await Exporter(settings).ExportAsync(source, [Seg(2, 6)]).WaitAsync(Waits.Long);

            Assert.True(outcome.Ok, outcome.Code + " " + outcome.Detail);
            var output = await ProbeAsync(outcome.FinalPath);
            Assert.Equal("hevc", output.VideoCodec);
            var times = await TestFfmpeg.FrameTimesAsync(tools, outcome.FinalPath);
            // 15 fps for about 6 s
            Assert.InRange(times.Count, 80, 100);
            AssertNoLegacyFiles(env.Library, env.Other);
        }

        [Fact]
        public async Task A_recording_blocks_the_reencode_but_not_the_copy() {
            if (tools == null) return;
            string source = await ExternalSourceAsync();

            var blocked = await Exporter(Reenc(), () => true).ExportAsync(source, [Seg(2, 6)]).WaitAsync(Waits.Long);
            Assert.Equal("encoder_in_use", blocked.Code);
            Assert.Empty(Exports(env.Library));

            var copy = await Exporter(Copy(), () => true).ExportAsync(source, [Seg(2, 6)]).WaitAsync(Waits.Long);
            Assert.True(copy.Ok, copy.Code);
        }

        [Fact]
        public async Task Two_clips_asked_in_the_same_second_are_two_files_and_neither_is_overwritten() {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            var exporter = Exporter(Copy());

            var first = await exporter.ExportAsync(source, [Seg(1, 4)]).WaitAsync(Waits.Long);
            string hash = ExportEnv.Sha(first.FinalPath);
            var second = await exporter.ExportAsync(source, [Seg(10, 4)]).WaitAsync(Waits.Long);

            Assert.True(first.Ok && second.Ok);
            Assert.NotEqual(first.FinalPath, second.FinalPath);
            Assert.Equal(hash, ExportEnv.Sha(first.FinalPath));
            Assert.EndsWith("_2-clp.mp4", second.FinalPath);

            // and at the very same instant, in parallel: one of them may land on a "(2)" name, none is lost or replaced
            var both = await Task.WhenAll(exporter.ExportAsync(source, [Seg(1, 4)]), exporter.ExportAsync(source, [Seg(3, 4)])).WaitAsync(Waits.Long);
            Assert.All(both, o => Assert.True(o.Ok, o.Code));
            Assert.Equal(4, Exports(env.Library).Length);
            Assert.Equal(hash, ExportEnv.Sha(first.FinalPath));
            AssertNoLegacyFiles(env.Library);
        }

        [Fact]
        public async Task The_clip_is_listed_by_the_library_with_its_session_and_source_edit() {
            if (tools == null) return;
            string source = await ExternalSourceAsync();
            // the source also lives in the library, as a session: its name is what parentFile keeps
            string session = Path.Combine(env.Library, "Game", "2026_12_21_08_00_00-ses.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(session));
            File.Copy(source, session);

            using var h = new ListingHarness();
            h.UsePlaysFolder(env.Library);
            var exporter = new ClipExporter(() => new ExportJobServices {
                Destinations = env.Policy(), Probe = new FfmpegExportProbe(tools), Runner = new FfmpegProcessRunner(tools), Gate = new ReencodeGate(),
            }, () => Copy(), (path, parent) => h.Services.Metadata.Update(path, m => {
                m.parentFile = Path.GetFileName(parent);
                m.source = ClipExporter.SourceKind;
                m.game = Path.GetFileName(Path.GetDirectoryName(parent));
            }), () => new DateTime(2026, 12, 21, 9, 8, 7));

            var outcome = await exporter.ExportAsync(session, [Seg(2, 5)]).WaitAsync(Waits.Long);
            Assert.True(outcome.Ok, outcome.Code + " " + outcome.Detail);
            h.Probe.Known[Path.GetFileName(outcome.FinalPath)] = (5, 30);
            h.Probe.Known[Path.GetFileName(session)] = (20, 30);

            // the sidecar says where the clip came from
            string sidecar = File.ReadAllText(MediaMetadataService.SidecarPath(outcome.FinalPath));
            Assert.Contains("2026_12_21_08_00_00-ses.mp4", sidecar);
            Assert.Contains("\"edit\"", sidecar);

            var list = h.IndexedFirst("Game", "Latest");
            var clip = Assert.Single(list.clips);
            Assert.Equal("2026_12_21_09_08_07-clp.mp4", clip.fileName);
            Assert.Equal("2026_12_21_08_00_00-ses.mp4", clip.metadata.parentFile);
            Assert.Equal("edit", clip.metadata.source);
            Assert.Equal("Game", clip.metadata.game);
            Assert.Equal("Game", clip.game);
            Assert.Contains(list.sessions, s => s.fileName == "2026_12_21_08_00_00-ses.mp4");
            Assert.Empty(list.corrupted);
            AssertNoLegacyFiles(env.Library);
        }

        [Fact]
        public async Task ClipCutter_waits_for_the_gate_before_it_re_encodes() {
            if (tools == null) return;
            string dir = Path.Combine(env.Base, "cutter");
            Directory.CreateDirectory(dir);
            // long GOP: the cut cannot be a copy, so it has to take the gate
            string src = await TestFfmpeg.MakeSourceAsync(tools, dir, "long.mp4", 60, 250);
            var gate = new ReencodeGate();
            var cutter = new ClipCutter(tools, gate: gate);
            var plan = ClipTrimPlanner.Plan(15, 37, 60, 60);
            string dst = Path.Combine(dir, "x-clp.mp4");

            Task<CutResult> cut;
            var lease = await gate.EnterAsync(CancellationToken.None);
            try {
                cut = cutter.CutAsync(src, dst, plan);
                await Task.Delay(1500);
                Assert.False(cut.IsCompleted);
                Assert.False(File.Exists(dst));
            }
            finally {
                lease.Dispose();
            }
            var result = await cut.WaitAsync(Waits.Long);
            Assert.True(result.Success, result.Error);
            Assert.Equal("reencode", result.Method);
        }
    }
}
