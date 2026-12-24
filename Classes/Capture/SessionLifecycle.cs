using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RePlays.Capture {
    // the profile of the running session: fixed at its start, only the live part (clip shortcuts, keybinds)
    // follows the game on screen. TSettings is what the recorder reads (the app's CaptureSettings)
    public sealed class ProfileSessionState<TSettings> where TSettings : class {
        private readonly object sync = new();
        private TSettings settings;
        private ResolvedProfile profile;
        private string game;

        public TSettings Settings { get { lock (sync) return settings; } }
        public ResolvedProfile Profile { get { lock (sync) return profile; } }
        public string Game { get { lock (sync) return game; } }
        public bool Active { get { lock (sync) return profile != null; } }

        public void Begin(string gameName, ResolvedProfile resolved, TSettings sessionSettings) {
            lock (sync) {
                profile = resolved;
                game = gameName;
                settings = sessionSettings;
            }
        }

        // the game on screen changed: false when there is no session to change
        public bool Rebase(string gameName, ResolvedProfile next, out ResolvedProfile applied) {
            lock (sync) {
                if (profile == null) {
                    applied = next;
                    return false;
                }
                applied = SessionRebase.Apply(profile, next);
                profile = applied;
                game = gameName;
                return true;
            }
        }

        public void End() {
            lock (sync) {
                settings = null;
                profile = null;
                game = null;
            }
        }
    }

    // what a new game's profile may change inside a session that is already running. The output was created
    // with the buffer of the game the session began with, so a shortcut can only ask for what that buffer
    // holds, and only when the session was started to cut clips at all
    public static class SessionRebase {
        public static ResolvedProfile Apply(ResolvedProfile session, ResolvedProfile next) {
            var notices = new List<ProfileWarning>();
            var fitted = FitClips(session, next.Profile.ClipHotkeys, notices);
            var warnings = next.Warnings.Concat(notices).ToList();
            return new ResolvedProfile(
                session.Profile with { ClipHotkeys = fitted, Keybinds = next.Profile.Keybinds, BookmarkSavesClip = next.Profile.BookmarkSavesClip },
                session.Buffer, warnings, next.UsesOverrides) { Staging = session.Staging };
        }

        // the seconds the session's buffer can promise: its capacity, or its configured time when the
        // capacity could not be estimated (the same promise the session was started with)
        public static double PromisedSeconds(BufferSizing buffer) => buffer.Uncertain ? buffer.MaxTimeSec : buffer.CapacitySec;

        public static List<ClipHotkey> FitClips(ResolvedProfile session, IReadOnlyList<ClipHotkey> wanted, List<ProfileWarning> notices) {
            var result = new List<ClipHotkey>();
            double promised = PromisedSeconds(session.Buffer);
            foreach (var clip in wanted ?? []) {
                var c = clip.Clone();
                bool active = !c.disabled && c.keys.Length > 0;
                if (active) {
                    if (!session.Profile.UseReplayBuffer) {
                        c.disabled = true;
                        notices.Add(new ProfileWarning("clip_session_without_buffer", c.id, "this recording has no replay buffer, the shortcut works from the next recording"));
                    }
                    else if (!session.Staging) {
                        // the replays of this session are saved to the library, not to the staging folder the cuts need
                        c.disabled = true;
                        notices.Add(new ProfileWarning("clip_session_without_staging", c.id, "this recording started without clip shortcuts, the shortcut works from the next recording"));
                    }
                    else if (c.seconds > 0 && c.seconds > promised + 0.5) {
                        c.disabled = true;
                        notices.Add(new ProfileWarning("clip_exceeds_session_buffer", c.id, $"{c.seconds} s is more than the {promised:0} s buffer of this recording, the shortcut works from the next recording"));
                    }
                }
                result.Add(c);
            }
            return result;
        }
    }

    // who a recording is of can change until it runs, and only by who is starting it: a game detected meanwhile
    // does not take the place of the one that is starting, while the shortcut chooses its game after its own
    // start began. Without this the recording keeps the previous session, and does not end with the game
    public static class SessionGate {
        public static bool CanReplace(bool recording, bool starting, bool restarting, bool byShortcut) =>
            restarting || (!recording && (!starting || byShortcut));
    }

    // a start that leaves nothing behind: whatever the attempt opened is released when it does not end
    // started, whether it said no or threw, so the next attempt begins from a clean state
    public static class StartAttempt {
        public static async Task<bool> RunAsync(Func<Task<bool>> body, Action cleanup, Action<Exception> onError = null) {
            bool started = false;
            try {
                started = await body();
            }
            catch (Exception e) {
                onError?.Invoke(e);
            }
            finally {
                if (!started) {
                    try {
                        cleanup();
                    }
                    catch (Exception e) {
                        onError?.Invoke(e);
                    }
                }
            }
            return started;
        }
    }
}