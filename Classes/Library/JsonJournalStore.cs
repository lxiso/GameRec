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
        // what the state may be missing: the caller brings it back in line with the disk (a reconcile) and compacts
        public bool NeedsRebuild { get; set; }
        public int JournalOpsApplied { get; set; }
        public int JournalLinesDiscarded { get; set; }
        // the last line was cut short (a power failure while writing): that operation was never acknowledged
        public bool JournalTailCut { get; set; }
        // a line in the middle could not be read, or operations are missing between two that were
        public bool JournalDamaged { get; set; }
        public bool JournalSequenceGap { get; set; }
        // the journal as it was found, kept before anything was dropped from it
        public string JournalKeptAs { get; set; }
    }

    // the library's own state: a snapshot and, after it, a journal with one operation per line. The snapshot is written
    // whole (atomically) and the one before it is kept; the journal is appended and flushed. What cannot be read is kept
    // aside under another name before it is dropped from the live file, never deleted. What the store holds is not
    // handed out: reads give copies, and the only way to change it is Apply, which writes the journal first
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
        LibraryState state = new();
        Dictionary<string, MediaRecord> items = new();
        int journalLines;
        // the live journal does not end on a line break (it could not be rewritten): the next write starts one
        bool needsLeadingNewline;

        public StoreLoadReport Report { get; private set; } = new();

        public JsonJournalStore(string directory, IFileOps fs = null, Func<DateTime> clock = null, Action<string> log = null) {
            this.directory = directory;
            this.fs = fs ?? DiskFileOps.Instance;
            this.clock = clock ?? (() => DateTime.Now);
            this.log = log;
        }

        // where the library keeps its files (the retries of the watched folders are kept next to them) and how it reaches them
        public string FolderPath => directory;
        public IFileOps Files => fs;

        string SnapshotPath => Path.Combine(directory, SnapshotName);
        string BackupPath => Path.Combine(directory, BackupName);
        string JournalPath => Path.Combine(directory, JournalName);

        public long Revision {
            get {
                lock (gate) return state.Revision;
            }
        }

        public int SchemaVersion {
            get {
                lock (gate) return state.SchemaVersion;
            }
        }

        // the records themselves, for what only reads them (a query over every record would copy all of them for nothing). The
        // store never changes a record it holds, a change puts a new one in its place, so what was read stays as it was; whoever
        // has them must not change them
        internal IReadOnlyList<MediaRecord> ReadOnlyItems() {
            lock (gate) return items.Values.ToList();
        }

        // copies: changing one changes nothing in the store
        public IReadOnlyList<MediaRecord> Items {
            get {
                lock (gate) return items.Values.Select(i => i.Clone()).ToList();
            }
        }

        public IReadOnlyList<LibraryRoot> Roots {
            get {
                lock (gate) return state.Roots.Select(r => r.Clone()).ToList();
            }
        }

        public IReadOnlyList<LibraryAlbum> Albums {
            get {
                lock (gate) return state.Albums.Select(a => a.Clone()).ToList();
            }
        }

        public IReadOnlyList<TrashEntry> Trash {
            get {
                lock (gate) return state.Trash.Select(t => t.Clone()).ToList();
            }
        }

        public IReadOnlyList<LedgerEntry> Ledger {
            get {
                lock (gate) return state.Ledger.Select(l => l.Clone()).ToList();
            }
        }

        public LedgerEntry FindLedger(string pathKey) {
            lock (gate) return state.Ledger.FirstOrDefault(l => string.Equals(l.PathKey, pathKey, StringComparison.Ordinal))?.Clone();
        }

        public TrashEntry FindTrash(string trashId) {
            lock (gate) return state.Trash.FirstOrDefault(t => t.TrashId == trashId)?.Clone();
        }

        public int Count {
            get {
                lock (gate) return items.Count;
            }
        }

        public MediaRecord Find(string id) {
            lock (gate) return items.TryGetValue(id, out var item) ? item.Clone() : null;
        }

        public string MetaValue(string key) {
            lock (gate) return state.Meta.TryGetValue(key, out var value) ? value : null;
        }

        public LibraryRoot FindRoot(string id) {
            lock (gate) return state.Roots.FirstOrDefault(r => r.Id == id)?.Clone();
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
                        report.NeedsRebuild = true;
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
                    report.NeedsRebuild = true;
                }
                if (loaded == null) {
                    loaded = new LibraryState();
                    // a first run has nothing to rebuild; a snapshot that was there and could not be read does
                    report.NeedsRebuild = !report.SnapshotMissing;
                }

                state = loaded;
                // the last record of an id is the one that counts, and the ids keep the order they first came in
                items = new Dictionary<string, MediaRecord>(state.Items.Count);
                foreach (var item in state.Items) {
                    if (!string.IsNullOrEmpty(item.Id)) items[item.Id] = item;
                }
                ReplayJournal(report);
                Report = report;
                if (journalLines > CompactAtLines || JournalSize() > CompactAtBytes) Compact();
                return report;
            }
        }

        public void Apply(JournalOp op) => ApplyBatch([op]);

        // changes one item as a read, a change and a write that nobody can come between: what the background work finds
        // out about a video is put in without undoing what the user did to it a moment ago. False when the item is gone
        public bool Update(string id, Func<MediaRecord, bool> change) {
            lock (gate) {
                if (!items.TryGetValue(id, out var item)) return false;
                var copy = item.Clone();
                if (!change(copy)) return true;
                ApplyBatch([JournalOp.Upsert(copy)]);
                return true;
            }
        }

        // one write for all of them: either the whole line group is in the journal or, after a crash, the part of it that
        // was written is read back one operation at a time
        public void ApplyBatch(IEnumerable<JournalOp> ops) {
            lock (gate) {
                var text = new StringBuilder();
                var accepted = new List<JournalOp>();
                long revision = state.Revision;
                foreach (var source in ops) {
                    // the store keeps its own copy: what the caller does with its object afterwards changes nothing here
                    var op = CopyOf(source);
                    op.Seq = ++revision;
                    text.Append(JsonSerializer.Serialize(op, LibraryJson.Options)).Append('\n');
                    accepted.Add(op);
                }
                if (accepted.Count == 0) return;
                Directory.CreateDirectory(directory);
                // written before it is applied: what the state holds is always in the journal, and when the write fails
                // the state is as it was
                using (var stream = new FileStream(JournalPath, FileMode.Append, FileAccess.Write, FileShare.Read)) {
                    byte[] bytes = new UTF8Encoding(false).GetBytes((needsLeadingNewline ? "\n" : "") + text);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                needsLeadingNewline = false;
                state.Revision = revision;
                journalLines += accepted.Count;
                foreach (var op in accepted) Apply(op, state);
            }
        }

        static JournalOp CopyOf(JournalOp op) => new() {
            Seq = op.Seq,
            Op = op.Op,
            Id = op.Id,
            Key = op.Key,
            Value = op.Value,
            Item = op.Item?.Clone(),
            Root = op.Root?.Clone(),
            Album = op.Album?.Clone(),
            Trash = op.Trash?.Clone(),
            Ledger = op.Ledger?.Clone(),
        };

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
                state.Items = items.Values.OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
                string json = JsonSerializer.Serialize(state, LibraryJson.Options);
                if (!SettingsFiles.WriteAtomic(fs, SnapshotPath, json, line => log?.Invoke(line))) return false;
                try {
                    if (fs.Exists(JournalPath)) fs.Delete(JournalPath);
                    needsLeadingNewline = false;
                }
                catch (Exception e) {
                    // harmless: the operations in it are already in the snapshot and are skipped by their numbers
                    log?.Invoke($"Could not empty the library journal: {e.Message}");
                }
                journalLines = 0;
                return true;
            }
        }

        // read as UTF-8 as it is, without making a text of ten megabytes first. What the text reading would have made of the
        // file differently (another encoding, a byte that is not UTF-8) is left to the text reading, as it always was
        LibraryState ParseSnapshot(string path) {
            byte[] bytes = fs.ReadAllBytes(path);
            int start = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) start = 3;
            bool otherEncoding = bytes.Length >= 2 && ((bytes[0] == 0xFE && bytes[1] == 0xFF) || (bytes[0] == 0xFF && bytes[1] == 0xFE));
            if (!otherEncoding) {
                try {
                    return JsonSerializer.Deserialize<LibraryState>(new ReadOnlySpan<byte>(bytes, start, bytes.Length - start), LibraryJson.Options);
                }
                catch (Exception) {
                    // damaged, or not UTF-8: the text reading says which, and gives the same answer it always gave
                }
            }
            return JsonSerializer.Deserialize<LibraryState>(fs.ReadAllText(path), LibraryJson.Options);
        }

        LibraryState TryReadSnapshot(string path, out bool unreadable) {
            unreadable = false;
            if (!fs.Exists(path)) return null;
            try {
                var read = ParseSnapshot(path);
                if (read == null) return null;
                read.Items ??= new List<MediaRecord>();
                read.Roots ??= new List<LibraryRoot>();
                read.Albums ??= new List<LibraryAlbum>();
                read.Trash ??= new List<TrashEntry>();
                read.Ledger ??= new List<LedgerEntry>();
                read.Meta ??= new Dictionary<string, string>();
                return read;
            }
            catch (Exception e) {
                unreadable = e is IOException or UnauthorizedAccessException;
                return null;
            }
        }

        void ReplayJournal(StoreLoadReport report) {
            journalLines = 0;
            needsLeadingNewline = false;
            if (!fs.Exists(JournalPath)) return;
            string text;
            try {
                text = fs.ReadAllText(JournalPath);
            }
            catch (Exception e) {
                log?.Invoke($"Could not read the library journal: {e.Message}");
                report.JournalDamaged = true;
                report.NeedsRebuild = true;
                return;
            }
            bool endsWithNewline = text.EndsWith('\n');
            string[] lines = text.Split('\n');
            int lastContent = Array.FindLastIndex(lines, l => l.TrimEnd('\r').Length > 0);
            var good = new List<string>();
            long expected = state.Revision + 1;
            for (int i = 0; i < lines.Length; i++) {
                string line = lines[i].TrimEnd('\r');
                if (line.Length == 0) continue;
                JournalOp op = null;
                try {
                    op = JsonSerializer.Deserialize<JournalOp>(line, LibraryJson.Options);
                }
                catch (JsonException) {
                    // cut short, or damaged
                }
                if (op == null || string.IsNullOrEmpty(op.Op)) {
                    report.JournalLinesDiscarded++;
                    if (i == lastContent && !endsWithNewline) report.JournalTailCut = true;
                    else report.JournalDamaged = true;
                    continue;
                }
                good.Add(line);
                if (op.Seq <= state.Revision) continue; // already in the snapshot
                // numbers that are not consecutive mean an operation is missing in between
                if (op.Seq != expected) report.JournalSequenceGap = true;
                expected = op.Seq + 1;
                Apply(op, state);
                state.Revision = op.Seq;
                report.JournalOpsApplied++;
            }
            journalLines = good.Count;
            if (report.JournalDamaged || report.JournalSequenceGap) report.NeedsRebuild = true;
            if (report.JournalLinesDiscarded == 0 && endsWithNewline) return;

            log?.Invoke($"The library journal had {report.JournalLinesDiscarded} line(s) that could not be read");
            // the journal as it was is kept before the live one is rewritten without those lines. When it cannot be
            // kept the live one is left as it is (the damage stays in it until the next compaction) and the next
            // operation starts on a new line
            string keptAs = KeepJournal();
            if (keptAs == null) {
                needsLeadingNewline = !endsWithNewline;
                return;
            }
            report.JournalKeptAs = keptAs;
            if (!SettingsFiles.WriteAtomic(fs, JournalPath, good.Count == 0 ? "" : string.Join("\n", good) + "\n", l => log?.Invoke(l))) needsLeadingNewline = !endsWithNewline;
        }

        string KeepJournal() {
            string baseName = SettingsMigration.CorruptFileName(JournalPath, clock());
            for (int i = 0; i < 100; i++) {
                string aside = baseName + (i == 0 ? "" : "." + i);
                if (fs.Exists(aside)) continue;
                try {
                    fs.Copy(JournalPath, aside, overwrite: false);
                    return aside;
                }
                catch (Exception e) {
                    log?.Invoke($"Could not keep the library journal as {aside}: {e.Message}");
                    return null;
                }
            }
            return null;
        }

        void Apply(JournalOp op, LibraryState target) {
            switch (op.Op) {
                case JournalOp.UpsertItem:
                    if (op.Item != null && !string.IsNullOrEmpty(op.Item.Id)) items[op.Item.Id] = op.Item;
                    break;
                case JournalOp.RemoveItem:
                    if (op.Id != null) items.Remove(op.Id);
                    break;
                case JournalOp.UpsertRoot:
                    if (op.Root != null) {
                        target.Roots.RemoveAll(r => r.Id == op.Root.Id);
                        target.Roots.Add(op.Root);
                    }
                    break;
                case JournalOp.UpsertTrash:
                    if (op.Trash != null && !string.IsNullOrEmpty(op.Trash.TrashId)) {
                        target.Trash.RemoveAll(t => t.TrashId == op.Trash.TrashId);
                        target.Trash.Add(op.Trash);
                    }
                    break;
                case JournalOp.UpsertAlbum:
                    if (op.Album != null && !string.IsNullOrEmpty(op.Album.Id)) {
                        target.Albums.RemoveAll(a => a.Id == op.Album.Id);
                        target.Albums.Add(op.Album);
                    }
                    break;
                case JournalOp.RemoveAlbum:
                    if (op.Id != null) target.Albums.RemoveAll(a => a.Id == op.Id);
                    break;
                case JournalOp.LedgerPut:
                    if (op.Ledger != null && !string.IsNullOrEmpty(op.Ledger.PathKey)) {
                        target.Ledger.RemoveAll(l => string.Equals(l.PathKey, op.Ledger.PathKey, StringComparison.Ordinal));
                        target.Ledger.Add(op.Ledger);
                    }
                    break;
                case JournalOp.SetMeta:
                    if (op.Key != null) target.Meta[op.Key] = op.Value;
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
