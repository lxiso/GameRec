using System;
using System.Threading.Tasks;

namespace RePlays.Highlights {
    // decides when a replay buffer save is really finished. libobs saves in the background: the
    // "saved" signal and the path that get_last_replay reports both arrive some time after the
    // request, and a signal can belong to an earlier save. The file counts once the path differs
    // from the one of before the request, whatever the signal says. The recorder supplies the
    // libobs calls, so this is testable without it
    public static class ReplaySaveConfirmer {
        public const int FallbackAfterMs = 2000;
        public const int TimeoutMs = 15000;
        public const int PollMs = 100;

        // arm returns a task that completes with the next "saved" signal. Returns null on timeout
        public static async Task<string> WaitForNewFileAsync(
            Func<string> getLastPath, string previousPath, Func<Task> arm, Func<int, Task> delay, Func<long> elapsedMs) {
            var signal = arm();
            bool signalSeen = false;
            while (true) {
                long elapsed = elapsedMs();
                if (signal.IsCompleted) {
                    // possibly the signal of an earlier save: keep looking at the path only
                    signalSeen = true;
                    signal = arm();
                }
                // without the signal (not confirmed for the libobs build in use) a changed path
                // after a short wait is taken instead
                if (signalSeen || elapsed > FallbackAfterMs) {
                    string path = getLastPath();
                    if (!string.IsNullOrEmpty(path) && path != previousPath) return path;
                }
                if (elapsed > TimeoutMs) return null;
                await delay(PollMs);
            }
        }
    }
}
