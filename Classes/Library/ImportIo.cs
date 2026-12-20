using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace RePlays.Library {
    public enum ImportEntryKind { Missing, File, Directory, Link, Other }

    public sealed class ImportStat {
        public ImportEntryKind Kind { get; set; }
        public long Size { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTime MtimeUtc { get; set; }
    }

    public sealed class ImportDirEntry {
        public string Name { get; set; }
        public ImportEntryKind Kind { get; set; }
    }

    // how the import looks at the user's disk, replaceable so that a file that cannot be read, a disk that fills up and a
    // source that is touched in the middle of a copy can be made to happen. Only reading is here, with the two ways of making
    // something in the recordings folder (a stream, a folder): they are asked of the library's file layer first, which refuses
    // what is under a folder that is only read. Moving and deleting go through IFileOps, never through this
    public interface IImportFiles {
        ImportStat Stat(string fullPath);
        IReadOnlyList<ImportDirEntry> List(string directory);
        // for reading while the recorder may still hold it
        Stream OpenRead(string fullPath);
        // exclusive: it fails when the file is already there
        Stream CreateNew(string fullPath);
        void CreateDirectory(string fullPath);
    }

    public class DiskImportFiles : IImportFiles {
        public static readonly DiskImportFiles Instance = new();

        public virtual ImportStat Stat(string fullPath) {
            try {
                var kind = DiskPathInspector.Instance.Inspect(fullPath);
                switch (kind) {
                    case PathEntryKind.Missing: return new ImportStat { Kind = ImportEntryKind.Missing };
                    case PathEntryKind.Link: return new ImportStat { Kind = ImportEntryKind.Link };
                    case PathEntryKind.Directory: return new ImportStat { Kind = ImportEntryKind.Directory };
                }
                var attributes = File.GetAttributes(fullPath);
                // a device or a pipe is not a file to take: whatever the system says it is, it does not get here as a file
                if ((attributes & FileAttributes.Device) != 0) return new ImportStat { Kind = ImportEntryKind.Other };
                var info = new FileInfo(fullPath);
                return new ImportStat { Kind = ImportEntryKind.File, Size = info.Length, CreatedUtc = info.CreationTimeUtc, MtimeUtc = info.LastWriteTimeUtc };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) {
                // it cannot be looked at: it is not a file that can be taken
                return new ImportStat { Kind = ImportEntryKind.Other };
            }
        }

        public virtual IReadOnlyList<ImportDirEntry> List(string directory) {
            var list = new List<ImportDirEntry>();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos()) {
                ImportEntryKind kind;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || entry.LinkTarget != null) kind = ImportEntryKind.Link;
                else kind = entry is DirectoryInfo ? ImportEntryKind.Directory : ImportEntryKind.File;
                list.Add(new ImportDirEntry { Name = entry.Name, Kind = kind });
            }
            return list;
        }

        public virtual Stream OpenRead(string fullPath) => new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.SequentialScan);

        public virtual Stream CreateNew(string fullPath) => new FileStream(fullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920);

        public virtual void CreateDirectory(string fullPath) => Directory.CreateDirectory(fullPath);
    }

    public static class ImportPaths {
        // a path as the ledger knows it: the full path, without a trailing separator, and in lower case where the file system
        // does not tell the cases apart
        public static string Key(string path) {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
        }

        public static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        public static bool IsUnder(string fullPath, string folder) {
            string f = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string p = Path.GetFullPath(fullPath);
            return p.StartsWith(f + Path.DirectorySeparatorChar, Comparison);
        }

        public static bool SameFolder(string a, string b) {
            return string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), Comparison);
        }
    }

    // the identity of a file's content without reading all of it (the two ends and the size), and the whole hash to settle it
    public static class ImportFingerprint {
        public const int BlockSize = 256 * 1024;
        // the whole content is compared automatically up to this size
        public const long ExactLimit = 512L * 1024 * 1024;

        public static string Partial(Stream stream, long size) {
            using var hash = SHA256.Create();
            int block = (int)Math.Min(size, BlockSize);
            var buffer = new byte[block];
            stream.Seek(0, SeekOrigin.Begin);
            ReadFully(stream, buffer, block);
            hash.TransformBlock(buffer, 0, block, null, 0);
            stream.Seek(size - block, SeekOrigin.Begin);
            ReadFully(stream, buffer, block);
            hash.TransformFinalBlock(buffer, 0, block);
            return "fp1:" + size + ":" + Convert.ToHexString(hash.Hash).ToLowerInvariant();
        }

        public static string Full(Stream stream) {
            using var hash = SHA256.Create();
            stream.Seek(0, SeekOrigin.Begin);
            return Convert.ToHexString(hash.ComputeHash(stream)).ToLowerInvariant();
        }

        static void ReadFully(Stream stream, byte[] buffer, int count) {
            int read = 0;
            while (read < count) {
                int n = stream.Read(buffer, read, count - read);
                if (n <= 0) throw new EndOfStreamException("the file is shorter than it was");
                read += n;
            }
        }
    }
}
