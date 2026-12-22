using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    // the contract of the track plan: how LibObsRecorder numbers sources and mixers TODAY. The plan is not connected to the
    // recorder; these tests fix what it says and mark what is not verified (the mixers of libobs) instead of deciding it
    public class AudioTrackPlanTests {
        private static AudioSourceSpec Out(string id, int vol = 100, bool dn = false) => new(AudioTrackKind.Output, id, "Label " + id, vol, dn);
        private static AudioSourceSpec In(string id, int vol = 100, bool dn = false) => new(AudioTrackKind.Input, id, "Label " + id, vol, dn);
        private static AudioSourceSpec App(string name, int vol = 100) => new(AudioTrackKind.Application, name, name, vol);

        private static AudioTrackInputs Inputs(IEnumerable<AudioSourceSpec> outs = null, IEnumerable<AudioSourceSpec> ins = null, IEnumerable<AudioSourceSpec> apps = null,
            bool game = false, bool idle = false, bool windows = true, int max = AudioTrackPlanner.LegacyMaxSources) =>
            new((outs ?? []).ToList(), (ins ?? []).ToList(), (apps ?? []).ToList(), game, idle, "My Game", "Win:Class:game.exe", windows, max);

        private static IEnumerable<AudioSourceSpec> Many(int n) => Enumerable.Range(1, n).Select(i => Out("dev" + i));

        [Fact]
        public void WithNoSourcesThereIsOnlyTheCombinedTrack() {
            var plan = AudioTrackPlanner.Plan(Inputs());
            var t = Assert.Single(plan.Tracks);
            Assert.Equal(new AudioTrackEntry(0, 1u, 0, AudioTrackKind.Combined, "combined", "combined", 1f, false, []), t, new EntryComparer());
            Assert.Equal(0, plan.SourceCount);
            Assert.Empty(plan.Warnings);
        }

        [Fact]
        public void SourcesFollowTheRecordersOrderOutputsInputsApplications() {
            var plan = AudioTrackPlanner.Plan(Inputs([Out("o1")], [In("i1", 50, true)], [App("Discord", 80)]));
            Assert.Equal(["combined", "(output) o1", "(input) i1", "(application) Discord"], plan.Tracks.Select(t => t.SourceId));
            Assert.Equal(["combined", "(output) Label o1", "(input) Label i1", "(application) Discord"], plan.Tracks.Select(t => t.Label));
            Assert.Equal([0, 1, 2, 3], plan.Tracks.Select(t => t.TrackIndex));
            Assert.Equal([0, 1, 2, 3], plan.Tracks.Select(t => t.EncoderMixerIdx));
            Assert.Equal([1u, 3u, 5u, 9u], plan.Tracks.Select(t => t.MixerBit));
            Assert.Equal([1f, 1f, 0.5f, 0.8f], plan.Tracks.Select(t => t.Volume));
            Assert.Equal([false, false, true, false], plan.Tracks.Select(t => t.Denoiser));
            Assert.Equal([AudioTrackKind.Combined, AudioTrackKind.Output, AudioTrackKind.Input, AudioTrackKind.Application], plan.Tracks.Select(t => t.Kind));
            Assert.Empty(plan.Warnings);
            Assert.All(plan.Tracks, t => Assert.Empty(t.Warnings));
        }

        [Theory]
        [InlineData(1, 1)]
        [InlineData(2, 2)]
        [InlineData(5, 5)]
        public void UpToFiveSourcesEachHasItsOwnMixerAndEncoder(int sources, int encoders) {
            var plan = AudioTrackPlanner.Plan(Inputs(Many(sources)));
            Assert.Equal(sources, plan.SourceCount);
            Assert.Equal(encoders, plan.Tracks.Count(t => t.Kind != AudioTrackKind.Combined && t.HasEncoder));
            // mixer bits 1..5, all distinct, each also on the combined mixer (bit 0)
            var bits = plan.Tracks.Skip(1).Select(t => t.MixerBit).ToList();
            Assert.Equal(sources, bits.Distinct().Count());
            Assert.All(bits, b => Assert.Equal(1u, b & 1u));
            Assert.Empty(plan.Warnings);
            Assert.All(plan.Tracks, t => Assert.Empty(t.Warnings));
        }

        [Fact]
        public void TheSixthSourceIsTheOneTheCodeAcceptsAndLibobsMayNot() {
            // the recorder creates an encoder with mixer_idx 6 while libobs is believed to have mixers 0..5: not verified
            // against the headers, so it is flagged and kept, not corrected
            var plan = AudioTrackPlanner.Plan(Inputs(Many(6)));
            var sixth = plan.Tracks[6];
            Assert.Equal(6, sixth.EncoderMixerIdx);
            Assert.True(sixth.HasEncoder);
            Assert.Equal(1u | (1u << 5), sixth.MixerBit);
            Assert.Contains("encoder_mixer_index_unverified", sixth.Warnings);
            Assert.Contains("mixer_shared", sixth.Warnings);
            // and it shares its mixer with the fifth
            Assert.Equal(plan.Tracks[5].MixerBit, sixth.MixerBit);
            Assert.Empty(plan.Tracks[5].Warnings);
            Assert.Empty(plan.Warnings);
        }

        [Fact]
        public void BeyondTheLimitASourceExistsButGetsNoEncoder() {
            var plan = AudioTrackPlanner.Plan(Inputs(Many(7)));
            var seventh = plan.Tracks[7];
            Assert.False(seventh.HasEncoder);
            Assert.Equal(-1, seventh.EncoderMixerIdx);
            Assert.Equal(1u | (1u << 5), seventh.MixerBit);
            Assert.Contains("exceeds_limit", seventh.Warnings);
            Assert.Equal(["exceeds_limit:(output) dev7"], plan.Warnings);
            Assert.Equal(6, plan.Tracks.Count(t => t.Kind != AudioTrackKind.Combined && t.HasEncoder));
        }

        [Fact]
        public void AConservativeLimitOfFiveDropsTheSixthEncoder() {
            // the alternative of open decision 5, as a parameter: nothing is decided, the plan can express it
            var plan = AudioTrackPlanner.Plan(Inputs(Many(6), max: 5));
            Assert.True(plan.Tracks[5].HasEncoder);
            Assert.False(plan.Tracks[6].HasEncoder);
            Assert.Equal(-1, plan.Tracks[6].EncoderMixerIdx);
            Assert.DoesNotContain("encoder_mixer_index_unverified", plan.Tracks[6].Warnings);
        }

        [Fact]
        public void WithTheSafeLimitTheSourcesBeyondItAreOnlyInTheCombinedTrack() {
            var plan = AudioTrackPlanner.Plan(Inputs(Many(7), max: AudioTrackPlanner.SafeMaxSources));
            Assert.Equal([0, 1, 2, 3, 4, 5, -1, -1], plan.Tracks.Select(t => t.EncoderMixerIdx));
            // no two tracks share a mixer, and no encoder is out of the mixers libobs has
            Assert.Equal([1u, 3u, 5u, 9u, 17u, 33u, 1u, 1u], plan.Tracks.Select(t => t.MixerBit));
            Assert.All(plan.Tracks, t => Assert.True(t.EncoderMixerIdx < AudioTrackPlanner.ObsMixers));
            Assert.Equal(["exceeds_limit"], plan.Tracks[6].Warnings);
            Assert.Equal(["exceeds_limit:(output) dev6", "exceeds_limit:(output) dev7"], plan.Warnings);
        }

        [Fact]
        public void ThePlanCarriesWhatLibobsOpens() {
            var app = new AudioSourceSpec(AudioTrackKind.Application, "Discord", "Discord", Target: "Discord:Chrome:Discord.exe");
            var plan = AudioTrackPlanner.Plan(Inputs([Out("o1")], apps: [app]));
            Assert.Equal([null, "o1", "Discord:Chrome:Discord.exe"], plan.Tracks.Select(t => t.Target));
            Assert.Equal("Win:Class:game.exe", AudioTrackPlanner.Plan(Inputs(game: true)).Tracks[1].Target);
        }

        [Fact]
        public void TheTrackMapNamesTheTracksThatWereRecordedInTheirOrder() {
            var plan = AudioTrackPlanner.Plan(Inputs([Out("o1"), Out("o2")], [In("i1")], max: AudioTrackPlanner.SafeMaxSources));
            // the encoder of the second output could not be made: what comes after it moves up in the file
            var map = AudioTrackPlanner.TrackMap(plan.Tracks.Where(t => t.SourceId != "(output) o2"));
            Assert.Equal([0, 1, 2], map.Select(t => t.index));
            Assert.Equal(["combined", "output", "input"], map.Select(t => t.kind));
            Assert.Equal([null, "Label o1", "Label i1"], map.Select(t => t.label));
        }

        [Fact]
        public void AMapIsUsedOnlyWhenItDescribesEveryStream() {
            static List<AudioTrackInfo> Map(params (int, string)[] t) => t.Select(x => new AudioTrackInfo { index = x.Item1, kind = x.Item2 }).ToList();
            var good = Map((0, "combined"), (1, "input"));
            Assert.Same(good, AudioTrackPlanner.MatchMap(good, 2));
            Assert.Null(AudioTrackPlanner.MatchMap(good, 1));
            Assert.Null(AudioTrackPlanner.MatchMap(good, 3));
            Assert.Null(AudioTrackPlanner.MatchMap(null, 0));
            Assert.Null(AudioTrackPlanner.MatchMap([], 0));
            Assert.Null(AudioTrackPlanner.MatchMap(Map((1, "combined"), (0, "input")), 2));
            Assert.Null(AudioTrackPlanner.MatchMap(Map((0, "combined"), (1, "<b>")), 2));
            Assert.Null(AudioTrackPlanner.MatchMap([null, good[1]], 2));
        }

        [Fact]
        public void TheMetadataKeepsTheMapAndOldFilesHaveNone() {
            var old = System.Text.Json.JsonSerializer.Deserialize<RePlays.Utils.VideoMetadata>("{\"duration\":3}");
            Assert.Null(old.trackMap);
            Assert.DoesNotContain("trackMap", System.Text.Json.JsonSerializer.Serialize(old));
            old.trackMap = AudioTrackPlanner.TrackMap(AudioTrackPlanner.Plan(Inputs([Out("o1")])).Tracks);
            var back = System.Text.Json.JsonSerializer.Deserialize<RePlays.Utils.VideoMetadata>(System.Text.Json.JsonSerializer.Serialize(old));
            Assert.Equal("Label o1", AudioTrackPlanner.MatchMap(back.trackMap, 2)[1].label);
        }

        [Fact]
        public void ARepeatedIdIsOneSourceAndTheCountDoesNotAdvance() {
            var plan = AudioTrackPlanner.Plan(Inputs([Out("same"), Out("other"), Out("same")], [In("same")]));
            // an input and an output with the same device id are different sources: the id carries the kind
            Assert.Equal(["combined", "(output) same", "(output) other", "(input) same"], plan.Tracks.Select(t => t.SourceId));
            Assert.Equal([0, 1, 2, 3], plan.Tracks.Select(t => t.EncoderMixerIdx));
            Assert.Equal(["duplicate_source:(output) same"], plan.Warnings);
        }

        [Fact]
        public void GameAudioOnWindowsReplacesEverythingWithTheOneApplication() {
            var plan = AudioTrackPlanner.Plan(Inputs([Out("o")], [In("i")], [App("Discord")], game: true));
            Assert.Equal(["combined", "(application) My Game"], plan.Tracks.Select(t => t.SourceId));
            Assert.Equal(AudioTrackKind.Application, plan.Tracks[1].Kind);
            Assert.Equal(1, plan.Tracks[1].EncoderMixerIdx);
            Assert.Empty(plan.Warnings);
        }

        [Fact]
        public void GameAudioDoesNotApplyToTheDesktopSession() {
            var plan = AudioTrackPlanner.Plan(Inputs([Out("o")], game: true, idle: true));
            Assert.Equal(["combined", "(output) o"], plan.Tracks.Select(t => t.SourceId));
            Assert.Empty(plan.Warnings);
        }

        [Fact]
        public void OnLinuxThereIsNoApplicationAudioAndNoGameAudio() {
            var plan = AudioTrackPlanner.Plan(Inputs([Out("o")], [In("i")], [App("Discord")], game: true, windows: false));
            Assert.Equal(["combined", "(output) o", "(input) i"], plan.Tracks.Select(t => t.SourceId));
            Assert.Equal(["game_audio_unavailable", "application_audio_unavailable:Discord"], plan.Warnings);
            // without the game option only the applications are reported
            var noGame = AudioTrackPlanner.Plan(Inputs([Out("o")], apps: [App("Discord")], windows: false));
            Assert.Equal(["application_audio_unavailable:Discord"], noGame.Warnings);
        }

        [Fact]
        public void TheApplicationSourceNeverHasTheDenoiser() {
            var plan = AudioTrackPlanner.Plan(Inputs(apps: [new AudioSourceSpec(AudioTrackKind.Application, "A", "A", 100, true)]));
            Assert.False(plan.Tracks[1].Denoiser);
        }

        [Theory]
        [InlineData(0, 0f)]
        [InlineData(100, 1f)]
        [InlineData(250, 2.5f)]
        [InlineData(-30, 0f)]
        public void VolumeIsAPercentageAndNeverNegative(int percent, float expected) {
            Assert.Equal(expected, AudioTrackPlanner.Plan(Inputs([Out("o", percent)])).Tracks[1].Volume);
        }

        [Fact]
        public void NullListsAreEmptyLists() {
            var plan = AudioTrackPlanner.Plan(new AudioTrackInputs(null, null, null, false, false, "g", "w", true));
            Assert.Single(plan.Tracks);
        }

        // AudioTrackEntry holds a list, which a record compares by reference
        private sealed class EntryComparer : IEqualityComparer<AudioTrackEntry> {
            public bool Equals(AudioTrackEntry a, AudioTrackEntry b) =>
                a.TrackIndex == b.TrackIndex && a.MixerBit == b.MixerBit && a.EncoderMixerIdx == b.EncoderMixerIdx && a.Kind == b.Kind && a.Label == b.Label
                && a.SourceId == b.SourceId && a.Volume == b.Volume && a.Denoiser == b.Denoiser && a.Warnings.SequenceEqual(b.Warnings);
            public int GetHashCode(AudioTrackEntry e) => e.TrackIndex;
        }
    }
}
