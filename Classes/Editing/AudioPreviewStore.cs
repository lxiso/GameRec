using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace RePlays.Editing {
    // the names of what the preview cache holds and of the address it is served under. An id is 128 random bits in hex: it is
    // the only thing of a file that the address carries, and nothing else of the address is read as a path
    public static class AudioPreviewNames {
        // under /media/<token>/ (a name no game has, like the one of the references)
        public const string Prefix = ".pv";
        public const string Extension = ".m4a";

        static readonly Regex IdPattern = new("\\A[0-9a-f]{32}\\z", RegexOptions.CultureInvariant);
        static readonly Regex FilePattern = new("\\Apv-[0-9a-f]{32}(\\.part)?\\.m4a\\z", RegexOptions.CultureInvariant);

        public static bool IsId(string id) => id != null && IdPattern.IsMatch(id);
        public static string FinalName(string id) => "pv-" + id + Extension;
        public static string TempName(string id) => "pv-" + id + ".part" + Extension;

        // the only names the cache creates, and so the only ones it ever removes
        public static bool IsCacheFileName(string name) => name != null && FilePattern.IsMatch(name);

        // the id a file name of the cache carries, or null
        public static string IdOf(string name) => IsCacheFileName(name) ? name.Substring(3, 32) : null;

        // "/<id>.m4a", the address after the prefix. A path, a second segment or any other name is no address
        public static bool TryParseAddress(string subpath, out string id) {
            id = null;
            if (string.IsNullOrEmpty(subpath)) return false;
            string name = subpath[0] == '/' ? subpath.Substring(1) : subpath;
            if (!name.EndsWith(Extension, StringComparison.Ordinal)) return false;
            string candidate = name.Substring(0, name.Length - Extension.Length);
            if (!IsId(candidate)) return false;
            id = candidate;
            return true;
        }
    }

    public sealed class AudioPreviewStoreOptions {
        // the folder of the cache, chosen by the host (never by the interface). One level: its parent has to exist
        public required string Root { get; init; }
        // folders the cache must not be in or hold (the library, the references, the folder of the media being previewed)
        public Func<IEnumerable<string>> Forbidden { get; init; } = () => [];
        public IPathInspector Inspector { get; init; } = DiskPathInspector.Instance;
        public INoReplaceMover Mover { get; init; } = NoReplaceMover.Default;
        public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
        public bool? Windows { get; init; }
        // after a sharing violation on the final rename (antivirus, indexer)
        public int MaxMoveRetries { get; init; } = 3;
        public Action<int> Wait { get; init; } = attempt => Thread.Sleep(50 * attempt);
    }

    public readonly record struct PreviewSweepResult(int Removed, int Kept, IReadOnlyList<string> Errors);

    // The disk side of the preview cache: one folder owned by the application, kept apart from the library, the references and
    // every export destination. Ownership is a marker made with CreateNew (a folder that was there before, with anything in
    // it and no marker, is never adopted), and the cache only ever creates, moves or removes files whose names it made itself
    // (pv-<id>.m4a and pv-<id>.part.m4a, directly in the folder). Directories, links to directories and files with any other
    // name are not touched. A file is written under the .part name and becomes final by a rename that never replaces
    public sealed class AudioPreviewStore {
        // the former name of the app, kept so that the folders already on the disk are still recognized
        public const string MarkerName = ".gamerec-preview-cache.json";
        public const string MarkerKind = "gamerec-preview-cache";
        public const int MarkerVersion = 1;
        const int MaxMarkerBytes = 4096;

        readonly AudioPreviewStoreOptions options;
        readonly IPathInspector inspector;
        readonly bool windows;

        public AudioPreviewStore(AudioPreviewStoreOptions options) {
            this.options = options ?? throw new ArgumentNullException(nameof(options));
            inspector = options.Inspector;
            windows = options.Windows ?? OperatingSystem.IsWindows();
        }

        public string Root => options.Root;

        public static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

        public string TempPath(string id) => PathOf(AudioPreviewNames.IsId(id) ? AudioPreviewNames.TempName(id) : throw new ArgumentException("not a preview id", nameof(id)));
        public string FinalPath(string id) => PathOf(AudioPreviewNames.IsId(id) ? AudioPreviewNames.FinalName(id) : throw new ArgumentException("not a preview id", nameof(id)));

        string PathOf(string name) => Path.Combine(options.Root, name);

        StringComparison Comparison => windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        static string Full(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        bool Inside(string folder, string path) =>
            string.Equals(folder, path, Comparison) || path.StartsWith(folder + Path.DirectorySeparatorChar, Comparison);

        // The cache folder is there, owned by us and apart from every folder named (the host's, and the ones of this call).
        // Creates the folder (one level) and the marker the first time. Returns false with a reason for the log only
        public bool TryEnsureRoot(IEnumerable<string> alsoForbidden, out string why) {
            why = null;
            string root;
            try {
                if (string.IsNullOrWhiteSpace(options.Root) || !Path.IsPathFullyQualified(options.Root) || options.Root.Contains('\0')) {
                    why = "the cache folder is not an absolute path";
                    return false;
                }
                root = Full(options.Root);
                if (root.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("..")) {
                    why = "parent segment";
                    return false;
                }
                foreach (string folder in (options.Forbidden() ?? []).Concat(alsoForbidden ?? [])) {
                    if (string.IsNullOrWhiteSpace(folder)) continue;
                    string other = Full(folder);
                    if (Inside(other, root) || Inside(root, other)) {
                        why = "the cache folder overlaps a folder of the library or of the media";
                        return false;
                    }
                }

                var kind = inspector.Inspect(root);
                bool made = false;
                if (kind == PathEntryKind.Missing) {
                    string parent = Path.GetDirectoryName(root);
                    if (parent == null || inspector.Inspect(parent) != PathEntryKind.Directory) {
                        why = "the parent of the cache folder is not there";
                        return false;
                    }
                    Directory.CreateDirectory(root);
                    made = true;
                    if (!windows) File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    kind = inspector.Inspect(root);
                }
                if (kind != PathEntryKind.Directory) {
                    why = "the cache folder is " + kind.ToString().ToLowerInvariant();
                    return false;
                }
                if (!windows && (File.GetUnixFileMode(root) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0) {
                    why = "the cache folder can be written by others";
                    return false;
                }

                string marker = PathOf(MarkerName);
                switch (inspector.Inspect(marker)) {
                    case PathEntryKind.File:
                        if (!MarkerValid(marker)) {
                            why = "the marker of the cache folder is not ours";
                            return false;
                        }
                        return true;
                    case PathEntryKind.Missing:
                        // a folder that was there before, with something in it, is not ours to adopt
                        if (!made && Directory.EnumerateFileSystemEntries(root).Any()) {
                            why = "the cache folder exists, is not marked and is not empty";
                            return false;
                        }
                        return WriteMarker(marker, out why);
                    default:
                        why = "the marker of the cache folder is not a file";
                        return false;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PlatformNotSupportedException) {
                why = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        bool WriteMarker(string marker, out string why) {
            why = null;
            try {
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(new { kind = MarkerKind, version = MarkerVersion, pid = Environment.ProcessId, createdUtc = options.UtcNow().ToString("O") });
                using var file = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                file.Write(json, 0, json.Length);
                file.Flush(flushToDisk: true);
                return true;
            }
            catch (IOException) {
                // made by someone between the look and the create: it is ours only if it says so
                if (inspector.Inspect(marker) == PathEntryKind.File && MarkerValid(marker)) return true;
                why = "the marker of the cache folder is not ours";
                return false;
            }
        }

        static bool MarkerValid(string marker) {
            try {
                using var file = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (file.Length is 0 or > MaxMarkerBytes) return false;
                var bytes = new byte[file.Length];
                int read = 0;
                while (read < bytes.Length) {
                    int n = file.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) break;
                    read += n;
                }
                using var doc = JsonDocument.Parse(bytes.AsMemory(0, read));
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == MarkerKind;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) {
                return false;
            }
        }

        // the folder is ours (marked); nothing is created. For the sweep, which never touches a folder it does not own
        bool Owned() {
            try {
                return inspector.Inspect(options.Root) == PathEntryKind.Directory && inspector.Inspect(PathOf(MarkerName)) == PathEntryKind.File && MarkerValid(PathOf(MarkerName));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) {
                return false;
            }
        }

        // the temporary becomes the final file, without replacing anything. Returns the size, or null (the temporary is left for
        // the caller to remove)
        public long? Commit(string id, long maxBytes) {
            string temp = TempPath(id), final = FinalPath(id);
            if (inspector.Inspect(temp) != PathEntryKind.File) return null;
            long size;
            try {
                size = new FileInfo(temp).Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return null;
            }
            if (size <= 0 || size > maxBytes) return null;
            for (int attempt = 1; ; attempt++) {
                var moved = options.Mover.TryMove(temp, final);
                if (moved.Result == MoveStatus.Moved) return size;
                if (!moved.Transient || attempt > options.MaxMoveRetries) return null;
                options.Wait(attempt);
            }
        }

        // removes one file the cache made (either of its two names). True when it is gone (or never was)
        public bool Delete(string id) {
            // nothing but an id of the cache names a file of it (an id with a separator or ".." would leave the folder)
            if (!AudioPreviewNames.IsId(id)) return false;
            bool gone = true;
            foreach (string name in new[] { AudioPreviewNames.FinalName(id), AudioPreviewNames.TempName(id) }) {
                string path = PathOf(name);
                try {
                    var kind = inspector.Inspect(path);
                    if (kind == PathEntryKind.Missing) continue;
                    // a directory is not ours; a link goes, never its target (File.Delete removes the link itself)
                    if (kind == PathEntryKind.Directory) {
                        gone = false;
                        continue;
                    }
                    File.Delete(path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    gone = false;
                }
            }
            return gone;
        }

        public bool Exists(string id) => AudioPreviewNames.IsId(id) && inspector.Inspect(FinalPath(id)) == PathEntryKind.File;

        // Removes what is in the folder with a name of the cache, that nobody holds (isLive) and that is older than minAge.
        // Only the first level, only the names of the cache, never a directory, and nothing at all in a folder that is not marked
        public PreviewSweepResult Sweep(Func<string, bool> isLive, TimeSpan minAge) {
            var errors = new List<string>();
            int removed = 0, kept = 0;
            if (!Owned()) return new PreviewSweepResult(0, 0, errors);
            DateTime limit = options.UtcNow() - minAge;
            IEnumerable<string> entries;
            try {
                entries = Directory.EnumerateFileSystemEntries(options.Root).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                errors.Add(e.Message);
                return new PreviewSweepResult(0, 0, errors);
            }
            foreach (string entry in entries) {
                string name = Path.GetFileName(entry);
                string id = AudioPreviewNames.IdOf(name);
                if (id == null) continue;
                if (isLive(id)) {
                    kept++;
                    continue;
                }
                try {
                    var kind = inspector.Inspect(entry);
                    if (kind is PathEntryKind.Directory or PathEntryKind.Missing) {
                        kept++;
                        continue;
                    }
                    // the time of the entry itself: a link is not followed
                    DateTime written = kind == PathEntryKind.Link ? new FileInfo(entry).CreationTimeUtc : new FileInfo(entry).LastWriteTimeUtc;
                    if (written > limit) {
                        kept++;
                        continue;
                    }
                    File.Delete(entry);
                    removed++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    kept++;
                    errors.Add(name + ": " + e.GetType().Name);
                }
            }
            return new PreviewSweepResult(removed, kept, errors);
        }
    }
}
