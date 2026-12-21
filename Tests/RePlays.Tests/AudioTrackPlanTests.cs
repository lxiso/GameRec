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
