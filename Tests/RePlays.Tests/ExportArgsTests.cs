using RePlays.Capture;
using RePlays.Editing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class ExportArgsTests {
        // names with spaces, both kinds of quote, accents and CJK: each must stay one argument
        private static readonly string Dir = Path.Combine(Path.GetTempPath(), "gamerec export 'q' \"d\" ação 日本語");
        private static readonly string Source = Path.Combine(Dir, "source 'x' \"y\".mp4");
        private static readonly string Output = Path.Combine(Dir, ".gamerec-export-0123", "out file.mp4");

        private static ExportPaths Paths(string source = null, string output = null) => new(source ?? Source, output ?? Output, name => Path.Combine(Dir, ".gamerec-export-0123", name));

        private static MediaProbe Probe(string pix = "yuv420p", params AudioStreamInfo[] audio) => new(true, 120, true, audio.Length > 0, "h264", pix, 0, 120, null) { AudioStreams = audio };

        private static ExportPlan Plan(VideoMode mode, EditPlan cuts, IReadOnlyList<int> tracks = null, string pix = "yuv420p", string format = null, ExportKind kind = ExportKind.Video, params AudioStreamInfo[] audio) {
            if (audio.Length == 0) audio = [ExportTestData.Aac(0), ExportTestData.Aac(1, 1)];
            return ExportTestData.Plan(new ExportRequest(kind, cuts, mode, tracks, format), Probe(pix, audio));
        }

        private static IReadOnlyList<string> Only(ExportCommands c) {
            Assert.True(c.Ok, c.Error);
            return Assert.Single(c.Steps).Args;
        }

        private static void AssertNeverReplaces(ExportCommands c) {
            foreach (var step in c.Steps) {
                Assert.DoesNotContain("-y", step.Args);
                Assert.Contains("-n", step.Args);
                Assert.Contains("-nostdin", step.Args);
                Assert.Equal(["-progress", "pipe:1", "-nostats"], step.Args.SkipWhile(a => a != "-progress").Take(3));
            }
        }

        [Fact]
        public void SingleStreamCopyCutsBeforeTheInputAndKeepsEveryStreamAsOneArgument() {
            var c = ExportArgs.Build(Plan(VideoMode.Copy, ExportTestData.Cuts((10, 25.5))), Paths());
            var a = Only(c);
            AssertNeverReplaces(c);
            Assert.Equal(["-ss", "10", "-i", Source, "-t", "15.5"], a.SkipWhile(x => x != "-ss").Take(6));
            Assert.Equal(1, a.Count(x => x == Source));
            Assert.Equal(Output, a[^1]);
            Assert.Equal(["-map", "0:v:0", "-map", "0:a:0", "-map", "0:a:1", "-c", "copy"], a.SkipWhile(x => x != "-map").Take(8));
            Assert.Contains("make_zero", a);
            Assert.Equal(15.5, c.ExpectedSec);
            Assert.Null(c.ListContent);
        }

        [Fact]
        public void ChosenTracksAreMappedInTheOrderAskedAndNoTrackMeansNoAudio() {
            var some = Only(ExportArgs.Build(Plan(VideoMode.Copy, ExportTestData.Cuts((0, 5)), [1]), Paths()));
            Assert.Equal(["-map", "0:v:0", "-map", "0:a:1"], some.SkipWhile(x => x != "-map").Take(4));
            Assert.DoesNotContain("0:a:0", some);

            var none = Only(ExportArgs.Build(Plan(VideoMode.Copy, ExportTestData.Cuts((0, 5)), []), Paths()));
            Assert.Contains("-an", none);
            Assert.DoesNotContain(none, x => x.StartsWith("0:a"));
        }

        [Fact]
        public void SeveralCopiedSegmentsAreCutToPiecesAndJoinedByTheConcatDemuxer() {
            var c = ExportArgs.Build(Plan(VideoMode.Copy, ExportTestData.Cuts((60, 70), (5, 8), (20, 30))), Paths(), windowsPaths: false);
            Assert.True(c.Ok, c.Error);
            AssertNeverReplaces(c);
            Assert.Equal(4, c.Steps.Count);
            // in time order, one piece each, every piece in the working directory
            Assert.Equal(["cut0", "cut1", "cut2", "join"], c.Steps.Select(s => s.Name));
            Assert.Equal(["5", "20", "60"], c.Steps.Take(3).Select(s => s.Args[s.Args.ToList().IndexOf("-ss") + 1]));
            Assert.Equal(["3", "10", "10"], c.Steps.Take(3).Select(s => s.Args[s.Args.ToList().IndexOf("-t") + 1]));
            var pieces = c.Steps.Take(3).Select(s => s.OutputPath).ToList();
            Assert.All(pieces, p => Assert.StartsWith(Path.Combine(Dir, ".gamerec-export-0123"), p));
            Assert.Equal(3, pieces.Distinct().Count());
            Assert.EndsWith("seg000.mp4", pieces[0]);

            var join = c.Steps[3];
            Assert.Equal(["-f", "concat", "-safe", "0", "-i", c.ListPath], join.Args.SkipWhile(x => x != "-f").Take(6));
            Assert.Equal(Output, join.Args[^1]);
            Assert.Equal(Output, join.OutputPath);
            Assert.Equal(string.Join("", pieces.Select(p => $"file '{p.Replace("'", "'\\''")}'\n")), c.ListContent);
            Assert.Contains("'\\''q'\\''", c.ListContent);
            Assert.Equal(23 + 23, c.ExpectedSec);
            // the list is data for the concat demuxer, never a media file
            Assert.EndsWith("concat.txt", c.ListPath);
        }

        [Fact]
        public void ConcatListQuotesAQuoteAndTurnsWindowsBackslashesAround() {
            Assert.Equal("file '/tmp/it'\\''s/a b.mp4'\nfile '/tmp/x.mp4'\n", ExportArgs.ConcatList(["/tmp/it's/a b.mp4", "/tmp/x.mp4"], windowsPaths: false));
            Assert.Equal("file 'C:/Users/a b/seg000.mp4'\n", ExportArgs.ConcatList([@"C:\Users\a b\seg000.mp4"], windowsPaths: true));
            // on Unix a backslash is a character of the name and stays
            Assert.Equal("file '/tmp/a\\b.mp4'\n", ExportArgs.ConcatList(["/tmp/a\\b.mp4"], windowsPaths: false));
        }

        [Fact]
        public void ReencodingOneSegmentSeeksToTheStartAndUsesTheSourcePixelFormat() {
            var c = ExportArgs.Build(Plan(VideoMode.Reencode, ExportTestData.Cuts((12, 20))), Paths());
            var a = Only(c);
            AssertNeverReplaces(c);
            // -ss before -i: what comes before the cut is not decoded
            Assert.Equal(["-ss", "12", "-i", Source, "-t", "8"], a.SkipWhile(x => x != "-ss").Take(6));
            Assert.Equal(["-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p"], a.SkipWhile(x => x != "-c:v").Take(8));
            Assert.Equal(["-c:a", "aac", "-b:a", "192k"], a.SkipWhile(x => x != "-c:a").Take(4));
            Assert.Equal(["-movflags", "+faststart", Output], a.TakeLast(3));

            var ten = Only(ExportArgs.Build(Plan(VideoMode.Reencode, ExportTestData.Cuts((12, 20)), pix: "yuv420p10le"), Paths()));
            Assert.Equal(["-c:v", "libx265", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p10le", "-tag:v", "hvc1"], ten.SkipWhile(x => x != "-c:v").Take(10));

            // mkv has no faststart
            var mkv = Only(ExportArgs.Build(Plan(VideoMode.Reencode, ExportTestData.Cuts((12, 20)), format: "mkv"), Paths(output: Path.Combine(Dir, "o.mkv"))));
            Assert.DoesNotContain("-movflags", mkv);
        }

        [Fact]
        public void ReencodingSeveralSegmentsBuildsOneFilterGraphWithAudioOnTheSameClock() {
            var c = ExportArgs.Build(Plan(VideoMode.Reencode, ExportTestData.Cuts((10, 20), (30, 35.25)), [1]), Paths());
            var a = Only(c);
            AssertNeverReplaces(c);
            string graph = a[a.ToList().IndexOf("-filter_complex") + 1];
            Assert.Equal(
                "[0:v:0]setpts=PTS-STARTPTS[v0];[0:a:1]asetpts=PTS-STARTPTS[a0_0];" +
                "[1:v:0]setpts=PTS-STARTPTS[v1];[1:a:1]asetpts=PTS-STARTPTS[a0_1];" +
                "[v0][a0_0][v1][a0_1]concat=n=2:v=1:a=1[vout][aout0]", graph);
            // each segment is an input that is open only on its own part of the recording
            Assert.Equal(["-ss", "10", "-t", "10", "-i", Source, "-ss", "30", "-t", "5.25", "-i", Source], a.SkipWhile(x => x != "-ss").Take(12));
            Assert.Equal(["-map", "[vout]", "-map", "[aout0]"], a.SkipWhile(x => x != "-map").Take(4));
            // the file names are not in the graph, so no quoting of them can matter there
            Assert.DoesNotContain("source", graph);
            Assert.Equal(15.25, c.ExpectedSec);
        }

        [Fact]
        public void ReencodingSeveralSegmentsWithoutAudioHasNoAudioInTheGraph() {
            var a = Only(ExportArgs.Build(Plan(VideoMode.Reencode, ExportTestData.Cuts((0, 5), (10, 15)), []), Paths()));
            string graph = a[a.ToList().IndexOf("-filter_complex") + 1];
            Assert.Equal("[0:v:0]setpts=PTS-STARTPTS[v0];[1:v:0]setpts=PTS-STARTPTS[v1];[v0][v1]concat=n=2:v=1:a=0[vout]", graph);
            Assert.DoesNotContain("-c:a", a);
        }

        [Fact]
        public void AnAacTrackIsExtractedWithoutEncodingToM4a() {
            var c = ExportArgs.Build(Plan(VideoMode.Auto, ExportTestData.Cuts((4, 14)), [1], kind: ExportKind.AudioTracks), Paths(output: Path.Combine(Dir, "t.m4a")));
            var a = Only(c);
            AssertNeverReplaces(c);
            Assert.Equal(["-ss", "4", "-i", Source, "-t", "10", "-map", "0:a:1", "-vn", "-c:a", "copy"], a.SkipWhile(x => x != "-ss").Take(11));
            Assert.DoesNotContain("0:v:0", a);
        }

        [Fact]
        public void OtherCodecsAndFormatsAreEncoded() {
            var opus = new AudioStreamInfo(0, 1, "opus", 2, null, 120, 0);
            Assert.Equal(["-c:a", "aac", "-b:a", "192k"], Only(ExportArgs.Build(Plan(VideoMode.Auto, ExportTestData.Cuts((0, 5)), [0], kind: ExportKind.AudioTracks, audio: opus), Paths(output: Path.Combine(Dir, "t.m4a")))).TakeLast(5).Take(4));
            var flac = Only(ExportArgs.Build(Plan(VideoMode.Auto, ExportTestData.Cuts((0, 5)), [0], format: "flac", kind: ExportKind.AudioTracks), Paths(output: Path.Combine(Dir, "t.flac"))));
            Assert.Equal(["-c:a", "flac"], flac.TakeLast(3).Take(2));
            var wav = Only(ExportArgs.Build(Plan(VideoMode.Auto, ExportTestData.Cuts((0, 5)), [0], format: "wav", kind: ExportKind.AudioTracks), Paths(output: Path.Combine(Dir, "t.wav"))));
            Assert.Equal(["-c:a", "pcm_s16le"], wav.TakeLast(3).Take(2));
        }

        [Fact]
        public void SeveralSegmentsOfATrackAreJoinedInAFilterAndEncoded() {
            var c = ExportArgs.Build(Plan(VideoMode.Auto, ExportTestData.Cuts((0, 5), (10, 12)), [0], kind: ExportKind.AudioTracks), Paths(output: Path.Combine(Dir, "t.m4a")));
            var a = Only(c);
            Assert.Equal("[0:a:0]asetpts=PTS-STARTPTS[a0];[1:a:0]asetpts=PTS-STARTPTS[a1];[a0][a1]concat=n=2:v=0:a=1[aout]", a[a.ToList().IndexOf("-filter_complex") + 1]);
            Assert.Equal(["-map", "[aout]", "-vn", "-c:a", "aac"], a.SkipWhile(x => x != "-map").Take(5));
            Assert.DoesNotContain("copy", a);
            Assert.Equal(7, c.ExpectedSec);
        }

        [Fact]
        public void AutoMustBeResolvedBeforeArgumentsExist() {
            var c = ExportArgs.Build(Plan(VideoMode.Auto, ExportTestData.Cuts((0, 5))), Paths());
            Assert.False(c.Ok);
            Assert.Equal(ExportArgErrors.ModeUnresolved, c.Error);
            Assert.Empty(c.Steps);
        }

        [Theory]
        [InlineData("relative/file.mp4")]
        [InlineData("-i")]
        [InlineData("-")]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("concat:/a|/b")]
        [InlineData("http://example.com/a.mp4")]
        public void OnlyAbsolutePathsBecomeArguments(string bad) {
            var plan = Plan(VideoMode.Copy, ExportTestData.Cuts((0, 5)));
            Func<string, string> temp = name => Path.Combine(Dir, name);
            Assert.Equal(ExportArgErrors.UnsafePath, ExportArgs.Build(plan, new ExportPaths(bad, Output, temp)).Error);
            Assert.Equal(ExportArgErrors.UnsafePath, ExportArgs.Build(plan, new ExportPaths(Source, bad, temp)).Error);
        }

        [Fact]
        public void ControlCharactersSameFileAndMissingPiecesAreRefused() {
            var plan = Plan(VideoMode.Copy, ExportTestData.Cuts((0, 5)));
            Assert.Equal(ExportArgErrors.UnsafePath, ExportArgs.Build(plan, Paths(source: Source + "\n")).Error);
            Assert.Equal(ExportArgErrors.UnsafePath, ExportArgs.Build(plan, Paths(output: Output + "\0")).Error);
            Assert.Equal(ExportArgErrors.SameFile, ExportArgs.Build(plan, Paths(output: Source.ToUpperInvariant())).Error);
            Assert.Equal(ExportArgErrors.UnsafePath, ExportArgs.Build(plan, null).Error);
            Assert.Equal(ExportArgErrors.UnsafePath, ExportArgs.Build(plan, new ExportPaths(Source, Output, null)).Error);
            Assert.Equal(ExportArgErrors.NoSegments, ExportArgs.Build(null, Paths()).Error);
            // a piece named outside the working directory by a broken TempPath is caught as well
            var many = Plan(VideoMode.Copy, ExportTestData.Cuts((0, 5), (10, 15)));
            Assert.Equal(ExportArgErrors.UnsafePath, ExportArgs.Build(many, new ExportPaths(Source, Output, name => "-" + name)).Error);
        }

        [Fact]
        public void ATrackThatTheSourceDoesNotListHasNoCommand() {
            var plan = Plan(VideoMode.Auto, ExportTestData.Cuts((0, 5)), [0], kind: ExportKind.AudioTracks);
            var broken = plan with { AudioTracks = [7] };
            Assert.Equal(ExportArgErrors.NoStreams, ExportArgs.Build(broken, Paths(output: Path.Combine(Dir, "t.m4a"))).Error);
        }

        [Fact]
        public void NoArgumentIsEverAShellCommandLine() {
            // every element of every step is one argument; none is a command line holding the paths
            foreach (var mode in new[] { VideoMode.Copy, VideoMode.Reencode }) {
                var c = ExportArgs.Build(Plan(mode, ExportTestData.Cuts((0, 5), (10, 15))), Paths());
                foreach (var step in c.Steps) {
                    Assert.DoesNotContain(step.Args, x => x.Contains(' ') && x != Source && x != Output && !x.StartsWith(Dir, StringComparison.Ordinal));
                    Assert.DoesNotContain(step.Args, x => x.StartsWith("ffmpeg", StringComparison.OrdinalIgnoreCase));
                }
            }
        }
    }

    public class ExportModeResolverTests {
        private static List<PacketInfo> Packets(params double[] keys) => keys.Select(k => new PacketInfo(k, 0.033, true)).ToList();

        [Fact]
        public void ExplicitModesAreKept() {
            Assert.Equal(VideoMode.Copy, ExportModeResolver.Resolve(VideoMode.Copy, [new EditSegment(1, 5)], null));
            Assert.Equal(VideoMode.Reencode, ExportModeResolver.Resolve(VideoMode.Reencode, [new EditSegment(1, 5)], Packets(1)));
        }

        [Fact]
        public void AutoCopiesOnlyWhenEverySegmentStartsNearAKeyframe() {
            var keys = Packets(0, 10, 20, 30);
            Assert.Equal(VideoMode.Copy, ExportModeResolver.Resolve(VideoMode.Auto, [new EditSegment(10.1, 15), new EditSegment(30, 35)], keys));
            // 12 is two seconds past the keyframe at 10: a copy would begin 2 s early
            Assert.Equal(VideoMode.Reencode, ExportModeResolver.Resolve(VideoMode.Auto, [new EditSegment(10.1, 15), new EditSegment(12, 18)], keys));
        }

        [Fact]
        public void AutoEncodesWhenNothingIsKnown() {
            Assert.Equal(VideoMode.Reencode, ExportModeResolver.Resolve(VideoMode.Auto, [new EditSegment(1, 5)], []));
            Assert.Equal(VideoMode.Reencode, ExportModeResolver.Resolve(VideoMode.Auto, [new EditSegment(1, 5)], null));
            Assert.Equal(VideoMode.Reencode, ExportModeResolver.Resolve(VideoMode.Auto, [], Packets(0)));
        }
    }
}
