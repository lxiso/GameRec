using RePlays.Capture;
using RePlays.Recorders;
using RePlays.Utils;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using static RePlays.Identity.Texts;
using static RePlays.Utils.Functions;

namespace RePlays.Services {
    // a picture of what is being recorded, saved in the library next to the videos of the game. The frame is
    // taken from the video pipeline of libobs (a raw video callback) at the size of the output, and turned into
    // a PNG by ffmpeg. That callback has not been run against a real libobs by the authors, so the shortcut and
    // this whole service are behind captureSettings.experimental "screenshot"; a screenshot needs a recording
    // or a buffer running (v1), since the video pipeline of libobs is what the frame comes from
    public static class ScreenshotService {
        private static readonly SemaphoreSlim gate = new(1, 1);
        private static DateTime last = DateTime.MinValue;

        public static bool Enabled => ProfileService.HasExperimental("screenshot");

        public static void Request() {
            if (!Enabled) return;
            if (DateTime.Now - last < TimeSpan.FromSeconds(1)) return;
            last = DateTime.Now;
            Task.Run(async () => {
                try {
                    await TakeAsync();
                }
                catch (Exception e) {
                    Logger.WriteLine("Screenshot failed: " + e);
                }
            });
        }

        public static async Task<string> TakeAsync() {
            if (!await gate.WaitAsync(0)) return null;
            try {
                if (!RecordingService.IsRecording || RecordingService.ActiveRecorder is not LibObsRecorder recorder) {
                    Notify.Toast(T("A screenshot needs a recording or the replay buffer running"), T("Screenshot"));
                    return null;
                }
                var session = RecordingService.GetCurrentSession();
                string game = string.IsNullOrWhiteSpace(session.GameTitle) ? "Game Unknown" : session.GameTitle;
                var taken = DateTime.Now;
                var frame = await recorder.CaptureFrameAsync();
                if (frame == null) {
                    Logger.WriteLine("[screenshot] no frame came from the video pipeline");
                    Notify.Toast(T("The screenshot could not be taken, no frame came in time"), T("Screenshot"));
                    return null;
                }

                string folder = Path.Join(GetPlaysFolder(), MakeValidFolderNameSimple(game));
                Directory.CreateDirectory(folder);
                string path = Path.Join(folder, taken.ToString("yyyy_MM_dd_HH_mm_ss") + "-shot.png");
                for (int n = 2; File.Exists(path); n++) path = Path.Join(folder, taken.ToString("yyyy_MM_dd_HH_mm_ss") + $"_{n}-shot.png");

                var (rgba, width, height) = frame.Value;
                if (!await WritePngAsync(rgba, width, height, path)) {
                    Notify.Toast(T("The screenshot could not be saved"), T("Screenshot"));
                    return null;
                }

                UpdateScreenshotMetadata(path, new ScreenshotInfo {
                    game = game,
                    takenAt = taken,
                    width = width,
                    height = height,
                    source = ProfileService.Current.sourceMode,
                });
                Logger.WriteLine($"[screenshot] saved {path}");
                Notify.Toast(T("Screenshot saved"), T("Screenshot"));
#if RELEASE && WINDOWS
                var t = Task.Run(() => GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy, true));
#else
                var t = Task.Run(() => GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy));
#endif
                _ = t.ContinueWith(h => WebMessage.SendMessage(h.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
                return path;
            }
            finally {
                gate.Release();
            }
        }

        // raw RGBA in, PNG out, through ffmpeg (a separate process, as everywhere else). The frame is fed to its
        // standard input, so nothing but the PNG is written to disk
        public static async Task<bool> WritePngAsync(byte[] rgba, int width, int height, string path) {
            string folder = GetFFmpegFolder();
            var info = new ProcessStartInfo {
                FileName = Path.Join(folder, "ffmpeg"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (string a in new[] { "-v", "error", "-y", "-f", "rawvideo", "-pix_fmt", "rgba", "-s", $"{width}x{height}", "-i", "-", "-frames:v", "1", path }) info.ArgumentList.Add(a);
            using var process = Process.Start(info);
            var stderr = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();
            try {
                await process.StandardInput.BaseStream.WriteAsync(rgba);
                process.StandardInput.Close();
            }
            catch (IOException e) {
                Logger.WriteLine("[screenshot] ffmpeg closed its input: " + e.Message);
            }
            await process.WaitForExitAsync();
            if (process.ExitCode != 0 || !File.Exists(path)) {
                Logger.WriteLine("[screenshot] ffmpeg failed: " + await stderr);
                return false;
            }
            return true;
        }
    }
}