using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RePlays.Capture;

namespace RePlays.Editing {
    public enum ExportKind { Video, AudioTracks }

    // Auto is a request, not a way of cutting: ExportModeResolver turns it into Copy or Reencode before arguments exist
    public enum VideoMode { Auto, Copy, Reencode }

    // how a re-encoded video is encoded, when the user's preference (the clip settings) has to be kept: the codec by its ffmpeg
    // name, CPU or GPU (which only chooses the quality option: -crf or -cq:v, as the old CreateClips did), the quality number
    // and an optional output frame rate. Null in the request means the defaults of the export (x264/x265 by the source)
    public sealed record EncoderSettings(string Codec, string Hardware, int Quality, int? Fps = null);

    // what the client asks for. Nothing in it is a path: the source is the media's id, the destination is chosen by the host
    public sealed record ExportRequest(
        ExportKind Kind,
        EditPlan Plan,
        VideoMode VideoMode = VideoMode.Auto,
        // the audio streams to keep, as indexes among the audio streams (0 is the first). Video: null keeps all of them,
        // empty keeps none. AudioTracks: exactly one
        IReadOnlyList<int> AudioTracks = null,
        // without the dot: mp4 | mkv for video, m4a | flac | wav for audio. Null takes the default of the kind
        string Format = null,
        string DesiredName = null,
        // only for a video that is re-encoded; asking for it with a copy is not an error (a copy has no encoder), it is
        // simply not used
        EncoderSettings Encoder = null);

    // a request that passed ExportRequestValidator: the plan is normalized against the measured source, the tracks exist,
    // the format is known and the name is one safe file name component
    public sealed record ExportPlan(
        ExportKind Kind,
        NormalizedEditPlan Plan,
        VideoMode VideoMode,
        IReadOnlyList<int> AudioTracks,
        string Format,
        string Name,
        // the source as probed: the arguments need its codecs
        MediaProbe Source,
        // validated, or null
        EncoderSettings Encoder = null) {
        public string Extension => "." + Format;
    }

    public sealed record ExportValidation(bool Valid, string Reason, ExportPlan Plan) {
        public static ExportValidation Invalid(string reason) => new(false, reason, null);
    }

    public static class ExportReasons {
        public const string NoRequest = "no_request";
        public const string UnreadableSource = "unreadable_source";
        public const string NoVideo = "no_video";
        public const string NoAudio = "no_audio_track";
        public const string TracksUnknown = "audio_tracks_unknown";
        public const string TrackOutOfRange = "track_out_of_range";
        public const string TrackDuplicate = "track_duplicate";
        public const string OneTrackRequired = "one_track_required";
        public const string UnsupportedFormat = "unsupported_format";
        public const string InvalidEncoder = "invalid_encoder";
    }

    public static class ExportRequestValidator {
        public const string DefaultVideoFormat = "mp4";
        // open decision 6 of the design: m4a by default, wav and flac on request
        public const string DefaultAudioFormat = "m4a";
        public static readonly IReadOnlyList<string> VideoFormats = ["mp4", "mkv"];
        public static readonly IReadOnlyList<string> AudioFormats = ["m4a", "flac", "wav"];
        // the encoders the clip settings offer (Settings > Clip). Nothing else reaches the command line
        public static readonly IReadOnlyList<string> Encoders = ["libx264", "libx265", "h264_nvenc", "hevc_nvenc", "h264_amf", "hevc_amf", "h264_qsv", "hevc_qsv"];
        public const int MaxQuality = 51;
        public const int MaxFps = 240;

        public static bool EncoderValid(EncoderSettings e) =>
            e != null && Encoders.Contains(e.Codec, StringComparer.Ordinal) && (e.Hardware == "CPU" || e.Hardware == "GPU") &&
            e.Quality >= 0 && e.Quality <= MaxQuality && (e.Fps == null || (e.Fps >= 1 && e.Fps <= MaxFps));

        public static ExportValidation Validate(ExportRequest request, MediaProbe source, EditLimits limits = null) {
            if (request == null) return ExportValidation.Invalid(ExportReasons.NoRequest);
            if (source == null || !source.Ok) return ExportValidation.Invalid(ExportReasons.UnreadableSource);
            if (request.Kind == ExportKind.Video && !source.HasVideo) return ExportValidation.Invalid(ExportReasons.NoVideo);

            string format = (request.Format ?? (request.Kind == ExportKind.Video ? DefaultVideoFormat : DefaultAudioFormat)).Trim().ToLowerInvariant();
            var allowed = request.Kind == ExportKind.Video ? VideoFormats : AudioFormats;
            if (!allowed.Contains(format)) return ExportValidation.Invalid(ExportReasons.UnsupportedFormat);

            double duration = source.FormatDuration;
            if (!(duration > 0) && source.AudioStreams != null) duration = source.AudioStreams.Select(a => a.DurationSec ?? 0).DefaultIfEmpty(0).Max();
            var plan = EditPlanner.Normalize(request.Plan, duration, limits);
            if (!plan.Valid) return ExportValidation.Invalid(plan.Reason);

            var tracks = ResolveTracks(request, source, out string trackError);
            if (trackError != null) return ExportValidation.Invalid(trackError);
            if (request.Encoder != null && request.Kind == ExportKind.Video && !EncoderValid(request.Encoder)) return ExportValidation.Invalid(ExportReasons.InvalidEncoder);

            return new ExportValidation(true, null, new ExportPlan(
                request.Kind, plan, request.Kind == ExportKind.Video ? request.VideoMode : VideoMode.Reencode, tracks, format,
                ExportNames.Sanitize(request.DesiredName), source, request.Kind == ExportKind.Video ? request.Encoder : null));
        }

        private static IReadOnlyList<int> ResolveTracks(ExportRequest request, MediaProbe source, out string error) {
            error = null;
            int available = source.AudioStreams?.Count ?? 0;
            var asked = request.AudioTracks;
            if (request.Kind == ExportKind.AudioTracks) {
                if (asked == null || asked.Count != 1) { error = ExportReasons.OneTrackRequired; return null; }
            }
            else if (asked == null) {
                // all of them, but only when the probe did list them: HasAudio alone says nothing of how many there are
                if (source.AudioStreams == null) {
                    if (source.HasAudio) error = ExportReasons.TracksUnknown;
                    return [];
                }
                return Enumerable.Range(0, available).ToList();
            }
            else if (asked.Count > 0 && source.AudioStreams == null) { error = ExportReasons.TracksUnknown; return null; }

            if (asked.Count > 0 && available == 0) { error = ExportReasons.NoAudio; return null; }
            var seen = new HashSet<int>();
            foreach (int t in asked) {
                if (t < 0 || t >= available) { error = ExportReasons.TrackOutOfRange; return null; }
                if (!seen.Add(t)) { error = ExportReasons.TrackDuplicate; return null; }
            }
            return asked.ToList();
        }
    }

    // the name wanted for the output as one component of a path: no separators, none of the characters Windows refuses,
    // no reserved device name, a bounded length. The extension comes from the format, never from here
    public static class ExportNames {
        public const string Fallback = "export";
        public const int MaxLength = 100;
        private static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", .. Enumerable.Range(1, 9).Select(i => "COM" + i), .. Enumerable.Range(1, 9).Select(i => "LPT" + i)];

        public static string Sanitize(string name) {
            if (string.IsNullOrWhiteSpace(name)) return Fallback;
            var sb = new StringBuilder(name.Length);
            foreach (char c in name) {
                if (char.IsControl(c) || "<>:\"/\\|?*".IndexOf(c) >= 0) sb.Append('_');
                else sb.Append(c);
            }
            string clean = sb.ToString();
            if (clean.Length > MaxLength) {
                int cut = char.IsHighSurrogate(clean[MaxLength - 1]) ? MaxLength - 1 : MaxLength;
                clean = clean[..cut];
            }
            // Windows drops trailing dots and spaces, which would make two different names one
            clean = clean.Trim().TrimEnd('.', ' ');
            if (clean.Length == 0) return Fallback;
            // CON, con.txt and "CON .x" are all the device
            string stem = clean.Split('.')[0].TrimEnd(' ');
            if (Reserved.Contains(stem, StringComparer.OrdinalIgnoreCase)) clean = "_" + clean;
            return clean;
        }
    }
}
