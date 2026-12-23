using RePlays.Capture;
using RePlays.Editing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // The arguments of ExportArgs run through the real ffmpeg and the output is measured by ffprobe and ExportVerifier. The
    // media lives in a temporary directory of the test; the production code of this stage creates none. Skipped (and
    // silent) when no ffmpeg is found, like the other tests of this collection
    [Collection("Real FFmpeg")]
    public class ExportRealFfmpegTests : IDisposable {
        private readonly string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gamerec export 'real' " + Guid.NewGuid().ToString("N"))).FullName;
        private readonly FfmpegTools tools = TestFfmpeg.Find();

        public void Dispose() {
            try { Directory.Delete(dir, true); } catch { }
        }

        // 20 s, a keyframe every second, with two audio streams (the second a copy of the first)
        private async Task<(string path, MediaProbe probe)> TwoAudioSourceAsync() {
            string one = await TestFfmpeg.MakeSourceAsync(tools, dir, "one source.mp4", 20, 30);
            string two = Path.Combine(dir, "two audio.mp4");
            var r = await tools.RunAsync(tools.Ffmpeg, ["-v", "error", "-i", one, "-i", one, "-map", "0", "-map", "1:a", "-c", "copy", two], TimeSpan.FromMinutes(1));
            Assert.Equal(0, r.ExitCode);
            return (two, await tools.ProbeAsync(two));
        }

        private async Task<(MediaProbe output, ExportProgress progress, ExportCommands commands)> RunAsync(string source, MediaProbe probe, ExportRequest request, string name, VideoMode resolved = VideoMode.Auto) {
            var validation = ExportRequestValidator.Validate(request, probe);
            Assert.True(validation.Valid, validation.Reason);
            var plan = validation.Plan;
            if (resolved != VideoMode.Auto) plan = plan with { VideoMode = resolved };
            string work = Directory.CreateDirectory(Path.Combine(dir, "work " + name)).FullName;
            string output = Path.Combine(work, "out" + plan.Extension);
            var commands = ExportArgs.Build(plan, new ExportPaths(source, output, n => Path.Combine(work, n)));
            Assert.True(commands.Ok, commands.Error);
            var progress = new ExportProgress(commands.Steps.Select(s => s.ExpectedSec).ToList());
            for (int i = 0; i < commands.Steps.Count; i++) {
                if (commands.ListPath != null && commands.Steps[i].Args.Contains(commands.ListPath)) File.WriteAllText(commands.ListPath, commands.ListContent);
                progress.BeginStep(i);
                var run = await tools.RunAsync(tools.Ffmpeg, commands.Steps[i].Args, TimeSpan.FromMinutes(2));
                Assert.True(run.ExitCode == 0, $"step {commands.Steps[i].Name}: {run.StdErr}");
                progress.FeedChunk(run.StdOut);
                Assert.True(progress.StepEnded, "ffmpeg did not print progress=end");
            }
            return (await tools.ProbeAsync(output), progress, commands);
        }

        [Fact]
        public async Task OneCopiedCutIsVerifiedAndReportsItsProgress() {
            if (tools == null) return;
            var (src, probe) = await TwoAudioSourceAsync();
            Assert.Equal(2, probe.AudioStreams.Count);
            var plan = ExportTestData.Plan(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((5, 11)), VideoMode.Copy), probe);
            var (output, progress, _) = await RunAsync(src, probe, new ExportRequest(ExportKind.Video, ExportTestData.Cuts((5, 11)), VideoMode.Copy), "copy1");
            var verdict = ExportVerifier.Verify(ExportExpectation.From(plan), output);
            Assert.True(verdict.Accepted, verdict.Reason);
            Assert.Equal(2, output.AudioStreams.Count);
            Assert.Equal(ExportProgress.Cap, progress.Fraction);
            Assert.False(progress.Completed);
        }

        [Fact]
        public async Task SeveralCopiedCutsAreJoinedWithoutLosingTheAudio() {
            if (tools == null) return;
            var (src, probe) = await TwoAudioSourceAsync();
            var request = new ExportRequest(ExportKind.Video, ExportTestData.Cuts((12, 15), (2, 6), (8, 10)), VideoMode.Copy);
            var plan = ExportTestData.Plan(request, probe);
            var (output, progress, commands) = await RunAsync(src, probe, request, "copyN");
            Assert.Equal(4, commands.Steps.Count);
            var verdict = ExportVerifier.Verify(ExportExpectation.From(plan), output);
            Assert.True(verdict.Accepted, verdict.Reason + " " + verdict.ErrorSec);
            Assert.Equal(2, output.AudioStreams.Count);
            Assert.Equal(ExportProgress.Cap, progress.Fraction);
        }

        [Fact]
        public async Task SeveralReencodedCutsAreInTheRightPlaceOfTheSource() {
            if (tools == null) return;
            var (src, probe) = await TwoAudioSourceAsync();
            // only the second audio stream is kept
            var request = new ExportRequest(ExportKind.Video, ExportTestData.Cuts((2.5, 4), (9, 11)), VideoMode.Reencode, [1]);
            var plan = ExportTestData.Plan(request, probe);
            var (output, _, commands) = await RunAsync(src, probe, request, "enc");
            Assert.Single(commands.Steps);
            var verdict = ExportVerifier.Verify(ExportExpectation.From(plan), output);
            Assert.True(verdict.Accepted, verdict.Reason + " " + verdict.ErrorSec);
            Assert.Single(output.AudioStreams);
            string produced = commands.Steps[0].OutputPath;
            // the luma of a frame is its time in the source: the clip begins at 2.5 and jumps from 4 to 9
            var times = await TestFfmpeg.FrameTimesAsync(tools, produced);
            Assert.InRange(times[0], 2.25, 2.75);
            Assert.InRange(times[^1], 10.5, 11.1);
            int jump = Enumerable.Range(1, times.Count - 1).First(i => times[i] - times[i - 1] > 2);
            Assert.InRange(times[jump - 1], 3.5, 4.1);
            Assert.InRange(times[jump], 8.75, 9.25);
        }

        [Fact]
        public async Task OneTrackIsExtractedAsM4aFlacAndWav() {
            if (tools == null) return;
            var (src, probe) = await TwoAudioSourceAsync();
            foreach (string format in new[] { "m4a", "flac", "wav" }) {
                var request = new ExportRequest(ExportKind.AudioTracks, ExportTestData.Cuts((3, 9)), AudioTracks: [1], Format: format);
                var plan = ExportTestData.Plan(request, probe);
                var (output, _, _) = await RunAsync(src, probe, request, "track-" + format);
                var verdict = ExportVerifier.Verify(ExportExpectation.From(plan), output);
                Assert.True(verdict.Accepted, $"{format}: {verdict.Reason} {verdict.ErrorSec}");
                Assert.False(output.HasVideo);
            }
        }

        [Fact]
        public async Task ARefusedOverwriteLeavesTheExistingFileAlone() {
            if (tools == null) return;
            var (src, probe) = await TwoAudioSourceAsync();
            var plan = ExportTestData.Plan(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((1, 3)), VideoMode.Copy), probe);
            string output = Path.Combine(dir, "taken.mp4");
            File.WriteAllText(output, "not a video");
            var commands = ExportArgs.Build(plan, new ExportPaths(src, output, n => Path.Combine(dir, n)));
            var run = await tools.RunAsync(tools.Ffmpeg, commands.Steps[0].Args, TimeSpan.FromMinutes(1));
            // what matters is the file. ffmpeg 6.1 refuses too, but ends with code 0, so the code says nothing by itself
            Assert.Contains("already exists", run.StdErr);
            Assert.Equal("not a video", File.ReadAllText(output));
        }

        [Fact]
        public async Task ATruncatedOutputIsRejected() {
            if (tools == null) return;
            var (src, probe) = await TwoAudioSourceAsync();
            var request = new ExportRequest(ExportKind.Video, ExportTestData.Cuts((2, 12)), VideoMode.Copy);
            var plan = ExportTestData.Plan(request, probe);
            // the same export, stopped a third of the way: what an interrupted process leaves
            var short_ = ExportTestData.Plan(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((2, 5)), VideoMode.Copy), probe);
            var (output, _, _) = await RunAsync(src, probe, new ExportRequest(ExportKind.Video, ExportTestData.Cuts((2, 5)), VideoMode.Copy), "trunc");
            var verdict = ExportVerifier.Verify(ExportExpectation.From(plan), output);
            Assert.False(verdict.Accepted);
            Assert.StartsWith("duration_off_by_", verdict.Reason);
            Assert.True(ExportVerifier.Verify(ExportExpectation.From(short_), output).Accepted);
        }
    }
}
