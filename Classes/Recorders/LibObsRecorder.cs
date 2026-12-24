using LibObs;
using RePlays.Capture;
using RePlays.Highlights;
using RePlays.Integrations;
using RePlays.Services;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static LibObs.Obs;
using static RePlays.Identity.Texts;
using static RePlays.Utils.Functions;
using Rect = RePlays.Services.WindowService.Rect;

namespace RePlays.Recorders {
    public class LibObsRecorder : BaseRecorder {
        public bool Connected { get; private set; }
        public bool DisplayCapture;
        public bool isStopping;

        static IntPtr windowHandle = IntPtr.Zero;
        static IntPtr output = IntPtr.Zero;
        static Rect windowSize;

        // while a session runs this is the snapshot its profile resolved to (the global settings with the
        // game's overrides), so a change made in the settings never reaches an output that is open.
        // Outside a session it is the global settings
        private static CaptureSettings captureSettings => ProfileService.Current;
        // what the caches of the hardware (encoders, rate controls, formats, devices) are written to,
        // which is never a session's snapshot
        private static CaptureSettings globalSettings => SettingsService.Settings.captureSettings;
        Dictionary<string, IntPtr> audioSources = new(), videoSources = new();
        Dictionary<string, IntPtr> audioEncoders = new(), videoEncoders = new();
        // what each audio track of this recording holds, written to its metadata when it ends. Null when the tracks were not
        // made from the plan
        List<AudioTrackInfo> trackMap;

        private readonly Dictionary<string, string> videoEncoderIds = new() {
#if WINDOWS
            {"Software (x264)", "obs_x264"},
            {"Hardware (NVENC AV1)", "jim_av1_nvenc"},
            {"Hardware (NVENC HEVC)", "jim_hevc_nvenc"},
            {"Hardware (NVENC)", "jim_nvenc"},
            {"Hardware (QSV)", "obs_qsv11"},
            {"Hardware (AMF)", "amd_amf_h264"},
            {"Hardware (AMD AVC)", "h264_texture_amf"},
            {"Hardware (AMD HEVC)", "h265_texture_amf"},
            {"Hardware (AMD AV1)", "av1_texture_amf"}
#else
            {"Software (x264)", "obs_x264"},
            {"Hardware (FFMPEG VAAPI H.264)", "ffmpeg_vaapi"},
            {"Hardware (GSTREAMER VAAPI H.264)", "obs-va-vah264enc"},
            {"Hardware (FFMPEG VAAPI HEVC)", "hevc_ffmpeg_vaapi"},
#endif
        };

        private readonly Dictionary<string, string> rate_controls = new() {
            {"VBR", "VBR"},
            {"VBR_LAT", "VBR_LAT"},
            {"QVBR", "QVBR"},
            {"HQVBR", "HQVBR"},
            {"HQCBR", "HQCBR"},
            {"CBR", "CBR"},
            {"CQP", "CQP"},
            {"Lossless", "Lossless"},
            {"ABR", "ABR"},
            {"CRF", "CRF"},
        };

        private Dictionary<string, List<string>> videoEncoderLink = new() {
            { "Software (x264)", new List<string> { "VBR", "CBR", "CRF" } },
            { "Hardware (NVENC)", new List<string> { "VBR", "CBR", "CQP", "Lossless" } },
            { "Hardware (QSV)", new List<string> { "VBR", "CBR" } },
            { "Hardware (AMF)", new List<string> { "VBR", "CBR", "ABR", "CRF" } },
            { "Hardware (AMD AVC)", new List<string> { "VBR", "VBR_LAT", "QVBR", "HQVBR", "HQCBR", "CBR", "CQP" } },
            { "Hardware (AMD HEVC)", new List<string> { "VBR", "VBR_LAT", "QVBR", "HQVBR", "HQCBR", "CBR", "CQP" } },
            { "Hardware (AMD AV1)", new List<string> { "VBR", "VBR_LAT", "QVBR", "HQVBR", "HQCBR", "CBR", "CQP" } },
        };


        private readonly FileFormat file_format_default = new FileFormat("fragmented_mp4", "Fragmented MP4 (.mp4)", false);
        private List<FileFormat> file_formats = new() {
            new FileFormat("fragmented_mp4", "Fragmented MP4 (.mp4)", false),
            new FileFormat("fragmented_mov", "Fragmented MOV (.mov)", false),
            new FileFormat("flv", "Flash Video (.flv)", false),
            new FileFormat("mkv", "Matroska Video (.mkv)", true),
            new FileFormat("mpegts", "MPEG-TS (.ts)", false),
            new FileFormat("mp4", "MP4 (.mp4)", true),
            new FileFormat("mov", "QuickTime (.mov)", true)
        };

#if WINDOWS
        const string audioOutSourceId = "wasapi_output_capture";
        const string audioInSourceId = "wasapi_input_capture";
        const string audioProcessSourceId = "wasapi_process_output_capture";
        const string audioEncoderId = "ffmpeg_aac";
        const string videoSourceId = "game_capture";
#else
        const string audioOutSourceId = "pulse_output_capture";
        const string audioInSourceId = "pulse_input_capture";
        const string audioEncoderId = "ffmpeg_aac";
        const string videoSourceId = "xcomposite_input";
#endif

        static bool signalOutputStop = false;
        static bool signalGCHookSuccess = false;
        static int signalGCHookAttempt = 0;

        static signal_callback_t outputStopCb;

        // the replay buffer of the current recording, as it was when the output was created (the
        // settings can change while recording)
        public bool ReplayBufferActive { get; private set; }
        public int ReplayBufferDurationSec { get; private set; }
        public int ReplayBufferSizeMb { get; private set; }
        // how long the buffer can really hold: the duration, or less when the size runs out first
        public double ReplayBufferCapacitySec { get; private set; }
        // the replay buffer saves into the staging folder (clip shortcuts are active)
        public bool ReplayStaging { get; private set; }
        public const string StagingFolder = ".staging";

        // the scene the video is composed in when sources can be switched inside an open output
        // (experimental: captureSettings.experimental "sceneSwitch"). Null is the plain path, a source
        // straight in channel 0 and the canvas of the window
        IntPtr scene = IntPtr.Zero;
        readonly Dictionary<string, IntPtr> sceneItems = new();
        static uint canvasWidth, canvasHeight, liveOutputWidth, liveOutputHeight;
        public bool SceneGraphActive => scene != IntPtr.Zero;

        // what the saves of this session measured, so the capacity of a quality-based rate (CQP, CRF) is
        // no longer a guess after the first one
        static double? observedBytesPerSec;

        // called with every verified save
        public void ObserveSave(long bytes, double durationSec) {
            if (durationSec < 5 || bytes <= 0) return;
            double rate = bytes / durationSec;
            observedBytesPerSec = observedBytesPerSec == null ? rate : observedBytesPerSec * 0.7 + rate * 0.3;
            var resolved = ProfileService.CurrentResolved;
            if (resolved == null || !ReplayBufferActive) return;
            var p = resolved.Profile;
            double? kbps = ProfileResolver.KnowsRate(p.RateControl) ? p.BitRate * 1000.0 : null;
            var estimate = BufferCapacity.Estimate(new BufferCapacityInput(ReplayBufferDurationSec, ReplayBufferSizeMb, kbps, p.AudioTrackCount * 160.0, observedBytesPerSec));
            ReplayBufferCapacitySec = estimate.CapacitySec;
        }

        // only one save of the replay buffer runs at a time, whoever asks for it (the manual
        // hotkey or the auto highlights)
        static readonly SemaphoreSlim saveGate = new(1, 1);
        static DateTime lastSaveRequest = DateTime.MinValue;
        static TaskCompletionSource<bool> replaySavedSignal;
        // libobs emits "saved" once the file of a replay buffer save has been written
        static readonly signal_callback_t replaySavedCb = (data, cd) => {
            replaySavedSignal?.TrySetResult(true);
        };

        [DllImport("libX11", EntryPoint = "XOpenDisplay")]
        public static extern IntPtr XOpenDisplay(IntPtr display);

        public override void Start() {
            if (Connected) return;

            // STARTUP
#if !WINDOWS
            string libobsPath = Path.Combine(Directory.GetCurrentDirectory(), "libobs.so");
            if (!File.Exists(libobsPath)) {
                throw new Exception("error: Missing libobs.so");
            }
            NativeLibrary.Load(libobsPath);
#endif
            if (obs_initialized()) {
                throw new Exception("error: obs already initialized");
            }

#if !WINDOWS
            obs_set_nix_platform(obs_nix_platform_type.OBS_NIX_PLATFORM_X11_EGL);
            obs_set_nix_platform_display(XOpenDisplay(IntPtr.Zero));
            base_set_log_handler(null, IntPtr.Zero);
#else
            // Warning: if you try to access methods/vars/etc. that are not static within the log handler,
            // it will cause a System.ExecutionEngineException, something to do with illegal memory
            //
            // Warning: This also does crashes on linux at a certain point. See https://github.com/dotnet/runtime/issues/48796
            base_set_log_handler(new log_handler_t((lvl, msg, args, p) => {
                try {
                    string formattedMsg = MarshalUtils.GetLogMessage(msg, args);
                    Logger.WriteLine(((LogErrorLevel)lvl) + ": " + formattedMsg);

                    // a very crude way to see if game_capture source has successfully hooked/capture application....
                    // does game_capture source provide any signals that we can alternatively use?
                    if (formattedMsg == "[game-capture: 'gameplay'] Starting capture") {
                        if (signalGCHookSuccess && RecordingService.IsRecording) {
                            // everytime the "Starting capture" signal occurs, there could be a possibility that the game window has resized
                            // check to see if windowSize is different from currentSize, if so, restart recording with correct output resolution
                            Rect currentSize = WindowService.GetWindowSize(windowHandle);
                            if ((currentSize.GetWidth() > 1 && currentSize.GetHeight() > 1) && // fullscreen tabbing check
                                ((IsValidAspectRatio(currentSize.GetWidth(), currentSize.GetHeight())) ||
                                    DetectionService.UserWhitelisted) && // if it is (assumed) valid game aspect ratio or user whitelisted for recording
                                (currentSize.GetWidth() != windowSize.GetWidth() || currentSize.GetHeight() != windowSize.GetHeight())) {
                                RestartRecording();
                            }
                            else {
                                Logger.WriteLine("Fullscreen game coming into focus? Ignoring attempt to restart recording.");
                            }
                        }
                        Logger.WriteLine("Successful game capture hook!");
                        signalGCHookSuccess = true;
                    }
                    // handle resolution changes on D3D
                    else if (formattedMsg.StartsWith("[game-capture: 'gameplay'] DXGI_SWAP_CHAIN_DESC:")) {
                        string[] lines = formattedMsg.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                        int width = 0, height = 0;
                        foreach (var line in lines) {
                            if (line.Trim().StartsWith("BufferDesc.Width:")) {
                                int.TryParse(line.Split(':')[1].Trim(), out width);
                            }
                            else if (line.Trim().StartsWith("BufferDesc.Height:")) {
                                int.TryParse(line.Split(':')[1].Trim(), out height);
                            }
                        }

                        if (width > 1 && height > 1) {
                            Rect currentSize = new Rect(0, 0, width, height);
                            if ((IsValidAspectRatio(currentSize.GetWidth(), currentSize.GetHeight())) ||
                                DetectionService.UserWhitelisted) { // if it is (assumed) valid game aspect ratio or user whitelisted for recording
                                if (currentSize.GetWidth() != windowSize.GetWidth() || currentSize.GetHeight() != windowSize.GetHeight()) {
                                    Logger.WriteLine($"Detected resolution change to {width}x{height}. Queueing recording restart...");
                                    RecordingService.RestartPending = true;
                                }
                                else RecordingService.RestartPending = false;
                            }
                        }
                    }
                    else if (formattedMsg == "[game-capture: 'gameplay'] capture stopped") {
                        signalGCHookSuccess = false;
                    }
                    else if (formattedMsg.StartsWith("[game-capture: 'gameplay'] attempting to hook")) {
                        Logger.WriteLine($"Waiting for successful graphics hook for... retry attempt #{signalGCHookAttempt}");
                        signalGCHookAttempt++;
                    }
                    else if (formattedMsg.Contains("No space left on device")) {
                        WebMessage.DisplayModal(T("No space left on drive {0}:. Free up some space by deleting files you do not need.", SettingsService.Settings.storageSettings.videoSaveDir[..1]), T("Unable to save video"), "warning");
                        RecordingService.StopRecording();
                    }
                }
                catch (Exception e) {
                    // something went wrong, most likely an issue with our sprintf implementation?
                    Logger.WriteLine(e.ToString());
                    Logger.WriteLine(e.StackTrace);
                }
            }), IntPtr.Zero);
#endif

            Logger.WriteLine("libobs version: " + obs_get_version_string());
            if (!obs_startup("en-US", null, IntPtr.Zero)) {
                throw new Exception("error on libobs startup");
            }
            // full paths: libobs resolves relative ones against the working directory, which is
            // only the app folder when RePlays is started through one of its shortcuts
            var appDir = AppContext.BaseDirectory.Replace(Path.DirectorySeparatorChar, '/').TrimEnd('/');
            obs_add_data_path(appDir + "/data/libobs/");
            obs_add_module_path(appDir + "/obs-plugins/64bit/", appDir + "/data/obs-plugins/%module%/");

            ResetAudio();
            ResetVideo();

            // some of these modules can prevent program startup in different environments for some odd reason
            // because this modules have callbacks to the obs frontend which we are not using because we are headless
            // best case is we should make changes to the libobs build script to exclude these modules
            // but for now this is fine...
            var blockedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
                "frontend-tools",
                "decklink-output-ui",
                "decklink-captions",
                "obs-websocket",
            };

            obs_find_modules((IntPtr param, ref obs_module_info info) => {
                string binPath = Marshal.PtrToStringAnsi(info.bin_path);
                string dataPath = Marshal.PtrToStringAnsi(info.data_path);
                string moduleName = Path.GetFileNameWithoutExtension(binPath);

                if (blockedModules.Contains(moduleName))
                    return;

                if (obs_open_module(out IntPtr module, binPath, dataPath) == 0)
                    obs_init_module(module);
            }, IntPtr.Zero);

            //obs_load_all_modules();
            obs_log_loaded_modules();
            obs_post_load_modules();

            // Warning: if you try to access methods/vars/etc. that are not static within the log handler,
            // it will cause a System.ExecutionEngineException, something to do with illegal memory
            outputStopCb = new signal_callback_t((data, cd) => {
                signalOutputStop = true;
            });

            Connected = true;
            Logger.WriteLine("Successfully started LibObs!");

            // post libobs initialization
            GetAvailableEncoders();
            GetAvailableRateControls();
            HasNvidiaAudioSDK();
            GetAvailableFileFormats();

        }

        const int RetryInterval = 2000; // 2 seconds
        const int MaxRetryAttempts = 20; // 20 retries
        public override async Task<bool> StartRecording() {
            if (output != IntPtr.Zero) return false;

            // whatever the attempt opened (the profile of the session, the shortcuts of the game, sources,
            // encoders, the output) is released when it does not end started, so the next attempt resolves
            // the profile again from the settings it finds then
            return await StartAttempt.RunAsync(
                StartRecordingCore,
                ReleaseAll,
                e => Logger.WriteLine("LibObs could not start the recording: " + e));
        }

        private async Task<bool> StartRecordingCore() {
            signalOutputStop = false;
            var session = RecordingService.GetCurrentSession();

            // the profile of this game is resolved once, here, and the session keeps it (the encoder, the
            // resolution, the buffer) until it ends. What can change while it runs is the shortcuts
            ProfileService.BeginSession(session.GameTitle, observedBytesPerSec, session.IsIdle ? "monitor" : null);
            HotkeyRegistry.Reload();

            windowHandle = session.WindowHandle;
#if WINDOWS
            var recordWindow = windowHandle == IntPtr.Zero ? "" : ObsWindow.Encode(WindowService.GetWindowTitle(windowHandle), WindowService.GetClassName(windowHandle), Path.GetFileName(session.Exe));
#else
            var recordWindow = windowHandle + "\r\n" + WindowService.GetWindowTitle(windowHandle) + "\r\n" + WindowService.GetClassName(windowHandle);
#endif
            // the desktop has no window whose size to wait for: the canvas is the screen
            if (windowHandle == IntPtr.Zero) ResetVideo();
            else await GetValidWindowSize();

            Logger.WriteLine($"Preparing to create libobs output [{bnum_allocs()}]...");

            audioEncoders.TryAdd("combined", obs_audio_encoder_create(audioEncoderId, "combined", IntPtr.Zero, 0, IntPtr.Zero));
            obs_encoder_set_audio(audioEncoders["combined"], obs_get_audio());
            trackMap = null;
            if (ProfileService.HasExperimental("audioTrackPlan")) SetupPlannedAudio(session.GameTitle, recordWindow, session.IsIdle);
            else
#if WINDOWS
            if (captureSettings.captureGameAudio && !session.IsIdle) CreateAudioApplicationSource(new AudioApplication(session.GameTitle, recordWindow));
            else SetupAudioSources();
#else
            {
                if (captureSettings.captureGameAudio && !session.IsIdle) Logger.WriteLine("Game-only audio capture is unavailable on Linux; using configured audio devices.");
                SetupAudioSources();
            }
#endif
            if (!await SetupVideoSources(recordWindow, session.Pid, session.ForceDisplayCapture)) return false;
            SetupOutput(session.VideoSavePath);
            if (CaptureCapabilityNote(out string note)) Logger.WriteLine(note);

            if (!await CheckIfReady()) return false;

            // preparations complete, launch the rocket
            Logger.WriteLine($"LibObs output is starting [{bnum_allocs()}]...");
            bool outputStartSuccess = obs_output_start(output);
            if (outputStartSuccess != true) {
                string error = obs_output_get_last_error(output).Trim();
                Logger.WriteLine("LibObs output recording error: '" + error + "'");
                if (error.Length <= 0) {
                    WebMessage.DisplayModal(T("An unexpected error occurred. Details were written to the logs."), T("Recording Error"), "warning");
                }
                else {
                    // the text of libobs goes in json made by hand, which a quote or a line break would end
                    string clean = string.Concat(error.Select(c => char.IsControl(c) ? ' ' : c == '"' ? '\'' : c == '\\' ? '/' : c));
                    WebMessage.DisplayModal(T("The recording could not start: {0}", clean), T("Recording Error"), "warning");
                }
                ReleaseAll();
                return false;
            }

            Logger.WriteLine($"LibObs started recording [{session.Pid}] [{session.GameTitle}] [{recordWindow}]");

            IntegrationService.Start(session.GameTitle);
            return true;
        }

        // what the session was started with, for the log: nothing in it is a claim about hardware, it only says
        // which tier the settings asked for and whether anything has proved it
        static bool CaptureCapabilityNote(out string note) {
            var p = ProfileService.CurrentResolved?.Profile;
            note = null;
            if (p == null) return false;
            var exposure = CapabilityGate.Evaluate(CapabilityStore.Report, p.Encoder, p.UseReplayBuffer ? "replay_buffer" : "session_file", p.Resolution, p.FrameRate, p.CaptureHdr, SettingsService.Settings.captureSettings.maxScreenResolution);
            note = $"[capture] {p.Encoder} {p.Resolution}p{p.FrameRate}, source {p.SourceMode}, {exposure.State}{(exposure.Reason != null ? " (" + exposure.Reason + ")" : "")}";
            return true;
        }

        private async Task<bool> CheckIfReady() {
            int retryAttempt = 0;
            bool canStartCapture = obs_output_can_begin_data_capture(output, 0);
            if (!canStartCapture) {
                while (!obs_output_initialize_encoders(output, 0) && retryAttempt < MaxRetryAttempts) {
                    Logger.WriteLine($"Waiting for encoders to finish initializing... retry attempt #{retryAttempt}");
                    await Task.Delay(RetryInterval);
                    retryAttempt++;
                }
                if (retryAttempt >= MaxRetryAttempts) {
                    Logger.WriteLine("Unable to get encoders to initialize");
                    ReleaseAll();
                    return false;
                }
            }
            retryAttempt = 0;

            // another null check just incase
            if (output == IntPtr.Zero) {
                Logger.WriteLine("LibObs output returned null, something really went wrong (this isn't suppose to happen)...");
                WebMessage.DisplayModal(T("An unexpected error occurred. Details were written to the logs."), T("Recording Error"), "warning");
                ReleaseAll();
                return false;
            }

            return true;
        }

        private void SetupOutput(string outputPath) {

            // SETUP NEW OUTPUT
            if (captureSettings.useReplayBuffer) {
                IntPtr bufferOutputSettings = obs_data_create();
                // with clip shortcuts the saved replay is only the source of the cuts: it goes to a staging
                // folder on the same volume, under a name the library does not list, and what is published
                // is moved or cut out of it. Without them the replay is the clip, saved where it always was
                ReplayStaging = ProfileService.CurrentResolved?.Profile.ClipHotkeys.Any(c => !c.disabled && c.keys.Length > 0) == true;
                if (ReplayStaging) {
                    string staging = Path.Combine(GetPlaysFolder(), StagingFolder);
                    Directory.CreateDirectory(staging);
                    obs_data_set_string(bufferOutputSettings, "directory", staging);
                    obs_data_set_string(bufferOutputSettings, "format", "%CCYY-%MM-%DD %hh-%mm-%ss-stg");
                }
                else {
                    obs_data_set_string(bufferOutputSettings, "directory", Path.GetDirectoryName(outputPath));
                    obs_data_set_string(bufferOutputSettings, "format", "%CCYY-%MM-%DD %hh-%mm-%ss-ses");
                }

                // Some users still have 'fragmented_mp4' as their format even if Replay Buffer is enabled. 
                // Verify if the selected format is compatible with the replay buffer. 
                // If not compatible, default to 'mp4' to ensure proper functionality. The settings of a new install said it
                // was compatible, so the name of a format is never used as an extension: no clip could be saved with it
                obs_data_set_string(bufferOutputSettings, "extension", captureSettings.fileFormat.isReplayBufferCompatible ? captureSettings.fileFormat.GetFileExtension() : "mp4");
                obs_data_set_int(bufferOutputSettings, "max_time_sec", captureSettings.replayBufferDuration);
                obs_data_set_int(bufferOutputSettings, "max_size_mb", captureSettings.replayBufferSize);
                output = obs_output_create("replay_buffer", "replay_buffer_output", bufferOutputSettings, IntPtr.Zero);

                obs_data_release(bufferOutputSettings);
                ReplayBufferActive = true;
                ReplayBufferDurationSec = (int)captureSettings.replayBufferDuration;
                ReplayBufferSizeMb = (int)captureSettings.replayBufferSize;
                ReplayBufferCapacitySec = ProfileService.CurrentResolved?.Buffer.CapacitySec ?? ReplayBufferDurationSec;
                Logger.WriteLine($"Replay buffer: {ReplayBufferDurationSec}s / {ReplayBufferSizeMb}MB, it can hold about {ReplayBufferCapacitySec:0}s ({(ReplayStaging ? "staging" : "library")})");
                signal_handler_connect(obs_output_get_signal_handler(output), "saved", replaySavedCb, IntPtr.Zero);
            }
            else {
                output = obs_output_create("ffmpeg_muxer", "simple_ffmpeg_output", IntPtr.Zero, IntPtr.Zero);


                // SETUP OUTPUT SETTINGS
                IntPtr outputSettings = obs_data_create();
                obs_data_set_string(outputSettings, "path", outputPath);
                obs_output_update(output, outputSettings);
                obs_data_release(outputSettings);
            }
            signal_handler_connect(obs_output_get_signal_handler(output), "stop", outputStopCb, IntPtr.Zero);

            obs_output_set_video_encoder(output, videoEncoders[captureSettings.encoder]);
            nuint idx = 0;
            foreach (var audioEncoder in audioEncoders) {
                obs_output_set_audio_encoder(output, audioEncoder.Value, idx);
                idx++;
            }
        }

        private async Task<bool> SetupVideoSources(string recordWindow, int pid, bool forceDisplayCapture) {
            string encoder = captureSettings.encoder;
            string rateControl = captureSettings.rateControl;
            string fileFormat = captureSettings.fileFormat.format;

            int retryAttempt = 0;

            // the profile asks for the monitor (or the desktop is captured while no game is running):
            // the same display source the app already falls back to, used from the start. It does not
            // wait for a hook and does not need a process
            if (captureSettings.sourceMode == "monitor" && ProfileService.IsWindows) {
                videoEncoders.TryAdd(encoder, GetVideoEncoder(encoder, rateControl, fileFormat));
                obs_encoder_set_video(videoEncoders[encoder], obs_get_video());
                StartDisplayCapture();
                signalGCHookAttempt = 0;
                Logger.WriteLine("Capturing the monitor, as the profile asks");
                return true;
            }

            if (forceDisplayCapture == false) {
                // SETUP NEW VIDEO SOURCE
                // - Create a source for the game_capture in channel 0
                IntPtr videoSourceSettings = obs_data_create();
                obs_data_set_string(videoSourceSettings, "capture_mode", WindowService.IsFullscreen(windowHandle) ? "any_fullscreen" : "window");
                obs_data_set_string(videoSourceSettings, "capture_window", recordWindow);
                obs_data_set_string(videoSourceSettings, "window", recordWindow);
                obs_data_set_string(videoSourceSettings, "rgb10a2_space", "srgb");
                // "capture_overlays" is the setting of the game_capture source of OBS that also hooks the overlays
                // (Steam, Discord). The source's own default is off, which is what the app has always run with, so
                // the profile's value is only applied behind the experimental flag until it is tried on a real game
                if (videoSourceId == "game_capture" && ProfileService.HasExperimental("captureOverlays")) {
                    obs_data_set_bool(videoSourceSettings, "capture_overlays", captureSettings.captureOverlays);
                }
#if WINDOWS
                if (captureSettings.captureHdr) {
                    if (WindowService.IsHdrEnabled(windowHandle)) {
                        Logger.WriteLine("HDR is enabled, setting HDR colorspace for game_capture source");
                        obs_data_set_string(videoSourceSettings, "rgb10a2_space", "2100pq");
                    }
                }
#endif
                videoSources.TryAdd("gameplay", obs_source_create(videoSourceId, "gameplay", videoSourceSettings, IntPtr.Zero));
                obs_data_release(videoSourceSettings);

                // SETUP VIDEO ENCODER
                videoEncoders.TryAdd(encoder, GetVideoEncoder(encoder, rateControl, fileFormat));
                obs_encoder_set_video(videoEncoders[encoder], obs_get_video());
                if (SourceSwitchService.SceneGraphEnabled) SetupSceneGraph("gameplay");
                else obs_set_output_source(0, videoSources["gameplay"]);

                // attempt to wait for game_capture source to hook first
                if (videoSourceId == "game_capture") {
                    retryAttempt = 0;
                    Logger.WriteLine($"Waiting for successful graphics hook for [{recordWindow}]...");

                    // SETUP HOOK SIGNAL HANDLERS
                    signal_handler_connect(obs_output_get_signal_handler(videoSources["gameplay"]), "hooked", (data, cd) => {
                        Logger.WriteLine("hooked");
                    }, IntPtr.Zero);
                    signal_handler_connect(obs_output_get_signal_handler(videoSources["gameplay"]), "unhooked", (data, cd) => {
                        Logger.WriteLine("unhooked");
                    }, IntPtr.Zero);

                    while (signalGCHookSuccess == false && retryAttempt < Math.Min(MaxRetryAttempts + signalGCHookAttempt, 30)) {
                        await Task.Delay(RetryInterval);
                        retryAttempt++;
                        // it was closed before it could be hooked: waiting on would keep the next game from being recorded
                        if (!signalGCHookSuccess && ProcessIsGone(pid)) {
                            Logger.WriteLine($"[{pid}] was closed before the graphics hook, giving up on it");
                            break;
                        }
                    }
                }
            }
            else {
                videoEncoders.TryAdd(encoder, GetVideoEncoder(encoder, rateControl, fileFormat));
                obs_encoder_set_video(videoEncoders[encoder], obs_get_video());
            }
            signalGCHookAttempt = 0;

            if (videoSourceId == "game_capture" && signalGCHookSuccess == false) {
                if (forceDisplayCapture == false) {
                    Logger.WriteLine($"Unable to get graphics hook for [{recordWindow}] after {retryAttempt} attempts");
                }
                Process process;

                try {
                    process = Process.GetProcessById(pid);
                }
                catch {
                    ReleaseAll();
                    return false;
                }

                //This is due to a bug in System.Diagnostics.Process (process.HasExited) Class https://www.giorgi.dev/net/access-denied-process-bugs/
                bool processHasExited = false;
                try {
                    processHasExited = process.HasExited;
                }
                catch (Exception ex) {
                    Logger.WriteLine("Could not get process exit status: " + ex.ToString());
                }

                if (captureSettings.useDisplayCapture && !processHasExited) {
                    Logger.WriteLine("Attempting to use display capture instead");
                    StartDisplayCapture(waitForGame: true);
                }
                else {
                    // a game that is open and is not recorded, because of a setting: without this nothing says so
                    if (!processHasExited) {
                        Logger.WriteLine(forceDisplayCapture ? "This game is only recorded by display capture, and that is turned off in the settings" : "Display capture is turned off in the settings, so the game is not recorded");
                        WebMessage.DisplayModal(T("This game could not be captured directly, and display capture is turned off. Turn it on in Settings > Capture to record it."), T("Recording Error"), "warning");
                    }
                    ReleaseAll();
                    return false;
                }
            }

            return true;
        }

        // only a process that surely ended: one that does not let itself be asked (an anti-cheat) is taken as running
        private static bool ProcessIsGone(int pid) {
            try {
                using var process = Process.GetProcessById(pid);
                return process.HasExited;
            }
            catch (ArgumentException) {
                return true;
            }
            catch (Exception) {
                return false;
            }
        }

        // the sources and the encoders as AudioTrackPlanner lays them out: every source with a track has a mixer of its own, and one
        // beyond the limit is only in the combined track (experimental "audioTrackPlan": not tried on a real recording yet)
        private void SetupPlannedAudio(string gameTitle, string gameWindow, bool isIdle) {
            AudioSourceSpec Device(AudioDevice d) => new(d.isInput ? AudioTrackKind.Input : AudioTrackKind.Output, d.deviceId, d.deviceLabel, d.deviceVolume, d.denoiser);
            var plan = AudioTrackPlanner.Plan(new AudioTrackInputs(
                captureSettings.outputDevices.Select(Device).ToList(),
                captureSettings.inputDevices.Select(Device).ToList(),
                captureSettings.audioApplications.Select(a => new AudioSourceSpec(AudioTrackKind.Application, a.name, a.name, a.applicationVolume, Target: a.windowClassNameId)).ToList(),
                captureSettings.captureGameAudio, isIdle, gameTitle, gameWindow, ProfileService.IsWindows, AudioTrackPlanner.SafeMaxSources));
            foreach (string warning in plan.Warnings) Logger.WriteLine($"[audio plan] {warning}");

            var recorded = new List<AudioTrackEntry>();
            foreach (var track in plan.Tracks) {
                if (track.Kind == AudioTrackKind.Combined) {
                    recorded.Add(track);
                    continue;
                }
                IntPtr source = CreatePlannedSource(track);
                if (source == IntPtr.Zero) {
                    Logger.WriteLine($"[audio plan] could not create the source {track.Label}");
                    continue;
                }
                audioSources[track.SourceId] = source;
                obs_set_output_source((uint)track.TrackIndex, source);
                obs_source_set_audio_mixers(source, track.MixerBit);
                obs_source_set_volume(source, track.Volume);
                if (track.Denoiser) AddDenoiser(source);
                if (!track.HasEncoder) continue;
                IntPtr encoder = obs_audio_encoder_create(audioEncoderId, track.Label, IntPtr.Zero, (UIntPtr)track.EncoderMixerIdx, IntPtr.Zero);
                if (encoder == IntPtr.Zero) {
                    Logger.WriteLine($"[audio plan] could not create the encoder of {track.Label}: it is only in the combined track");
                    continue;
                }
                obs_encoder_set_audio(encoder, obs_get_audio());
                audioEncoders[track.SourceId] = encoder;
                recorded.Add(track);
            }
            trackMap = AudioTrackPlanner.TrackMap(recorded);
            Logger.WriteLine($"[audio plan] tracks: {string.Join(", ", trackMap.Select(t => $"{t.index}={t.kind}"))}");
        }

        private IntPtr CreatePlannedSource(AudioTrackEntry track) {
            if (track.Kind != AudioTrackKind.Application) {
                bool isInput = track.Kind == AudioTrackKind.Input;
                return obs_audio_source_create(isInput ? audioInSourceId : audioOutSourceId, track.Label, deviceId: track.Target, mono: isInput);
            }
#if WINDOWS
            IntPtr settings = obs_data_create();
            obs_data_set_string(settings, "window", track.Target);
            obs_data_set_int(settings, "priority", ObsWindow.PriorityExe);
            return obs_audio_source_create(audioProcessSourceId, track.Label, settings: settings, mono: false);
#else
            return IntPtr.Zero;
#endif
        }

        private static void AddDenoiser(IntPtr source) {
            nint settings = obs_data_create();
            obs_data_set_string(settings, "method", "denoiser");
            obs_data_set_string(settings, "versioned_id", "noise_suppress_filter_v2");
            nint noiseSuppressFilter = obs_source_create("noise_suppress_filter", "Noise Suppression", settings, IntPtr.Zero);
            obs_source_filter_add(source, noiseSuppressFilter);
            obs_data_release(settings);
        }

        private void SetupAudioSources() {
            // SETUP NEW AUDIO SOURCES & ENCODERS
            // - Create sources for output and input devices
            // TODO: isolate game audio and discord app audio
            // TODO: have user adjustable audio tracks, especially if the user is trying to use more than 6 tracks (6 is the limit)
            //       as of now, if the audio sources exceed 6 tracks, then those tracks will be defaulted to track 6 (index = 5)
            foreach (var outputDevice in captureSettings.outputDevices) {
                CreateAudioDeviceSource(outputDevice);
            }
            foreach (var inputDevice in captureSettings.inputDevices) {
                CreateAudioDeviceSource(inputDevice);
            }

            // TODO: Implement frontend for selecting applications
            foreach (var audioApplication in captureSettings.audioApplications) {
                CreateAudioApplicationSource(audioApplication);
            }
        }

        private void CreateAudioApplicationSource(AudioApplication application) {
#if WINDOWS
            string id = "(application) " + application.name;
            IntPtr settings = obs_data_create();
            obs_data_set_string(settings, "window", application.windowClassNameId);
            audioSources.TryAdd(id, obs_audio_source_create(audioProcessSourceId, id, settings: settings, mono: false));
            obs_set_output_source((uint)audioSources.Count, audioSources[id]);
            obs_source_set_audio_mixers(audioSources[id], 1 | (uint)(1 << Math.Min(audioSources.Count, 5)));
            obs_source_set_volume(audioSources[id], application.applicationVolume / (float)100);
            if (audioSources.Count <= 6) {
                audioEncoders.TryAdd(id, obs_audio_encoder_create(audioEncoderId, id, IntPtr.Zero, (UIntPtr)(audioSources.Count), IntPtr.Zero));
                obs_encoder_set_audio(audioEncoders[id], obs_get_audio());
            }
            else
                Logger.WriteLine($"[Warning] Exceeding 6 audio sources ({audioSources.Count}), cannot add another track (max = 6)");
#else
            Logger.WriteLine($"Application audio capture is unavailable on Linux: {application.name}");
#endif
        }

        private void CreateAudioDeviceSource(AudioDevice device) {
            string deviceType = device.isInput ? "(input) " : "(output) ";
            string id = deviceType + device.deviceId;
            string label = deviceType + device.deviceLabel;
            audioSources.TryAdd(id, obs_audio_source_create(device.isInput ? audioInSourceId : audioOutSourceId, label, deviceId: device.deviceId, mono: device.isInput));
            obs_set_output_source((uint)audioSources.Count, audioSources[id]);
            obs_source_set_audio_mixers(audioSources[id], 1 | (uint)(1 << Math.Min(audioSources.Count, 5)));
            obs_source_set_volume(audioSources[id], device.deviceVolume / (float)100);
            if (audioSources.Count <= 6) {
                audioEncoders.TryAdd(id, obs_audio_encoder_create(audioEncoderId, label, IntPtr.Zero, (UIntPtr)(audioSources.Count), IntPtr.Zero));
                obs_encoder_set_audio(audioEncoders[id], obs_get_audio());
            }
            else
                Logger.WriteLine($"[Warning] Exceeding 6 audio sources ({audioSources.Count}), cannot add another track (max = 6)");

            if (device.denoiser) AddDenoiser(audioSources[id]);
        }

        private async Task GetValidWindowSize() {
            int retryAttempt = 0;
            windowSize = WindowService.GetWindowSize(windowHandle);
            // sometimes, the inital window size might be in a middle of a transition, and gives us a weird dimension
            // this is a quick a dirty check: if there aren't more than 1120 pixels, we can assume it needs a retry
            while (windowSize.GetWidth() + windowSize.GetHeight() < 1120 && retryAttempt < MaxRetryAttempts) {
                Logger.WriteLine($"Waiting to retrieve correct window size (currently {windowSize.GetWidth()}x{windowSize.GetHeight()})... retry attempt #{retryAttempt}");
                await Task.Delay(RetryInterval);
                retryAttempt++;
                windowSize = WindowService.GetWindowSize(windowHandle);
            }
            if (windowSize.GetWidth() + windowSize.GetHeight() < 1120 && retryAttempt >= MaxRetryAttempts) {
                Logger.WriteLine($"Possible issue in getting correct window size {windowSize.GetWidth()}x{windowSize.GetHeight()}");
                ResetVideo();
            }
            else {
                Logger.WriteLine($"Game capture window size: {windowSize.GetWidth()}x{windowSize.GetHeight()}");
                ResetVideo(windowHandle, windowSize.GetWidth(), windowSize.GetHeight());
            }
        }


        // the source of a game that had no picture yet when the screen started being recorded in its place
        IntPtr waitingGameSource = IntPtr.Zero;
        readonly object videoSourcesLock = new();

        [DllImport(importLibrary, CallingConvention = CallingConvention.Cdecl)]
        static extern void obs_source_inc_showing(IntPtr source);

        [DllImport(importLibrary, CallingConvention = CallingConvention.Cdecl)]
        static extern void obs_source_dec_showing(IntPtr source);

        // waitForGame: a game that takes long to draw (Project Zomboid, almost a minute) is only late. Its source goes on trying,
        // and the recording changes to it as soon as it has a picture, instead of showing the whole screen until the end
        private void StartDisplayCapture(bool waitForGame = false) {
            lock (videoSourcesLock) {
                if (waitForGame && scene == IntPtr.Zero && videoSources.TryGetValue("gameplay", out IntPtr game)) {
                    // a source that is not on any output only tries to hook while something says it is showing
                    obs_source_inc_showing(game);
                    waitingGameSource = game;
                }
                else ReleaseVideoSources();
                ResumeDisplayOutput();
                DisplayCapture = true;
                if (waitingGameSource != IntPtr.Zero) _ = ChangeToGameWhenItDraws(waitingGameSource);
            }
        }

        private async Task ChangeToGameWhenItDraws(IntPtr game) {
            try {
                while (true) {
                    await Task.Delay(500);
                    lock (videoSourcesLock) {
                        // the recording ended, or began again, while it waited
                        if (waitingGameSource != game) return;
                        if (!signalGCHookSuccess || obs_source_get_width(game) <= 1 || obs_source_get_height(game) <= 1) continue;
                        // before the start is complete there is no recording to restart yet
                        if (!RecordingService.IsRecording) continue;

                        // the video was opened with the size the window had: with another one it has to begin again
                        Rect size = WindowService.GetWindowSize(windowHandle);
                        if (size.GetWidth() > 1 && size.GetHeight() > 1 && (size.GetWidth() != windowSize.GetWidth() || size.GetHeight() != windowSize.GetHeight())) {
                            Logger.WriteLine($"The game has a picture now, at {size.GetWidth()}x{size.GetHeight()}: restarting the recording on it");
                            StopWaitingForGame();
                            break;
                        }

                        obs_set_output_source(0, game);
                        StopWaitingForGame();
                        if (videoSources.Remove("display", out IntPtr display)) {
                            obs_source_remove(display);
                            obs_source_release(display);
                        }
                        DisplayCapture = false;
                        Logger.WriteLine("The game has a picture now: changed from the screen to the game");
                        return;
                    }
                }
                RestartRecording();
            }
            catch (Exception e) {
                Logger.WriteLine("Could not change from the screen to the game: " + e);
            }
        }

        private void StopWaitingForGame() {
            if (waitingGameSource == IntPtr.Zero) return;
            obs_source_dec_showing(waitingGameSource);
            waitingGameSource = IntPtr.Zero;
        }

        private IntPtr GetVideoEncoder(string encoder, string rateControl, string format) {
            IntPtr videoEncoderSettings = obs_data_create();
            obs_data_set_bool(videoEncoderSettings, "use_bufsize", true);
            obs_data_set_string(videoEncoderSettings, "profile", "high");

            //Didn't really know how to handle the presets so it's just hacked for now.
            switch (encoder) {
                case "Hardware (NVENC HEVC)":
                case "Hardware (NVENC)":
                    obs_data_set_string(videoEncoderSettings, "preset", "Quality");
                    break;
                case "Software (x264)":
                    obs_data_set_string(videoEncoderSettings, "preset", "veryfast");
                    break;
                case "Hardware (FFMPEG VAAPI HEVC)":
                case "Hardware (FFMPEG VAAPI H.264)":
                    // TODO: properly implement vaapi device selection
                    // obs-ffmpeg-vaapi does not(?) automatically get GPU render device,
                    // so we have to try to do it. this current implementation only gets
                    // the first render device; does not account for other devices;
                    // does not account for hevc compatibility; etc.
                    // https://github.com/obsproject/obs-studio/blob/5697b085da46d6d50e129c264b9c08ecc37914fe/plugins/obs-ffmpeg/obs-ffmpeg-vaapi.c#L805
                    if (Directory.Exists("/dev/dri/by-path")) {
                        string[] pciDevices = Directory.GetFiles("/dev/dri/by-path/");
                        foreach (string fileName in pciDevices) {
                            if (fileName.EndsWith("-render", StringComparison.OrdinalIgnoreCase)) {
                                obs_data_set_string(videoEncoderSettings, "vaapi_device", fileName);
                                break;
                            }
                        }
                    }
                    obs_data_set_int(videoEncoderSettings, "profile", 100);
                    break;
            }

            obs_data_set_string(videoEncoderSettings, "rate_control", rate_controls[rateControl]);
            obs_data_set_int(videoEncoderSettings, "bitrate", (uint)captureSettings.bitRate * 1000);

            switch (rateControl) {
                case "VBR":
                    obs_data_set_int(videoEncoderSettings, "max_bitrate", (uint)captureSettings.maxBitRate * 1000);
                    break;
                case "CQP":
                    obs_data_set_int(videoEncoderSettings, "cqp", (uint)captureSettings.cqLevel);
                    break;
                case "CRF":
                    obs_data_set_int(videoEncoderSettings, "crf", (uint)captureSettings.cqLevel);
                    break;
            }

            // See https://github.com/obsproject/obs-studio/blob/9d2715fe72849bb8c1793bb964ba3d9dc2f189fe/UI/window-basic-main-outputs.cpp#L1310C1-L1310C1
            bool is_fragmented = format.StartsWith("fragmented", StringComparison.OrdinalIgnoreCase);
            bool is_lossless = rateControl == "Lossless";

            if (is_fragmented && !is_lossless) {
                string mux_frag = "movflags=frag_keyframe+empty_moov+delay_moov";
                obs_data_set_string(videoEncoderSettings, "muxer_settings", mux_frag);
                Logger.WriteLine("Video Encoder muxer flags: " + mux_frag);
            }

            IntPtr encoderPtr = obs_video_encoder_create(videoEncoderIds[encoder], "Replays Recorder", videoEncoderSettings, IntPtr.Zero);
            obs_data_release(videoEncoderSettings);
            return encoderPtr;
        }

        // the manual save is a request to the highlight queue, the same one the auto clips use, so
        // it is held until its file is confirmed and its markers written. Never blocks the caller
        // (the hotkey calls this from the input hook thread)
        public override bool? TrySaveReplayBufferAndBookmarks() {
            if (!ReplayBufferActive) return null;
            HighlightService.RequestManualSave(DateTime.Now);
            return true;
        }

        // saves the replay buffer and returns the file only once libobs reports a path different
        // from the previous save. The only place that saves it: the gate is held until the file is
        // confirmed, so the "saved" signal of one save can never complete another. It touches no
        // bookmarks, storage or video list: the caller verifies the file and publishes it
        public override async Task<ReplaySaveResult> SaveReplayBufferAsync() {
            if (!ReplayBufferActive || output == IntPtr.Zero) return ReplaySaveResult.Fail("the replay buffer is not running");

            await saveGate.WaitAsync();
            DateTime requestedAt = DateTime.Now;
            try {
                // obs names the file after the second it is written in, so two saves within one
                // second would be given the same name
                var wait = lastSaveRequest.AddMilliseconds(1100) - DateTime.Now;
                if (wait > TimeSpan.Zero) await Task.Delay(wait);
                if (!ReplayBufferActive || output == IntPtr.Zero) return ReplaySaveResult.Fail("the recording stopped");

                var ph = obs_output_get_proc_handler(output);
                string previous = LastReplayPath.Read(ph);
                requestedAt = DateTime.Now;
                lastSaveRequest = requestedAt;
                Logger.WriteLine("Trying to save replay buffer");
                if (!proc_handler_call(ph, "save", new calldata_t())) {
                    return ReplaySaveResult.Fail("libobs could not save the replay buffer", requestedAt);
                }

                // the file counts once the reported path is a new one; a "saved" signal alone is
                // not trusted since it can belong to an earlier save (see ReplaySaveConfirmer)
                var watch = Stopwatch.StartNew();
                string path = await ReplaySaveConfirmer.WaitForNewFileAsync(
                    () => LastReplayPath.Read(ph),
                    previous,
                    () => {
                        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        replaySavedSignal = signal;
                        return signal.Task;
                    },
                    ms => Task.Delay(ms),
                    () => watch.ElapsedMilliseconds);
                if (string.IsNullOrEmpty(path)) return ReplaySaveResult.Fail("libobs did not report a new saved file", requestedAt);
                Logger.WriteLine($"Replay buffer saved to {path}");
                return new ReplaySaveResult(true, path, requestedAt, null);
            }
            catch (Exception e) {
                Logger.WriteLine("Failed to save replay buffer: " + e);
                return ReplaySaveResult.Fail("unexpected error while saving", requestedAt);
            }
            finally {
                replaySavedSignal = null;
                saveGate.Release();
            }
        }

        // the game lost the focus: with the policy "monitor" the capture shows the screen the game is on
        // until it comes back. It is a source switch inside the scene, so it only exists with the scene graph;
        // with the policy "keep" (what it always was) nothing happens
        CaptureTarget refocusTarget;

        public override void LostFocus() {
            if (!SceneGraphActive || captureSettings.focusLossPolicy != "monitor" || refocusTarget != null) return;
            var current = SourceSwitchService.Current;
            if (current == null || current.Kind != CaptureSourceKind.Game) return;
            refocusTarget = current;
            _ = SwitchSourceAsync(new CaptureTarget(CaptureSourceKind.Monitor, MonitorId: "of-game", GameName: current.GameName), (nint)windowHandle);
        }

        public override void GainedFocus() {
            var back = refocusTarget;
            if (back == null || !SceneGraphActive) return;
            refocusTarget = null;
            _ = SwitchSourceAsync(back, (nint)windowHandle);
        }

        void SetupSceneGraph(string sourceKey) {
            scene = obs_scene_create("replays-scene");
            var item = obs_scene_add(scene, videoSources[sourceKey]);
            FitItem(item);
            sceneItems[sourceKey] = item;
            obs_set_output_source(0, obs_scene_get_source(scene));
            Logger.WriteLine($"Scene graph on, canvas {canvasWidth}x{canvasHeight}");
        }

        // the source is scaled to fit inside the canvas, which does not change while the output is open, and
        // centred: a source of another size or shape gets bars instead of changing the video
        static void FitItem(IntPtr item) {
            var bounds = new vec2 { x = canvasWidth, y = canvasHeight };
            var centre = new vec2 { x = canvasWidth / 2f, y = canvasHeight / 2f };
            obs_sceneitem_set_bounds_type(item, OBS_BOUNDS_SCALE_INNER);
            obs_sceneitem_set_bounds_alignment(item, OBS_ALIGN_CENTER);
            obs_sceneitem_set_bounds(item, ref bounds);
            obs_sceneitem_set_pos(item, ref centre);
        }

        void ReleaseSceneGraph() {
            if (scene == IntPtr.Zero) return;
            obs_set_output_source(0, IntPtr.Zero);
            foreach (var item in sceneItems.Values) obs_sceneitem_remove(item);
            sceneItems.Clear();
            obs_scene_release(scene);
            scene = IntPtr.Zero;
            refocusTarget = null;
        }

        // makes the new source in the scene without showing it, waits until it has a picture (a hook for a game, a
        // size for a screen), then shows it and takes the old one out. When it never has one the old source stays
        public async Task<bool> SwitchSourceAsync(CaptureTarget target, nint hwnd) {
            if (scene == IntPtr.Zero) return false;
            string key = "src-" + target.Key;
            if (videoSources.ContainsKey(key)) return false;

            IntPtr settings = obs_data_create();
            string id = SourceIds.For(target.Kind, true);
            if (id == null) {
                obs_data_release(settings);
                return false;
            }
            switch (target.Kind) {
                case CaptureSourceKind.Game:
                    obs_data_set_string(settings, "capture_mode", WindowService.IsFullscreen(hwnd) ? "any_fullscreen" : "window");
                    obs_data_set_string(settings, "capture_window", target.WindowString);
                    obs_data_set_string(settings, "window", target.WindowString);
                    obs_data_set_string(settings, "rgb10a2_space", "srgb");
                    break;
                case CaptureSourceKind.Window:
                    obs_data_set_string(settings, "window", target.WindowString);
                    break;
                case CaptureSourceKind.Monitor: {
#if WINDOWS
                        var screen = hwnd == 0 || target.MonitorId == "primary" ? System.Windows.Forms.Screen.PrimaryScreen : System.Windows.Forms.Screen.FromHandle(hwnd);
                        string monitorId = WindowService.GetMonitorId(screen.DeviceName);
                        if (monitorId != "") obs_data_set_string(settings, "monitor_id", monitorId);
#endif
                        break;
                    }
            }
            IntPtr source = obs_source_create(id, key, settings, IntPtr.Zero);
            obs_data_release(settings);
            if (source == IntPtr.Zero) return false;

            IntPtr item = obs_scene_add(scene, source);
            obs_sceneitem_set_visible(item, false);

            bool ready = false;
            for (int i = 0; i < 40 && !ready; i++) {
                ready = obs_source_get_width(source) > 1 && obs_source_get_height(source) > 1;
                if (!ready) await Task.Delay(500);
            }
            if (!ready) {
                Logger.WriteLine($"[switch] {key} never had a picture, keeping the current source");
                obs_sceneitem_remove(item);
                obs_source_remove(source);
                obs_source_release(source);
                return false;
            }

            FitItem(item);
            var old = sceneItems.ToArray();
            obs_sceneitem_set_visible(item, true);
            foreach (var o in old) obs_sceneitem_set_visible(o.Value, false);
            videoSources[key] = source;
            sceneItems[key] = item;
            windowHandle = hwnd;

            // a short grace, so the first frame of the new source is already out when the old one goes
            await Task.Delay(500);
            foreach (var o in old) {
                obs_sceneitem_remove(o.Value);
                sceneItems.Remove(o.Key);
                if (videoSources.Remove(o.Key, out var oldSource)) {
                    obs_source_remove(oldSource);
                    obs_source_release(oldSource);
                }
            }
            return true;
        }

        // one frame of what is being recorded, at the size of the output, as RGBA. null when none came in time.
        // Experimental (captureSettings.experimental "screenshot"): not run against a real libobs by its authors
        readonly raw_video_callback_t[] rawCallbackHolder = new raw_video_callback_t[1];

        public async Task<(byte[] Rgba, int Width, int Height)?> CaptureFrameAsync(int timeoutMs = 3000) {
            if (output == IntPtr.Zero || liveOutputWidth == 0 || liveOutputHeight == 0) return null;
            int width = (int)liveOutputWidth, height = (int)liveOutputHeight;
            var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            int taken = 0;
            raw_video_callback_t callback = (param, frame) => {
                if (Interlocked.Exchange(ref taken, 1) == 1) return;
                try {
                    IntPtr data = Marshal.ReadIntPtr(frame, 0);
                    int stride = Marshal.ReadInt32(frame, 8 * IntPtr.Size);
                    var bytes = new byte[width * height * 4];
                    for (int y = 0; y < height; y++) Marshal.Copy(IntPtr.Add(data, y * stride), bytes, y * width * 4, width * 4);
                    tcs.TrySetResult(bytes);
                }
                catch (Exception e) {
                    tcs.TrySetException(e);
                }
            };
            // the delegate has to outlive the call: libobs keeps its pointer until it is removed
            rawCallbackHolder[0] = callback;
            var info = new video_scale_info {
                format = video_format.VIDEO_FORMAT_RGBA,
                width = (uint)width,
                height = (uint)height,
                range = video_range_type.VIDEO_RANGE_DEFAULT,
                colorspace = video_colorspace.VIDEO_CS_DEFAULT,
            };
            obs_add_raw_video_callback(ref info, callback, IntPtr.Zero);
            try {
                await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            }
            finally {
                obs_remove_raw_video_callback(callback, IntPtr.Zero);
                rawCallbackHolder[0] = null;
            }
            if (!tcs.Task.IsCompletedSuccessfully) return null;
            return (tcs.Task.Result, width, height);
        }

        public void PauseDisplayOutput() {
            ReleaseVideoSources();
        }

        public void ResumeDisplayOutput() {
            var monitor_id = "";
#if WINDOWS
            var screen = windowHandle == 0 ? System.Windows.Forms.Screen.PrimaryScreen : System.Windows.Forms.Screen.FromHandle(windowHandle);
            monitor_id = WindowService.GetMonitorId(screen.DeviceName);
#endif
            IntPtr videoSourceSettings = obs_data_create();
            // obs_data_set_int(videoSourceSettings, "method", 0); // automatic
            if (monitor_id != "") {
                obs_data_set_string(videoSourceSettings, "monitor_id", monitor_id);
            }
            videoSources.TryAdd("display", obs_source_create("monitor_capture", "display", videoSourceSettings, IntPtr.Zero));
            obs_data_release(videoSourceSettings);
            obs_set_output_source(0, videoSources["display"]);
        }

        public void GetAvailableEncoders() {
            UIntPtr idx = UIntPtr.Zero;
            string id = "";
            List<string> availableEncoders = new();
            while (obs_enum_encoder_types(idx, ref id)) {
                idx = UIntPtr.Add(idx, 1);
                if (id == string.Empty)
                    continue;
                switch (id) {
                    case "jim_av1_nvenc":
                        availableEncoders.Add("Hardware (NVENC AV1)");
                        break;
                    case "jim_nvenc":
                        availableEncoders.Add("Hardware (NVENC)");
                        break;
                    case "jim_hevc_nvenc":
                        availableEncoders.Add("Hardware (NVENC HEVC)");
                        break;
                    case "amd_amf_h264":
                        availableEncoders.Add("Hardware (AMF)");
                        break;
                    case "h264_texture_amf":
                        availableEncoders.Add("Hardware (AMD AVC)");
                        break;
                    case "h265_texture_amf":
                        availableEncoders.Add("Hardware (AMD HEVC)");
                        break;
                    case "av1_texture_amf":
                        availableEncoders.Add("Hardware (AMD AV1)");
                        break;
                    case "obs_qsv11":
                        availableEncoders.Add("Hardware (QSV)");
                        break;
                    case "ffmpeg_vaapi":
                        availableEncoders.Add("Hardware (FFMPEG VAAPI H.264)");
                        break;
                    case "hevc_ffmpeg_vaapi":
                        availableEncoders.Add("Hardware (FFMPEG VAAPI HEVC)");
                        break;
                    case "obs-va-vah264enc":
                        availableEncoders.Add("Hardware (GSTREAMER VAAPI H.264)");
                        break;
                }
            }
            //As x264 is a software encoder, it must be supported on all platforms
            availableEncoders.Add("Software (x264)");
            Logger.WriteLine("Encoder options: " + string.Join(", ", availableEncoders));
            globalSettings.encodersCache = availableEncoders;
            if (!availableEncoders.Contains(globalSettings.encoder)) {
                if (!string.IsNullOrWhiteSpace(globalSettings.encoder))
                    WebMessage.DisplayModal(T("The previously selected encoder is no longer available. The encoder has been reset to the default option: {0}.", availableEncoders[0]), T("Encoder warning"), "warning");

                globalSettings.encoder = availableEncoders[0];
            }
            SettingsService.SaveSettings();
        }

        public bool HasNvidiaAudioSDK() {
            bool exists = Path.Exists("C:\\Program Files\\NVIDIA Corporation\\NVIDIA Audio Effects SDK");
            if (globalSettings.hasNvidiaAudioSDK != exists) {
                globalSettings.hasNvidiaAudioSDK = exists;
                SettingsService.SaveSettings();
            }
            return exists;
        }

        public void GetAvailableRateControls() {
            Logger.WriteLine("Selected encoder: " + globalSettings.encoder);
            if (videoEncoderLink.TryGetValue(globalSettings.encoder, out List<string> availableRateControls)) {
                Logger.WriteLine("Rate Control options: " + string.Join(", ", availableRateControls));
                globalSettings.rateControlCache = availableRateControls;
                if (!availableRateControls.Contains(globalSettings.rateControl))
                    globalSettings.rateControl = availableRateControls[0];
                SettingsService.SaveSettings();
            }
        }

        public void GetAvailableFileFormats() {
            Logger.WriteLine("File format: " + globalSettings.fileFormat);

            var selectedFormat = globalSettings.fileFormat;

            // Check if we have an invalid file format selected
            if (selectedFormat == null
                || file_formats.Where(x => x.format == selectedFormat.format).Any() == false) {
                // Invalid file format, default to file_format_default.
                selectedFormat = file_format_default;
                globalSettings.fileFormat = selectedFormat;
            }

            globalSettings.fileFormatsCache = file_formats;
            SettingsService.SaveSettings();
        }

        public override async Task<bool> StopRecording() {
            if (output == IntPtr.Zero || isStopping) return false;
            isStopping = true;
            signalGCHookSuccess = false;
            var session = RecordingService.GetCurrentSession();

            // Stop output
            obs_output_stop(output);
            // attempt to check if output signalled stop
            int retryAttempt = 0;
            while (signalOutputStop == false && retryAttempt < MaxRetryAttempts / 2) {
                Logger.WriteLine($"Waiting for obs_output to stop... retry attempt #{retryAttempt}");
                await Task.Delay(RetryInterval);
                retryAttempt++;
            }
            isStopping = false;
            if (retryAttempt >= MaxRetryAttempts / 2) {
                Logger.WriteLine($"Failed to get obs_output_stop signal, forcing output to stop.");
                obs_output_force_stop(output);
            }

            bool isReplayBuffer = IsUsingReplayBuffer();

            // CLEANUP
            ReleaseAll();

            DisplayCapture = false;

            if (!isReplayBuffer) {
                Logger.WriteLine($"Session recording saved to {session.VideoSavePath}");
                RecordingService.lastVideoDuration = GetVideoDuration(session.VideoSavePath);
            }

            // before the bookmarks are saved: an integration that reads the matches when it stops adds its own here
            var integration = await IntegrationService.StopAsync();
            try {
                // a replay buffer has no file of the whole recording to write them next to
                if (isReplayBuffer) integration = null;
                if (integration is LeagueOfLegendsIntegration lol) lol.UpdateMetadataWithStats(session.VideoSavePath);
                else if (integration is DeadlockIntegration deadlock) deadlock.UpdateMetadataWithStats(session.VideoSavePath);
            }
            catch (Exception e) {
                Logger.WriteLine($"Could not write the stats of the game: {e.Message}");
            }

            // save before the video list refresh below so the refreshed metadata
            // already carries the bookmarks
            if (!isReplayBuffer) {
                BookmarkService.SaveBookmarks(session.VideoSavePath);
                var recordedTracks = trackMap;
                if (recordedTracks != null && File.Exists(session.VideoSavePath)) UpdateMetadata(session.VideoSavePath, metadata => metadata.trackMap = recordedTracks);
            }
            else {
                // there is no file left for them, and the next recording counts its time from its own start
                int dropped = BookmarkService.TakeBookmarks().Count;
                if (dropped > 0) Logger.WriteLine($"Dropped {dropped} bookmarks that no replay was saved for");
            }

#if RELEASE && WINDOWS
            var t = Task.Run(() => {
                var v = GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy, true);
                WebMessage.SendMessage(v);
                return Task.CompletedTask;
            });
#else
            var t = Task.Run(() => {
                var v = GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy);
                WebMessage.SendMessage(v);
                return Task.CompletedTask;
            });
#endif
            Logger.WriteLine($"LibObs stopped recording {session.Pid} {session.GameTitle} [{bnum_allocs()}]");
            return !signalOutputStop;
        }

        private static void RestartRecording() {
            if (output == IntPtr.Zero) return;
            RecordingService.RestartRecording();
        }

        private IntPtr obs_audio_source_create(string id, string name, IntPtr settings = new(), string deviceId = "default", bool mono = false) {
            if (settings == IntPtr.Zero) {
                settings = obs_data_create();
                obs_data_set_string(settings, "device_id", deviceId);
            }
            IntPtr source = obs_source_create(id, name, settings, IntPtr.Zero);

            // Down audio source mix to mono
            // TODO: make this a user configurable setting instead
            if (mono) {
                uint flags = obs_source_get_flags(source) | (1 << 1);
                obs_source_set_flags(source, flags);
            }
            obs_data_release(settings);
            return source;
        }

        public static void ResetAudio() {
            obs_audio_info avi = new() {
                samples_per_sec = 44100,
                speakers = speaker_layout.SPEAKERS_STEREO
            };
            bool resetAudioCode = obs_reset_audio(ref avi);
        }

        public static void ResetVideo(nint windowHandle = 0, int outputWidth = 1, int outputHeight = 1) {
            //Screen ratio to calculate output width.
            double screenRatio = (double)outputWidth / (double)outputHeight;

#if WINDOWS
            var screen = windowHandle == 0 ? System.Windows.Forms.Screen.PrimaryScreen : System.Windows.Forms.Screen.FromHandle(windowHandle);
            var screenWidth = screen.Bounds.Width;
            var screenHeight = screen.Bounds.Height;
#else
            var screenWidth = 1920;
            var screenHeight = 1080;
#endif

            obs_video_info ovi = new() {
                adapter = 0,
#if WINDOWS
                graphics_module = "libobs-d3d11",
#else
                graphics_module = "libobs-opengl",
#endif
                fps_num = (uint)captureSettings.frameRate,
                fps_den = 1,
                base_width = (uint)(outputWidth > 1 ? outputWidth : screenWidth),
                base_height = (uint)(outputHeight > 1 ? outputHeight : screenHeight),
                output_width = (uint)(outputWidth > 1 ? Convert.ToInt32(captureSettings.resolution * screenRatio) : screenWidth),
                output_height = (uint)(outputHeight > 1 ? captureSettings.resolution : screenHeight),
                output_format = video_format.VIDEO_FORMAT_NV12,
                gpu_conversion = true,
                colorspace = video_colorspace.VIDEO_CS_DEFAULT,
                range = video_range_type.VIDEO_RANGE_DEFAULT,
                scale_type = obs_scale_type.OBS_SCALE_BILINEAR,
            };
#if WINDOWS
            if (captureSettings.captureHdr) {
                if (WindowService.IsHdrEnabled(windowHandle)) obs_set_video_levels(300, 1000);
            }
#endif
            int resetVideoCode = obs_reset_video(ref ovi);
            if (resetVideoCode != 0) {
                throw new Exception("error on libobs reset video: " + ((VideoResetError)resetVideoCode).ToString());
            }
            canvasWidth = ovi.base_width;
            canvasHeight = ovi.base_height;
            liveOutputWidth = ovi.output_width;
            liveOutputHeight = ovi.output_height;
        }

        private void ReleaseAll() {
            ReleaseOutput();
            ReleaseSources();
            ReleaseEncoders();
            // the session is over: the settings go back to the global ones and the shortcuts to the
            // global set, until the next game's profile is resolved
            ProfileService.EndSession();
            try {
                HotkeyRegistry.Reload();
            }
            catch (Exception e) {
                Logger.WriteLine("Could not reload the shortcuts: " + e.Message);
            }
        }

        private void ReleaseSources() {
            ReleaseVideoSources();
            ReleaseAudioSources();
        }

        private void ReleaseVideoSources() {
            lock (videoSourcesLock) {
                StopWaitingForGame();
                ReleaseSceneGraph();
                foreach (var videoSource in videoSources.Values) {
                    obs_source_remove(videoSource);
                    obs_source_release(videoSource);
                }
                videoSources.Clear();
            }
            Logger.WriteLine("Released Video Sources.");
        }

        private void ReleaseAudioSources() {
            foreach (var audioSource in audioSources.Values) {
                obs_source_remove(audioSource);
                obs_source_release(audioSource);
            }
            audioSources.Clear();
            Logger.WriteLine("Released Audio Sources.");
        }

        public void ReleaseEncoders() {
            Logger.WriteLine("Releasing Video Encoders.");
            foreach (var encoder in videoEncoders) {
                var reference = obs_encoder_get_ref(encoder.Value);
                if (reference == IntPtr.Zero) {
                    Logger.WriteLine($"Could not release video encoder ({encoder.Key}), does not exist.");
                    continue;
                }
                obs_encoder_release(reference);
                obs_encoder_release(encoder.Value);
            }
            videoEncoders.Clear();
            Logger.WriteLine("Releasing Audio Encoders.");
            foreach (var encoder in audioEncoders) {
                var reference = obs_encoder_get_ref(encoder.Value);
                if (reference == IntPtr.Zero) {
                    Logger.WriteLine($"Could not release audio encoder ({encoder.Key}), does not exist.");
                    continue;
                }
                obs_encoder_release(reference);
                obs_encoder_release(encoder.Value);
            }
            audioEncoders.Clear();
            Logger.WriteLine("Released Encoders.");
        }

        private void ReleaseOutput() {
            Logger.WriteLine("Releasing Output.");
            ReplayBufferActive = false;
            var reference = obs_output_get_ref(output);
            if (reference == IntPtr.Zero) {
                output = IntPtr.Zero;
                Logger.WriteLine("Could not release output, does not exist.");
                return;
            }
            signal_handler_disconnect(obs_output_get_signal_handler(reference), "stop", outputStopCb, IntPtr.Zero);
            signal_handler_disconnect(obs_output_get_signal_handler(reference), "saved", replaySavedCb, IntPtr.Zero);
            obs_output_release(reference);
            obs_output_release(output);
            output = IntPtr.Zero;
            Logger.WriteLine("Released Output.");
        }

        public bool IsUsingReplayBuffer() {
            var refOutput = obs_output_get_ref(output);
            if (refOutput == IntPtr.Zero) {
                Logger.WriteLine("Failed to get output reference");
                return false;
            }

            var id = obs_output_get_id(refOutput);
            return id == "replay_buffer";
        }
    }
}
