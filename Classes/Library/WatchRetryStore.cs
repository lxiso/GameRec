using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RePlays.Library {
    public static class RetryStates {
        public const string Retrying = "retrying";
        public const string GaveUp = "gaveUp";
    }

    // what the importer remembers of a file of a watched folder that could not be brought in: enough to not offer it as new
    // after a restart (given up, same size and date) and to go on with the wait where it was (retrying). No file name beyond
    // the normalized path the ledger already keeps, no message of the failure, no hash
    public sealed class RetryRecord {
        // ImportPaths.Key of the file
        public string PathKey { get; set; }
        public string RootId { get; set; }
        public long Size { get; set; }
        public DateTime MtimeUtc { get; set; }
        // one of the codes of ImportFailure/ImportRejection (a short identifier, never free text)
        public string Code { get; set; }
        // the failures so far (a retry is waiting for its time) or all that were allowed (given up)
        public int Attempts { get; set; }
        // retrying: not before this time
        public DateTime NotBeforeUtc { get; set; }
        public string State { get; set; }
        public DateTime SinceUtc { get; set; }

        public bool GaveUp => State == RetryStates.GaveUp;
        public RetryRecord Clone() => (RetryRecord)MemberwiseClone();
    }

    public sealed class RetryLoadReport {
        public bool FileMissing { get; set; }
        public int Loaded { get; set; }
        // records that were not valid (or beyond the limit) and are not kept
        public int Dropped { get; set; }
        // the file could not be read as a whole: where it was kept, and the list starts empty
        public string CorruptKeptAs { get; set; }
    }

    // the retry state of the watched folders, a file of its own next to the library state. It is a hint and not a fact: what is lost
    // (a file that cannot be read, a damaged one, a full disk) costs a few more attempts at a file, and never an item, a ledger entry
    // or the library state, which is why it is not in the journal (a damaged line there asks for a rebuild of the whole library, and
    // every write there changes the revision the interface follows). Written whole and atomically, bounded in count and size,
    // and only inside the library's own folder
    public sealed class WatchRetryStore {
        public const string FileName = "library.retries.json";
        public const int SchemaVersion = 1;
        public const int MaxEntries = 1000;
        public const int MaxKeyLength = 1024;
        public const int MaxCodeLength = 64;
        public const int MaxRootIdLength = 128;
        public const long MaxFileBytes = 4L * 1024 * 1024;

        readonly string directory;
        readonly IFileOps fs;
        readonly Func<DateTime> clock;
        readonly Action<string> log;

        public WatchRetryStore(string directory, IFileOps fs = null, Func<DateTime> clock = null, Action<string> log = null) {
            this.directory = directory;
            this.fs = fs ?? DiskFileOps.Instance;
            this.clock = clock ?? (() => DateTime.UtcNow);
            this.log = log;
        }

        public string FilePath => Path.Combine(directory, FileName);
        public RetryLoadReport Report { get; private set; } = new();

        // what could be read, one record at a time: a record that is not valid is left out, and the rest stays
        public List<RetryRecord> Load() {
            var report = new RetryLoadReport();
            var result = new List<RetryRecord>();
            Report = report;
            string path = FilePath;
            try {
                if (!fs.Exists(path)) {
                    report.FileMissing = true;
                    return result;
                }
                if (Directory.Exists(path)) {
                    // not a file: nothing can be read or written there
                    log?.Invoke($"Watched folders: '{path}' is a folder, retries are not kept");
                    report.CorruptKeptAs = null;
                    return result;
                }
                if (File.Exists(path) && new FileInfo(path).Length > MaxFileBytes) throw new InvalidDataException("the retry file is too large");
                using var document = JsonDocument.Parse(fs.ReadAllText(path));
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("not an object");
                if (!root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != SchemaVersion)
                    throw new InvalidDataException("unknown schema version");
                if (!root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array) throw new InvalidDataException("no entries");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var element in entries.EnumerateArray()) {
                    RetryRecord record = null;
                    try {
                        record = element.Deserialize<RetryRecord>(LibraryJson.Options);
                    }
                    catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) {
                        // this one only
                    }
                    if (record == null || !Normalize(record) || !seen.Add(record.PathKey) || result.Count >= MaxEntries) {
                        report.Dropped++;
                        continue;
                    }
                    result.Add(record);
                }
                report.Loaded = result.Count;
                if (report.Dropped > 0) log?.Invoke($"Watched folders: {report.Dropped} retry record(s) could not be used and were left out");
            }
            catch (Exception e) when (e is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException) {
                // kept under another name, never deleted; the list starts empty (the files are offered as if new: a few more attempts)
                result.Clear();
                report.Loaded = 0;
                string aside = SettingsMigration.CorruptFileName(path, clock());
                var moved = SettingsFiles.SetAside(fs, path, aside, line => log?.Invoke(line));
                if (moved != AsideResult.Failed) report.CorruptKeptAs = aside;
                log?.Invoke($"Watched folders: the retry file could not be read ({e.Message}); it was kept as {aside} and the retries start over");
            }
            return result;
        }

        // the whole list, in one step. False when it could not be written (the previous file stays as it was)
        public bool Save(IEnumerable<RetryRecord> records) {
            try {
                var list = records.Where(IsPersistable).OrderBy(r => r.PathKey, StringComparer.Ordinal).Take(MaxEntries).Select(r => r.Clone()).ToList();
                string json = JsonSerializer.Serialize(new RetryFile { SchemaVersion = SchemaVersion, Entries = list }, LibraryJson.Options);
                Directory.CreateDirectory(directory);
                return SettingsFiles.WriteAtomic(fs, FilePath, json, line => log?.Invoke(line));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) {
                log?.Invoke($"Watched folders: could not write the retries: {e.Message}");
                return false;
            }
        }

        sealed class RetryFile {
            public int SchemaVersion { get; set; }
            public List<RetryRecord> Entries { get; set; }
        }

        // a record may be written only when it is made of nothing that could be misread later
        public static bool IsPersistable(RetryRecord r) {
            if (r == null || string.IsNullOrEmpty(r.PathKey) || r.PathKey.Length > MaxKeyLength || r.PathKey.Any(char.IsControl)) return false;
            if (string.IsNullOrEmpty(r.RootId) || r.RootId.Length > MaxRootIdLength || r.RootId.Any(char.IsControl)) return false;
            if (r.State != RetryStates.Retrying && r.State != RetryStates.GaveUp) return false;
            if (r.Size < 0 || r.Attempts < 0 || r.Attempts > 1000) return false;
            if (string.IsNullOrEmpty(r.Code) || r.Code.Length > MaxCodeLength || !r.Code.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) return false;
            try {
                return Path.IsPathFullyQualified(r.PathKey) && string.Equals(ImportPaths.Key(r.PathKey), r.PathKey, StringComparison.Ordinal);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
                return false;
            }
        }

        // dates read as UTC, and a record that is not valid is refused
        static bool Normalize(RetryRecord r) {
            if (r == null) return false;
            r.MtimeUtc = DateTime.SpecifyKind(r.MtimeUtc, DateTimeKind.Utc);
            r.NotBeforeUtc = DateTime.SpecifyKind(r.NotBeforeUtc, DateTimeKind.Utc);
            r.SinceUtc = DateTime.SpecifyKind(r.SinceUtc, DateTimeKind.Utc);
            return IsPersistable(r);
        }
    }
}
