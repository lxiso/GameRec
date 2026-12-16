using System;
using System.Collections.Generic;
using System.IO;

namespace RePlays.Library {
    public sealed class ScanEntry {
        // relative to the root, always with '/'
        public string Rel { get; set; }
        public long Size { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTime MtimeUtc { get; set; }
    }

    // walks a root and reports what is there: name, size and dates. It opens no file and starts no process
    public static class LibraryScanner {
        // folders of the app itself (thumbnails and metadata, replays waiting to be cut, the library's trash)
        public static readonly string[] AppFolders = [".thumbs", ".staging", ".trash"];

        // returns false (and nothing) when the root is not there: that is a root that is offline, not one that is empty
        public static bool TryScan(string rootPath, out List<ScanEntry> entries, Action<string> log = null) {
            entries = new List<ScanEntry>();
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath)) return false;
            string root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Walk(new DirectoryInfo(root), root, entries, log);
            return true;
        }

        static void Walk(DirectoryInfo directory, string root, List<ScanEntry> entries, Action<string> log) {
            IEnumerable<FileSystemInfo> children;
            try {
                children = directory.EnumerateFileSystemInfos();
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) {
                log?.Invoke($"Could not read a folder, it was skipped: {e.Message}");
                return;
            }
            foreach (FileSystemInfo child in children) {
                try {
                    if (child is DirectoryInfo subdirectory) {
                        if (Array.IndexOf(AppFolders, subdirectory.Name) >= 0) continue;
                        // a link to a folder is not followed: what is behind it may be anywhere, and is not part of the root
                        if ((subdirectory.Attributes & FileAttributes.ReparsePoint) != 0 || subdirectory.LinkTarget != null) continue;
                        Walk(subdirectory, root, entries, log);
                    }
                    else if (child is FileInfo file) {
                        if (!MediaKinds.IsListed(file.Name)) continue;
                        string rel = file.FullName.Substring(root.Length + 1).Replace('\\', '/');
                        entries.Add(new ScanEntry { Rel = rel, Size = file.Length, CreatedUtc = file.CreationTimeUtc, MtimeUtc = file.LastWriteTimeUtc });
                    }
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException) {
                    // a file that went away or cannot be read between listing and looking at it
                    log?.Invoke($"Could not look at '{child.Name}', it was skipped: {e.Message}");
                }
            }
        }
    }
}
