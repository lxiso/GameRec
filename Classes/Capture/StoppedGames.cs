using System;
using System.Collections.Concurrent;

namespace RePlays.Capture {
    // the games whose recording the user stopped. Their windows are still there, and any event of one (a resize,
    // the focus coming back) would be taken for a game that just opened and start the recording again. So each of
    // them does not start by itself until it is closed; the shortcut that starts a recording still works
    public sealed class StoppedGames {
        readonly ConcurrentDictionary<int, string> stopped = new();

        // pid 0 is the desktop, which is no game
        public void Stop(int pid, string exe) {
            if (pid != 0) stopped[pid] = exe ?? "";
        }

        public bool Holds(int pid, string exe) {
            if (!stopped.TryGetValue(pid, out string stoppedExe)) return false;
            // the path is empty when an anti-cheat does not let it be read, which says nothing against it
            if (stoppedExe == "" || string.IsNullOrEmpty(exe) || string.Equals(stoppedExe, exe, StringComparison.OrdinalIgnoreCase)) return true;
            // an id that now belongs to another program was given again by the system, after the game was closed
            Release(pid);
            return false;
        }

        // the game was closed, or the user started to record it again
        public void Release(int pid) => stopped.TryRemove(pid, out _);
    }
}
