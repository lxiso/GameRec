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
                if (moved != AsideResult.Failed) {
                    report.CorruptKeptAs = aside;
                    log?.Invoke($"Watched folders: the retry file could not be read ({e.Message}); it was kept as {aside} and the retries start over");
                }
                else {
                    // it could not be kept, so it must not be written over: Save keeps trying to keep it first
                    lock (asideGate) unpreserved = true;
                    log?.Invoke($"Watched folders: the retry file could not be read ({e.Message}) and could not be kept aside; it is left as it is and nothing is written over it until it can be");
                }
            }
            return result;
        }

        readonly object asideGate = new();
        // the file that is there is unreadable and was promised to be kept: no write until it is
        bool unpreserved;

        // true while the unreadable file could not be kept aside, and so nothing is written
        public bool WriteProtected {
            get { lock (asideGate) return unpreserved; }
        }

        // tries again to keep the unreadable file; true when there is nothing left to protect
        bool ReleaseProtection() {
            lock (asideGate) {
                if (!unpreserved) return true;
                string path = FilePath;
                try {
                    if (!fs.Exists(path)) {
                        unpreserved = false;
                        return true;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    log?.Invoke($"Watched folders: the retries are not written, the retry file cannot be checked: {e.Message}");
                    return false;
                }
                string aside = SettingsMigration.CorruptFileName(path, clock());
                if (SettingsFiles.SetAside(fs, path, aside, line => log?.Invoke(line)) == AsideResult.Failed) {
                    log?.Invoke("Watched folders: the retries are not written, the unreadable retry file still cannot be kept aside");
                    return false;
                }
                unpreserved = false;
                log?.Invoke($"Watched folders: the unreadable retry file was kept as {aside}");
                return true;
            }
        }

        // the whole list, in one step. False when it could not be written (the previous file stays as it was). What does not fit
        // in MaxFileBytes (what Load accepts, counted in the bytes of the file, where the escaping of the characters weighs) is
        // left out, and a file given up on is what stays the longest: a retry goes first, the oldest first
        public bool Save(IEnumerable<RetryRecord> records) {
            try {
                if (!ReleaseProtection()) return false;
                var ranked = records.Where(IsPersistable)
                    .GroupBy(r => r.PathKey, StringComparer.Ordinal).Select(g => g.First())
                    .OrderByDescending(r => r.GaveUp).ThenByDescending(r => r.SinceUtc).ThenBy(r => r.PathKey, StringComparer.Ordinal)
                    .Take(MaxEntries).Select(r => r.Clone()).ToList();
                string json = Fit(ranked, out int kept);
                if (kept < ranked.Count) log?.Invoke($"Watched folders: the retries do not fit in {MaxFileBytes} bytes, {ranked.Count - kept} of them were left out of the file");
                Directory.CreateDirectory(directory);
                return SettingsFiles.WriteAtomic(fs, FilePath, json, line => log?.Invoke(line));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) {
                log?.Invoke($"Watched folders: could not write the retries: {e.Message}");
                return false;
            }
        }

        // the most of the ranked list (by its priority) whose file is not above the limit; the size only grows with the count
        static string Fit(List<RetryRecord> ranked, out int kept) {
            string Render(int count) => JsonSerializer.Serialize(new RetryFile {
                SchemaVersion = SchemaVersion,
                Entries = ranked.Take(count).OrderBy(r => r.PathKey, StringComparer.Ordinal).ToList(),
            }, LibraryJson.Options);
            bool Fits(string text) => System.Text.Encoding.UTF8.GetByteCount(text) <= MaxFileBytes;

            string all = Render(ranked.Count);
            if (Fits(all)) {
                kept = ranked.Count;
                return all;
            }
            int low = 0, high = ranked.Count - 1;
            string best = Render(0);
            kept = 0;
            while (low <= high) {
                int mid = (low + high) / 2;
                string text = Render(mid);
                if (Fits(text)) {
                    best = text;
                    kept = mid;
                    low = mid + 1;
                }
                else high = mid - 1;
            }
            return best;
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
