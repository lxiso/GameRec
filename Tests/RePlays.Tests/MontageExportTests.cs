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
    // a project as one video: what is refused before anything runs, what the tool is asked for, and who is told
    public class MontageExportTests {
        static MontageProject Project(params (string id, double s, double e)[] clips) => new() {
            Id = new string('9', 32), Revision = 3, Name = "Best of", Clips = clips.Select(c => new MontageClip(c.id, c.s, c.e)).ToList(),
        };

        static void AnswerExactly(CoordRig rig, double seconds) =>
            rig.Probe.Output = _ => Probes.Media(seconds);

        [Fact]
        public async Task A_project_becomes_one_clip_of_the_library_in_the_order_of_the_project() {
            using var rig = new CoordRig();
            AnswerExactly(rig, 9);
            var asked = new List<IReadOnlyList<string>>();
            rig.Runner.Script = (args, o, c) => {
                lock (asked) asked.Add(args);
                return Task.FromResult(FakeExportRunner.Default(args, o));
            };
            var result = await rig.Finish(rig.Coordinator.StartMontage(Project(("lib1", 20, 24), ("ext1", 1, 5), ("lib1", 2, 3))));
            Assert.True(result.Ok, result.Code + " " + string.Join("|", rig.Logs));
            Assert.Equal(["2026_12_21_10_00_00-clp.mp4"], rig.ExportsEntries());
            Assert.Equal(new string('9', 32), result.MediaId);
            Assert.Equal([rig.LibraryMediaPath, rig.External, rig.LibraryMediaPath], asked.Take(3).Select(a => a[a.ToList().IndexOf("-i") + 1]));
            Assert.Equal(["20", "1", "2"], asked.Take(3).Select(a => a[a.ToList().IndexOf("-ss") + 1]));
            Assert.Contains("concat", asked[3]);
            Assert.All(asked, a => Assert.DoesNotContain("-y", a));
            var note = Assert.Single(rig.Annotated).Media;
            Assert.Equal(("Best of", "Games", null), (note.Title, note.Game, note.FileName));
        }

        [Fact]
        public void A_missing_video_refuses_the_export_and_is_named() {
            using var rig = new CoordRig();
            var answers = new List<ExportStartOutcome>();
            var started = rig.Coordinator.StartMontage(Project(("lib1", 0, 1), ("gone", 0, 1), ("gone", 2, 3)), answers.Add);
            Assert.Equal((false, ExportStartCodes.MissingMedia), (started.Ok, started.Code));
            Assert.Equal(["gone"], started.Missing);
            Assert.Same(started, Assert.Single(answers));
            Assert.False(Directory.Exists(rig.Exports));
            Assert.Equal(ExportStartCodes.InvalidRequest, rig.Coordinator.StartMontage(Project()).Code);
        }

        [Fact]
        public async Task A_montage_shorter_than_asked_is_not_published() {
            using var rig = new CoordRig();
            AnswerExactly(rig, 7);
            var result = await rig.Finish(rig.Coordinator.StartMontage(Project(("lib1", 0, 4), ("ext1", 0, 4))));
            Assert.Equal("verification_rejected", result.Code);
            Assert.Empty(rig.ExportsEntries());
        }

        [Fact]
        public async Task A_cancel_between_the_pieces_leaves_nothing() {
            using var rig = new CoordRig();
            rig.HoldRunner();
            var started = rig.Coordinator.StartMontage(Project(("lib1", 0, 4), ("ext1", 0, 4)));
            await rig.WaitStarted();
            Assert.True(rig.Coordinator.Cancel(started.JobId).Ok);
            Assert.Equal("cancelled", (await rig.Finish(started)).Code);
            Assert.Empty(rig.ExportsEntries());
        }

        [Fact]
        public void An_excerpt_past_the_end_is_cut_there_and_one_outside_is_refused() {
            var probes = new Dictionary<string, MediaProbe> { ["a"] = Probes.Media(10) };
            Assert.Equal(120, Assert.Single(MontagePlanner.Plan([new("a", 8, 12)], probes).Pieces).Frames);
            var bad = MontagePlanner.Plan([new("a", 0, 1), new("a", 10, 12)], probes);
            Assert.Equal((false, MontageReasons.OutOfRange, 1), (bad.Valid, bad.Reason, bad.BadIndex));
            Assert.Equal(MontageReasons.Unreadable, MontagePlanner.Plan([new("b", 0, 1)], probes).Reason);
        }

        [Theory]
        [InlineData("libx265", "CPU", "libx264")]
        [InlineData("hevc_amf", "GPU", "libx264")]
        [InlineData("h264_nvenc", "GPU", "h264_nvenc")]
        [InlineData("libx264", "CPU", "libx264")]
        public void The_encoder_is_one_that_is_known_to_work(string chosen, string hardware, string used) {
            var commands = MontageArgs.Build([new(@"C:\v\a.mp4", 0, 60, true)], new MontageLook(1080), new EncoderSettings(chosen, hardware, 21), @"C:\w\out.mp4", n => @"C:\w\" + n);
            if (!OperatingSystem.IsWindows()) return;
            var args = commands.Steps[0].Args.ToList();
            Assert.Equal(used, args[args.IndexOf("-c:v") + 1]);
        }

        [Fact]
        public void The_message_exports_the_revision_the_host_holds() {
            string dir = Path.Combine(Path.GetTempPath(), "gamerec-projexp-" + Guid.NewGuid().ToString("N"));
            try {
                var store = new MontageProjectStore(() => dir);
                var p = store.Create("p", null, [new MontageClip("m1", 0, 1)]).Project;
                var sent = new List<(string Name, JsonElement Data)>();
                var exported = new List<MontageProject>();
                byte[] picture = null;
                var messages = new MontageProjectMessages(store, (n, json) => sent.Add((n, JsonDocument.Parse(json).RootElement)), null, (project, title, reply) => {
                    exported.Add(project);
                    picture = title;
                    reply(new ExportStartOutcome(false, null, ExportStartCodes.MissingMedia, ["m1"]));
                });
                messages.Handle("ProjectExport", JsonSerializer.Serialize(new { requestId = "r1", projectId = p.Id, baseRevision = 7 }));
                Assert.Equal(("ExportStarted", MontageCodes.RevisionConflict), (sent[^1].Name, sent[^1].Data.GetProperty("code").GetString()));
                Assert.Empty(exported);
                messages.Handle("ProjectExport", JsonSerializer.Serialize(new { requestId = "r2", projectId = p.Id, baseRevision = 1 }));
                Assert.Equal(p.Id, Assert.Single(exported).Id);
                Assert.Equal(("r2", "m1"), (sent[^1].Data.GetProperty("requestId").GetString(), sent[^1].Data.GetProperty("missing")[0].GetString()));
                Assert.Null(picture);
                // a picture is far larger than any other message
                byte[] large = new byte[300_000];
                large[^1] = 7;
                messages.Handle("ProjectExport", JsonSerializer.Serialize(new { projectId = p.Id, baseRevision = 1, titleImage = Convert.ToBase64String(large) }));
                Assert.Equal(large, picture);
                messages.Handle("ProjectExport", JsonSerializer.Serialize(new { projectId = p.Id, baseRevision = 1, titleImage = "not base64" }));
                Assert.Null(picture);
            }
            finally {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }
    }

    // the real ffmpeg, on videos that have nothing in common: size, shape, frame rate, sound. Each source has its own colour and
    // a flash with a beep at a known moment, so the order, the length and the sync are read from the result
    [Collection("Real FFmpeg")]
    public class MontageRealTests : IDisposable {
        readonly string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gamerec montage 'real' " + Guid.NewGuid().ToString("N"))).FullName;
        readonly FfmpegTools tools = TestFfmpeg.Find();

        public void Dispose() {
            try { Directory.Delete(dir, true); } catch { }
        }

        // white, with a 1 kHz beep, from 3.0 to 3.2 s; otherwise the grey level given, in silence
        async Task<string> Make(string name, string size, string fps, int grey, bool sound, string extra = null) {
            string path = Path.Combine(dir, name);
            var args = new List<string> { "-v", "error", "-f", "lavfi", "-i", $"color=c=black:s={size}:r={fps}:d=6,format=yuv420p,geq=lum='if(between(T,3,3.1999),235,{grey})':cb=128:cr=128" };
            if (sound) args.AddRange(["-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=44100:duration=6,volume='if(between(t,3,3.2),1,0)':eval=frame", "-c:a", "aac"]);
            args.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-g", "250"]);
            if (extra != null) args.AddRange(extra.Split(' '));
            args.Add(path);
            var r = await tools.RunAsync(tools.Ffmpeg, args, TimeSpan.FromMinutes(1));
            Assert.True(r.ExitCode == 0, r.StdErr);
            return path;
        }

        [Fact]
        public async Task Videos_of_different_sizes_rates_and_sound_are_joined_in_order_and_in_sync() {
            if (tools == null) return;
            var made = await Task.WhenAll(
                Make("wide.mp4", "640x360", "60", 40, true),
                Make("tall.mkv", "270x480", "30000/1001", 90, true),
                Make("mute.mp4", "320x240", "24", 140, false));
            var store = new FakeMediaResolver();
            string library = Directory.CreateDirectory(Path.Combine(dir, "library")).FullName;
            for (int i = 0; i < 3; i++) store.Items["m" + i] = new ExportMedia("m" + i, made[i], Path.GetFileName(made[i]), "G", false);
            var gate = new ReencodeGate();
            var results = new List<ExportResultEvent>();
            var logs = new List<string>();
            var fractions = new List<double>();
            var coordinator = new ExportCoordinator(store, () => new ExportJobServices {
                Destinations = new ExportDestinations(library, () => [], () => []),
                Probe = new FfmpegExportProbe(tools), SourceProbe = new FfmpegExportProbe(tools, measureVideoSpan: false), Runner = new FfmpegProcessRunner(tools), Gate = gate,
            }, () => null, null, p => fractions.Add(p.Fraction), results.Add, null, logs.Add);
            // 14 pieces of odd lengths: a drift per join would add up. Each has its flash 0.5 s after it begins (the mute one: only the flash)
            var clips = new List<MontageClip>();
            int[] order = [0, 1, 2, 1, 0, 2, 0, 1, 1, 0, 2, 0, 1, 0];
            for (int i = 0; i < order.Length; i++) clips.Add(new MontageClip("m" + order[i], 2.5, 3.5 + i * 0.0137));
            var started = coordinator.StartMontage(new MontageProject { Id = "p", Name = "n", Height = 720, Clips = clips });
            Assert.True(started.Ok, started.Code);
            Assert.True(await coordinator.WhenIdleAsync(TimeSpan.FromMinutes(2)));
            Assert.True(results[0].Ok, string.Join("\n", logs));
            Assert.Equal(fractions.OrderBy(x => x), fractions);

            string output = Assert.Single(Directory.GetFileSystemEntries(Path.Combine(library, "Exports")));
            var frames = clips.Select(c => (int)Math.Round((c.End - c.Start) * 60, MidpointRounding.AwayFromZero)).ToList();
            var luma = await Levels(output);
            Assert.Equal(frames.Sum(), luma.Count);

            // the picture: which source each piece is, and the frame its flash begins on
            var starts = new List<int>();
            int at = 0;
            foreach (int n in frames) {
                starts.Add(at);
                at += n;
            }
            var flashes = Enumerable.Range(1, luma.Count - 1).Where(i => luma[i] > 200 && luma[i - 1] <= 200).ToList();
            Assert.Equal(order.Length, flashes.Count);
            int[] grey = [40, 90, 140];
            for (int i = 0; i < order.Length; i++) {
                Assert.InRange(luma[starts[i] + 5], grey[order[i]] - 6, grey[order[i]] + 6);
                // a source of 24 frames a second can only be right to one of its own frames
                Assert.InRange(flashes[i] - starts[i], 28, 33);
            }

            // the sound: a beep for each flash that has one, at the same moment
            var beeps = await Beeps(output);
            var expected = Enumerable.Range(0, order.Length).Where(i => order[i] != 2).Select(i => flashes[i] / 60.0).ToList();
            Assert.Equal(expected.Count, beeps.Count);
            for (int i = 0; i < beeps.Count; i++) Assert.InRange(beeps[i] - expected[i], -0.045, 0.045);

            var probe = await tools.ProbeAsync(output);
            Assert.InRange(probe.VideoSpan, (frames.Sum() - 1) / 60.0, (frames.Sum() + 1) / 60.0);
            // nothing of the sources changed place
            Assert.Equal(3, Directory.GetFiles(dir).Length);
        }

        [Fact]
        public async Task Volumes_a_dissolve_and_the_music_are_what_the_project_says() {
            if (tools == null) return;
            async Task Run(params string[] args) {
                var r = await tools.RunAsync(tools.Ffmpeg, ["-v", "error", .. args], TimeSpan.FromMinutes(1));
                Assert.True(r.ExitCode == 0, r.StdErr);
            }
            string Grey(int level) => $"color=c=black:s=320x180:r=60:d=5,format=yuv420p,geq=lum={level}:cb=128:cr=128";
            string Tone(int hz) => $"sine=frequency={hz}:sample_rate=48000:duration=5,pan=stereo|c0=c0|c1=c0";
            string game = Path.Combine(dir, "game.mkv"), clip = Path.Combine(dir, "clip.mp4"), song = Path.Combine(dir, "song.wav");
            await Task.WhenAll(
                // the first stream is the two others together, as a recording of the application has it
                Run("-f", "lavfi", "-i", Grey(40), "-f", "lavfi", "-i", Tone(3000), "-f", "lavfi", "-i", Tone(500), "-f", "lavfi", "-i", Tone(1500), "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:a", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", game),
                // one channel here and in the song: as loud as the others
                Run("-f", "lavfi", "-i", Grey(200), "-f", "lavfi", "-i", "sine=frequency=900:sample_rate=48000:duration=5", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", clip),
                Run("-f", "lavfi", "-i", "sine=frequency=6000:sample_rate=44100:duration=1.3", song));
            var store = new FakeMediaResolver();
            store.Items["game"] = new ExportMedia("game", game, "game.mkv", "G", false);
            store.Items["clip"] = new ExportMedia("clip", clip, "clip.mp4", "G", false);
            string library = Directory.CreateDirectory(Path.Combine(dir, "library")).FullName;
            var gate = new ReencodeGate();
            var results = new List<ExportResultEvent>();
            var logs = new List<string>();
            var coordinator = new ExportCoordinator(store, () => new ExportJobServices {
                Destinations = new ExportDestinations(library, () => [], () => []),
                Probe = new FfmpegExportProbe(tools), SourceProbe = new FfmpegExportProbe(tools, measureVideoSpan: false), Runner = new FfmpegProcessRunner(tools), Gate = gate,
            }, () => null, null, null, results.Add, null, logs.Add);
            var project = new MontageProject {
                Id = "p", Name = "n", Height = 720, Music = new MontageMusic("m", 0.5),
                Clips = [new("game", 1, 4, [new(1, 0.5), new(2, 0), new(7, 1)], 1), new("clip", 0, 3), new("clip", 1, 2, [])],
            };
            Assert.Equal(ExportStartCodes.MissingMusic, coordinator.StartMontage(project, musicPath: song + ".gone").Code);
            Assert.True(coordinator.StartMontage(project, musicPath: song).Ok);
            Assert.True(await coordinator.WhenIdleAsync(TimeSpan.FromMinutes(2)));
            Assert.True(results[0].Ok, string.Join("\n", logs));

            // 3 s and 3 s with one in common, and one more
            string output = Assert.Single(Directory.GetFileSystemEntries(Path.Combine(library, "Exports")));
            var luma = await Levels(output);
            Assert.Equal(360, luma.Count);
            Assert.Equal(MontageProjectStore.TotalSec(project.Clips), luma.Count / 60.0, 3);
            Assert.InRange(luma[110], 36, 44);
            Assert.InRange(luma[150], 105, 135);
            Assert.InRange(luma[190], 194, 206);
            for (int i = 121; i < 180; i++) Assert.True(luma[i] >= luma[i - 1] - 1, $"frame {i}");

            string raw = Path.Combine(dir, "library", "mix.raw");
            await Run("-i", output, "-vn", "-ac", "1", "-ar", "48000", "-f", "s16le", raw);
            var bytes = File.ReadAllBytes(raw);
            // how loud a tone is in the 0.2 s from a moment, against the tone of the sources (which is 1/8 of the full scale)
            double Level(double at, int hz) {
                double re = 0, im = 0;
                int n = 9600, from = (int)(at * 48000);
                for (int i = 0; i < n; i++) {
                    double v = BitConverter.ToInt16(bytes, (from + i) * 2) / 32768.0;
                    re += v * Math.Cos(2 * Math.PI * hz * i / 48000);
                    im += v * Math.Sin(2 * Math.PI * hz * i / 48000);
                }
                return 2 * Math.Sqrt(re * re + im * im) / n * 8;
            }
            Assert.InRange(Level(1, 500), 0.45, 0.55);
            Assert.True(Level(1, 1500) < 0.02);
            Assert.True(Level(1, 3000) < 0.02);
            // in the middle of the dissolve both are heard, each at 0.7 of its own
            Assert.InRange(Level(2.4, 500), 0.3, 0.41);
            Assert.InRange(Level(2.4, 900), 0.6, 0.82);
            Assert.InRange(Level(4, 900), 0.93, 1.07);
            Assert.True(Level(4, 500) < 0.02);
            Assert.True(Level(5.4, 900) < 0.02);
            // the song is 1.3 s long: it goes on, and is fading at the end
            foreach (double at in new[] { 0.5, 1.5, 3.0, 3.7 }) Assert.InRange(Level(at, 6000), 0.42, 0.56);
            Assert.InRange(Level(5.7, 6000), 0.02, 0.2);
        }

        [Fact]
        public async Task A_vertical_video_keeps_the_part_that_was_chosen_and_the_title_is_over_the_time_asked_for() {
            if (tools == null) return;
            async Task Run(params string[] args) {
                var r = await tools.RunAsync(tools.Ffmpeg, ["-v", "error", .. args], TimeSpan.FromMinutes(1));
                Assert.True(r.ExitCode == 0, r.StdErr);
            }
            // darker to lighter from left to right, so the level of a point says which part of the picture it is
            string wide = Path.Combine(dir, "wide.mp4"), png = Path.Combine(dir, "title.png");
            await Run("-f", "lavfi", "-i", "color=c=black:s=1280x720:r=60:d=2,format=yuv420p,geq=lum=30+160*X/W:cb=128:cr=128", "-c:v", "libx264", "-preset", "ultrafast", "-crf", "10", wide);
            // a white band at the top, transparent below it
            await Run("-f", "lavfi", "-i", "color=c=white:s=720x1280:d=1,format=rgba,geq=r=255:g=255:b=255:a=255*lt(Y\\,100)", "-frames:v", "1", png);
            var store = new FakeMediaResolver();
            store.Items["wide"] = new ExportMedia("wide", wide, "wide.mp4", "G", false);
            string library = Directory.CreateDirectory(Path.Combine(dir, "library")).FullName;
            var gate = new ReencodeGate();
            var results = new List<ExportResultEvent>();
            var logs = new List<string>();
            var coordinator = new ExportCoordinator(store, () => new ExportJobServices {
                Destinations = new ExportDestinations(library, () => [], () => []),
                Probe = new FfmpegExportProbe(tools), SourceProbe = new FfmpegExportProbe(tools, measureVideoSpan: false), Runner = new FfmpegProcessRunner(tools), Gate = gate,
            }, () => null, null, null, results.Add, null, logs.Add);
            var project = new MontageProject {
                Id = "p", Name = "n", Height = 720, Vertical = true, Title = new MontageTitle("t", "top", 1.25),
                Clips = [new("wide", 0, 1, null, 0.5, 0), new("wide", 0, 1, null, 0, 1), new("wide", 0, 1, null, 0, 0.5), new("wide", 0, 1)],
            };
            byte[] title = File.ReadAllBytes(png);
            Assert.Equal(ExportStartCodes.InvalidRequest, coordinator.StartMontage(project).Code);
            Assert.Equal(ExportStartCodes.InvalidRequest, coordinator.StartMontage(project with { Vertical = false }, title: title).Code);
            Assert.True(coordinator.StartMontage(project, title: title).Ok);
            Assert.True(await coordinator.WhenIdleAsync(TimeSpan.FromMinutes(2)));
            Assert.True(results[^1].Ok, string.Join("\n", logs));

            string output = Directory.GetFileSystemEntries(Path.Combine(library, "Exports")).OrderBy(File.GetCreationTimeUtc).Last();
            string raw = Path.Combine(dir, "library", "frames.raw");
            await Run("-i", output, "-vf", "extractplanes=y", "-f", "rawvideo", raw);
            var bytes = File.ReadAllBytes(raw);
            const int size = 720 * 1280;
            Assert.Equal(210L * size, bytes.LongLength);
            int At(int frame, int x, int y) => bytes[(long)frame * size + y * 720 + x];
            // where a column of the output is in the source, when the part that stays begins at this share of what is left out
            double Level(int x, double crop) => 30 + 160 * ((1280 * 16 / 9.0 - 720) * crop + x) / (1280 * 16 / 9.0);
            foreach (var (frame, crop) in new[] { (10, 0.0), (70, 1.0), (120, 0.5) })
                foreach (int x in new[] { 40, 360, 680 }) Assert.True(Math.Abs(At(frame, x, 640) - Level(x, crop)) < 4, $"frame {frame} x {x}: {At(frame, x, 640)} for {Level(x, crop):0}");
            // the whole picture, with bars over and under it
            Assert.InRange(At(180, 360, 640), 106, 114);
            Assert.InRange(At(180, 360, 300), 0, 17);
            // the title is there in the plain excerpt, through the dissolve, and not a frame more than 1.25 s
            foreach (int frame in new[] { 0, 29, 30, 59, 60, 74 }) Assert.True(At(frame, 360, 50) > 225, $"frame {frame}");
            foreach (int frame in new[] { 75, 76, 100, 160 }) Assert.True(At(frame, 360, 50) < 200, $"frame {frame}");
            Assert.True(At(20, 360, 140) < 200);
        }

        // the level of the middle of every frame (the bars of a video of another shape are left out)
        async Task<List<int>> Levels(string path) {
            string raw = Path.Combine(dir, "library", "luma.raw");
            var r = await tools.RunAsync(tools.Ffmpeg, ["-v", "error", "-i", path, "-vf", "crop=64:64,scale=2:2:flags=area", "-f", "rawvideo", "-pix_fmt", "yuv420p", raw], TimeSpan.FromMinutes(1));
            Assert.True(r.ExitCode == 0, r.StdErr);
            // 2x2 in yuv420p: four bytes of luma and two of colour for each frame, with the range as it is in the file
            return File.ReadAllBytes(raw).Where((_, i) => i % 6 == 0).Select(b => (int)b).ToList();
        }

        // when each beep begins, from the samples
        async Task<List<double>> Beeps(string path) {
            string raw = Path.Combine(dir, "library", "sound.raw");
            var r = await tools.RunAsync(tools.Ffmpeg, ["-v", "error", "-i", path, "-vn", "-ac", "1", "-ar", "8000", "-f", "s16le", raw], TimeSpan.FromMinutes(1));
            Assert.True(r.ExitCode == 0, r.StdErr);
            var bytes = File.ReadAllBytes(raw);
            var starts = new List<double>();
            double last = -1;
            for (int i = 0; i + 1 < bytes.Length; i += 2) {
                if (Math.Abs((int)BitConverter.ToInt16(bytes, i)) < 700) continue;
                double t = i / 2 / 8000.0;
                if (last < 0 || t - last > 0.1) starts.Add(t);
                last = t;
            }
            return starts;
        }
    }
}
