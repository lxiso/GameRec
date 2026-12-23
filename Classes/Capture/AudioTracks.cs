using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Capture {
    public enum AudioTrackKind { Combined, Output, Input, Application }

    // a configured source, as the settings hold it (AudioDevice / AudioApplication), with nothing of libobs in it
    // Target is what libobs opens: the id of the device, or the window ("title:class:exe") of the application; Id when null
    public sealed record AudioSourceSpec(AudioTrackKind Kind, string Id, string Label, int VolumePercent = 100, bool Denoiser = false, string Target = null);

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
        // what libobs opens for the source (see AudioSourceSpec.Target)
        public string Target { get; init; }
        // the name to show, without the kind in front of it; null for the combined track
        public string Name { get; init; }
    }

    // one audio track of a recorded file, as its .metadata keeps it: which track it is (0 is the first) and what was sent to it
    public sealed class AudioTrackInfo {
        public int index { get; set; }
        // combined, output, input or application
        public string kind { get; set; }
        public string label { get; set; }
    }

    public sealed record AudioTrackPlan(IReadOnlyList<AudioTrackEntry> Tracks, IReadOnlyList<string> Warnings) {
        // the sources, without the combined track
        public int SourceCount => Tracks.Count(t => t.Kind != AudioTrackKind.Combined);
    }

    // The audio tracks of a recording as LibObsRecorder.StartRecording/SetupAudioSources build them today, written down as
    // data. The recorder follows it only with the experimental "audioTrackPlan", and then with SafeMaxSources; without it the
    // recorder still counts sources itself, and with LegacyMaxSources this says what it does then, faults included:
    //  - source n (1 based, counted as the recorder counts: a repeated id does not add one) goes to mixer bits 0 and
    //    min(n, 5), and its encoder gets mixer_idx n while n <= MaxSources (6, the limit of the code)
    //  - libobs has six mixers (0..5: MAX_AUDIO_MIXES in media-io/audio-io.h of 32.0.2), so for n = 6 that mixer_idx is out of
    //    range and sources 5 and 6 share a mixer; and an output takes six audio encoders (obs_output_set_audio_encoder
    //    ignores the seventh), so the sixth source never has a track of its own. Read in the source, not tried on a recording
    //  - the game audio of Windows replaces every device and application source with one application source of the game
    public static class AudioTrackPlanner {
        public const int LegacyMaxSources = 6;
        // the sources that can have a track of their own next to the combined one. A source beyond them is heard in the
        // combined track only: sending it to the last mixer as well would mix it into the track of another source
        public const int SafeMaxSources = ObsMixers - 1;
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
                specs.Add(new AudioSourceSpec(AudioTrackKind.Application, input.GameTitle, input.GameTitle, Target: input.GameWindow));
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
                bool combinedOnly = !hasEncoder && input.MaxSources <= SafeMaxSources;
                if (count > ObsMixers - 1 && !combinedOnly) entryWarnings.Add("mixer_shared");
                tracks.Add(new AudioTrackEntry(
                    count,
                    combinedOnly ? 1u : 1u | (1u << Math.Min(count, 5)),
                    encoderIdx,
                    spec.Kind,
                    Label(spec),
                    id,
                    Math.Max(0, spec.VolumePercent) / 100f,
                    // only devices have the filter; the application source never had it
                    spec.Denoiser && spec.Kind != AudioTrackKind.Application,
                    entryWarnings) { Target = spec.Target ?? spec.Id, Name = spec.Label ?? spec.Id });
            }
            return new AudioTrackPlan(tracks, warnings);
        }

        // what the .metadata of the recording says of its tracks. `recorded` are the tracks whose encoder was made, in the order the
        // output was given them, which is the order of the audio streams of the file
        public static List<AudioTrackInfo> TrackMap(IEnumerable<AudioTrackEntry> recorded) =>
            recorded.Take(ObsMixers).Select((t, i) => new AudioTrackInfo { index = i, kind = KindName(t.Kind), label = t.Name }).ToList();

        // the map of a file, by track, or null when it does not describe these streams (another number of them: the file was
        // edited or replaced since). A map that is only partly right would put a name on the wrong track
        public static IReadOnlyList<AudioTrackInfo> MatchMap(IReadOnlyList<AudioTrackInfo> map, int streams) {
            if (map == null || map.Count == 0 || map.Count != streams) return null;
            for (int i = 0; i < map.Count; i++) {
                if (map[i] == null || map[i].index != i || !KindNames.Contains(map[i].kind)) return null;
            }
            return map;
        }

        private static readonly string[] KindNames = Enum.GetValues<AudioTrackKind>().Select(KindName).ToArray();

        private static string KindName(AudioTrackKind kind) => kind.ToString().ToLowerInvariant();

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
