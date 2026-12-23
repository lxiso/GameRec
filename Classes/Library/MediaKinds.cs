using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RePlays.Library {
    public enum MediaKind { Session, Replay, Clip, AutoClip, Screenshot, Import, Montage, Project }
    public enum RootKind { Library, External }
    public enum MediaOrigin { Recorded, Imported, Watched }

    // what the library calls each file. The rules are the ones the listing has always had (the suffix of the name and
    // the extension), kept exactly, plus the kinds of this stage that have no producer yet
    public static class MediaKinds {
        // compared as the listing compares them: exact, so ".MP4" is not listed (it never was)
        public static readonly string[] VideoExtensions = [".mp4", ".mkv", ".mov", ".flv"];
        public const string ScreenshotExtension = ".png";

        // is this file one the listing shows (before looking at what the sidecar says)
        public static bool IsListed(string fileName) {
            string extension = Path.GetExtension(fileName);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            if (extension == ScreenshotExtension) return stem.EndsWith("-shot", StringComparison.Ordinal);
            if (!VideoExtensions.Contains(extension)) return false;
            return stem.EndsWith("-ses", StringComparison.Ordinal) || stem.EndsWith("-man", StringComparison.Ordinal) ||
                stem.EndsWith("-clp", StringComparison.Ordinal) || stem.EndsWith("-imp", StringComparison.Ordinal);
        }

        // a video of someone else's folder: any name, and the extension in any case (a recorder writes .MP4)
        public static bool IsVideoFile(string fileName) =>
            VideoExtensions.Contains(Path.GetExtension(fileName).ToLowerInvariant());

        // the working folder of an export job (.gamerec-export-<id>), and the files in it, are never media: the scan, the
        // watcher and the counts all step over it
        public const string ExportWorkspacePrefix = ".gamerec-export-";

        public static bool IsExportWorkspaceName(string name) =>
            name != null && name.StartsWith(ExportWorkspacePrefix, StringComparison.Ordinal);

        // a relative path (either separator) that goes through an export workspace folder
        public static bool IsInsideExportWorkspace(string relativePath) {
            if (string.IsNullOrEmpty(relativePath)) return false;
            foreach (string part in relativePath.Split('/', '\\')) {
                if (IsExportWorkspaceName(part)) return true;
            }
            return false;
        }

        static readonly string[] TransientExtensions = [".part", ".tmp", ".temp", ".crdownload", ".partial", ".download"];

        // what a program names a file it is still making. Such a file has a video extension only by accident (~clip.mp4),
        // and one that is a video in the end has the real name afterwards
        public static bool IsTransientName(string fileName) {
            if (fileName.StartsWith('~')) return true;
            string stem = Path.GetFileNameWithoutExtension(fileName);
            // clip.mp4.part has no video extension, clip.part.mp4 is a name some tools use while they write
            string inner = Path.GetExtension(stem).ToLowerInvariant();
            return inner.Length > 0 && TransientExtensions.Contains(inner);
        }

        // false when the file is not one the library knows
        public static bool TryClassify(string fileName, bool hasAutoClip, bool hasClip, RootKind root, MediaOrigin origin, out MediaKind kind) {
            kind = MediaKind.Session;
            if (!IsListed(fileName)) return false;
            string stem = Path.GetFileNameWithoutExtension(fileName);
            // what was brought in (an external folder, a copy made by the import) is never taken for what the app recorded
            if (root == RootKind.External || origin != MediaOrigin.Recorded || stem.EndsWith("-imp", StringComparison.Ordinal)) {
                kind = MediaKind.Import;
                return true;
            }
            if (Path.GetExtension(fileName) == ScreenshotExtension) {
                kind = MediaKind.Screenshot;
                return true;
            }
            if (stem.EndsWith("-ses", StringComparison.Ordinal) || stem.EndsWith("-man", StringComparison.Ordinal)) kind = MediaKind.Session;
            else if (hasAutoClip) kind = MediaKind.AutoClip;
            else if (hasClip) kind = MediaKind.Replay;
            else kind = MediaKind.Clip;
            return true;
        }

        // the game is the name of the folder the file is in, and for a file straight in the root, the root's own name:
        // that is what the listing has always done
        public static string GameOf(string relative, string rootFolderName) {
            int slash = relative.LastIndexOf('/');
            if (slash < 0) return rootFolderName;
            string directory = relative.Substring(0, slash);
            int previous = directory.LastIndexOf('/');
            return previous < 0 ? directory : directory.Substring(previous + 1);
        }
    }

    // the date of a media that does not change when the file is copied or moved: the one in its name, else the oldest of
    // the creation and the last write, else the last write
    public static class CapturedAt {
        static readonly Regex Underscored = new(@"^(\d{4})_(\d{2})_(\d{2})_(\d{2})_(\d{2})_(\d{2})", RegexOptions.CultureInvariant);
        static readonly Regex Spaced = new(@"^(\d{4})-(\d{2})-(\d{2}) (\d{2})-(\d{2})-(\d{2})", RegexOptions.CultureInvariant);

        // a creation date before this is the answer of a system that does not keep one (1601, 1970), not a date
        static readonly DateTime EarliestValid = new(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public static DateTime Resolve(string fileNameWithoutExtension, DateTime createdUtc, DateTime lastWriteUtc, TimeZoneInfo local) {
            if (TryFromName(fileNameWithoutExtension, local, out DateTime fromName)) return fromName;
            bool createdOk = createdUtc >= EarliestValid;
            bool writtenOk = lastWriteUtc >= EarliestValid;
            if (createdOk && writtenOk) return createdUtc < lastWriteUtc ? createdUtc : lastWriteUtc;
            if (writtenOk) return lastWriteUtc;
            return createdOk ? createdUtc : lastWriteUtc;
        }

        public static bool TryFromName(string name, TimeZoneInfo local, out DateTime utc) {
            utc = default;
            var match = Underscored.Match(name);
            if (!match.Success) match = Spaced.Match(name);
            if (!match.Success) return false;
            try {
                var wall = new DateTime(
                    int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture),
                    int.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[6].Value, CultureInfo.InvariantCulture),
                    DateTimeKind.Unspecified);
                // a time that does not exist (the hour skipped when the clocks go forward) is not trusted
                if (local.IsInvalidTime(wall)) return false;
                utc = TimeZoneInfo.ConvertTimeToUtc(wall, local);
                return true;
            }
            catch (Exception) {
                // a month 13, a 31st of February
                return false;
            }
        }
    }
}
