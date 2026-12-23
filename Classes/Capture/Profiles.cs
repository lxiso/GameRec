using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace RePlays.Capture {
    // Seconds <= 0 means the whole buffer. Keys empty means no key yet
    public sealed class ClipHotkey {
        public string id { get; set; }
        public string label { get; set; }
        public int seconds { get; set; }
        public string[] keys { get; set; } = [];
        public bool disabled { get; set; }

        public ClipHotkey Clone() => new() { id = id, label = label, seconds = seconds, keys = (string[])keys?.Clone() ?? [], disabled = disabled };
    }

    public sealed class KeybindOverride {
        public string[] keys { get; set; } = [];
        public bool disabled { get; set; }
    }

    // the part of a game's profile that differs from the global one. Only what is present replaces:
    // null means "inherit". Clip shortcuts and keybinds replace as a whole (they do not merge)
    public sealed class ProfileOverrides {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string recordingMode { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? useReplayBuffer { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? replayBufferDuration { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? replayBufferSize { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string replayBufferSizeMode { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string encoder { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string rateControl { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? resolution { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? frameRate { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? bitRate { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? cqLevel { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? captureGameAudio { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? captureHdr { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string sourceMode { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string focusLossPolicy { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? captureOverlays { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string bufferBackend { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? bookmarkSavesClip { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<ClipHotkey> clipHotkeys { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, KeybindOverride> keybinds { get; set; }
    }

    public sealed class GameProfile {
        public ProfileOverrides overrides { get; set; } = new();
        // when set, the profile also matches by this executable even if the title differs
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string matchExe { get; set; }
    }

    // the settings a session is started with: global with the game's overrides on top, validated
    public sealed record CaptureProfile {
        public string RecordingMode { get; init; } = "automatic";
        public bool UseReplayBuffer { get; init; }
        public int ReplayBufferDuration { get; init; } = 30;
        public int ReplayBufferSizeMb { get; init; } = 500;
        public string ReplayBufferSizeMode { get; init; } = "manual";
        public string Encoder { get; init; } = "";
        public string RateControl { get; init; } = "";
        public int Resolution { get; init; } = 1080;
        public int FrameRate { get; init; } = 60;
        public int BitRate { get; init; } = 50;
        public int CqLevel { get; init; } = 20;
        public bool CaptureGameAudio { get; init; }
        public bool CaptureHdr { get; init; }
        public string SourceMode { get; init; } = "game";
        public string FocusLossPolicy { get; init; } = "keep";
        public bool CaptureOverlays { get; init; } = true;
        public string BufferBackend { get; init; } = "ram";
        public bool BookmarkSavesClip { get; init; } = true;
        public int AudioTrackCount { get; init; } = 1;
        public IReadOnlyList<ClipHotkey> ClipHotkeys { get; init; } = [];
        public IReadOnlyDictionary<string, KeybindOverride> Keybinds { get; init; } = new Dictionary<string, KeybindOverride>();
    }

    public sealed record ProfileWarning(string Code, string Field, string Detail);

    // Dmax and capacity are what the buffer is created with (§5): the longest clip the shortcuts ask
    // for, bounded by the size, so the promise a shortcut makes is the one the buffer can keep
    public sealed record ResolvedProfile(
        CaptureProfile Profile,
        BufferSizing Buffer,
        IReadOnlyList<ProfileWarning> Warnings,
        bool UsesOverrides) {
        public int ReplayBufferMaxTimeSec => Buffer.MaxTimeSec;
        public int ReplayBufferMaxSizeMb => Buffer.MaxSizeMb;
        // the replays of the session go to the staging folder because clip shortcuts were set when it began.
        // It is decided with the output and a game that comes later cannot change it
        public bool Staging { get; init; }
    }

    public sealed record ResolveContext(
        CapabilityReport Report,
        int MaxScreenResolution,
        bool IsWindows,
        bool ExperimentalWindowCapture,
        // §9.4: false until the reports of both backends are attached
        bool ReplayBackendSelectionEnabled,
        double? ObservedBytesPerSec) {
        // the scene graph that switching sources in place needs (experimental, off unless asked for)
        public bool SceneSwitch { get; init; }
        public bool UnlockTiers { get; init; }
    }

    public static class ProfileResolver {
        public const int MaxClipSeconds = 1800;
        public const int MaxClipShortcuts = 12;

        public static readonly string[] SourceModes = ["game", "window", "monitor"];

        // the fields that cannot change while a session runs (the output is already created)
        public static readonly string[] SessionFields = [
            "encoder", "rateControl", "resolution", "frameRate", "bitRate", "cqLevel", "captureGameAudio",
            "captureHdr", "useReplayBuffer", "replayBufferDuration", "replayBufferSize", "bufferBackend", "sourceMode",
        ];

        public static ResolvedProfile Resolve(CaptureProfile global, IReadOnlyList<ClipHotkey> globalClips, ProfileOverrides o, ResolveContext ctx) {
            o ??= new ProfileOverrides();
            var warnings = new List<ProfileWarning>();
            bool uses = HasAny(o);

            var clips = Normalize(o.clipHotkeys ?? globalClips?.Select(c => c.Clone()).ToList() ?? [], warnings);
            var p = global with {
                RecordingMode = o.recordingMode ?? global.RecordingMode,
                UseReplayBuffer = o.useReplayBuffer ?? global.UseReplayBuffer,
                ReplayBufferDuration = Math.Max(1, o.replayBufferDuration ?? global.ReplayBufferDuration),
                ReplayBufferSizeMb = Math.Max(1, o.replayBufferSize ?? global.ReplayBufferSizeMb),
                ReplayBufferSizeMode = o.replayBufferSizeMode ?? global.ReplayBufferSizeMode,
                Encoder = o.encoder ?? global.Encoder,
                RateControl = o.rateControl ?? global.RateControl,
                Resolution = o.resolution ?? global.Resolution,
                FrameRate = o.frameRate ?? global.FrameRate,
                BitRate = Math.Max(1, o.bitRate ?? global.BitRate),
                CqLevel = Math.Clamp(o.cqLevel ?? global.CqLevel, 1, 51),
                CaptureGameAudio = o.captureGameAudio ?? global.CaptureGameAudio,
                CaptureHdr = o.captureHdr ?? global.CaptureHdr,
                SourceMode = o.sourceMode ?? global.SourceMode,
                FocusLossPolicy = o.focusLossPolicy ?? global.FocusLossPolicy,
                CaptureOverlays = o.captureOverlays ?? global.CaptureOverlays,
                BufferBackend = o.bufferBackend ?? global.BufferBackend,
                BookmarkSavesClip = o.bookmarkSavesClip ?? global.BookmarkSavesClip,
                ClipHotkeys = clips,
                Keybinds = o.keybinds ?? global.Keybinds,
            };

            p = CoerceSource(p, ctx, warnings);
            p = CoerceFocus(p, ctx, warnings);
            p = CoerceBackend(p, ctx, warnings);
            p = CheckCapabilities(p, ctx, warnings);

            // a shortcut can only ask for what a replay buffer holds
            var active = clips.Where(c => !c.disabled && c.keys.Length > 0).ToList();
            int longest = active.Where(c => c.seconds > 0).Select(c => c.seconds).DefaultIfEmpty(0).Max();
            if (!p.UseReplayBuffer && active.Count > 0) {
                warnings.Add(new ProfileWarning("clip_hotkeys_need_replay_buffer", "clipHotkeys", "clip shortcuts only work while the replay buffer is on"));
            }

            double? videoKbps = KnowsRate(p.RateControl) ? p.BitRate * 1000.0 : null;
            double audioKbps = p.AudioTrackCount * 160.0;
            var sizing = BufferCapacity.Plan(
                p.ReplayBufferDuration, p.UseReplayBuffer ? longest : 0, p.ReplayBufferSizeMb,
                p.ReplayBufferSizeMode == "auto", videoKbps, audioKbps, ctx?.ObservedBytesPerSec,
                active.Where(c => c.seconds > 0).Select(c => c.seconds));
            if (p.UseReplayBuffer) {
                foreach (string w in sizing.Warnings) warnings.Add(new ProfileWarning(w, "replayBuffer", null));
            }
            return new ResolvedProfile(p, sizing, warnings, uses) { Staging = p.UseReplayBuffer && active.Count > 0 };
        }

        // CBR, VBR and ABR state a rate; CQP, CRF, lossless and the quality based ones do not
        public static bool KnowsRate(string rateControl) => rateControl is "CBR" or "VBR" or "ABR" or "VBR_LAT" or "HQVBR" or "HQCBR";

        public static bool HasAny(ProfileOverrides o) {
            return o.recordingMode != null || o.useReplayBuffer != null || o.replayBufferDuration != null || o.replayBufferSize != null
                || o.replayBufferSizeMode != null || o.encoder != null || o.rateControl != null || o.resolution != null
                || o.frameRate != null || o.bitRate != null || o.cqLevel != null || o.captureGameAudio != null || o.captureHdr != null
                || o.sourceMode != null || o.focusLossPolicy != null || o.captureOverlays != null || o.bufferBackend != null
                || o.bookmarkSavesClip != null || o.clipHotkeys != null || o.keybinds != null;
        }

        // unique ids, a sane number of seconds, no more than a reasonable number of shortcuts
        public static List<ClipHotkey> Normalize(IEnumerable<ClipHotkey> clips, List<ProfileWarning> warnings = null) {
            var result = new List<ClipHotkey>();
            var ids = new HashSet<string>();
            foreach (var c in clips ?? []) {
                if (c == null) continue;
                var clone = c.Clone();
                clone.seconds = Math.Clamp(clone.seconds, 0, MaxClipSeconds);
                if (string.IsNullOrWhiteSpace(clone.id)) clone.id = "clip-" + (clone.seconds == 0 ? "full" : clone.seconds.ToString());
                string baseId = clone.id;
                for (int n = 2; !ids.Add(clone.id); n++) clone.id = baseId + "-" + n;
                if (string.IsNullOrWhiteSpace(clone.label)) clone.label = clone.seconds == 0 ? "Full" : clone.seconds + " s";
                clone.keys ??= [];
                if (result.Count >= MaxClipShortcuts) {
                    warnings?.Add(new ProfileWarning("too_many_clip_hotkeys", "clipHotkeys", "only the first " + MaxClipShortcuts + " are used"));
                    break;
                }
                result.Add(clone);
            }
            return result;
        }

        private static CaptureProfile CoerceSource(CaptureProfile p, ResolveContext ctx, List<ProfileWarning> warnings) {
            string mode = SourceModes.Contains(p.SourceMode) ? p.SourceMode : "game";
            if (mode != p.SourceMode) warnings.Add(new ProfileWarning("source_mode_unknown", "sourceMode", p.SourceMode));
            string reason = SourceAvailability.UnavailableReason(mode, ctx?.IsWindows ?? true, ctx?.ExperimentalWindowCapture ?? false);
            if (reason != null) {
                warnings.Add(new ProfileWarning("source_mode_unavailable", "sourceMode", mode + ": " + reason));
                mode = "game";
            }
            return p with { SourceMode = mode };
        }

        // going to the monitor when the game loses focus is a source switch inside the output; without the
        // scene graph the capture cannot change source, so the policy stays "keep" and says why
        private static CaptureProfile CoerceFocus(CaptureProfile p, ResolveContext ctx, List<ProfileWarning> warnings) {
            if (p.FocusLossPolicy == "monitor" && !(ctx?.SceneSwitch ?? false)) {
                warnings.Add(new ProfileWarning("focus_policy_unavailable", "focusLossPolicy", "needs the scene graph (experimental sceneSwitch), keeping the capture on the game"));
                return p with { FocusLossPolicy = "keep" };
            }
            return p with { FocusLossPolicy = p.FocusLossPolicy == "monitor" ? "monitor" : "keep" };
        }

        private static CaptureProfile CoerceBackend(CaptureProfile p, ResolveContext ctx, List<ProfileWarning> warnings) {
            string backend = p.BufferBackend ?? "ram";
            if (backend != "ram" && !(ctx?.ReplayBackendSelectionEnabled ?? false)) {
                warnings.Add(new ProfileWarning("backend_gate_closed", "bufferBackend", "the disk backend has no approved measurement, using ram"));
                backend = "ram";
            }
            return p with { BufferBackend = backend == "disk" ? "disk" : "ram" };
        }

        // a value that is known to fail is not started with silently, and one that is only unproven
        // is kept and labelled: the profile of a user who runs 144 fps today keeps running it
        private static CaptureProfile CheckCapabilities(CaptureProfile p, ResolveContext ctx, List<ProfileWarning> warnings) {
            if (ctx?.Report == null) return p;
            string path = p.UseReplayBuffer ? "replay_buffer" : "session_file";
            var exposure = CapabilityGate.Evaluate(ctx.Report, p.Encoder, path, p.Resolution, p.FrameRate, p.CaptureHdr, ctx.MaxScreenResolution, ctx.UnlockTiers);
            switch (exposure.State) {
                case ExposureState.Verified:
                    break;
                case ExposureState.Unverified:
                case ExposureState.NeedsProbe:
                    warnings.Add(new ProfileWarning("capture_not_verified", "capture", exposure.Reason));
                    break;
                case ExposureState.Blocked when exposure.Reason is "probe_failed" or "unsupported": {
                        var plan = FallbackPlanner.Plan(ctx.Report, path, p.Encoder, p.Resolution, p.FrameRate, EncoderCatalog.All.Select(e => e.Label).ToArray(), ctx.MaxScreenResolution);
                        var step = plan.FirstOrDefault();
                        if (step != null) {
                            warnings.Add(new ProfileWarning("fallback_applied", "capture", $"{p.Encoder} {p.Resolution}p{p.FrameRate} -> {step.Encoder} {step.Resolution}p{step.Fps} ({step.Reason})"));
                            return p with { Encoder = step.Encoder, Resolution = step.Resolution, FrameRate = step.Fps };
                        }
                        warnings.Add(new ProfileWarning("capture_known_to_fail", "capture", exposure.Reason));
                        break;
                    }
                case ExposureState.Blocked:
                    warnings.Add(new ProfileWarning("capture_not_available", "capture", exposure.Reason));
                    break;
            }
            return p;
        }
    }

    public static class SourceAvailability {
        // null means the source mode can be chosen. window_capture and the Linux monitor sources have
        // not been run against libobs 32.0.2 here, so they stay behind an explicit experimental flag
        public static string UnavailableReason(string mode, bool isWindows, bool experimentalWindowCapture) {
            switch (mode) {
                case "game":
                    return null;
                case "monitor":
                    return isWindows ? null : "monitor capture on Linux is not verified (the source id is not confirmed)";
                case "window":
                    if (!isWindows) return "window capture on Linux is the same source as game capture";
                    return experimentalWindowCapture ? null : "window capture is not verified yet (experimental)";
                default:
                    return "unknown mode";
            }
        }

        public static IReadOnlyList<string> Selectable(bool isWindows, bool experimentalWindowCapture) =>
            ProfileResolver.SourceModes.Where(m => UnavailableReason(m, isWindows, experimentalWindowCapture) == null).ToList();
    }
}