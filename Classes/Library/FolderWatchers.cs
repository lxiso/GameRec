using System;
using System.IO;

namespace RePlays.Library {
    // a watcher of one folder. It only says "something may have changed": it is a hint to look sooner, never a source of
    // truth (a share, an exFAT volume or a full inotify table may say nothing at all). The callbacks run on a thread of the
    // watcher and must only record the hint
    public interface IFolderWatcher : IDisposable { }

    public interface IFolderWatcherFactory {
        // throws when the folder cannot be watched (it is not there, no more handles): the caller goes on with the periodic scan
        IFolderWatcher Create(string path, bool recursive, Action<string> changed, Action<string> failed);
    }

    // which events are worth a look: a name that can be a video (or the step before one, a file that is renamed when it is
    // done) and a name without an extension, which can be a folder that moved with videos in it. Not a text file
    public static class WatchHints {
        public static bool IsRelevant(string name) {
            if (string.IsNullOrEmpty(name)) return true;
            if (MediaKinds.IsInsideExportWorkspace(name)) return false;
            string fileName = Path.GetFileName(name);
            if (string.IsNullOrEmpty(fileName)) return true;
            if (Path.GetExtension(fileName).Length == 0) return true;
            return MediaKinds.IsVideoFile(fileName) || MediaKinds.IsTransientName(fileName);
        }
    }

    public sealed class FileSystemFolderWatcherFactory : IFolderWatcherFactory {
        public static readonly FileSystemFolderWatcherFactory Instance = new();

        public IFolderWatcher Create(string path, bool recursive, Action<string> changed, Action<string> failed) =>
            new FileSystemFolderWatcher(path, recursive, changed, failed);
    }

    // FileSystemWatcher for one folder. The events are filtered and forwarded; nothing here reads or writes the folder
    public sealed class FileSystemFolderWatcher : IFolderWatcher {
        readonly FileSystemWatcher watcher;
        // the buffer that holds the events until they are read: a burst that does not fit is an Error, and the answer to that is a scan
        const int BufferBytes = 64 * 1024;

        public FileSystemFolderWatcher(string path, bool recursive, Action<string> changed, Action<string> failed) {
            watcher = new FileSystemWatcher(path) {
                IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite,
                InternalBufferSize = BufferBytes,
            };
            void Hint(string name) {
                if (WatchHints.IsRelevant(name)) changed(name);
            }
            watcher.Created += (_, e) => Hint(e.Name);
            watcher.Changed += (_, e) => Hint(e.Name);
            watcher.Deleted += (_, e) => Hint(e.Name);
            watcher.Renamed += (_, e) => {
                // the old name or the new one can be the video
                if (WatchHints.IsRelevant(e.Name) || WatchHints.IsRelevant(e.OldName)) changed(e.Name);
            };
            watcher.Error += (_, e) => failed(e.GetException()?.GetType().Name ?? "Error");
            try {
                watcher.EnableRaisingEvents = true;
            }
            catch {
                watcher.Dispose();
                throw;
            }
        }

        public void Dispose() {
            try {
                watcher.EnableRaisingEvents = false;
            }
            catch (Exception e) when (e is ObjectDisposedException or IOException) { }
            watcher.Dispose();
        }
    }
}