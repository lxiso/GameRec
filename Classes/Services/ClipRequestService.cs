using RePlays.Capture;
using RePlays.Utils;
using System;
using System.Collections.Concurrent;
using static RePlays.Identity.Texts;

namespace RePlays.Services {
    // a press of a clip shortcut, on the thread of the input hook: it only checks that a clip can be made,
    // takes the moment of the press and hands it to the highlight queue, which saves the replay buffer
    // once for every press of the same moment and cuts each one out of it
    public static class ClipRequestService {
        // a held or bounced key must not make two clips
        private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(2);
        private static readonly ConcurrentDictionary<string, DateTime> lastPress = new();

        public static void Press(string shortcutId, int seconds) {
            DateTime now = DateTime.Now;
            if (!RecordingService.IsRecording || !HighlightService.ReplayBufferRecording) {
                Logger.WriteLine($"Clip shortcut {shortcutId} ignored, there is no replay buffer recording");
                Notify.Toast(T("Clip shortcuts need a recording with the replay buffer on"), T("Clip"));
                return;
            }
            if (lastPress.TryGetValue(shortcutId, out var last) && now - last < Debounce) return;
            lastPress[shortcutId] = now;

            // the clip belongs to the game that is on at this moment, not at the moment its file is written
            string game = RecordingService.GetCurrentSession().GameTitle;
            Functions.PlaySound(Functions.GetResourcesFolder() + "bookmark.wav");
            Logger.WriteLine($"Clip shortcut {shortcutId} ({(seconds <= 0 ? "full" : seconds + " s")}) at {now:HH:mm:ss.fff}");
            HighlightService.RequestClip(new ClipRequest(Guid.NewGuid().ToString("N"), shortcutId, seconds, now, game));
        }

        public static void Reset() => lastPress.Clear();
    }

    // one place for the messages shown to the user, so that what is shown does not depend on the window
    // being open: while the window is closed to the tray there is no web view to receive a toast, and the
    // notice goes to the tray balloon
    public static class Notify {
        // true when the notice was shown as a tray balloon, which is what happens while the window is
        // closed to the tray (there is no page to receive it). withWindow: even with the window open, for a
        // notice to someone who is looking at another program
        public static bool TryBalloon(string title, string message, bool withWindow = false) {
#if WINDOWS
            try {
                var webView = WindowsInterface.webView2;
                bool hasWebView = webView != null && !webView.IsDisposed;
                if ((withWindow || !hasWebView) && WindowsInterface.Instance != null && !WindowsInterface.Instance.IsDisposed) {
                    WindowsInterface.Instance.Invoke(new Action(() => WindowsInterface.Instance.DisplayNotification(title, message)));
                    return true;
                }
            }
            catch (Exception e) {
                Logger.WriteLine("Could not show the tray balloon: " + e.Message);
            }
#endif
            return false;
        }

        public static void Balloon(string message, string title) {
            string clean = message.Replace('"', '\'').Replace('\\', '/');
            if (!TryBalloon(title, clean, withWindow: true)) WebMessage.DisplayModal(clean, title, "none");
        }

        public static void Toast(string message, string title) {
            string clean = message.Replace('"', '\'').Replace('\\', '/');
            if (TryBalloon(title, clean)) return;
            WebMessage.DisplayModal(clean, title, "none");
        }
    }
}