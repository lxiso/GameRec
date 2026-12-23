using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RePlays.Library {
    // the small rules of what the user can type into the library
    public static class LibraryTags {
        public const int MaxLength = 32;
        public const int MaxPerItem = 20;

        // trimmed, lower case, inner spaces collapsed to one. Null when it is not a tag: empty, too long, has a comma, or
        // starts with '#'
        public static string Normalize(string tag) {
            if (tag == null) return null;
            string text = Regex.Replace(tag.Trim(), @"\s+", " ").ToLowerInvariant();
            if (text.Length == 0 || text.Length > MaxLength) return null;
            if (text.Contains(',') || text[0] == '#') return null;
            // control characters make a tag that cannot be seen or typed again
            if (text.Any(char.IsControl)) return null;
            return text;
        }
    }

    public static class LibraryTitles {
        public const int MaxLength = 200;

        // null clears the title (back to the name of the file); false when it cannot be one
        public static bool TryNormalize(string title, out string normalized) {
            normalized = null;
            if (title == null) return true;
            string text = Regex.Replace(title.Trim(), @"\s+", " ");
            if (text.Any(char.IsControl) || text.Length > MaxLength) return false;
            normalized = text.Length == 0 ? null : text;
            return true;
        }
    }

    // what cannot be in the name of a file or folder. The same on every system: on Linux only '/' is refused by the system
    // itself, but the recordings may be on a disk that Windows also reads, or be copied to one
    public static class PortableNames {
        const string Refused = "<>:\"/\\|?*";

        public static bool IsRefused(char c) => char.IsControl(c) || Refused.Contains(c);
    }

    public static class GameNames {
        public const int MaxLength = 100;
        static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];

        // a name for the folder of a game: what the user typed without what a folder cannot hold. Null when nothing usable is
        // left, or when it would be a folder of the application (.thumbs, .trash) or a way up
        public static string Sanitize(string name) {
            if (string.IsNullOrWhiteSpace(name)) return null;
            var text = new StringBuilder();
            foreach (char c in name.Trim()) {
                if (PortableNames.IsRefused(c)) continue;
                text.Append(c);
            }
            string result = text.ToString().Trim().TrimEnd('.', ' ');
            if (result.Length == 0 || result.Length > MaxLength) return null;
            if (result[0] == '.') return null; // .thumbs, .trash, .staging, "..": the folders of the application and the way up
            string stem = result.Split('.')[0].TrimEnd(' ');
            if (Reserved.Contains(stem, StringComparer.OrdinalIgnoreCase)) return null;
            return result;
        }
    }

    public static class NameCollision {
        static readonly Regex Suffixed = new(@"^(?<stem>.*?)(?<suffix>-(ses|man|clp|shot|imp))$", RegexOptions.CultureInvariant);

        // the number goes before the suffix of the kind (x_2-ses.mp4, as the app names the clips it makes in the same
        // second): after it, the name would no longer say what the file is
        public static string Next(string fileName, Func<string, bool> exists) {
            if (!exists(fileName)) return fileName;
            string extension = Path.GetExtension(fileName);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            var match = Suffixed.Match(stem);
            string head = match.Success ? match.Groups["stem"].Value : stem;
            string tail = match.Success ? match.Groups["suffix"].Value : "";
            for (int i = 2; i < 10000; i++) {
                string candidate = head + "_" + i + tail + extension;
                if (!exists(candidate)) return candidate;
            }
            throw new IOException("no free name");
        }
    }

    public static class RestoredName {
        static readonly Regex Suffixed = new(@"^(?<stem>.*?)(?<suffix>-(ses|man|clp|shot|imp))$", RegexOptions.CultureInvariant);

        // a media that comes back where another one is: it is not put over it. The mark goes before the suffix of the kind, so
        // that the name still says what the file is (x_restored-ses.mp4, then x_restored_2-ses.mp4)
        public static string Next(string fileName, Func<string, bool> exists) {
            if (!exists(fileName)) return fileName;
            string extension = Path.GetExtension(fileName);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            var match = Suffixed.Match(stem);
            string head = match.Success ? match.Groups["stem"].Value : stem;
            string tail = match.Success ? match.Groups["suffix"].Value : "";
            for (int i = 1; i < 10000; i++) {
                string candidate = head + "_restored" + (i == 1 ? "" : "_" + i) + tail + extension;
                if (!exists(candidate)) return candidate;
            }
            throw new IOException("no free name");
        }
    }

    // which session a clip came from: written down by the producers (the file name of the session, in the clip's
    // sidecar) and, for the clips from before that, inferred from the time, and marked as inferred
    public static class ParentLinker {
        // returns the records that changed. Never touches a record that is a parent already or that the user linked
        public static List<MediaRecord> Resolve(IReadOnlyList<MediaRecord> records) {
            var changed = new List<MediaRecord>();
            // where the file system tells two folder names apart, so does the library
            var names = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var sessionsByFolder = records
                .Where(r => r.State == ItemState.Ok && r.Kind == MediaKind.Session)
                .GroupBy(r => Folder(r), names)
                .ToDictionary(g => g.Key, g => g.ToList(), names);

            foreach (var clip in records.Where(r => r.Kind is MediaKind.Clip or MediaKind.Replay or MediaKind.AutoClip)) {
                if (clip.ParentId != null && !clip.ParentInferred) continue; // written by a producer
                if (!sessionsByFolder.TryGetValue(Folder(clip), out var sessions)) {
                    if (clip.ParentId != null && clip.ParentInferred) Change(changed, clip, null, false);
                    continue;
                }
                string parentId = null;
                bool inferred = false;
                if (!string.IsNullOrEmpty(clip.ParentFile)) {
                    var named = sessions.FirstOrDefault(s => string.Equals(s.Rel.Substring(s.Rel.LastIndexOf('/') + 1), clip.ParentFile, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                    parentId = named?.Id;
                }
                if (parentId == null) {
                    // the clip was taken while exactly one session of the same game was running
                    var running = sessions.Where(s => s.DurationSec is > 0 && s.CapturedAtUtc <= clip.CapturedAtUtc && clip.CapturedAtUtc <= s.CapturedAtUtc.AddSeconds(s.DurationSec.Value)).ToList();
                    if (running.Count == 1) {
                        parentId = running[0].Id;
                        inferred = true;
                    }
                }
                if (clip.ParentId != parentId || (parentId != null && clip.ParentInferred != inferred)) Change(changed, clip, parentId, inferred);
            }
            return changed;
        }

        static void Change(List<MediaRecord> changed, MediaRecord clip, string parentId, bool inferred) {
            var copy = clip.Clone();
            copy.ParentId = parentId;
            copy.ParentInferred = parentId != null && inferred;
            changed.Add(copy);
        }

        static string Folder(MediaRecord r) {
            int slash = r.Rel.LastIndexOf('/');
            return r.RootId + "|" + (slash < 0 ? "" : r.Rel.Substring(0, slash));
        }
    }
}
