using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace RePlays.Library {
    public sealed class StoreLoadReport {
        public bool SnapshotMissing { get; set; }
        // the snapshot could not be read: where it was kept, and what the state was rebuilt from
        public string CorruptSnapshotKeptAs { get; set; }
        public bool RecoveredFromBackup { get; set; }
        // nothing could be read and the state is empty: the caller rebuilds it from the disk
        public bool NeedsRebuild { get; set; }
        public int JournalOpsApplied { get; set; }
        public int JournalLinesDiscarded { get; set; }
    }

    // the library's own state: a snapshot and, after it, a journal with one operation per line. The snapshot is written
    // whole (atomically) and the one before it is kept; the journal is appended and flushed. A line cut short by a power
    // failure is dropped; a snapshot that cannot be read is kept aside, never deleted
    public sealed class JsonJournalStore {
        public const string SnapshotName = "library.json";
        public const string BackupName = "library.json.bak";
        public const string JournalName = "library.journal.jsonl";
        public const int CompactAtLines = 2000;
        public const long CompactAtBytes = 5L * 1024 * 1024;

        readonly string directory;
        readonly IFileOps fs;
        readonly Func<DateTime> clock;
        readonly Action<string> log;
        readonly object gate = new();
        Dictionary<string, MediaRecord> items = new();
        int journalLines;

        public LibraryState State { get; private set; } = new();
        public StoreLoadReport Report { get; private set; } = new();

        public JsonJournalStore(string directory, IFileOps fs = null, Func<DateTime> clock = null, Action<string> log = null) {
            this.directory = directory;
            this.fs = fs ?? DiskFileOps.Instance;
            this.clock = clock ?? (() => DateTime.Now);
            this.log = log;
        }

        string SnapshotPath => Path.Combine(directory, SnapshotName);
        string BackupPath => Path.Combine(directory, BackupName);
        string JournalPath => Path.Combine(directory, JournalName);

        public IReadOnlyCollection<MediaRecord> Items {
            get {
                lock (gate) return items.Values.ToList();
            }
        }

        public MediaRecord Find(string id) {
            lock (gate) return items.TryGetValue(id, out var item) ? item : null;
        }

        public string MetaValue(string key) {
            lock (gate) return State.Meta.TryGetValue(key, out var value) ? value : null;
        }

        public LibraryRoot FindRoot(string id) {
            lock (gate) return State.Roots.FirstOrDefault(r => r.Id == id);
        }

        public StoreLoadReport Load() {
            lock (gate) {
                Directory.CreateDirectory(directory);
                var report = new StoreLoadReport();
                LibraryState loaded = TryReadSnapshot(SnapshotPath, out bool unreadable);
                if (!fs.Exists(SnapshotPath)) {
                    report.SnapshotMissing = true;
                    // a snapshot that went missing between two compactions: the one before it is the best there is
                    if (fs.Exists(BackupPath)) {
                        loaded = TryReadSnapshot(BackupPath, out _);
                        report.RecoveredFromBackup = loaded != null;
                    }
                }
                else if (loaded == null) {
                    // kept, not deleted: it may be all that is left of what the user did
                    string aside = SettingsMigration.CorruptFileName(SnapshotPath, clock());
                    var result = SettingsFiles.SetAside(fs, SnapshotPath, aside, line => log?.Invoke(line));
                    if (result != AsideResult.Failed) report.CorruptSnapshotKeptAs = aside;
                    log?.Invoke($"The library snapshot could not be read ({(unreadable ? "unreadable" : "invalid")}), it was kept as {aside}");
                    loaded = TryReadSnapshot(BackupPath, out _);
                    report.RecoveredFromBackup = loaded != null;
                }
                if (loaded == null) {
                    loaded = new LibraryState();
                    // a first run has nothing to rebuild; a snapshot that was there and could not be read does
                    report.NeedsRebuild = !report.SnapshotMissing;
                }

                State = loaded;
                items = State.Items.Where(i => !string.IsNullOrEmpty(i.Id)).GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.Last());
                ReplayJournal(report);
                Report = report;
                if (journalLines > CompactAtLines || JournalSize() > CompactAtBytes) Compact();
                return report;
            }
        }

        public void Apply(JournalOp op) => ApplyBatch([op]);

        // one write for all of them: either the whole line group is in the journal or, after a crash, the part of it that
        // was written is read back one operation at a time
        public void ApplyBatch(IEnumerable<JournalOp> ops) {
            lock (gate) {
                var text = new StringBuilder();
                var accepted = new List<JournalOp>();
                long revision = State.Revision;
                foreach (var op in ops) {
                    op.Seq = ++revision;
                    text.Append(JsonSerializer.Serialize(op, LibraryJson.Options)).Append('\n');
                    accepted.Add(op);
                }
                if (accepted.Count == 0) return;
                Directory.CreateDirectory(directory);
                // written before it is applied: what the state holds is always in the journal, and when the write fails
                // the state is as it was
                using (var stream = new FileStream(JournalPath, FileMode.Append, FileAccess.Write, FileShare.Read)) {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(text.ToString());
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                State.Revision = revision;
                journalLines += accepted.Count;
                foreach (var op in accepted) Apply(op, State);
            }
        }

        // writes the state as the new snapshot (keeping the one it replaces as the backup) and empties the journal. When
        // the snapshot cannot be written the journal stays: nothing is lost
        public bool Compact() {
            lock (gate) {
                Directory.CreateDirectory(directory);
                if (fs.Exists(SnapshotPath) && TryReadSnapshot(SnapshotPath, out _) != null) {
                    try {
                        fs.Copy(SnapshotPath, BackupPath, overwrite: true);
                    }
                    catch (Exception e) {
                        log?.Invoke($"Could not keep the previous library snapshot as a backup: {e.Message}");
                    }
                }
                State.Items = items.Values.OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
                string json = JsonSerializer.Serialize(State, LibraryJson.Options);
                if (!SettingsFiles.WriteAtomic(fs, SnapshotPath, json, line => log?.Invoke(line))) return false;
                try {
                    if (fs.Exists(JournalPath)) fs.Delete(JournalPath);
                }
                catch (Exception e) {
                    // harmless: the operations in it are already in the snapshot and are skipped by their numbers
                    log?.Invoke($"Could not empty the library journal: {e.Message}");
                }
                journalLines = 0;
                return true;
            }
        }

        LibraryState TryReadSnapshot(string path, out bool unreadable) {
            unreadable = false;
            if (!fs.Exists(path)) return null;
            try {
                var state = JsonSerializer.Deserialize<LibraryState>(fs.ReadAllText(path), LibraryJson.Options);
                if (state == null) return null;
                state.Items ??= new List<MediaRecord>();
                state.Roots ??= new List<LibraryRoot>();
                state.Meta ??= new Dictionary<string, string>();
                return state;
            }
            catch (Exception e) {
                unreadable = e is IOException or UnauthorizedAccessException;
                return null;
            }
        }

        void ReplayJournal(StoreLoadReport report) {
            journalLines = 0;
            if (!fs.Exists(JournalPath)) return;
            string text;
            try {
                text = fs.ReadAllText(JournalPath);
            }
            catch (Exception e) {
                log?.Invoke($"Could not read the library journal: {e.Message}");
                return;
            }
            bool endsWithNewline = text.EndsWith('\n');
            string[] lines = text.Split('\n');
            var good = new List<string>();
            for (int i = 0; i < lines.Length; i++) {
                string line = lines[i].TrimEnd('\r');
                if (line.Length == 0) continue;
                JournalOp op = null;
                try {
                    op = JsonSerializer.Deserialize<JournalOp>(line, LibraryJson.Options);
                }
                catch (JsonException) {
                    // a line cut short by a power failure (the last one), or damaged
                }
                if (op == null || string.IsNullOrEmpty(op.Op)) {
                    report.JournalLinesDiscarded++;
                    continue;
                }
                good.Add(line);
                if (op.Seq <= State.Revision) continue; // already in the snapshot
                Apply(op, State);
                State.Revision = op.Seq;
                report.JournalOpsApplied++;
            }
            journalLines = good.Count;
            if (report.JournalLinesDiscarded > 0 || !endsWithNewline) {
                log?.Invoke($"The library journal had {report.JournalLinesDiscarded} line(s) that could not be read, they were dropped");
                // what is kept is written back whole, so that the next operation does not start in the middle of a line
                SettingsFiles.WriteAtomic(fs, JournalPath, good.Count == 0 ? "" : string.Join("\n", good) + "\n", l => log?.Invoke(l));
            }
        }

        void Apply(JournalOp op, LibraryState state) {
            switch (op.Op) {
                case JournalOp.UpsertItem:
                    if (op.Item != null && !string.IsNullOrEmpty(op.Item.Id)) items[op.Item.Id] = op.Item;
                    break;
                case JournalOp.RemoveItem:
                    if (op.Id != null) items.Remove(op.Id);
                    break;
                case JournalOp.UpsertRoot:
                    if (op.Root != null) {
                        state.Roots.RemoveAll(r => r.Id == op.Root.Id);
                        state.Roots.Add(op.Root);
                    }
                    break;
                case JournalOp.SetMeta:
                    if (op.Key != null) state.Meta[op.Key] = op.Value;
                    break;
            }
        }

        long JournalSize() {
            try {
                return fs.Exists(JournalPath) ? new FileInfo(JournalPath).Length : 0;
            }
            catch (Exception) {
                return 0;
            }
        }
    }
}
