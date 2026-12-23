using RePlays.Capture;
using RePlays.Utils;
using System.Linq;
using System.Text.Json;

namespace RePlays.Services {
    // what the settings page is told about this machine and this scope (the global profile or a game's):
    // which options can be selected, which are only unproven and which are not available, why, the capacity
    // of the buffer and the conflicts of the shortcuts. The page offers nothing that is not in here
    public static class CapabilityApi {
        private static readonly int[] Resolutions = [480, 720, 1080, 1440, 2160];
        private static readonly int[] FrameRates = [15, 30, 60, 120, 144];

        public static string Build(string game) {
            var settings = SettingsService.Settings;
            var resolved = ProfileService.Resolve(game);
            var p = resolved.Profile;
            string path = p.UseReplayBuffer ? "replay_buffer" : "session_file";
            var report = CapabilityStore.Report;
            int maxScreen = settings.captureSettings.maxScreenResolution;
            bool windows = ProfileService.IsWindows;
            // the user chose to be shown the tiers that no probe has verified (experimental "unlockTiers")
            bool unlock = ProfileService.HasExperimental("unlockTiers");

            object Option(int value, Exposure e) => new { value, state = e.State.ToString(), reason = e.Reason, selectable = e.Selectable };

            var payload = new {
                game,
                platform = windows ? "windows" : "linux",
                hook = new { running = KeybindService.HookRunning, error = KeybindService.HookError },
                sourceModes = ProfileResolver.SourceModes.Select(m => {
                    string reason = SourceAvailability.UnavailableReason(m, windows, ProfileService.HasExperimental("windowCapture"));
                    return new { mode = m, selectable = reason == null, reason };
                }),
                resolutions = Resolutions.Select(r => Option(r, CapabilityGate.Evaluate(report, p.Encoder, path, r, p.FrameRate, false, maxScreen, unlock))),
                frameRates = FrameRates.Select(f => Option(f, CapabilityGate.Evaluate(report, p.Encoder, path, p.Resolution, f, false, maxScreen, unlock))),
                presets = Presets.Visible(report, p.Encoder, path, maxScreen, unlock).Select(v => new {
                    id = v.Preset.Id,
                    resolution = v.Preset.Resolution,
                    fps = v.Preset.Fps,
                    bitRate = v.Preset.BitRateMbps,
                    state = v.Exposure.State.ToString(),
                    selectable = v.Exposure.Selectable,
                }),
                encoders = settings.captureSettings.encodersCache.Select(label => new {
                    label,
                    codec = EncoderCatalog.CodecOf(label),
                    rateControls = EncoderCatalog.RateControlsFor(label),
                }),
                buffer = new {
                    maxTimeSec = resolved.ReplayBufferMaxTimeSec,
                    maxSizeMb = resolved.ReplayBufferMaxSizeMb,
                    capacitySec = resolved.Buffer.CapacitySec,
                    uncertain = resolved.Buffer.Uncertain,
                    promisesLongestClip = resolved.Buffer.PromisesLongestClip,
                    warnings = resolved.Buffer.Warnings,
                },
                warnings = resolved.Warnings.Select(w => new { code = w.Code, field = w.Field, detail = w.Detail }),
                conflicts = HotkeyRegistry.Conflicts(settings).Select(c => new {
                    kind = c.Kind.ToString(),
                    severity = c.Severity.ToString(),
                    actionId = c.ActionId,
                    otherActionId = c.OtherActionId,
                    chord = c.Chord,
                    note = c.Note,
                }),
                fixedActions = HotkeyRegistry.ActiveFixedIds(),
                // what the library can do on this machine: the interface shows only what is confirmed here (a drop of files
                // only when the host has a verified way to receive their paths)
                library = RePlays.Library.ImportCapabilities.Describe(NativeImportPicker.Available, Functions.LibraryWatchFunctional, NativeImportPicker.FolderAvailable),
                features = new {
                    clipHotkeys = true,
                    screenshot = ScreenshotService.Enabled,
                    sceneSwitch = SourceSwitchService.SceneGraphEnabled,
                    idleDesktop = ProfileService.HasExperimental("idleDesktop"),
                    windowCapture = ProfileService.HasExperimental("windowCapture"),
                    // the choice of backend is closed until both have an approved measurement (ReplayBackendGate)
                    backendSelection = ReplayBackendGate.SelectionEnabled,
                    // a track for each application the user picks: never on Linux, whose libobs sources have no such capture
                    appAudio = AudioApplicationService.Enabled,
                    hdr = CapabilityGate.HdrPipelineImplemented,
                },
            };
            var message = new WebMessage { message = "Capabilities", data = JsonSerializer.Serialize(payload) };
            return JsonSerializer.Serialize(message);
        }
    }
}