using System;
using System.Collections.Generic;
using System.IO;

namespace RePlays.Identity {
    // brings the data (settings, library, projects) of the app under its former name, or else of an installed RePlays, to
    // the folder of ReClutch, once. The other app may still be in use: nothing of it is changed or removed, and what it
    // has open is read all the same
    public static class DataFolderImport {
        // copied last. A copy that was interrupted has none, so the next start does it again
        public const string SettingsFile = "userSettings.json";

        // made again when they are needed
        static readonly HashSet<string> notCopied = new(StringComparer.OrdinalIgnoreCase) { "logs.txt", "preview-cache" };
        // the profile of the interface. An open app holds some of its files so that nobody else can read them, and the
        // copy works without them
        const string WebViewProfile = "EBWebView";

        // the first folder with data is the one used, even when it could not be copied: an older one would take its place
        // for good, because this is only done while there are no settings
        public static string RunFirst(IEnumerable<string> sources, string destination) {
            foreach (string source in sources) {
                if (Run(source, destination) is { } done) return done;
            }
            return null;
        }

        // null when there was nothing to do, otherwise what to write to the log
        public static string Run(string source, string destination) {
            if (File.Exists(Path.Combine(destination, SettingsFile))) return null;
            if (!File.Exists(Path.Combine(source, SettingsFile))) return null;
            try {
                int skipped = 0;
                Copy(source, destination, top: true, optional: false, ref skipped);
                CopyFile(Path.Combine(source, SettingsFile), Path.Combine(destination, SettingsFile));
                string note = skipped == 0 ? "" : $" ({skipped} files of the interface profile were in use and left out)";
                return $"Copied the data from {source} to {destination}{note}";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return $"Could not copy the data from {source} to {destination}: {e.Message}";
            }
        }

        static void Copy(string source, string destination, bool top, bool optional, ref int skipped) {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.EnumerateFiles(source)) {
                string name = Path.GetFileName(file);
                if (top && (notCopied.Contains(name) || name.Equals(SettingsFile, StringComparison.OrdinalIgnoreCase))) continue;
                try {
                    CopyFile(file, Path.Combine(destination, name));
                }
                catch (Exception e) when (optional && e is (IOException or UnauthorizedAccessException)) {
                    skipped++;
                }
            }
            foreach (string folder in Directory.EnumerateDirectories(source)) {
                string name = Path.GetFileName(folder);
                if (top && notCopied.Contains(name)) continue;
                bool profile = top && name.Equals(WebViewProfile, StringComparison.OrdinalIgnoreCase);
                Copy(folder, Path.Combine(destination, name), false, optional || profile, ref skipped);
            }
        }

        // File.Copy refuses a file that another program has open for writing
        static void CopyFile(string source, string destination) {
            using var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var to = new FileStream(destination, FileMode.Create, FileAccess.Write);
            from.CopyTo(to);
        }
    }
}
