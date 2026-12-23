using RePlays.Capture;
using RePlays.Editing;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class ExportVerifierTests {
        private static MediaProbe Out(double duration, double? videoStart = 0, params AudioStreamInfo[] audio) => new(true, duration, true, audio.Length > 0, "h264", "yuv420p", videoStart, videoStart + duration, null) {
            AudioStreams = audio,
        };

        private static ExportExpectation Video(double sec, int segments = 1, int audio = 2, params int[] channels) => new(ExportKind.Video, sec, segments, audio, channels.Length == 0 ? null : channels);

        private static AudioStreamInfo A(int i, int channels = 2, double? dur = 30, double? start = 0) => new(i, i + 1, "aac", channels, null, dur, start);

        [Fact]
        public void AnOutputThatIsWhatWasPlannedIsAccepted() {
            var v = ExportVerifier.Verify(Video(30), Out(30.2, 0, A(0), A(1)));
            Assert.True(v.Accepted, v.Reason);
            Assert.Equal(30, v.ActualSec, 0);
        }

        [Fact]
        public void ADurationOffByMoreThanTheToleranceIsRejected() {
            var v = ExportVerifier.Verify(Video(30), Out(31.2, 0, A(0), A(1)));
            Assert.False(v.Accepted);
            Assert.StartsWith("duration_off_by_", v.Reason);
            // a truncated file
            Assert.False(ExportVerifier.Verify(Video(30), Out(4, 0, A(0), A(1))).Accepted);
        }

        [Fact]
        public void TheToleranceGrowsWithTheJoinsAndIsBounded() {
            Assert.Equal(0.5, ExportVerifier.Tolerance(1));
            Assert.Equal(0.75, ExportVerifier.Tolerance(2));
            Assert.Equal(2.5, ExportVerifier.Tolerance(9));
            Assert.Equal(5, ExportVerifier.Tolerance(50));
            Assert.Equal(0.5, ExportVerifier.Tolerance(0));
            // 1.2 s of error: too much for one cut, fine for five (tolerance 1.5)
            Assert.False(ExportVerifier.Verify(Video(30, 1), Out(31.2, 0, A(0), A(1))).Accepted);
            Assert.True(ExportVerifier.Verify(Video(30, 5), Out(31.2, 0, A(0), A(1))).Accepted);
        }

        [Fact]
        public void LostOrExtraAudioStreamsAreRejected() {
            var lost = ExportVerifier.Verify(Video(30), Out(30, 0, A(0)));
            Assert.Equal("audio_tracks_lost_1_of_2", lost.Reason);
            Assert.Equal("audio_lost", ExportVerifier.Verify(Video(30), Out(30)).Reason);
            Assert.Equal("audio_tracks_extra_2_of_1", ExportVerifier.Verify(Video(30, 1, 1), Out(30, 0, A(0), A(1))).Reason);
            // video with no audio asked for: none is right, one is extra
            Assert.True(ExportVerifier.Verify(Video(30, 1, 0), Out(30)).Accepted);
            Assert.False(ExportVerifier.Verify(Video(30, 1, 0), Out(30, 0, A(0))).Accepted);
        }

        [Fact]
        public void ChannelsAreComparedTrackByTrack() {
            var expected = Video(30, 1, 2, 2, 1);
            Assert.True(ExportVerifier.Verify(expected, Out(30, 0, A(0, 2), A(1, 1))).Accepted);
            Assert.Equal("channels_mismatch_track_1", ExportVerifier.Verify(expected, Out(30, 0, A(0, 2), A(1, 2))).Reason);
            Assert.Equal("channels_mismatch_track_0", ExportVerifier.Verify(expected, Out(30, 0, A(0, 1), A(1, 1))).Reason);
            // an unknown count of channels (0) in the plan is not compared
            Assert.True(ExportVerifier.Verify(Video(30, 1, 1, 0), Out(30, 0, A(0, 6))).Accepted);
        }

        [Fact]
        public void AStartThatIsNotZeroIsRejected() {
            var v = ExportVerifier.Verify(Video(30), Out(30, 4, A(0), A(1)));
            Assert.Equal("start_not_zero", v.Reason);
        }

        [Fact]
        public void NoVideoOrNoProbeIsRejected() {
            Assert.Equal("no_video", ExportVerifier.Verify(Video(30), new MediaProbe(true, 30, false, true, null, null, null, null, null) { AudioStreams = [A(0), A(1)] }).Reason);
            Assert.StartsWith("unreadable", ExportVerifier.Verify(Video(30), null).Reason);
            Assert.StartsWith("unreadable: boom", ExportVerifier.Verify(Video(30), new MediaProbe(false, 0, false, false, null, null, null, null, "boom")).Reason);
        }

        [Fact]
        public void AProbeWithoutTheStreamListCannotConfirmTheTracks() {
            var unlisted = new MediaProbe(true, 30, true, true, "h264", "yuv420p", 0, 30, null);
            Assert.Equal("audio_tracks_unknown", ExportVerifier.Verify(Video(30), unlisted).Reason);
            Assert.Equal("audio_lost", ExportVerifier.Verify(Video(30), new MediaProbe(true, 30, true, false, "h264", "yuv420p", 0, 30, null)).Reason);
            Assert.True(ExportVerifier.Verify(Video(30, 1, 0), new MediaProbe(true, 30, true, false, "h264", "yuv420p", 0, 30, null)).Accepted);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(double.NaN)]
        [InlineData(double.PositiveInfinity)]
        public void AnExpectationThatMakesNoSenseRejectsWhateverIsProbed(double sec) {
            Assert.Equal("bad_expectation", ExportVerifier.Verify(Video(sec), Out(30, 0, A(0), A(1))).Reason);
            Assert.Equal("bad_expectation", ExportVerifier.Verify(null, Out(30)).Reason);
            Assert.Equal("bad_expectation", ExportVerifier.Verify(Video(30, 0), Out(30)).Reason);
        }

        private static ExportExpectation Track(double sec, int segments = 1, params int[] channels) => new(ExportKind.AudioTracks, sec, segments, 1, channels.Length == 0 ? null : channels);
        private static MediaProbe AudioOut(double container, params AudioStreamInfo[] audio) => new(true, container, false, audio.Length > 0, null, null, null, null, null) { AudioStreams = audio, AudioStart = audio.FirstOrDefault()?.StartSec };

        [Fact]
        public void AnExtractedTrackIsOneAudioStreamOfTheRightLength() {
            Assert.True(ExportVerifier.Verify(Track(10, 1, 2), AudioOut(10.1, A(0, 2, 10.05))).Accepted);
            Assert.Equal("audio_lost", ExportVerifier.Verify(Track(10), AudioOut(10)).Reason);
            Assert.Equal("audio_tracks_extra_2_of_1", ExportVerifier.Verify(Track(10), AudioOut(10, A(0), A(1))).Reason);
            Assert.StartsWith("duration_off_by_", ExportVerifier.Verify(Track(10), AudioOut(3, A(0, 2, 3))).Reason);
            Assert.Equal("channels_mismatch_track_0", ExportVerifier.Verify(Track(10, 1, 1), AudioOut(10, A(0, 2, 10))).Reason);
            Assert.Equal("start_not_zero", ExportVerifier.Verify(Track(10), AudioOut(10, A(0, 2, 10, 3))).Reason);
        }

        [Fact]
        public void AnAudioStreamWithoutADurationOfItsOwnIsAsLongAsItsContainer() {
            Assert.True(ExportVerifier.Verify(Track(10), AudioOut(10, A(0, 2, null))).Accepted);
            Assert.False(ExportVerifier.Verify(Track(10), AudioOut(2, A(0, 2, null))).Accepted);
        }

        [Fact]
        public void AnExtractedTrackWithAPictureOrWrongExpectationIsRejected() {
            var withVideo = new MediaProbe(true, 10, true, true, "mjpeg", "yuvj420p", 0, 10, null) { AudioStreams = [A(0, 2, 10)] };
            Assert.Equal("unexpected_video", ExportVerifier.Verify(Track(10), withVideo).Reason);
            Assert.Equal("bad_expectation", ExportVerifier.Verify(new ExportExpectation(ExportKind.AudioTracks, 10, 1, 0, null), AudioOut(10, A(0))).Reason);
        }

        [Fact]
        public void TheExpectationComesFromThePlan() {
            var probe = ExportTestData.Probe(100, ExportTestData.Aac(0, 2), ExportTestData.Aac(1, 1));
            var plan = ExportTestData.Plan(new ExportRequest(ExportKind.Video, ExportTestData.Cuts((0, 10), (20, 25)), AudioTracks: [1, 0]), probe);
            var e = ExportExpectation.From(plan);
            Assert.Equal(15, e.ExpectedSec);
            Assert.Equal(2, e.SegmentCount);
            Assert.Equal(2, e.ExpectedAudioStreams);
            Assert.Equal([1, 2], e.ExpectedChannels);
            Assert.True(ExportVerifier.Verify(e, Out(15.3, 0, A(0, 1), A(1, 2))).Accepted);
            Assert.False(ExportVerifier.Verify(e, Out(15.3, 0, A(0, 2), A(1, 1))).Accepted);
        }
    }

    public class MediaProbeParserTests {
        private const string TwoAudios = """
        {
          "streams": [
            { "index": 0, "codec_type": "video", "codec_name": "h264", "pix_fmt": "yuv420p", "start_time": "0.000000" },
            { "index": 1, "codec_type": "audio", "codec_name": "aac", "channels": 2, "start_time": "0.021000", "duration": "30.000000", "tags": { "title": "combined" } },
            { "index": 2, "codec_type": "audio", "codec_name": "opus", "channels": 1, "start_time": "0.000000", "tags": { "TITLE": "(input) Microphone", "language": "und" } },
            { "index": 3, "codec_type": "audio", "codec_name": "aac", "channels": 6, "start_time": "N/A", "duration": "N/A", "tags": { "title": "  " } }
          ],
          "format": { "duration": "30.020000" }
        }
        """;

        [Fact]
        public void EveryAudioStreamIsListedWithItsOwnIndexCodecChannelsAndTitle() {
            var p = MediaProbeParser.ParseStreams(TwoAudios);
            Assert.True(p.Ok);
            Assert.True(p.HasVideo);
            Assert.True(p.HasAudio);
            Assert.Equal(30.02, p.FormatDuration, 3);
            Assert.Equal(3, p.AudioStreams.Count);
            Assert.Equal(new AudioStreamInfo(0, 1, "aac", 2, "combined", 30, 0.021), p.AudioStreams[0]);
            Assert.Equal(new AudioStreamInfo(1, 2, "opus", 1, "(input) Microphone", null, 0), p.AudioStreams[1]);
            // N/A is no number, a blank title is no title; the audio index counts audio streams only
            Assert.Equal(new AudioStreamInfo(2, 3, "aac", 6, null, null, null), p.AudioStreams[2]);
            // what the older callers read is unchanged: the start of the FIRST audio stream, the first video
            Assert.Equal(0.021, p.AudioStart);
            Assert.Equal(0, p.VideoStreamStart);
            Assert.Equal("h264", p.VideoCodec);
            Assert.Equal("yuv420p", p.PixFmt);
        }

        [Fact]
        public void AudioIndexesCountOnlyAudioStreamsWhateverComesBetween() {
            var p = MediaProbeParser.ParseStreams("""
            { "streams": [
              { "index": 0, "codec_type": "audio", "codec_name": "aac", "channels": 2 },
              { "index": 1, "codec_type": "video", "codec_name": "h264" },
              { "index": 2, "codec_type": "subtitle" },
              { "index": 3, "codec_type": "audio", "codec_name": "aac", "channels": 2 } ] }
            """);
            Assert.Equal([0, 1], p.AudioStreams.Select(a => a.Index));
            Assert.Equal([0, 3], p.AudioStreams.Select(a => a.StreamIndex));
        }

        [Fact]
        public void AFileWithoutAudioHasAnEmptyListNotNull() {
            var p = MediaProbeParser.ParseStreams("""{ "streams": [ { "codec_type": "video", "codec_name": "h264" } ], "format": { "duration": "5" } }""");
            Assert.True(p.Ok);
            Assert.False(p.HasAudio);
            Assert.NotNull(p.AudioStreams);
            Assert.Empty(p.AudioStreams);
            Assert.Null(p.AudioStart);
        }

        [Fact]
        public void MissingFieldsAndOddValuesDoNotThrow() {
            var p = MediaProbeParser.ParseStreams("""{ "streams": [ { "codec_type": "audio" }, { "codec_type": "audio", "channels": "2", "tags": [] } ], "format": { "duration": "inf" } }""");
            Assert.True(p.Ok, p.Error);
            Assert.Equal(0, p.FormatDuration);
            Assert.Equal(2, p.AudioStreams.Count);
            Assert.Equal(new AudioStreamInfo(0, 0, null, 0, null, null, null), p.AudioStreams[0]);
            Assert.Equal(0, p.AudioStreams[1].Channels);
        }

        [Theory]
        [InlineData("")]
        [InlineData("not json")]
        [InlineData("[1,2")]
        [InlineData("[]")]
        [InlineData("42")]
        public void UnreadableJsonIsAProbeThatIsNotOk(string json) {
            var p = MediaProbeParser.ParseStreams(json);
            Assert.False(p.Ok);
            Assert.False(string.IsNullOrEmpty(p.Error));
        }

        [Fact]
        public void TheProbeKeepsItsHandWrittenForm() {
            // a MediaProbe built the old way has no list, which is not the same as no audio streams
            var old = new MediaProbe(true, 30, true, true, "h264", "yuv420p", 0, 30, null);
            Assert.Null(old.AudioStreams);
            Assert.Equal(old, old with { });
        }
    }
}
