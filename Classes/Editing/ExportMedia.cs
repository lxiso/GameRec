using RePlays.Library;
using System;
using System.IO;
using System.Linq;

namespace RePlays.Editing {
    // the media an export reads, as the host found it from the id the interface sent. Path is the file (never sent back to the
    // interface), Game is what the library says of it (the clip made from it gets the same one). Title is only of a montage,
    // which has no file of its own: the name of the project
    public sealed record ExportMedia(string Id, string Path, string FileName, string Game, bool External, string Title = null);

    // media id -> file. The interface says which media, never which file: what is not an id of the library, a media that is
    // gone or offline, a path the guards turn down, a link on the way, all come back as null, so that an id cannot be used to
    // ask what exists on the disk
    public interface IExportMediaResolver {
        ExportMedia Resolve(string mediaId);
    }

    // The resolver of the host. A recording of the library goes through MediaPathGuard (under the recordings folder, no link in
    // any component); a reference to a file elsewhere goes through the external resolver, which is the same check that serves
    // it to the player. Nothing else is looked up: no path from the interface, no second spelling of the same file
    public sealed class LibraryExportMediaResolver : IExportMediaResolver {
        public const int MaxIdLength = 128;

        readonly JsonJournalStore store;
        readonly Func<string> playsFolder;
        readonly Func<string, string> externalVideo;
        readonly IPathInspector inspector;

        // externalVideo: the id of a reference to its file, or null (ExternalMediaResolver.ResolveVideo)
        public LibraryExportMediaResolver(JsonJournalStore store, Func<string> playsFolder, Func<string, string> externalVideo, IPathInspector inspector = null) {
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            this.playsFolder = playsFolder ?? throw new ArgumentNullException(nameof(playsFolder));
            this.externalVideo = externalVideo ?? throw new ArgumentNullException(nameof(externalVideo));
            this.inspector = inspector ?? DiskPathInspector.Instance;
        }

        public ExportMedia Resolve(string mediaId) {
            if (!ShapeOk(mediaId)) return null;
            var record = store.Find(mediaId);
            if (record == null || record.State != ItemState.Ok || string.IsNullOrEmpty(record.Rel)) return null;
            if (!MediaKinds.VideoExtensions.Contains(System.IO.Path.GetExtension(record.Rel).ToLowerInvariant())) return null;
            var root = store.FindRoot(record.RootId);
            string name = record.Rel.Substring(record.Rel.LastIndexOf('/') + 1);

            if (root != null && root.Kind == RootKind.External) {
                if (root.State == RootState.Offline) return null;
                string path = externalVideo(mediaId);
                return string.IsNullOrEmpty(path) ? null : new ExportMedia(mediaId, path, name, record.Game, true);
            }

            // a recording of the library is read only from the folder the library is made for: its root has to be the main one,
            // online, and at the folder the settings name now (a root that is gone, stale or another one is never read as that folder)
            if (root == null || root.Kind != RootKind.Library || root.Id != LibraryIndexer.MainRootId || root.State != RootState.Online) return null;
            string folder = playsFolder();
            if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(root.Path)) return null;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(NormalizeFolder(root.Path), NormalizeFolder(folder), comparison)) return null;
            var rejection = MediaPathGuard.TryResolve(folder, record.Rel, out var guarded, out _, inspector);
            if (rejection != PathRejection.None || inspector.Inspect(guarded.FullPath) != PathEntryKind.File) return null;
            string game = record.Game;
            if (string.IsNullOrEmpty(game)) {
                string rootName = System.IO.Path.GetFileName(System.IO.Path.GetFullPath(folder).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
                game = MediaKinds.GameOf(record.Rel, rootName);
            }
            return new ExportMedia(mediaId, guarded.FullPath, name, game, false);
        }

        static string NormalizeFolder(string path) => System.IO.Path.GetFullPath(path).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);

        // an id is a short word of plain characters: anything else is not one of ours and is not looked up
        public static bool ShapeOk(string id) {
            if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength) return false;
            foreach (char c in id) {
                if (!(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_' || c == '.')) return false;
            }
            return true;
        }
    }
}
