using RePlays.Capture;
using RePlays.Editing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace RePlays.Tests {
    internal static class ExportTestData {
        public static MediaProbe Probe(double duration = 120, params AudioStreamInfo[] audio) => new(true, duration, true, audio.Length > 0, "h264", "yuv420p", 0, duration, null) {
            AudioStreams = audio,
        };

        public static AudioStreamInfo Aac(int index, int channels = 2, string title = null) => new(index, index + 1, "aac", channels, title, 120, 0);

        public static ExportPlan Plan(ExportRequest request, MediaProbe probe) {
            var v = ExportRequestValidator.Validate(request, probe);
            Assert.True(v.Valid, v.Reason);
            return v.Plan;
        }

        public static EditPlan Cuts(params (double s, double e)[] segs) => new("media-1", segs.Select(x => new EditSegment(x.s, x.e)).ToList());
    }

    public class ExportRequestTests {
        [Fact]
        public void ValidRequestIsNormalizedAgainstTheMeasuredDuration() {
            var probe = ExportTestData.Probe(100, ExportTestData.Aac(0), ExportTestData.Aac(1, 1));
            var v = ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((90, 200), (10, 20))), probe);
            Assert.True(v.Valid);
            Assert.Equal([new EditSegment(10, 20), new EditSegment(90, 100)], v.Plan.Plan.Segments);
            Assert.Equal("mp4", v.Plan.Format);
            Assert.Equal(".mp4", v.Plan.Extension);
            // null keeps every audio stream the probe listed
            Assert.Equal([0, 1], v.Plan.AudioTracks);
            Assert.Equal(VideoMode.Auto, v.Plan.VideoMode);
        }

        [Fact]
        public void BadPlansAndUnreadableSourcesAreRefusedWithTheirReason() {
            var probe = ExportTestData.Probe(100, ExportTestData.Aac(0));
            Assert.Equal(ExportReasons.NoRequest, ExportRequestValidator.Validate(null, probe).Reason);
            Assert.Equal(ExportReasons.UnreadableSource, ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 1))), null).Reason);
            Assert.Equal(ExportReasons.UnreadableSource, ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 1))), new MediaProbe(false, 0, false, false, null, null, null, null, "x")).Reason);
            Assert.Equal(EditReasons.NotFinite, ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((double.NaN, 1))), probe).Reason);
            var audioOnly = new MediaProbe(true, 100, false, true, null, null, null, null, null) { AudioStreams = [ExportTestData.Aac(0)] };
            Assert.Equal(ExportReasons.NoVideo, ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 1))), audioOnly).Reason);
        }

        [Fact]
        public void AudioTracksOfAVideoAreCheckedAgainstWhatTheFileHas() {
            var probe = ExportTestData.Probe(100, ExportTestData.Aac(0), ExportTestData.Aac(1));
            ExportValidation V(params int[] tracks) => ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 5)), AudioTracks: tracks), probe);
            Assert.Equal([1], V(1).Plan.AudioTracks);
            Assert.Equal([1, 0], V(1, 0).Plan.AudioTracks);
            Assert.Empty(V().Plan.AudioTracks);
            Assert.Equal(ExportReasons.TrackOutOfRange, V(2).Reason);
            Assert.Equal(ExportReasons.TrackOutOfRange, V(-1).Reason);
            Assert.Equal(ExportReasons.TrackDuplicate, V(0, 0).Reason);

            var silent = ExportTestData.Probe(100);
            Assert.Equal(ExportReasons.NoAudio, ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 5)), AudioTracks: [0]), silent).Reason);
            Assert.Empty(ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 5))), silent).Plan.AudioTracks);
        }

        [Fact]
        public void AProbeThatDidNotListTheStreamsCannotBeTrustedWithTrackIndexes() {
            var unlisted = new MediaProbe(true, 100, true, true, "h264", "yuv420p", 0, 100, null);
            Assert.Equal(ExportReasons.TracksUnknown, ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 5))), unlisted).Reason);
            Assert.Equal(ExportReasons.TracksUnknown, ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 5)), AudioTracks: [0]), unlisted).Reason);
            // and nothing is asked of audio the file does not have
            var silent = new MediaProbe(true, 100, true, false, "h264", "yuv420p", 0, 100, null);
            Assert.True(ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 5))), silent).Valid);
        }

        [Fact]
        public void AnAudioExportTakesExactlyOneTrackAndTheAudioFormats() {
            var probe = ExportTestData.Probe(100, ExportTestData.Aac(0), ExportTestData.Aac(1));
            ExportValidation V(IReadOnlyList<int> tracks, string format = null) => ExportRequestValidator.Validate(new ExportRequest(ExportKind.AudioTracks, ExportTestData.Cuts((0, 5)), AudioTracks: tracks, Format: format), probe);
            Assert.Equal("m4a", V([1]).Plan.Format);
            Assert.Equal("flac", V([0], " FLAC ").Plan.Format);
            Assert.Equal(ExportReasons.OneTrackRequired, V(null).Reason);
            Assert.Equal(ExportReasons.OneTrackRequired, V([]).Reason);
            Assert.Equal(ExportReasons.OneTrackRequired, V([0, 1]).Reason);
            Assert.Equal(ExportReasons.TrackOutOfRange, V([5]).Reason);
            Assert.Equal(ExportReasons.UnsupportedFormat, V([0], "mp4").Reason);
            Assert.Equal(ExportReasons.UnsupportedFormat, ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 5)), Format: "m4a"), probe).Reason);
            Assert.Equal(ExportReasons.UnsupportedFormat, ExportRequestValidator.Validate(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 5)), Format: "../x"), probe).Reason);
        }

        [Theory]
        [InlineData(null, "export")]
        [InlineData("", "export")]
        [InlineData("   ", "export")]
        [InlineData("my clip", "my clip")]
        [InlineData("a/b\\c", "a_b_c")]
        [InlineData("../../etc/passwd", ".._.._etc_passwd")]
        [InlineData("..", "export")]
        [InlineData("what?*<>|:\"", "what_______")]
        [InlineData("clip.", "clip")]
        [InlineData("con", "_con")]
        [InlineData("NUL.txt", "_NUL.txt")]
        [InlineData("Lpt1 .x", "_Lpt1 .x")]
        [InlineData("console", "console")]
        [InlineData("ação 日本語", "ação 日本語")]
        [InlineData("line\nbreak", "line_break")]
        public void NamesAreOneSafeComponent(string wanted, string expected) {
            Assert.Equal(expected, ExportNames.Sanitize(wanted));
        }

        [Fact]
        public void NamesAreBoundedWithoutBreakingAPair() {
            string name = ExportNames.Sanitize(new string('a', 99) + "\U0001F600tail");
            Assert.Equal(99, name.Length);
            Assert.Equal(100, ExportNames.Sanitize(new string('b', 500)).Length);
        }
    }

    // the production code of the editing stage never replaces a file: -n for ffmpeg, a mover with no overwrite mode.
    // This scans the sources, so a later change that adds one fails here and not in a user's library
    public class ExportNeverOverwritesTests {
        private static string EditingDir() {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 10 && dir != null; i++, dir = Path.GetDirectoryName(dir)) {
                string candidate = Path.Combine(dir, "Classes", "Editing");
                if (Directory.Exists(candidate)) return candidate;
            }
            throw new DirectoryNotFoundException("Classes/Editing not found above " + AppContext.BaseDirectory);
        }

        [Fact]
        public void NoOverwriteInTheEditingSources() {
            var files = Directory.GetFiles(EditingDir(), "*.cs", SearchOption.AllDirectories);
            Assert.NotEmpty(files);
            var forbidden = new[] {
                new Regex(@"""-y""", RegexOptions.Compiled),
                new Regex(@"overwrite\s*:\s*true", RegexOptions.Compiled),
                new Regex(@"File\.Copy\([^;]*,\s*true\s*\)", RegexOptions.Compiled),
                new Regex(@"File\.Replace\(", RegexOptions.Compiled),
                new Regex(@"FileMode\.(Create|Truncate)\b", RegexOptions.Compiled),
            };
            foreach (string file in files) {
                string text = File.ReadAllText(file);
                foreach (var rx in forbidden) Assert.False(rx.IsMatch(text), $"{Path.GetFileName(file)} matches {rx}");
            }
        }
    }
}
