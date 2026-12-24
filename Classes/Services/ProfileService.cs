using RePlays.Capture;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using static RePlays.Identity.Texts;
using static RePlays.Utils.Functions;

namespace RePlays.Services {
    // the profile of the game on screen: global settings with the overrides of the game, resolved once at
    // the start of a session into a snapshot the session keeps for its whole life
    public static class ProfileService {
        private static readonly ProfileSessionState<CaptureSettings> session = new();

        // the settings the recorder reads: the session's snapshot while there is one, the global ones otherwise
        public static CaptureSettings Current => session.Settings ?? SettingsService.Settings.captureSettings;

        public static ResolvedProfile CurrentResolved => session.Profile;

        public static string CurrentGame => session.Game;

        public static bool HasExperimental(string feature) => SettingsService.Settings.captureSettings.experimental?.Contains(feature) == true;

        public static bool IsWindows =>
#if WINDOWS
            true;
#else
            false;
#endif

        public static CaptureProfile FromSettings(CaptureSettings s) {
            int tracks = Math.Min(6, s.outputDevices.Count + s.inputDevices.Count + s.audioApplications.Count);
            return new CaptureProfile {
                RecordingMode = s.recordingMode,
                UseReplayBuffer = s.useReplayBuffer,
                ReplayBufferDuration = (int)s.replayBufferDuration,
                ReplayBufferSizeMb = (int)s.replayBufferSize,
                ReplayBufferSizeMode = s.replayBufferSizeMode,
                Encoder = s.encoder,
                RateControl = s.rateControl,
                Resolution = s.resolution,
                FrameRate = s.frameRate,
                BitRate = s.bitRate,
                CqLevel = s.cqLevel,
                CaptureGameAudio = s.captureGameAudio,
                CaptureHdr = s.captureHdr,
                SourceMode = s.sourceMode,
                FocusLossPolicy = s.focusLossPolicy,
                CaptureOverlays = s.captureOverlays,
                BufferBackend = s.bufferBackend,
                BookmarkSavesClip = s.bookmarkSavesClip,
                AudioTrackCount = Math.Max(1, tracks),
            };
        }

        // a copy of the global settings with the resolved profile written over it
        public static CaptureSettings ToSettings(CaptureSettings global, ResolvedProfile resolved) {
            var copy = JsonSerializer.Deserialize<CaptureSettings>(JsonSerializer.Serialize(global));
            var p = resolved.Profile;
            copy.recordingMode = p.RecordingMode;
            copy.useReplayBuffer = p.UseReplayBuffer;
            copy.replayBufferDuration = (uint)Math.Max(1, resolved.ReplayBufferMaxTimeSec);
            copy.replayBufferSize = (uint)Math.Max(1, resolved.ReplayBufferMaxSizeMb);
            copy.encoder = p.Encoder;
            copy.rateControl = p.RateControl;
            copy.resolution = p.Resolution;
            copy.frameRate = p.FrameRate;
            copy.bitRate = p.BitRate;
            copy.cqLevel = p.CqLevel;
            copy.captureGameAudio = p.CaptureGameAudio;
            copy.captureHdr = p.CaptureHdr;
            copy.sourceMode = p.SourceMode;
            copy.focusLossPolicy = p.FocusLossPolicy;
            copy.captureOverlays = p.CaptureOverlays;
            copy.bufferBackend = p.BufferBackend;
            copy.bookmarkSavesClip = p.BookmarkSavesClip;
            return copy;
        }

        public static ProfileOverrides OverridesFor(string game) {
            if (game != null && SettingsService.Settings.gameProfiles.TryGetValue(game, out var gp)) return gp?.overrides;
            return null;
        }

        public static ResolveContext Context(double? observedBytesPerSec = null) {
            return new ResolveContext(
                CapabilityStore.Report,
                SettingsService.Settings.captureSettings.maxScreenResolution,
                IsWindows,
                HasExperimental("windowCapture"),
                ReplayBackendGate.SelectionEnabled,
                observedBytesPerSec) { SceneSwitch = HasExperimental("sceneSwitch"), UnlockTiers = HasExperimental("unlockTiers") };
        }

        // no state: the profile that the game would start with now (the settings page uses it for the
        // capacity of the buffer and the warnings)
        public static ResolvedProfile Resolve(string game, double? observedBytesPerSec = null) {
            var settings = SettingsService.Settings;
            return ProfileResolver.Resolve(FromSettings(settings.captureSettings), settings.clipHotkeys, OverridesFor(game), Context(observedBytesPerSec));
        }

        // a session starts: its profile is fixed from here to its end
        public static CaptureSettings BeginSession(string game, double? observedBytesPerSec = null, string forceSourceMode = null) {
            var resolved = Resolve(game, observedBytesPerSec);
            // the desktop capture while no game runs is the monitor, whatever the global profile says
            if (forceSourceMode != null) resolved = resolved with { Profile = resolved.Profile with { SourceMode = forceSourceMode } };
            var settings = ToSettings(SettingsService.Settings.captureSettings, resolved);
            session.Begin(game, resolved, settings);
            foreach (var w in resolved.Warnings) {
                Logger.WriteLine($"[profile] {game}: {w.Code} ({w.Field}) {w.Detail}");
            }
            if (resolved.UsesOverrides) Logger.WriteLine($"[profile] {game}: profile of the game applied");
            return settings;
        }

        // the game changed in the middle of a session: only what is live is read again (shortcuts), and only
        // as far as the buffer the session was started with can keep what they promise; everything that the
        // open output was made with stays as the session had it
        public static ResolvedProfile Rebase(string game) {
            var resolved = Resolve(game);
            var before = session.Profile?.Profile;
            if (!session.Rebase(game, resolved, out var applied)) return resolved;
            var after = resolved.Profile;
            if (before.Encoder != after.Encoder || before.Resolution != after.Resolution || before.FrameRate != after.FrameRate
                || before.BitRate != after.BitRate || before.UseReplayBuffer != after.UseReplayBuffer || before.CaptureGameAudio != after.CaptureGameAudio) {
                Logger.WriteLine($"[profile] {game}: the profile of this game asks for another capture setup, it takes effect on the next recording");
            }
            var held = applied.Warnings.Where(w => w.Code.StartsWith("clip_session_") || w.Code == "clip_exceeds_session_buffer").ToList();
            foreach (var w in held) Logger.WriteLine($"[profile] {game}: {w.Code} ({w.Field}) {w.Detail}");
            if (held.Count > 0) {
                string why = held[0].Code switch {
                    "clip_session_without_buffer" => T("This recording has no replay buffer, they work from the next one."),
                    "clip_session_without_staging" => T("This recording started without clip shortcuts, they work from the next one."),
                    _ => T("They are longer than the buffer of this recording, they work from the next one."),
                };
                Notify.Toast(T("Clip shortcuts of {0} that are off in this recording: {1}. {2}", game, held.Count, why), T("Capture"));
            }
            return applied;
        }

        public static void EndSession() => session.End();
    }

    // capabilities.json: what was measured on this machine. It is separate from userSettings.json
    // (a cache of the hardware is not a preference) and is discarded when the machine state changes
    public static class CapabilityStore {
        private static readonly object sync = new();
        private static CapabilityReport report;

        private static string FilePath => Path.Join(GetCfgFolder(), "capabilities.json");

        public static CapabilityReport Report {
            get {
                lock (sync) {
                    report ??= Load();
                    return report;
                }
            }
        }

        public static string Fingerprint() {
            string gpu = "";
            string driver = "";
#if WINDOWS
            try {
                using var searcher = new System.Management.ManagementObjectSearcher("SELECT Name, DriverVersion FROM Win32_VideoController");
                var parts = new List<string>();
                var drivers = new List<string>();
                foreach (System.Management.ManagementObject o in searcher.Get()) {
                    parts.Add(o["Name"]?.ToString() ?? "?");
                    drivers.Add(o["DriverVersion"]?.ToString() ?? "?");
                }
                gpu = string.Join(",", parts);
                driver = string.Join(",", drivers);
            }
            catch (Exception e) {
                Logger.WriteLine("Could not read the video controllers for the capability fingerprint: " + e.Message);
            }
#else
            // the driver version on Linux is not read: a driver change does not invalidate the report there
            gpu = SettingsService.Settings.generalSettings.device.gpuManufacturer ?? "";
#endif
            return string.Join("|", Environment.OSVersion.Platform, gpu, driver, "obs32.0.2", Updater.currentVersion, SettingsService.Settings.captureSettings.maxScreenResolution);
        }

        private static CapabilityReport Load() {
            string fingerprint = Fingerprint();
            try {
                if (File.Exists(FilePath)) {
                    var loaded = JsonSerializer.Deserialize<CapabilityReport>(File.ReadAllText(FilePath));
                    if (loaded != null) {
                        var current = loaded.ForFingerprint(fingerprint);
                        if (!ReferenceEquals(current, loaded)) Logger.WriteLine("[capabilities] the hardware or the versions changed, every capability is unknown again");
                        return current;
                    }
                }
            }
            catch (Exception e) {
                // a report that cannot be read is rebuilt: everything above the baseline goes back to unknown
                Logger.WriteLine("[capabilities] could not read capabilities.json: " + e.Message);
            }
            return CapabilityReport.Empty(fingerprint);
        }

        public static void Save() {
            lock (sync) {
                if (report == null) return;
                File.WriteAllText(FilePath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            }
        }

        public static void Record(CapabilityEntry entry) {
            lock (sync) {
                report ??= Load();
                report.Record(entry);
            }
            Save();
        }
    }
}