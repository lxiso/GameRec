using RePlays.Library;
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using static RePlays.Identity.Texts;
using static RePlays.Utils.Functions;

namespace RePlays.Utils {
    public static class Compression {
        static readonly ConcurrentDictionary<int, double> fileTime = new();
        // next to the video, same extension. (it used to be the file name with ".mp4" or ".mkv" replaced, which for any
        // other extension was the video itself)
        public static string CompressedRelative(string relative) {
            string extension = Path.GetExtension(relative);
            return relative.Substring(0, relative.Length - extension.Length) + "-compressed" + extension;
        }

        public static void CompressFile(GuardedPath media, CompressClip data) {
            var compressed = MediaPathGuard.ResolveOrThrow(media.Root, CompressedRelative(media.Relative));
            string filePath = media.FullPath;
            // a file that already has the name of the result is not ours to write over, or to delete if this fails
            if (File.Exists(compressed.FullPath)) {
                Logger.WriteLine("The video was not compressed: there is already a file with the name of the result");
                WebMessage.DisplayModal(T("Failed to compress the file"), T("Error"), "warning");
                return;
            }
            ProcessStartInfo startInfo = new ProcessStartInfo {
                FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (string argument in FfmpegArgs.Compress(filePath, data.quality, compressed.FullPath)) startInfo.ArgumentList.Add(argument);

            Process process = new Process {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };

            process.OutputDataReceived += (s, e) => ffmpeg_input(e.Data, process, data.game);
            process.ErrorDataReceived += (s, e) => ffmpeg_input(e.Data, process, data.game);
            process.Exited += async (sender, e) => {
                // nobody waits for this: what is not caught here closes the application
                try {
                    await p_ExitedAsync(media, compressed, process);
                }
                catch (Exception ex) {
                    Logger.WriteLine("The video could not be compressed: " + ex);
                    WebMessage.DisplayModal(T("Failed to compress the file"), T("Error"), "warning");
                }
            };
            process.Start();
            fileTime[process.Id] = 0;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            WebMessage.DisplayToast(process.Id.ToString(), data.game, T("Compressing"), "none", (long)0, 100);
        }

        static void ffmpeg_input(string e, Process process, string game) {
            if (e == null)
                return;

            if (e.Contains("Duration: ")) {
                if (TimeSpan.TryParse(e.Trim().Substring(10).Split(',')[0], CultureInfo.InvariantCulture, out var length)) fileTime[process.Id] = length.TotalSeconds;
            }

            if (e.Contains("frame=") && e.Contains("speed=") && !e.Contains("Lsize=")) {
                if (FfmpegArgs.ProgressSeconds(e) is double done && fileTime.TryGetValue(process.Id, out double total))
                    WebMessage.DisplayToast(process.Id.ToString(), game, T("Compressing"), "none", Convert.ToInt32(done), Convert.ToInt32(total));
            }
        }

        static async Task p_ExitedAsync(GuardedPath original, GuardedPath compressed, Process process) {
            WebMessage.DestroyToast(process.Id.ToString());
            fileTime.TryRemove(process.Id, out _);

            string filePathOriginal = original.FullPath;
            string filePathCompressed = compressed.FullPath;

            if (process.ExitCode != 0 || !File.Exists(filePathCompressed)) {
                Logger.WriteLine($"The video could not be compressed: ffmpeg ended with {process.ExitCode}");
                if (File.Exists(filePathCompressed)) File.Delete(compressed.Revalidate().FullPath);
                WebMessage.DisplayModal(T("Failed to compress the file"), T("Error"), "warning");
                return;
            }

            long originalFileSize = new FileInfo(filePathOriginal).Length;
            long compressedFileSize = new FileInfo(filePathCompressed).Length;

            var startInfo = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffprobe"),
            };
            foreach (string argument in FfmpegArgs.Verify(filePathCompressed)) startInfo.ArgumentList.Add(argument);

            using var verifyProcess = Process.Start(startInfo);
            string output = verifyProcess.StandardOutput.ReadToEnd();
            Logger.WriteLine("Output: " + output);
            verifyProcess.WaitForExit();

            if (compressedFileSize > originalFileSize || compressedFileSize == 0 || !string.IsNullOrWhiteSpace(output)) {
                if (compressedFileSize == 0 || !string.IsNullOrWhiteSpace(output)) WebMessage.DisplayModal(T("Failed to compress the file"), T("Error"), "warning");
                if (compressedFileSize > originalFileSize) WebMessage.DisplayModal(T("The compressed file turned out to be larger than the original file. We will keep the original file."), T("Compression size"), "warning");
                File.Delete(compressed.Revalidate().FullPath);
                return;
            }

            try {
                // the video is replaced by its compressed copy: checked again, a link could have appeared while it ran
                MediaReplacer.Replace(original, compressed, RePlays.Capture.DiskFileOps.Instance);
            }
            catch (Exception ex) {
                Logger.WriteLine($"Error: {ex.Message}");
                WebMessage.DisplayModal(T("Failed to compress the file"), T("Error"), "warning");
                return;
            }

#if RELEASE && WINDOWS
            var t = await Task.Run(() => GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy, true));
#else
            var t = await Task.Run(() => GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy));
#endif

            Logger.WriteLine(t);
            WebMessage.SendMessage(t);

            WebMessage.DisplayModal(T("Successfully compressed the file from {0} to {1}", GetReadableFileSize(originalFileSize), GetReadableFileSize(compressedFileSize)), T("Success"), "success");

        }
    }
}