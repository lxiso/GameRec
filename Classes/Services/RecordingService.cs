using RePlays.Capture;
using RePlays.Highlights;
using RePlays.Recorders;
using RePlays.Utils;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Timers;
using static RePlays.Identity.Texts;
using static RePlays.Utils.Functions;
using Timer = System.Timers.Timer;


namespace RePlays.Services {
    public static class RecordingService {
        public static BaseRecorder ActiveRecorder;

        private static Timer recordingTimer = new Timer(100);
        public static DateTime startTime;
        public static double lastVideoDuration = 0;
        private static Session currentSession = new(0, 0, "Game Unknown");
        public static bool IsStopping { get; internal set; }
        public static bool IsRecording { get; internal set; }
        public static bool IsPaused { get; internal set; }
        private static bool IsPreRecording { get; set; }
        private static bool IsRestarting { get; set; }
        public static bool GameInFocus { get; set; }

        public static bool RestartPending { get; set; } = false;

        const int retryInterval = 2000; // 2 second
        const int maxRetryAttempts = 20; // 30 retries

        public class Session(int pid, nint windowHandle, string gameTitle, string exe = null, bool forceDisplayCapture = false) {
            public int Pid { get; internal set; } = pid;
            public nint WindowHandle { get; internal set; } = windowHandle;
            public string GameTitle { get; internal set; } = gameTitle;
            public string Exe { get; internal set; } = exe;
            public bool ForceDisplayCapture { get; internal set; } = forceDisplayCapture;
            // only the desktop is being captured: no game, no process, no window
            public bool IsIdle { get; internal set; }
            private string _videoSavePath = "";
            public string VideoSavePath {
                get => Path.GetFullPath(_videoSavePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                internal set => _videoSavePath = value;
            }
        }

        public static async void Start(Type type) {
            Logger.WriteLine("RecordingService starting...");
            DetectionService.Start();
            if (type == typeof(PlaysLTCRecorder)) {
                ActiveRecorder = new PlaysLTCRecorder();
                ActiveRecorder.Start();
                return;
            }

            ActiveRecorder = new LibObsRecorder();
            Logger.WriteLine("Creating a new ActiveRecorder");
            await Task.Run(() => ActiveRecorder.Start());
            //Update user settings
            WebMessage.SendMessage(GetUserSettings());
            await Task.Run(() => DetectionService.CheckTopLevelWindows());
            // after the games that are already running had their chance: with none of them, the desktop
            if (!IsRecording && !IsPreRecording) await StartIdleDesktopAsync();
        }

        // captures the primary monitor while no game is running, when the user asked for it. It is a real
        // session (it uses the encoder and the buffer like any other), so it only starts in the modes that
        // record by themselves. Experimental: the flag idleDesktop in captureSettings.experimental
        public static async Task StartIdleDesktopAsync() {
            var settings = SettingsService.Settings.captureSettings;
            if (!ProfileService.HasExperimental("idleDesktop") || settings.idleCapture != "desktop") return;
            // the monitor source of the desktop is the Windows one; on Linux its id is not verified
            if (!ProfileService.IsWindows) return;
            if (settings.recordingMode is not ("automatic" or "whitelist")) return;
            if (IsRecording || IsPreRecording) return;
            currentSession = new Session(0, 0, "Desktop", null, forceDisplayCapture: true) { IsIdle = true };
            Logger.WriteLine("Starting the desktop capture, no game is running");
            StartRecording(false);
            await Task.Delay(0);
        }

        // the game on screen changed while the recording goes on (the source was switched in place). The
        // recording keeps its file or its buffer and its start time, so the markers and the clips already
        // planned stay valid; only who the session is for changes
        public static void SwitchSession(int pid, nint windowHandle, string gameTitle, string exeFile) {
            currentSession.Pid = pid;
            currentSession.WindowHandle = windowHandle;
            currentSession.GameTitle = gameTitle;
            currentSession.Exe = exeFile;
            currentSession.IsIdle = false;
            currentSession.ForceDisplayCapture = false;
            Logger.WriteLine($"Session switched to [{pid}][{gameTitle}]");
        }

        public static void SetCurrentSession(int pid, nint windowHandle, string gameTitle, string exeFile, bool forceDisplayCapture = false, bool byShortcut = false) {
            if (!SessionGate.CanReplace(IsRecording, IsPreRecording, IsRestarting, byShortcut)) {
                Logger.WriteLine($"Cannot set current session, active recording session in progress [{currentSession.Pid}][{currentSession.GameTitle}]");
                return;
            }
            currentSession = new Session(pid, windowHandle, gameTitle, exeFile, forceDisplayCapture);
        }

        public static Session GetCurrentSession() {
            return currentSession;
        }

        private static async Task<bool> GetGoodWindowHandle() {
            // the desktop has no window to wait for
            if (currentSession.IsIdle) return true;
            int retryAttempt = 0;
            while ((DetectionService.HasBadWordInClassName(currentSession.WindowHandle) || currentSession.WindowHandle == IntPtr.Zero) && retryAttempt < maxRetryAttempts) {
                Logger.WriteLine($"Waiting to retrieve process handle... retry attempt #{retryAttempt}");
                await Task.Delay(retryInterval);
                retryAttempt++;
                // alternate on retry attempts, one or the other might get us a better handle
                currentSession.WindowHandle = WindowService.GetWindowHandleByProcessId(currentSession.Pid, retryAttempt % 2 == 1);
            }
            if (retryAttempt >= maxRetryAttempts) {
                return false;
            }
            return true;
        }

        private static bool HandleManualRecord() {
            if (WindowService.GetForegroundWindow(out int processId, out nint hwid)) {
                if (processId != 0 || hwid != 0) {
                    WindowService.GetExecutablePathFromProcessId(processId, out string executablePath);
                    if (DetectionService.AutoDetectGame(processId, executablePath, hwid, autoRecord: false)) return true;
                    // never the session that was there before: it is of another game, perhaps closed already
                    Logger.WriteLine($"The shortcut was used on a program that is not recorded: [{processId}][{executablePath}]");
                    string program = Path.GetFileNameWithoutExtension(executablePath);
                    Notify.Balloon(string.IsNullOrEmpty(program)
                        ? T("This program is not a game that can be recorded. Switch to the game and press the shortcut again.")
                        : T("{0} is not a game that can be recorded. Switch to the game and press the shortcut again.", program), T("Not recording"));
                    return false;
                }
                return false;
            }
            return false;
        }

        private static bool SetSessionDetails() {
            string dir = Path.Join(GetPlaysFolder(), "/" + MakeValidFolderNameSimple(currentSession.GameTitle) + "/");
            try {
                Directory.CreateDirectory(dir);
            }
            catch (Exception e) {
                WebMessage.DisplayModal(T("Unable to create folder {0}. Do you have permission to create it?", dir.Replace('\\', '/')), T("Recording Error"), "warning");
                Logger.WriteLine(e.ToString());
                return false;
            }
            string videoNameTimeStamp = DateTime.Now.ToString("yyyy_MM_dd_HH_mm_ss");

            FileFormat currentFileFormat = SettingsService.Settings.captureSettings.fileFormat ?? (new FileFormat("mp4", "MP4 (.mp4)", true));
            Logger.WriteLine($"Output file format: " + currentFileFormat.ToString());
            currentSession.VideoSavePath = Path.Join(dir, videoNameTimeStamp + "-ses." + currentFileFormat.GetFileExtension());
            return true;
        }

        //[STAThread]
        public static async void StartRecording(bool manual) {
            if (IsRecording || IsPreRecording) {
                Logger.WriteLine($"Cannot start recording, already recording [{currentSession.Pid}][{currentSession.GameTitle}]");
                return;
            }

            IsPreRecording = true;
            bool result = true;

            if (manual) result = HandleManualRecord();
            if (result) result = await GetGoodWindowHandle();
            if (result) result = SetSessionDetails();
            if (result) result = await ActiveRecorder.StartRecording();
            Logger.WriteLine("Start Success: " + result);
            Logger.WriteLine("Still allowed to record: " + (!IsRecording && result));
            if (!IsRecording && result) {
                Logger.WriteLine("Current Session PID: " + currentSession.Pid);

                startTime = DateTime.Now;
                HighlightService.ResetSession();
                ClipRequestService.Reset();
                SourceSwitchService.OnSessionStarted();
                recordingTimer.Elapsed += OnTimedEvent;
                recordingTimer.Start();

                Logger.WriteLine($"Start Recording: {currentSession.Pid}, {currentSession.GameTitle}");
                IsRecording = true;
                IsPreRecording = false;
                if (manual) StoppedByUser.Release(currentSession.Pid);
                GameInFocus = true;

                if (SettingsService.Settings.captureSettings.useRecordingStartSound) {
                    Functions.PlaySound(Functions.GetResourcesFolder() + "start_recording.wav");
                }
                if (RestartPending) {
                    RestartPending = false;
                    RestartRecording();
                }
            }
            if (!result) {
                // recorder failed to start properly so lets restart the currentSession Pid
                currentSession.Pid = 0;
            }
            IsPreRecording = false;
        }

        private static void OnTimedEvent(object source, ElapsedEventArgs e) {
            if (!IsStopping) {
                WebMessage.DisplayToast("Recording", currentSession.GameTitle, "", "none", GetTotalRecordingTimeInSeconds());
            }
        }

        public static readonly StoppedGames StoppedByUser = new();

        public static async void StopRecording(bool user = false) {
            await StopRecordingAsync(user);
        }

        public static async Task StopRecordingAsync(bool user = false) {
            RestartPending = false;
            if (!IsRecording) {
                Logger.WriteLine($"Cannot stop recording, no recording in progress");
                return;
            }
            IsStopping = true;

            // a replay buffer recording writes no file when it stops, so the auto clips that are
            // still waiting for their window (the game closed, or the user stopped) are saved first
            await HighlightService.FlushAsync(user ? FlushReason.Stopped : FlushReason.GameClosed);

            bool error = await ActiveRecorder.StopRecording();

            if (error) {
                Logger.WriteLine("Warning: ActiveRecorder did not successfully stopped recording!");
            }

            if (user) {
                Logger.WriteLine("User-initiated stop recording.");
            }

            if (IsRecording || user || error) {
                recordingTimer.Elapsed -= OnTimedEvent;
                recordingTimer.Stop();
                Logger.WriteLine($"Stop Recording: {currentSession.Pid}, {currentSession.GameTitle}");
                // before IsRecording changes: from there on an event of the window could start it again
                if (user) StoppedByUser.Stop(currentSession.Pid, currentSession.Exe);
                currentSession.Pid = 0;
                WebMessage.DestroyToast("Recording");
                IsRecording = false;
                IsStopping = false;
                SourceSwitchService.OnSessionEnded();
                HighlightService.EndSession();
                StorageService.ManageStorage();
            }
        }

        public static async void RestartRecording() {
            if (!IsRecording || IsRestarting) {
                Logger.WriteLine($"Cannot restart recording, no recording in progress or already restarting [{currentSession.Pid}][{currentSession.GameTitle}]");
                return;
            }
            IsRestarting = true;
            RestartPending = false;

            // the new file measures its time from a new startTime, so what is waiting is saved before
            await HighlightService.FlushAsync(FlushReason.Restart);

            bool stopResultError = await ActiveRecorder.StopRecording();
            bool newSession = SetSessionDetails();
            bool startResult = false;
            if (newSession) startResult = await ActiveRecorder.StartRecording();

            if (!stopResultError && startResult) {
                // The restart writes to a new video file, so timestamps (bookmarks, toast
                // timer) must be measured from now - not from the original session start.
                startTime = DateTime.Now;
                HighlightService.ResetSession();
                Logger.WriteLine("Recording restart successful");
            }
            else {
                Logger.WriteLine($"Issue trying to restart recording. Could stop {!stopResultError}, could start {startResult}");
                StopRecording(); //Better to fully stop than end in a limbo state
            }
            IsRestarting = false;
        }

        public static void LostFocus() {
            GameInFocus = false;
            ActiveRecorder.LostFocus();
        }

        public static void GainedFocus() {
            GameInFocus = true;
            ActiveRecorder.GainedFocus();
        }

        public static int GetTotalRecordingTimeInSeconds() {
            return (int)(DateTime.Now - startTime).TotalSeconds;
        }
        public static double GetTotalRecordingTimeInSecondsWithDecimals(DateTime? dateTime = null) {
            if (dateTime == null) dateTime = DateTime.Now;

            return (dateTime.Value - startTime).TotalMilliseconds / 1000;
        }
    }
}