using System;
using System.IO;

namespace RePlays.Capture {
    // how an executable the user added by hand is compared with the one of a running process. Both
    // places that used to compare (the game check by full path, the non game check by file name) use
    // this, so an entry means the same thing in both
    public static class ExecutableMatcher {
        public static string Normalize(string path) {
            if (string.IsNullOrWhiteSpace(path)) return "";
            return path.Trim().Trim('"').Replace('\\', '/').ToLowerInvariant();
        }

        public static string FileName(string path) {
            string n = Normalize(path);
            int slash = n.LastIndexOf('/');
            return slash >= 0 ? n[(slash + 1)..] : n;
        }

        // an entry that has a folder must be the same file; an entry that is only a name (game.exe)
        // matches that file wherever it is
        public static bool Matches(string stored, string candidate) {
            string s = Normalize(stored);
            string c = Normalize(candidate);
            if (s.Length == 0 || c.Length == 0) return false;
            if (s == c) return true;
            bool storedIsName = !s.Contains('/');
            return storedIsName && s == FileName(c);
        }

        // the entry that a path typed or chosen by the user becomes. A bare name stays a name
        public static string ToEntry(string input) {
            string trimmed = (input ?? "").Trim().Trim('"');
            if (trimmed.Length == 0) return "";
            return trimmed.ToLowerInvariant();
        }

        public static string DisplayName(string entry) {
            string n = (entry ?? "").Replace('\\', '/');
            int slash = n.LastIndexOf('/');
            return Path.GetFileName(slash >= 0 ? n : "/" + n);
        }
    }
}