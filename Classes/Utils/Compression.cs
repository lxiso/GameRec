using RePlays.Library;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using static RePlays.Utils.Functions;

namespace RePlays.Utils {
    public static class Compression {
        static Dictionary<int, double> fileTime = new Dictionary<int, double>();
        // next to the video, same extension. (it used to be the file name with ".mp4" or ".mkv" replaced, which for any
        // other extension was the video itself)
        public static string CompressedRelative(string relative) {
            string extension = Path.GetExtension(relative);
            return relative.Substring(0, relative.Length - extension.Length) + "-compressed" + extension;
        }

        public static void CompressFile(GuardedPath media, CompressClip data) {
            var compressed = MediaPathGuard.ResolveOrThrow(media.Root, CompressedRelative(media.Relative));
            string filePath = media.FullPath;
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
            process.Start();
            process.Exited += async (sender, e) => await p_ExitedAsync(sender, e, media, compressed, process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            fileTime.Add(process.Id, 0);

            WebMessage.DisplayToast(process.Id.ToString(), data.game, "Compressing", "none", (long)0, 100);
        }

        static void ffmpeg_input(string e, Process process, string game) {
            if (e == null)
                return;

            if (e.Contains("Duration: ")) {
                fileTime[process.Id] = TimeSpan.Parse(e.ToString().Trim().Substring(10, 11)).TotalSeconds;
            }

            if (e.Contains("frame=") && e.Contains("speed=") && !e.Contains("Lsize=")) {
                Logger.WriteLine(e);
                try {
                    WebMessage.DisplayToast(process.Id.ToString(), game, "Compressing", "none", Convert.ToInt32(TimeSpan.Parse(e.Trim().Substring(48, 11)).TotalSeconds), Convert.ToInt32(fileTime[process.Id]));
                }
                catch (Exception ex) {
                    Logger.WriteLine("Error: {}", ex.Message);
                }
            }
        }

        static async Task p_ExitedAsync(object sender, EventArgs e, GuardedPath original, GuardedPath compressed, Process process) {
            WebMessage.DestroyToast(process.Id.ToString());
            process.Kill();

            string filePathOriginal = original.FullPath;
            string filePathCompressed = compressed.FullPath;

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
                if (compressedFileSize == 0 || !string.IsNullOrWhiteSpace(output)) WebMessage.DisplayModal("Failed to compress the file", "Error", "warning");
                if (compressedFileSize > originalFileSize) WebMessage.DisplayModal("The compressed file turned out to be larger than the original file. We will keep the original file.", "Compression size", "warning");
                File.Delete(compressed.Revalidate().FullPath);
                return;
            }

            try {
                // the video is replaced by its compressed copy: checked again, a link could have appeared while it ran
                File.Delete(original.Revalidate().FullPath);
                File.Move(compressed.Revalidate().FullPath, filePathOriginal);
            }
            catch (Exception ex) {
                Logger.WriteLine($"Error: {ex.Message}");
                WebMessage.DisplayModal("Failed to compress the file", "Error", "warning");
                return;
            }

#if RELEASE && WINDOWS
            var t = await Task.Run(() => GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy, true));
#else
            var t = await Task.Run(() => GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy));
#endif

            Logger.WriteLine(t);
            WebMessage.SendMessage(t);

            WebMessage.DisplayModal("Successfully compressed the file from " + GetReadableFileSize(originalFileSize) + " to " + GetReadableFileSize(compressedFileSize), "Success", "success");

        }
    }
}