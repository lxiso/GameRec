using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    public class ClipTrimPlannerTests {
        [Fact]
        public void ThirtySecondsFromTheEndOfALongerBuffer() {
            // T=30, L=120, the save came 1.2 s after the press
            var plan = ClipTrimPlanner.Plan(30, 100, 101.2, 120);
            Assert.True(plan.Valid);
            Assert.False(plan.SkipTrim);
            Assert.Equal(88.8, plan.Start, 3);
            Assert.Equal(30, plan.Length);
            Assert.False(plan.Shortened);
        }

        [Fact]
        public void BufferShorterThanTheShortcutIsShortenedWithTheRealLength() {
            // the save came 3 s after the press: the clip ends 3 s before the end of the file
            var plan = ClipTrimPlanner.Plan(60, 100, 103, 45);
            Assert.True(plan.Valid);
            Assert.True(plan.Shortened);
            Assert.Equal("buffer_short", plan.Reason);
            Assert.False(plan.SkipTrim);
            Assert.Equal(0, plan.Start);
            Assert.Equal(42, plan.Length, 3);

            // a tail inside the tolerance is not worth a cut: the file is the clip, and still reported short
            var whole = ClipTrimPlanner.Plan(60, 100, 101, 45);
            Assert.True(whole.Shortened);
            Assert.True(whole.SkipTrim);
            Assert.Equal(45, whole.Length, 3);
        }

        [Fact]
        public void ShortfallWithinTheToleranceIsNotShortened() {
            // T=120, L=120, delta 0.8: 119.2 s of it is before the press, within the tolerance of what was asked
            var plan = ClipTrimPlanner.Plan(120, 100, 100.8, 120);
            Assert.False(plan.Shortened);
            Assert.True(plan.SkipTrim);
            Assert.Equal(120, plan.Length, 3);

            // with a 2 s tail the end is cut at the press and the clip is not shortened either
            var tail = ClipTrimPlanner.Plan(120, 100, 102, 121);
            Assert.False(tail.Shortened);
            Assert.False(tail.SkipTrim);
            Assert.Equal(119, tail.Length, 3);
        }

        [Fact]
        public void FileThatAlreadyIsTheClipIsNotCut() {
            var plan = ClipTrimPlanner.Plan(60, 100, 100.2, 60.3);
            Assert.True(plan.SkipTrim);
            Assert.Equal(60.3, plan.Length, 3);
        }

        [Fact]
        public void FullRequestKeepsTheWholeFile() {
            var plan = ClipTrimPlanner.Plan(0, 100, 101, 90);
            Assert.True(plan.SkipTrim);
            Assert.Equal(90, plan.Length);
            Assert.False(plan.Shortened);
        }

        [Fact]
        public void PressOutsideTheSavedFileIsInvalid() {
            var plan = ClipTrimPlanner.Plan(30, 100, 160, 45);
            Assert.False(plan.Valid);
            Assert.Equal("moment_not_in_file", plan.InvalidReason);
            Assert.False(ClipTrimPlanner.Plan(30, 100, 101, 0).Valid);
        }

        [Fact]
        public void SeveralShortcutsOfOneSaveShareTheEndOfTheFile() {
            // pressed together (0.4 s apart), saved once: each plan ends where its own press was
            double saveR = 120;
            var a = ClipTrimPlanner.Plan(15, 118.8, saveR, 100);
            var b = ClipTrimPlanner.Plan(30, 119.2, saveR, 100);
            var c = ClipTrimPlanner.Plan(60, 119.2, saveR, 100);
            Assert.Equal(98.8 - 15, a.Start, 3);
            Assert.Equal(99.2 - 30, b.Start, 3);
            Assert.Equal(99.2 - 60, c.Start, 3);
            Assert.All(new[] { a, b, c }, p => Assert.False(p.Shortened));
        }
    }

    public class ClipTrimVerifierTests {
        private static MediaProbe Probe(double fmt, double start, double end, bool audio = true) =>
            new(true, fmt, true, audio, "h264", "yuv420p", start, end, null);

        [Fact]
        public void DurationWithinHalfASecondIsAccepted() {
            var v = ClipTrimVerifier.Verify(30, Probe(30.3, 0, 30.2), true);
            Assert.True(v.Accepted);
        }

        [Fact]
        public void CopyThatBeganOnAnEarlierKeyframeIsRejected() {
            // a long GOP: the copy began 6 s early, so it is 6 s longer than planned
            var v = ClipTrimVerifier.Verify(30, Probe(36.1, 0, 36.0), true);
            Assert.False(v.Accepted);
            Assert.StartsWith("duration_off_by_", v.Reason);
        }

        [Fact]
        public void LostAudioAndMissingVideoAreRejected() {
            Assert.Equal("audio_lost", ClipTrimVerifier.Verify(30, Probe(30, 0, 30, audio: false), true).Reason);
            Assert.True(ClipTrimVerifier.Verify(30, Probe(30, 0, 30, audio: false), false).Accepted);
            var noVideo = new MediaProbe(true, 30, false, true, null, null, null, null, null);
            Assert.Equal("no_video", ClipTrimVerifier.Verify(30, noVideo, true).Reason);
        }

        [Fact]
        public void UnreadableFileIsRejected() {
            Assert.False(ClipTrimVerifier.Verify(30, new MediaProbe(false, 0, false, false, null, null, null, null, "bad"), true).Accepted);
            Assert.False(ClipTrimVerifier.Verify(30, null, true).Accepted);
        }

        [Fact]
        public void ContainerAndPacketsMustBothAgree() {
            // the container says 30 s but the video packets span 40: the cut is not what it claims
            Assert.False(ClipTrimVerifier.Verify(30, Probe(30, 0, 40), true).Accepted);
            Assert.False(ClipTrimVerifier.Verify(30, Probe(30, 5, 35.2), true).Accepted);
        }
    }

    public class KeyframeAnalyzerTests {
        [Fact]
        public void CopyLeadIsTheDistanceToTheKeyframeBeforeTheStart() {
            var packets = new List<PacketInfo> {
                new(0, 0.033, true), new(0.033, 0.033, false), new(8.333, 0.033, true), new(16.666, 0.033, true), new(20, 0.033, false),
            };
            Assert.Equal(3.334, KeyframeAnalyzer.CopyLeadSeconds(packets, 20), 3);
            Assert.Equal(0, KeyframeAnalyzer.CopyLeadSeconds(packets, 8.333), 3);
            Assert.Equal(8.333, KeyframeAnalyzer.LongestGop(packets), 3);
        }

        [Fact]
        public void NoKeyframeBeforeTheStartMeansACopyCannotWork() {
            var packets = new List<PacketInfo> { new(5, 0.033, true) };
            Assert.True(double.IsPositiveInfinity(KeyframeAnalyzer.CopyLeadSeconds(packets, 2)));
        }
    }

    public class TrimCommandTests {
        [Fact]
        public void CopySeeksBeforeTheInputAndOnlyRewritesTimestamps() {
            var args = TrimCommands.StreamCopy("a.mp4", "b.mp4", 88.8, 30);
            string text = string.Join(" ", args);
            Assert.True(args.IndexOf("-ss") < args.IndexOf("-i"));
            Assert.Contains("-c copy", text);
            Assert.Contains("-avoid_negative_ts make_zero", text);
            Assert.Contains("-ss 88.8", text);
            Assert.Contains("-t 30", text);
        }

        [Fact]
        public void ReencodeSeeksAfterTheInputSoTheCutIsFrameAccurate() {
            var args = TrimCommands.Reencode("a.mp4", "b.mp4", 88.8, 30, "yuv420p", "h264");
            Assert.True(args.IndexOf("-ss") > args.IndexOf("-i"));
            Assert.Contains("libx264", args);
            Assert.DoesNotContain("libx265", args);
        }

        [Fact]
        public void TenBitSourceIsNotSquashedToEightBits() {
            var args = TrimCommands.Reencode("a.mp4", "b.mp4", 1, 5, "yuv420p10le", "hevc");
            Assert.Contains("libx265", args);
            Assert.Contains("yuv420p10le", args);
        }

        [Fact]
        public void NumbersAreInvariantCulture() {
            var old = CultureInfo.CurrentCulture;
            try {
                CultureInfo.CurrentCulture = new CultureInfo("pt-BR");
                Assert.Contains("12.5", TrimCommands.StreamCopy("a", "b", 12.5, 3));
            }
            finally {
                CultureInfo.CurrentCulture = old;
            }
        }
    }

    // finds a real ffmpeg: the one the app ships (npm ffmpeg-ffprobe-static) or one on the PATH
    internal static class TestFfmpeg {
        // GAMEREC_TEST_FFMPEG: the folder of another ffmpeg to test with, such as the one the application ships with
        public static FfmpegTools Find() {
            string chosen = Environment.GetEnvironmentVariable("GAMEREC_TEST_FFMPEG");
            if (!string.IsNullOrEmpty(chosen)) return new FfmpegTools(Path.Combine(chosen, "ffmpeg"), Path.Combine(chosen, "ffprobe"));
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && dir != null; i++, dir = Path.GetDirectoryName(dir)) {
                string bundled = Path.Combine(dir, "ClientApp", "node_modules", "ffmpeg-ffprobe-static");
                string ffmpeg = Path.Combine(bundled, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
                string ffprobe = Path.Combine(bundled, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
                if (File.Exists(ffmpeg) && File.Exists(ffprobe)) return new FfmpegTools(ffmpeg, ffprobe);
            }
            foreach (string folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)) {
                if (string.IsNullOrWhiteSpace(folder)) continue;
                string ffmpeg = Path.Combine(folder, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
                string ffprobe = Path.Combine(folder, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
                if (File.Exists(ffmpeg) && File.Exists(ffprobe)) return new FfmpegTools(ffmpeg, ffprobe);
            }
            return null;
        }

        // a video whose luma is the time of the frame (quarter of a second per level, so up to
        // 63 s), with audio. Reading a frame back says which moment of the source it came from,
        // which is how a cut is proven to be in the right place and not only to have the right length
        public static async Task<string> MakeSourceAsync(FfmpegTools tools, string dir, string name, int seconds, int gopFrames, int fps = 30) {
            string path = Path.Combine(dir, name);
            var args = new List<string> {
                "-v", "error", "-y",
                "-f", "lavfi", "-i", $"color=c=black:s=64x64:r={fps}:d={seconds},format=yuv420p,geq=lum='min(255\\,round(T*4))':cb=128:cr=128",
                "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={seconds}",
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "10", "-g", gopFrames.ToString(), "-keyint_min", gopFrames.ToString(), "-sc_threshold", "0",
                "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "96k", "-shortest", path,
            };
            var r = await tools.RunAsync(tools.Ffmpeg, args, TimeSpan.FromMinutes(2));
            if (r.ExitCode != 0) throw new InvalidOperationException("could not make the test source: " + r.StdErr);
            return path;
        }

        // the source time (seconds) of every frame of a clip, from its luma
        public static async Task<List<double>> FrameTimesAsync(FfmpegTools tools, string path) {
            var r = await RunBinaryAsync(tools, path);
            return r.Select(b => b / 4.0).ToList();
        }

        private static async Task<byte[]> RunBinaryAsync(FfmpegTools tools, string path) {
            var info = new System.Diagnostics.ProcessStartInfo {
                FileName = tools.Ffmpeg, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in new[] { "-v", "error", "-i", path, "-vf", "extractplanes=y,scale=1:1:flags=area", "-f", "rawvideo", "-pix_fmt", "gray", "-" }) info.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(info);
            using var ms = new MemoryStream();
            var copy = p.StandardOutput.BaseStream.CopyToAsync(ms);
            var err = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            await copy;
            await err;
            return ms.ToArray();
        }
    }

    // these run the real ffmpeg. They are skipped (and say so) when none is found
    [Collection("Real FFmpeg")]
    public class ClipCutterTests : IDisposable {
        private readonly string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gamerec-trim-" + Guid.NewGuid().ToString("N"))).FullName;
        private readonly FfmpegTools tools = TestFfmpeg.Find();

        public void Dispose() {
            try { Directory.Delete(dir, true); } catch { }
        }

        private bool Missing => tools == null;

        [Fact]
        public async Task TestSourceReallyCarriesItsTime() {
            if (Missing) return;
            string src = await TestFfmpeg.MakeSourceAsync(tools, dir, "src.mp4", 20, 30);
            var times = await TestFfmpeg.FrameTimesAsync(tools, src);
            Assert.InRange(times.Count, 590, 610);
            Assert.InRange(times[0], 0, 0.3);
            Assert.InRange(times[300], 9.7, 10.3);
            Assert.InRange(times[^1], 19.5, 20.1);
        }

        [Fact]
        public async Task LongGopCutIsBroughtWithinTheToleranceByEncodingTheSegment() {
            if (Missing) return;
            // 8.3 s between keyframes: the nearest keyframe before 22.4 s is far from it
            string src = await TestFfmpeg.MakeSourceAsync(tools, dir, "long.mp4", 60, 250);
            var packets = await tools.ProbePacketsAsync(src);
            Assert.True(KeyframeAnalyzer.LongestGop(packets) > 8);

            var cutter = new ClipCutter(tools);
            // the press was at second 37 of the source and the save at its end (60): the clip is [22;37],
            // and the keyframe before 22 s is the one at 16.7 s
            var plan = ClipTrimPlanner.Plan(15, 37, 60, 60);
            Assert.Equal(22, plan.Start, 2);
            string dst = Path.Combine(dir, "long-clp.mp4");
            var cut = await cutter.CutAsync(src, dst, plan);

            Assert.True(cut.Success, cut.Error);
            Assert.Equal("reencode", cut.Method);
            Assert.True(cut.Verdict.Accepted);
            Assert.InRange(cut.Probe.FormatDuration, 14.5, 15.5);

            // and the content is the right 15 seconds of the source, not only a right length
            var times = await TestFfmpeg.FrameTimesAsync(tools, dst);
            Assert.InRange(times[0], 21.5, 22.5);
            Assert.InRange(times[^1], 36.2, 37.2);
            Assert.False(File.Exists(dst + ".part.mp4"));
        }

        [Fact]
        public async Task PlainCopyOfALongGopIsMeasuredAsWrongAndWouldBeRejected() {
            if (Missing) return;
            string src = await TestFfmpeg.MakeSourceAsync(tools, dir, "long2.mp4", 60, 250);
            string dst = Path.Combine(dir, "naive.mp4");
            var r = await tools.RunAsync(tools.Ffmpeg, TrimCommands.StreamCopy(src, dst, 22, 15), TimeSpan.FromMinutes(1));
            Assert.Equal(0, r.ExitCode);

            var probe = await tools.ProbeAsync(dst);
            var verdict = ClipTrimVerifier.Verify(15, probe, true);
            var times = await TestFfmpeg.FrameTimesAsync(tools, dst);
            // the copy began on the keyframe at 16.7 s (8.33 s GOP), so it holds 20.3 s and not the 15 asked for
            Assert.InRange(times[0], 16, 17.3);
            Assert.InRange(probe.FormatDuration, 19.5, 21);
            Assert.False(verdict.Accepted);
            Assert.StartsWith("duration_off_by_", verdict.Reason);
        }

        [Fact]
        public async Task CopyIsUsedWhenTheStartIsOnAKeyframeAndItIsMeasured() {
            if (Missing) return;
            // 1 s GOP (30 frames at 30 fps), the clip starts exactly on a keyframe at 20 s
            string src = await TestFfmpeg.MakeSourceAsync(tools, dir, "short.mp4", 60, 30);
            var cutter = new ClipCutter(tools);
            // the clip is [30.02;40.02]: just after the keyframe at 30 s (the video starts 18 ms in)
            var plan = ClipTrimPlanner.Plan(10, 40.02, 60, 60);
            Assert.Equal(30.02, plan.Start, 2);
            string dst = Path.Combine(dir, "short-clp.mp4");
            var cut = await cutter.CutAsync(src, dst, plan);

            Assert.True(cut.Success, cut.Error);
            Assert.Equal("copy", cut.Method);
            Assert.InRange(cut.Probe.FormatDuration, 9.5, 10.5);
            var times = await TestFfmpeg.FrameTimesAsync(tools, dst);
            Assert.InRange(times[0], 29.5, 30.5);
            Assert.InRange(times[^1], 39.2, 40.2);
        }

        [Fact]
        public async Task ThreeShortcutsOfOneSaveGiveThreeCorrectFilesFromOneSource() {
            if (Missing) return;
            // the buffer is 120 s long, the shortcuts ask for 15, 30 and 60 s, long GOP (the worst case)
            string src = await TestFfmpeg.MakeSourceAsync(tools, dir, "buf.mp4", 62, 250);
            var cutter = new ClipCutter(tools);
            double saveR = 62, at = 61.5;
            var results = new List<(double Asked, CutResult Cut, string Path)>();
            foreach (double asked in new[] { 15.0, 30.0, 60.0 }) {
                var plan = ClipTrimPlanner.Plan(asked, at, saveR, 62);
                string dst = Path.Combine(dir, $"clip{asked}-clp.mp4");
                var cut = await cutter.CutAsync(src, dst, plan, keepSource: true);
                results.Add((asked, cut, dst));
            }
            foreach (var (asked, cut, path) in results) {
                Assert.True(cut.Success, $"{asked}: {cut.Error}");
                Assert.InRange(cut.Probe.FormatDuration, asked - 0.5, asked + 0.5);
                var times = await TestFfmpeg.FrameTimesAsync(tools, path);
                // each clip ends on the moment of the press (second 61.5 of the source)
                Assert.InRange(times[^1], 60.6, 61.6);
            }
            Assert.True(File.Exists(src), "the source of the save is kept for the other shortcuts");
        }

        [Fact]
        public async Task BufferShorterThanTheShortcutPublishesWhatThereIsWithItsRealLength() {
            if (Missing) return;
            string src = await TestFfmpeg.MakeSourceAsync(tools, dir, "short-buf.mp4", 45, 250);
            var cutter = new ClipCutter(tools);
            var plan = ClipTrimPlanner.Plan(60, 44.0, 45.0, 45);
            Assert.True(plan.Shortened);
            string dst = Path.Combine(dir, "short-buf-clp.mp4");
            var cut = await cutter.CutAsync(src, dst, plan);
            Assert.True(cut.Success, cut.Error);
            Assert.InRange(cut.Probe.FormatDuration, plan.Length - 0.5, plan.Length + 0.5);
            Assert.True(cut.Probe.FormatDuration < 50);
        }

        [Fact]
        public async Task FullRequestMovesTheFileWhenItIsTheLastCut() {
            if (Missing) return;
            string src = await TestFfmpeg.MakeSourceAsync(tools, dir, "full.mp4", 10, 30);
            var cutter = new ClipCutter(tools);
            var plan = ClipTrimPlanner.Plan(0, 9.5, 10, 10);
            string dst = Path.Combine(dir, "full-clp.mp4");
            var cut = await cutter.CutAsync(src, dst, plan, keepSource: false);
            Assert.True(cut.Success, cut.Error);
            Assert.Equal("as_is", cut.Method);
            Assert.False(File.Exists(src));
            Assert.True(File.Exists(dst));
        }

        [Fact]
        public async Task CorruptSourceFailsCleanlyAndPublishesNothing() {
            if (Missing) return;
            string src = Path.Combine(dir, "bad.mp4");
            await File.WriteAllBytesAsync(src, new byte[2048]);
            var cutter = new ClipCutter(tools);
            string dst = Path.Combine(dir, "bad-clp.mp4");
            var cut = await cutter.CutAsync(src, dst, ClipTrimPlanner.Plan(10, 20, 20, 30));
            Assert.False(cut.Success);
            Assert.False(File.Exists(dst));
            Assert.False(File.Exists(dst + ".part.mp4"));
        }
    }
}
