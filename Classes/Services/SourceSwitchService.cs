using RePlays.Capture;
using RePlays.Highlights;
using RePlays.Recorders;
using RePlays.Utils;
using System;
using System.Threading;
using System.Threading.Tasks;
using static RePlays.Identity.Texts;

namespace RePlays.Services {
    // switching what is captured while the output stays open: another game, a window, the monitor. The
    // rules (the states, the order of the candidates, who a clip belongs to) are in RePlays.Capture and
    // tested; the part that talks to libobs (CaptureGraph in the recorder) has not been run against a
    // real libobs here, so everything in this class is behind captureSettings.experimental "sceneSwitch"
    // and is not offered in the interface
    public static class SourceSwitchService {
        private static readonly GameCandidateRegistry registry = new();
        private static readonly SemaphoreSlim gate = new(1, 1);
        private static SourceState state = SourceState.NoSession;
        private static CaptureTarget current;

        public static SourceSegmentLog Segments { get; } = new();

        public static bool SceneGraphEnabled => ProfileService.HasExperimental("sceneSwitch") && ProfileService.IsWindows;

        // true when a window that opens during a recording is worth looking at: to remember the game for the
        // shortcut, or because only the desktop is being captured and a game may take over
        public static bool WantsCandidates => SceneGraphEnabled || (RecordingService.IsRecording && RecordingService.GetCurrentSession().IsIdle);

        public static CaptureTarget Current => current;

        // a recording begins: the log of who was on screen starts with it
        public static void OnSessionStarted() {
            Segments.Reset();
            var session = RecordingService.GetCurrentSession();
            var kind = session.IsIdle || ProfileService.Current.sourceMode == "monitor" ? CaptureSourceKind.Monitor : CaptureSourceKind.Game;
            current = kind == CaptureSourceKind.Monitor ? MonitorTarget() : new CaptureTarget(CaptureSourceKind.Game, session.Pid, session.Exe, null, null, GameName: session.GameTitle);
            Segments.Record(0, kind, session.GameTitle);
            state = session.IsIdle ? SourceState.Idle : SourceState.Active;
        }

        public static void OnSessionEnded() {
            state = SourceState.NoSession;
            current = null;
        }

        public static CaptureTarget MonitorTarget() => new(CaptureSourceKind.Monitor, MonitorId: "primary", GameName: "Desktop");

        public static void AddCandidate(CaptureTarget game, nint windowHandle) {
            registry.Add(game);
            var session = RecordingService.GetCurrentSession();
            bool idle = RecordingService.IsRecording && session.IsIdle;
            var action = TransitionPolicy.OnGameDetected(RecordingService.IsRecording, idle, ProfileService.Current.transitionToGame, SceneGraphEnabled);
            Logger.WriteLine($"[switch] game seen while recording: {game.GameName} [{game.Pid}] -> {action}");
            switch (action) {
                case GameDetectedAction.SwitchInPlace:
                    Task.Run(() => SwitchAsync(game, windowHandle));
                    break;
                case GameDetectedAction.RestartOnGame:
                    Task.Run(async () => {
                        // the desktop recording ends (what it holds is its own file or buffer) and the game's starts
                        await RecordingService.StopRecordingAsync(false);
                        RecordingService.SetCurrentSession(game.Pid, windowHandle, game.GameName, game.Exe);
                        RecordingService.StartRecording(false);
                    });
                    break;
            }
        }

        public static void RemoveCandidate(int pid) => registry.Remove(pid);

        // the shortcut: monitor -> newest game -> older games -> monitor. One candidate is nothing to switch to
        public static void CycleSource() {
            if (!RecordingService.IsRecording) return;
            // a game that closed since it was seen is not somewhere to switch to
            foreach (var game in registry.Games) {
                try {
                    if (System.Diagnostics.Process.GetProcessById(game.Pid).HasExited) registry.Remove(game.Pid);
                }
                catch (Exception) {
                    registry.Remove(game.Pid);
                }
            }
            var next = registry.Next(current, MonitorTarget());
            if (next == null) {
                Notify.Toast(T("There is no other game to switch to"), T("Capture"));
                return;
            }
            Task.Run(() => SwitchAsync(next, 0));
        }

        public static async Task SwitchAsync(CaptureTarget target, nint windowHandle) {
            if (!SceneGraphEnabled) {
                Logger.WriteLine("[switch] refused, the scene graph is not enabled (captureSettings.experimental: sceneSwitch)");
                return;
            }
            if (!await gate.WaitAsync(0)) return;
            try {
                var recorder = RecordingService.ActiveRecorder as LibObsRecorder;
                var next = SourceStateMachine.Next(state == SourceState.Idle ? SourceState.Idle : state, SourceEvent.SwitchRequested);
                if (recorder == null || !recorder.SceneGraphActive || next == null || target.Key == current?.Key) return;
                var before = state;
                state = next.Value;

                // what is waiting for the old game is saved before it stops being on screen; the intake stays
                // open, the recording goes on
                await HighlightService.FlushAsync(FlushReason.SourceSwitch, closeIntake: false);

                bool ok = await recorder.SwitchSourceAsync(target, windowHandle);
                if (!ok) {
                    state = SourceStateMachine.Next(SourceState.Switching, SourceEvent.SwitchTimeout) ?? before;
                    Notify.Toast(T("The new source did not respond, the capture stays where it was"), T("Capture"));
                    return;
                }
                state = SourceStateMachine.Next(SourceState.Switching, SourceEvent.SwitchReady) ?? SourceState.Active;
                current = target;
                string game = target.GameName ?? "Desktop";
                // the start time of the recording does not change: the buffer or the file is the same one
                if (target.Kind == CaptureSourceKind.Monitor) {
                    RecordingService.SwitchSession(0, 0, game, null);
                    RecordingService.GetCurrentSession().IsIdle = target.GameName == "Desktop";
                }
                else {
                    RecordingService.SwitchSession(target.Pid, windowHandle, game, target.Exe);
                }
                Segments.Record(RecordingService.GetTotalRecordingTimeInSecondsWithDecimals(), target.Kind, game);
                ProfileService.Rebase(game);
                HotkeyRegistry.Reload();
                Logger.WriteLine($"[switch] now capturing {game} ({target.Kind})");
            }
            catch (Exception e) {
                Logger.WriteLine("[switch] failed: " + e);
            }
            finally {
                gate.Release();
            }
        }
    }
}