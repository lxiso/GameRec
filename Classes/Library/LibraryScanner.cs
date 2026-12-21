using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RePlays.Library {
    public sealed class ScanEntry {
        // relative to the root, always with '/'
        public string Rel { get; set; }
        public long Size { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTime MtimeUtc { get; set; }
    }

    public sealed class ScanResult {
        public List<ScanEntry> Entries { get; } = new();
        // folders (relative, "" for the root itself) that could not be read to the end: what is under them was not seen
        // all the way, so something that is not in Entries is not known to be gone
        public List<string> IncompleteFolders { get; } = new();
        // video files that are there but that the scan does not list (a link, a hidden file, a name the recorder is still using):
        // not seeing them in Entries does not mean they are gone
        public List<string> SkippedFiles { get; } = new();
        // false: the subfolders were not walked, so what is in them was not seen
        public bool Recursive { get; set; } = true;
        public bool Complete => IncompleteFolders.Count == 0;

        // can this path be said to be gone, if the scan did not find it
        public bool CoversPath(string rel) {
            // the folders are compared as the file system compares them: on Windows a folder renamed in its case is the same folder
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!Recursive && rel.Contains('/')) return false;
            foreach (string skipped in SkippedFiles) if (string.Equals(skipped, rel, cmp)) return false;
            foreach (string folder in IncompleteFolders) {
                if (folder.Length == 0) return false;
                if (rel.StartsWith(folder + "/", cmp)) return false;
            }
            return true;
        }
    }

    // how the scanner looks at the disk, replaceable so that a folder that cannot be read can be made to happen
    public sealed class ScanSeams {
        public Func<DirectoryInfo, IEnumerable<FileSystemInfo>> Enumerate { get; set; } = d => d.EnumerateFileSystemInfos();
        // a link or any reparse point: not followed and not listed, for folders and for files
        public Func<FileSystemInfo, bool> IsLink { get; set; } = info => (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null;
        // hidden or system, or a name that starts with a dot: not looked into in a folder of someone else
        public Func<FileSystemInfo, bool> IsHidden { get; set; } = info => (info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || info.Name.StartsWith('.');
    }

    // what the scan of a folder is for. Recorded is the recordings folder: only what the application names, as it always was.
    // External is a folder of someone else (a recorder, a capture card): any video, whatever it is called
    public sealed class ScanOptions {
        public static readonly ScanOptions Recorded = new();
        public bool ArbitraryNames { get; set; }
        public bool Recursive { get; set; } = true;
        public static ScanOptions External(bool recursive) => new() { ArbitraryNames = true, Recursive = recursive };
    }

    // walks a root and reports what is there: name, size and dates. It opens no file and starts no process
    public static class LibraryScanner {
        // folders of the app itself (thumbnails and metadata, replays waiting to be cut, the library's trash)
        public static readonly string[] AppFolders = [".thumbs", ".staging", ".trash"];

        // false when the root is not there: that is a root that is offline, not one that is empty
        public static bool TryScan(string rootPath, out ScanResult result, Action<string> log = null, ScanSeams seams = null, ScanOptions options = null) {
            options ??= ScanOptions.Recorded;
            result = new ScanResult { Recursive = options.Recursive };
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath)) return false;
            string root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Walk(new DirectoryInfo(root), root, "", result, log, seams ?? new ScanSeams(), options);
            return true;
        }

        static void Walk(DirectoryInfo directory, string root, string relDirectory, ScanResult result, Action<string> log, ScanSeams seams, ScanOptions options) {
            IEnumerator<FileSystemInfo> children;
            try {
                children = seams.Enumerate(directory).GetEnumerator();
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException) {
                log?.Invoke($"Could not read a folder, what is under it is not known: {e.Message}");
                result.IncompleteFolders.Add(relDirectory);
                return;
            }
            using (children) {
                while (true) {
                    FileSystemInfo child;
                    try {
                        if (!children.MoveNext()) break;
                        child = children.Current;
                    }
                    catch (Exception e) when (e is UnauthorizedAccessException or IOException) {
                        // the listing broke half way (a drive that went away, a folder that was removed)
                        log?.Invoke($"A folder could not be read to the end, what is under it is not known: {e.Message}");
                        result.IncompleteFolders.Add(relDirectory);
                        break;
                    }
                    try {
                        if (child is DirectoryInfo subdirectory) {
                            if (Array.IndexOf(AppFolders, subdirectory.Name) >= 0) continue;
                            if (MediaKinds.IsExportWorkspaceName(subdirectory.Name)) continue;
                            // a link to a folder is not followed: what is behind it may be anywhere, and is not part of the root
                            if (seams.IsLink(subdirectory)) continue;
                            if (!options.Recursive) continue;
                            if (options.ArbitraryNames && seams.IsHidden(subdirectory)) continue;
                            Walk(subdirectory, root, relDirectory.Length == 0 ? subdirectory.Name : relDirectory + "/" + subdirectory.Name, result, log, seams, options);
                        }
                        else if (child is FileInfo file) {
                            bool listed = options.ArbitraryNames ? MediaKinds.IsVideoFile(file.Name) : MediaKinds.IsListed(file.Name);
                            if (!listed) continue;
                            string rel = relDirectory.Length == 0 ? file.Name : relDirectory + "/" + file.Name;
                            // nor is a link to a file: it can be a media from anywhere
                            if (seams.IsLink(file)) {
                                if (options.ArbitraryNames) result.SkippedFiles.Add(rel);
                                continue;
                            }
                            if (options.ArbitraryNames && (seams.IsHidden(file) || MediaKinds.IsTransientName(file.Name))) {
                                result.SkippedFiles.Add(rel);
                                continue;
                            }
                            result.Entries.Add(new ScanEntry { Rel = rel, Size = file.Length, CreatedUtc = file.CreationTimeUtc, MtimeUtc = file.LastWriteTimeUtc });
                        }
                    }
                    catch (Exception e) when (e is UnauthorizedAccessException or IOException) {
                        // a file that went away or cannot be read between listing and looking at it: it is not known to be gone
                        log?.Invoke($"Could not look at '{child.Name}': {e.Message}");
                        result.IncompleteFolders.Add(relDirectory);
                    }
                }
            }
        }
    }
}
