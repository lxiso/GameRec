using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace RePlays.Library {
    // what is served of a file that is not in the recordings folder (an import by reference), and how the interface is told
    // where to fetch it. The address carries the id of the media and never a path: the path is found here, in the index, by
    // the host, and what is found is checked again before it is opened
    public static class ExternalMediaIds {
        static readonly Regex Shape = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);

        // ids are made by the host (a GUID without dashes); anything else in an address is not one of ours
        public static bool IsValid(string id) => id != null && Shape.IsMatch(id);
    }

    // what the resolver asks of the disk about one step of a path (a seam, so that a link or a slow volume can be put in a test)
    public interface IExternalFileInspector {
        // exists: the entry is there; link: it is a link of any kind (where it leads is not known)
        void Inspect(string path, bool directory, out bool exists, out bool link);
    }

    sealed class DiskInspector : IExternalFileInspector {
        public void Inspect(string path, bool directory, out bool exists, out bool link) {
            FileSystemInfo info = directory ? new DirectoryInfo(path) : new FileInfo(path);
            exists = info.Exists;
            link = exists && ExternalMediaResolver.IsLink(info);
        }
    }

    public enum ExternalResolution { Ok, Rejected, Gone }

    public sealed class ExternalMediaResolver {
        readonly JsonJournalStore store;
        readonly Func<string> thumbsFolder;
        readonly IExternalFileInspector inspector;

        public ExternalMediaResolver(JsonJournalStore store, Func<string> thumbsFolder, IExternalFileInspector inspector = null) {
            this.store = store;
            this.thumbsFolder = thumbsFolder;
            this.inspector = inspector ?? new DiskInspector();
        }

        // the file of the media, or null: not an id of ours, not a media, not in a folder the library reads, an extension that
        // is not a video, a root that is offline, a name the guard turns down, something that is not under the root, a link
        // (the file or a folder on the way) or no file. "Null" is all the caller learns, so that an address cannot be used to
        // ask what exists on the disk
        public string ResolveVideo(string mediaId) {
            if (!ExternalMediaIds.IsValid(mediaId)) return null;
            var record = store.Find(mediaId);
            if (record == null || record.State == ItemState.Missing) return null;
            var root = store.FindRoot(record.RootId);
            if (root == null || root.Kind != RootKind.External || root.State == RootState.Offline) return null;
            return Resolve(record, root, out string full) == ExternalResolution.Ok ? full : null;
        }

        // the same checks for a record and a root the caller already has (the worker of the pictures). Gone: the path is sound
        // and the file is not there; Rejected: the path, or something on the way, is not to be followed
        public ExternalResolution Resolve(MediaRecord record, LibraryRoot root, out string full) {
            full = null;
            if (!TryPlan(record, root, out string rootFull, out string[] parts, out string candidate)) return ExternalResolution.Rejected;

            // nothing below the root may be a link: where it leads is not known (the root itself is the user's choice)
            string current = rootFull;
            for (int i = 0; i < parts.Length; i++) {
                current = Path.Combine(current, parts[i]);
                bool last = i == parts.Length - 1;
                bool exists;
                bool link;
                try {
                    inspector.Inspect(current, !last, out exists, out link);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    return ExternalResolution.Rejected;
                }
                if (link) return ExternalResolution.Rejected;
                if (!exists) return ExternalResolution.Gone;
            }
            full = candidate;
            return ExternalResolution.Ok;
        }

        // what can be said of the path without asking the disk anything: the shape of the record, the extension, the names and
        // that the result is under the root
        public bool IsPlausible(MediaRecord record, LibraryRoot root) => TryPlan(record, root, out _, out _, out _);

        static bool TryPlan(MediaRecord record, LibraryRoot root, out string rootFull, out string[] parts, out string full) {
            rootFull = null;
            parts = null;
            full = null;
            if (record == null || root == null || root.Kind != RootKind.External || string.IsNullOrEmpty(root.Path) || string.IsNullOrEmpty(record.Rel)) return false;
            if (!MediaKinds.VideoExtensions.Contains(Path.GetExtension(record.Rel).ToLowerInvariant())) return false;
            parts = record.Rel.Split('/');
            foreach (string part in parts) {
                if (MediaPathGuard.ValidateComponent(part, OperatingSystem.IsWindows(), out _) != PathRejection.None) return false;
            }
            try {
                rootFull = Path.GetFullPath(root.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                full = Path.GetFullPath(Path.Combine(rootFull, string.Join(Path.DirectorySeparatorChar, parts)));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
                return false;
            }
            return ImportPaths.IsUnder(full, rootFull);
        }

        // the small picture of the media, in the folder of the application (never next to the file), or null
        public string ResolveThumbnail(string mediaId) {
            if (!ExternalMediaIds.IsValid(mediaId)) return null;
            var record = store.Find(mediaId);
            if (record == null) return null;
            var root = store.FindRoot(record.RootId);
            if (root == null || root.Kind != RootKind.External) return null;
            string folder = thumbsFolder();
            if (string.IsNullOrEmpty(folder)) return null;
            var file = new FileInfo(Path.Combine(folder, ExternalThumbnails.FileName(mediaId)));
            return file.Exists && !IsLink(file) ? file.FullName : null;
        }

        internal static bool IsLink(FileSystemInfo info) {
            try {
                return info.LinkTarget != null || (info.Attributes & FileAttributes.ReparsePoint) != 0;
            }
            catch (IOException) {
                return true;
            }
        }
    }

    // when the interface may be given a file:// address instead of one of the server. The answer is no unless every condition
    // holds: Windows, a release build (the interface is a file there), the webview of the application asking, and the user's
    // setting. The server address works everywhere, has Range for seeking and asks for the token, so it is the default; the
    // file address was not verified against a real WebView2 (S6) and is an explicit choice
    public static class ExternalMediaPolicy {
        public const string ServerMode = "server";
        public const string FileMode = "file";

        public static bool FileUriAllowed(bool windows, bool release, string setting) =>
            windows && release && string.Equals(setting, FileMode, StringComparison.OrdinalIgnoreCase);
    }

    public sealed class ExternalMediaLinks {
        readonly Func<string> serverBase;
        readonly Func<bool> fileUriAllowed;

        // serverBase: where the media is served from, with the token in it (http://localhost:3011/media/<token>)
        public ExternalMediaLinks(Func<string> serverBase, Func<bool> fileUriAllowed = null) {
            this.serverBase = serverBase;
            this.fileUriAllowed = fileUriAllowed ?? (() => false);
        }

        // whether a file address may be given at all: when it may, the caller must check the file completely first
        // (ExternalMediaResolver) and pass the path that was found; otherwise no path is needed and the disk is not asked
        public bool WantsFileUri(bool isRePlaysWebView) => isRePlaysWebView && fileUriAllowed();

        // the file name is only there for the type the browser guesses from it; the server looks the media up by id.
        // verifiedPath: a file the resolver found whole, never a path put together from the index
        public string MediaUrl(string mediaId, string fileName, string verifiedPath, bool isRePlaysWebView) {
            if (verifiedPath != null && WantsFileUri(isRePlaysWebView)) {
                try {
                    return new Uri(verifiedPath).AbsoluteUri;
                }
                catch (UriFormatException) {
                    // the server is the way back
                }
            }
            return $"{serverBase()}/{ExternalMediaPaths.Prefix}/m/{mediaId}/{Uri.EscapeDataString(fileName)}";
        }

        public string ThumbnailUrl(string mediaId) => $"{serverBase()}/{ExternalMediaPaths.Prefix}/t/{ExternalThumbnails.FileName(mediaId)}";
    }

    public static class ExternalMediaPaths {
        // under /media/<token>/: a name no game has (the folders of the library that start with a dot are the library's own)
        public const string Prefix = ".ext";

        public enum Kind { None, Video, Thumbnail }

        // the address after the prefix: /m/<id>/<name> or /t/<id>.jpg. Anything else, a path included, is no address
        public static Kind Parse(string subpath, out string mediaId, out string name) {
            mediaId = null;
            name = null;
            if (string.IsNullOrEmpty(subpath)) return Kind.None;
            string[] parts = subpath.Split('/');
            // a leading slash gives an empty first part
            if (parts.Length > 0 && parts[0].Length == 0) parts = parts.Skip(1).ToArray();
            if (parts.Length == 3 && parts[0] == "m" && ExternalMediaIds.IsValid(parts[1]) && IsPlainName(parts[2])) {
                mediaId = parts[1];
                name = parts[2];
                return Kind.Video;
            }
            if (parts.Length == 2 && parts[0] == "t" && parts[1].EndsWith(ExternalThumbnails.Extension, StringComparison.Ordinal)) {
                string id = parts[1].Substring(0, parts[1].Length - ExternalThumbnails.Extension.Length);
                if (ExternalMediaIds.IsValid(id)) {
                    mediaId = id;
                    name = parts[1];
                    return Kind.Thumbnail;
                }
            }
            return Kind.None;
        }

        static bool IsPlainName(string name) =>
            name.Length > 0 && name != "." && name != ".." && name.IndexOfAny(['/', '\\', ':', '\0']) < 0;
    }

    // where the pictures of the media that is not in the recordings folder are kept, and how they are made. Never next to the
    // source: the folder is the application's own (cfg/library/thumbs/<mediaId>.jpg)
    public interface IExternalThumbnailMaker {
        // the picture when there is one
        string Find(string mediaId);
        // makes it (a frame in the middle of the video) and gives the path, or null when it could not be made
        string Make(string videoPath, double durationSec, string mediaId, CancellationToken cancel);
        // what was made for a media that left the library
        void Delete(string mediaId);
    }

    public sealed class ExternalThumbnails : IExternalThumbnailMaker {
        public const string Extension = ".jpg";
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

        readonly Func<string> folder;
        readonly IToolRunner runner;
        readonly Func<string> ffmpegPath;
        readonly Action<string> log;
        readonly TimeSpan timeout;

        public ExternalThumbnails(Func<string> folder, IToolRunner runner, Func<string> ffmpegPath, Action<string> log = null, TimeSpan? timeout = null) {
            this.folder = folder;
            this.runner = runner;
            this.ffmpegPath = ffmpegPath;
            this.log = log ?? (_ => { });
            this.timeout = timeout ?? DefaultTimeout;
        }

        public static string FileName(string mediaId) => mediaId + Extension;

        public string PathFor(string mediaId) => ExternalMediaIds.IsValid(mediaId) ? Path.Combine(folder(), FileName(mediaId)) : null;

        public string Find(string mediaId) {
            string path = PathFor(mediaId);
            return path != null && File.Exists(path) ? path : null;
        }

        public string Make(string videoPath, double durationSec, string mediaId, CancellationToken cancel) {
            string final = PathFor(mediaId);
            if (final == null) return null;
            if (File.Exists(final)) return final;
            // the picture is made under another name and put in place whole: a half-written one is never served
            string temporary = Path.Combine(folder(), mediaId + ".part" + Extension);
            try {
                Directory.CreateDirectory(folder());
                if (File.Exists(temporary)) File.Delete(temporary);
                var result = runner.Run(ffmpegPath(), FfmpegArgs.Thumbnail(videoPath, durationSec / 2, temporary), timeout, cancel);
                if (result.TimedOut) {
                    log($"The picture of a media took too long and was given up: {mediaId}");
                    return null;
                }
                if (!File.Exists(temporary) || new FileInfo(temporary).Length == 0) {
                    log($"The picture of a media could not be made ({mediaId}): {Tail(result.StdErr)}");
                    return null;
                }
                File.Move(temporary, final, true);
                return final;
            }
            catch (OperationCanceledException) {
                throw;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) {
                log($"The picture of a media could not be made ({mediaId}): {e.Message}");
                return null;
            }
            finally {
                try {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
                catch (Exception) {
                    // a leftover with a name of its own is only clutter
                }
            }
        }

        public void Delete(string mediaId) {
            string path = PathFor(mediaId);
            if (path == null) return;
            try {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                log($"A picture could not be removed: {e.Message}");
            }
        }

        static string Tail(string text) {
            text = (text ?? "").Trim();
            return text.Length <= 300 ? text : text.Substring(text.Length - 300);
        }
    }
}
