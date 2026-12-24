using Microsoft.Win32;
using RePlays.Services;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Integrations {
    // the replays the game writes are read with r6-dissect when the recording ends
    internal class RainbowSixIntegration : Integration {
        const string Releases = "https://api.github.com/repos/redraskal/r6-dissect/releases";
        const string SteamGameId = "359550";
        const string UbisoftGameId = "635";
        // the recording waits for this to be shown as finished
        static readonly TimeSpan ReadingLimit = TimeSpan.FromSeconds(60);

        static readonly string ToolFolder = Path.Combine(Functions.GetTempFolder(), "r6-dissect");
        static readonly string Tool = Path.Combine(ToolFolder, "r6-dissect.exe");
        static readonly string HashFile = Path.Combine(ToolFolder, "md5.txt");

        readonly CancellationTokenSource stop = new();
        Task preparing = Task.CompletedTask;

        public override Task Start() {
            preparing = Prepare();
            return preparing;
        }

        // without internet, or with a download that is not whole, the copy that is already there goes on being used
        async Task Prepare() {
            try {
                using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
                client.DefaultRequestHeaders.UserAgent.ParseAdd(RePlays.Identity.AppIdentity.UserAgent);
                using var releases = JsonDocument.Parse(await client.GetStringAsync(Releases, stop.Token));
                string version = releases.RootElement.EnumerateArray().First().GetProperty("tag_name").GetString();
                string zipUrl = $"https://github.com/redraskal/r6-dissect/releases/download/{version}/r6-dissect-{version}-windows-amd64.zip";
                string expected = (await client.GetStringAsync(zipUrl + ".md5", stop.Token)).Trim().ToLowerInvariant();
                if (File.Exists(Tool) && File.Exists(HashFile) && File.ReadAllText(HashFile).Trim() == expected) {
                    Logger.WriteLine($"r6-dissect {version} is already downloaded");
                    return;
                }

                Logger.WriteLine($"Downloading r6-dissect {version}");
                byte[] zip = await client.GetByteArrayAsync(zipUrl, stop.Token);
                string actual = Convert.ToHexString(MD5.HashData(zip)).ToLowerInvariant();
                if (actual != expected) throw new InvalidDataException($"the download is not whole (md5 {actual}, expected {expected})");
                Install(zip, actual);
                Logger.WriteLine($"r6-dissect {version} verified and extracted");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception e) {
                Logger.WriteLine($"Could not update r6-dissect, {(File.Exists(Tool) ? "using the copy already here" : "there is no copy of it")}: {e.Message}");
            }
        }

        // extracted next to it and only then put in place, so that there is always a whole copy
        static void Install(byte[] zip, string hash) {
            string fresh = ToolFolder + ".new";
            if (Directory.Exists(fresh)) Directory.Delete(fresh, true);
            using (var archive = new ZipArchive(new MemoryStream(zip))) archive.ExtractToDirectory(fresh);
            if (!File.Exists(Path.Combine(fresh, Path.GetFileName(Tool)))) throw new InvalidDataException("the download has no r6-dissect.exe");
            File.WriteAllText(Path.Combine(fresh, Path.GetFileName(HashFile)), hash);
            if (Directory.Exists(ToolFolder)) Directory.Delete(ToolFolder, true);
            Directory.Move(fresh, ToolFolder);
        }

        public override async Task Shutdown() {
            Logger.WriteLine("Shutting down Rainbow Six integration");
            stop.Cancel();
            await preparing;
            if (!File.Exists(Tool)) {
                Logger.WriteLine("r6-dissect.exe not found, the matches cannot be read");
                return;
            }
            string replays = FindReplayFolder();
            if (replays == null) {
                Logger.WriteLine("Could not find the MatchReplay folder of Rainbow Six");
                return;
            }

            var matches = Directory.GetDirectories(replays).Where(d => Directory.GetLastWriteTime(d) >= RecordingService.startTime).ToList();
            Logger.WriteLine($"{matches.Count} Rainbow Six matches are from this recording");
            using var limit = new CancellationTokenSource(ReadingLimit);
            foreach (string match in matches) {
                try {
                    await AddBookmarks(match, limit.Token);
                }
                catch (OperationCanceledException) {
                    Logger.WriteLine("Reading the Rainbow Six matches took too long, the rest is left out");
                    return;
                }
                catch (Exception e) {
                    Logger.WriteLine($"Could not read the Rainbow Six match {Path.GetFileName(match)}: {e.Message}");
                }
            }
        }

        static async Task AddBookmarks(string match, CancellationToken limit) {
            string output = Path.Combine(Functions.GetTempFolder(), $"match_{Guid.NewGuid():N}.json");
            try {
                string said = await RunTool(limit, match, "-o", output);
                if (!File.Exists(output)) throw new IOException("r6-dissect wrote nothing: " + said);
                var events = SiegeMatch.Read(await File.ReadAllTextAsync(output, limit), out int unreadable);
                if (events == null) throw new InvalidDataException("r6-dissect wrote something else");
                Logger.WriteLine($"Rainbow Six match {Path.GetFileName(match)}: {events.Count(e => e.IsKill)} kills, {events.Count(e => !e.IsKill)} deaths, {unreadable} rounds not read");
                foreach (var e in events) {
                    BookmarkService.AddBookmark(new Bookmark { type = e.IsKill ? Bookmark.BookmarkType.Kill : Bookmark.BookmarkType.Death }, e.At);
                }
            }
            finally {
                File.Delete(output);
            }
        }

        // straight, with no command line in between: the paths go as they are
        static async Task<string> RunTool(CancellationToken limit, params string[] arguments) {
            var info = new ProcessStartInfo(Tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            using var process = Process.Start(info);
            try {
                var output = process.StandardOutput.ReadToEndAsync(limit);
                var errors = process.StandardError.ReadToEndAsync(limit);
                await process.WaitForExitAsync(limit);
                return (await output + await errors).Trim();
            }
            catch (OperationCanceledException) {
                process.Kill(true);
                process.WaitForExit(2000);
                throw;
            }
        }

        // the game may have been in both stores: an entry left behind has no folder
        static string FindReplayFolder() => InstallFolders().Select(f => Path.Combine(f, "MatchReplay")).FirstOrDefault(Directory.Exists);

        static IEnumerable<string> InstallFolders() {
            if (ReadRegistry($@"SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\{UbisoftGameId}", "InstallDir") is string ubisoft) yield return ubisoft;
            if (ReadRegistry(@"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath") is not string steam) yield break;
            string libraries = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(libraries)) yield break;
            string library = SteamLibraries.FolderWith(File.ReadAllText(libraries), SteamGameId);
            if (library != null) yield return Path.Combine(library, "steamapps", "common", "Tom Clancy's Rainbow Six Siege");
        }

        static string ReadRegistry(string path, string name) {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            return key?.GetValue(name)?.ToString();
        }
    }
}
