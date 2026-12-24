using System;

namespace RePlays.Capture {
    // the game whose recording the user stopped. Its window is still there, and any event of it (a resize, the
    // focus coming back) would be taken for a game that just opened and start the recording again. So the game
    // does not start by itself until it is closed; the shortcut that starts a recording still works
    public sealed class StoppedGame {
        sealed record Process(int Pid, string Exe);
        volatile Process stopped;

        // pid 0 is the desktop, which is no game
        public void Stop(int pid, string exe) => stopped = pid == 0 ? null : new Process(pid, exe ?? "");

        public void Clear() => stopped = null;

        // an id that now belongs to another program was given again by the system, after the game was closed
        public bool Holds(int pid, string exe) {
            var game = stopped;
            if (game == null) return false;
            if (game.Pid != pid) return false;
            // the path is empty when an anti-cheat does not let it be read, which says nothing against it
            if (game.Exe == "" || string.IsNullOrEmpty(exe) || string.Equals(game.Exe, exe, StringComparison.OrdinalIgnoreCase)) return true;
            stopped = null;
            return false;
        }

        // a process ended: when it is the game, the same id is a new start from now on
        public void Closed(int pid) {
            if (stopped?.Pid == pid) stopped = null;
        }
    }
}
