using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Capture {
    public enum CaptureSourceKind { Game, Window, Monitor }

    // what a source is aimed at. Pid/Exe/Title/Class identify a game or a window; MonitorId a screen
    public sealed record CaptureTarget(CaptureSourceKind Kind, int Pid = 0, string Exe = null, string Title = null, string WindowClass = null, string MonitorId = null, string GameName = null) {
        // the source settings string libobs wants for a window: title:class:exe
        public string WindowString => $"{Escape(Title)}:{Escape(WindowClass)}:{Exe}";
        private static string Escape(string s) => (s ?? "").Replace(":", "#3A");
        public string Key => Kind == CaptureSourceKind.Monitor ? "monitor:" + MonitorId : $"{Kind}:{Pid}";
    }

    public static class SourceIds {
        // the libobs source id for a kind on a platform; null when none is verified
        public static string For(CaptureSourceKind kind, bool isWindows) => (kind, isWindows) switch {
            (CaptureSourceKind.Game, true) => "game_capture",
            (CaptureSourceKind.Window, true) => "window_capture",
            (CaptureSourceKind.Monitor, true) => "monitor_capture",
            (CaptureSourceKind.Game, false) => "xcomposite_input",
            (CaptureSourceKind.Window, false) => "xcomposite_input",
            _ => null,
        };
    }

    public enum SourceState { NoSession, Idle, Preparing, Active, Switching, Degraded, Failed, Ending }

    public enum SourceEvent {
        AppStarted,
        GameDetected,
        SourceReady,
        PrepareTimeout,
        FallbackApplied,
        NoFallback,
        SwitchRequested,
        SwitchReady,
        SwitchTimeout,
        WindowClosed,
        WindowBack,
        ProcessEnded,
        UserStopped,
        Ended,
    }

    // the states of §4.3. Null means the event does not apply in that state (it is ignored, never
    // acted on), which is what keeps a late timer or a repeated hotkey from corrupting a session
    public static class SourceStateMachine {
        public static SourceState? Next(SourceState state, SourceEvent ev, bool idleCapture = false, bool transitionToGame = true) {
            switch (state, ev) {
                case (SourceState.NoSession, SourceEvent.AppStarted): return idleCapture ? SourceState.Idle : SourceState.NoSession;
                case (SourceState.NoSession, SourceEvent.GameDetected): return SourceState.Preparing;
                case (SourceState.Idle, SourceEvent.GameDetected): return transitionToGame ? SourceState.Preparing : SourceState.Idle;
                case (SourceState.Preparing, SourceEvent.SourceReady): return SourceState.Active;
                case (SourceState.Preparing, SourceEvent.PrepareTimeout): return SourceState.Failed;
                case (SourceState.Failed, SourceEvent.FallbackApplied): return SourceState.Active;
                case (SourceState.Failed, SourceEvent.NoFallback): return SourceState.NoSession;
                case (SourceState.Active, SourceEvent.SwitchRequested): return SourceState.Switching;
                case (SourceState.Idle, SourceEvent.SwitchRequested): return SourceState.Switching;
                case (SourceState.Switching, SourceEvent.SwitchReady): return SourceState.Active;
                // the new source never came: the old one stays and the user is told
                case (SourceState.Switching, SourceEvent.SwitchTimeout): return SourceState.Active;
                case (SourceState.Active, SourceEvent.WindowClosed): return SourceState.Degraded;
                // the window closed while a switch was running: the switch is dropped, the old source is gone
                case (SourceState.Switching, SourceEvent.WindowClosed): return SourceState.Degraded;
                case (SourceState.Degraded, SourceEvent.WindowBack): return SourceState.Active;
                case (SourceState.Degraded, SourceEvent.FallbackApplied): return SourceState.Active;
                case (SourceState.Active, SourceEvent.ProcessEnded):
                case (SourceState.Degraded, SourceEvent.ProcessEnded):
                case (SourceState.Switching, SourceEvent.ProcessEnded):
                case (SourceState.Active, SourceEvent.UserStopped):
                case (SourceState.Degraded, SourceEvent.UserStopped):
                case (SourceState.Switching, SourceEvent.UserStopped):
                case (SourceState.Idle, SourceEvent.UserStopped):
                    return SourceState.Ending;
                case (SourceState.Ending, SourceEvent.Ended): return SourceState.NoSession;
                default: return null;
            }
        }
    }

    public enum GameDetectedAction {
        // the game replaces what is being captured, in place
        SwitchInPlace,
        // only the desktop was being captured and the output cannot change source: that recording ends
        // and the game's starts
        RestartOnGame,
        // it is remembered for the switch shortcut and nothing else changes
        RegisterOnly,
        // no session yet: start one on the game
        StartSession,
    }

    public static class TransitionPolicy {
        // what a game that shows up does. While only the desktop is captured (idleSession) and the
        // user wants the transition, the game takes over: in place with the scene graph (the output, the
        // file or the buffer go on), by ending the desktop recording and starting the game's without it.
        // A game that shows up while another game is being recorded is only remembered
        public static GameDetectedAction OnGameDetected(bool sessionRunning, bool idleSession, bool transitionToGame, bool sceneGraph) {
            if (!sessionRunning) return GameDetectedAction.StartSession;
            if (idleSession && transitionToGame) return sceneGraph ? GameDetectedAction.SwitchInPlace : GameDetectedAction.RestartOnGame;
            return GameDetectedAction.RegisterOnly;
        }
    }

    // the games the app recognised, kept even while another recording is running (§4.6)
    public sealed class GameCandidateRegistry {
        private readonly object sync = new();
        private readonly List<(CaptureTarget Target, long Order)> items = [];
        private long counter;

        public void Add(CaptureTarget game) {
            lock (sync) {
                items.RemoveAll(i => i.Target.Pid == game.Pid && game.Pid != 0);
                items.Add((game, ++counter));
            }
        }

        public void Remove(int pid) {
            lock (sync) items.RemoveAll(i => i.Target.Pid == pid);
        }

        public IReadOnlyList<CaptureTarget> Games {
            get {
                lock (sync) return items.OrderByDescending(i => i.Order).Select(i => i.Target).ToList();
            }
        }

        // the cycle is [the monitor, the newest game, ...older games] and then the monitor again. Null
        // means there is nothing to switch to (a single candidate)
        public CaptureTarget Next(CaptureTarget current, CaptureTarget monitor) {
            var games = Games;
            var cycle = new List<CaptureTarget>();
            if (monitor != null) cycle.Add(monitor);
            cycle.AddRange(games);
            if (cycle.Count < 2) return null;
            int index = cycle.FindIndex(c => c.Key == current?.Key);
            return cycle[(index + 1) % cycle.Count];
        }
    }

    public sealed class SourceSegment {
        public double t { get; set; }
        public string kind { get; set; }
        public string game { get; set; }
    }

    // who was on screen when, in the clock of the recording, so that a clip is given to the game
    // that was active at the moment of its press (not at the moment its file was written)
    public sealed class SourceSegmentLog {
        private readonly List<SourceSegment> segments = [];
        private readonly object sync = new();

        public void Reset() {
            lock (sync) segments.Clear();
        }

        public void Record(double t, CaptureSourceKind kind, string game) {
            lock (sync) {
                if (segments.Count > 0 && segments[^1].kind == kind.ToString() && segments[^1].game == game) return;
                segments.Add(new SourceSegment { t = Math.Max(0, t), kind = kind.ToString(), game = game });
            }
        }

        public IReadOnlyList<SourceSegment> Snapshot() {
            lock (sync) return segments.Select(s => new SourceSegment { t = s.t, kind = s.kind, game = s.game }).ToList();
        }

        public string GameAt(double t) {
            lock (sync) {
                SourceSegment found = null;
                foreach (var s in segments) {
                    if (s.t <= t + 1e-9) found = s;
                    else break;
                }
                return found?.game;
            }
        }

        // the segments that fall inside a clip [start, start+length], shifted to the clip's own time
        public IReadOnlyList<SourceSegment> ForClip(double start, double length) {
            lock (sync) {
                var result = new List<SourceSegment>();
                SourceSegment before = null;
                foreach (var s in segments) {
                    if (s.t <= start) before = s;
                    else if (s.t < start + length) result.Add(new SourceSegment { t = s.t - start, kind = s.kind, game = s.game });
                }
                if (before != null) result.Insert(0, new SourceSegment { t = 0, kind = before.kind, game = before.game });
                return result;
            }
        }
    }
}