using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Capture {
    public enum AudioTrackKind { Combined, Output, Input, Application }

    // a configured source, as the settings hold it (AudioDevice / AudioApplication), with nothing of libobs in it
    public sealed record AudioSourceSpec(AudioTrackKind Kind, string Id, string Label, int VolumePercent = 100, bool Denoiser = false);

    public sealed record AudioTrackInputs(
        IReadOnlyList<AudioSourceSpec> Outputs,
        IReadOnlyList<AudioSourceSpec> Inputs,
        IReadOnlyList<AudioSourceSpec> Applications,
        bool CaptureGameAudio,
        // the session is the desktop (no game): game audio does not apply
        bool IsIdle,
        // the title of the game and the window string of its session, for the one application source of game audio
        string GameTitle,
        string GameWindow,
        bool IsWindows,
        int MaxSources = AudioTrackPlanner.LegacyMaxSources);

    public sealed record AudioTrackEntry(
        // the position of the track in the output: 0 is "combined"
        int TrackIndex,
        // the mixers the source is sent to (bit 0 is the combined mixer)
        uint MixerBit,
        // the mixer_idx the encoder of the track would be created with; -1 when no encoder is created
        int EncoderMixerIdx,
        AudioTrackKind Kind,
        string Label,
        string SourceId,
        // 1.0 is 100 %
        float Volume,
        bool Denoiser,
        IReadOnlyList<string> Warnings) {
        public bool HasEncoder => EncoderMixerIdx >= 0;
    }

    public sealed record AudioTrackPlan(IReadOnlyList<AudioTrackEntry> Tracks, IReadOnlyList<string> Warnings) {
        // the sources, without the combined track
        public int SourceCount => Tracks.Count(t => t.Kind != AudioTrackKind.Combined);
    }

    // The audio tracks of a recording as LibObsRecorder.StartRecording/SetupAudioSources build them today, written down as
    // data. NOT connected to the recorder yet (E4.6): the recorder still counts sources itself. This is the contract that
    // change will have to keep or deliberately alter, and it carries the known doubts as warnings instead of fixing them:
    //  - source n (1 based, counted as the recorder counts: a repeated id does not add one) goes to mixer bits 0 and
    //    min(n, 5), and its encoder gets mixer_idx n while n <= MaxSources (6, the limit of the code)
    //  - libobs has six mixers (0..5), so for n = 6 that mixer_idx would be out of range and sources 5 and 6 share a mixer.
    //    That is NOT verified against the libobs headers (not in the checkout): the plan only flags it, it does not decide
    //  - the game audio of Windows replaces every device and application source with one application source of the game
    public static class AudioTrackPlanner {
        public const int LegacyMaxSources = 6;
        // the number of mixers libobs is believed to have (MAX_AUDIO_MIXES): 0 is the combined one
        public const int ObsMixers = 6;

        public static AudioTrackPlan Plan(AudioTrackInputs input) {
            var warnings = new List<string>();
            var tracks = new List<AudioTrackEntry> {
                new(0, 1u, 0, AudioTrackKind.Combined, "combined", "combined", 1f, false, []),
            };

            var specs = new List<AudioSourceSpec>();
            if (input.IsWindows && input.CaptureGameAudio && !input.IsIdle) {
                // one source, the application of the game, instead of the devices
                specs.Add(new AudioSourceSpec(AudioTrackKind.Application, input.GameTitle, input.GameTitle));
            }
            else {
                if (input.CaptureGameAudio && !input.IsIdle && !input.IsWindows) warnings.Add("game_audio_unavailable");
                specs.AddRange(input.Outputs ?? []);
                specs.AddRange(input.Inputs ?? []);
                if (input.IsWindows) specs.AddRange(input.Applications ?? []);
                else {
                    foreach (var app in input.Applications ?? []) warnings.Add("application_audio_unavailable:" + app.Id);
                }
            }

            var seen = new HashSet<string>();
            int count = 0;
            foreach (var spec in specs) {
                string id = SourceId(spec);
                if (!seen.Add(id)) {
                    warnings.Add("duplicate_source:" + id);
                    continue;
                }
                count++;
                var entryWarnings = new List<string>();
                bool hasEncoder = count <= input.MaxSources;
                int encoderIdx = hasEncoder ? count : -1;
                if (!hasEncoder) {
                    entryWarnings.Add("exceeds_limit");
                    warnings.Add("exceeds_limit:" + id);
                }
                else if (encoderIdx >= ObsMixers) entryWarnings.Add("encoder_mixer_index_unverified");
                if (count > ObsMixers - 1) entryWarnings.Add("mixer_shared");
                tracks.Add(new AudioTrackEntry(
                    count,
                    1u | (1u << Math.Min(count, 5)),
                    encoderIdx,
                    spec.Kind,
                    Label(spec),
                    id,
                    Math.Max(0, spec.VolumePercent) / 100f,
                    // only devices have the filter; the application source never had it
                    spec.Denoiser && spec.Kind != AudioTrackKind.Application,
                    entryWarnings));
            }
            return new AudioTrackPlan(tracks, warnings);
        }

        // the id and the label the recorder gives a source today
        public static string SourceId(AudioSourceSpec spec) => Prefix(spec.Kind) + spec.Id;

        private static string Label(AudioSourceSpec spec) => spec.Kind == AudioTrackKind.Application ? SourceId(spec) : Prefix(spec.Kind) + spec.Label;

        private static string Prefix(AudioTrackKind kind) => kind switch {
            AudioTrackKind.Output => "(output) ",
            AudioTrackKind.Input => "(input) ",
            AudioTrackKind.Application => "(application) ",
            _ => "",
        };
    }
}
