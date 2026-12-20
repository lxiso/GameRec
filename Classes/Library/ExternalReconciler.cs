using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Library {
    // whether a folder is there, asked in a way that a share that does not answer cannot hold the caller
    public interface IRootProbe {
        bool IsAvailable(string path);
    }

    public sealed class DiskRootProbe : IRootProbe {
        public static readonly DiskRootProbe Instance = new();
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(3);

        public bool IsAvailable(string path) {
            if (string.IsNullOrWhiteSpace(path)) return false;
            // the call itself cannot be cancelled: when it hangs, it is left to finish on its own and the folder counts as not there
            var task = Task.Run(() => Directory.Exists(path));
            try {
                return task.Wait(Timeout) && task.Result;
            }
            catch (AggregateException) {
                return false;
            }
        }
    }

    public sealed class ExternalReconcileResult {
        public string RootId { get; set; }
        // the folder is not there: nothing in it is marked, nothing is looked at
        public bool RootOffline { get; set; }
        // it was offline and is there again: nothing is imported again, the items are as they were
        public bool Reconnected { get; set; }
        // the scan was cut short (a folder that could not be read): what it did not see is not known to be gone
        public bool ScanIncomplete { get; set; }
        // every known item was not found in a folder that has nothing in it: a share that is not mounted looks like this, and
        // so does a folder that was emptied. Nothing is marked, and the next time something is in it, it is judged
        public bool SuspectEmpty { get; set; }
        public int Unchanged { get; set; }
        public int Restored { get; set; }
        public int MarkedMissing { get; set; }
        public int Uncertain { get; set; }
        // seen in the ledger with the same size and date: brought in before, or taken out by the user, not offered again
        public int Known { get; set; }
        // the file of a reference changed in place (a folder that is not watched): the index follows the file
        public int Modified { get; set; }
        public List<WatchCandidate> New { get; } = new();
        public List<WatchCandidate> Changed { get; } = new();
    }

    public sealed class ExternalReconcilerServices {
        public IRootProbe Probe { get; set; } = DiskRootProbe.Instance;
        public IImportFiles Files { get; set; } = DiskImportFiles.Instance;
        public ScanSeams Seams { get; set; }
        public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
        public Action<string> Log { get; set; } = _ => { };
    }

    // brings the index of a root that is not the recordings folder in line with the disk. It only reads the disk (the
    // library never moves, renames, writes or deletes in these folders), writes only the index, and never tells "gone" from
    // "not seen": a root that is not there, a folder that could not be read and a listing that is empty where there was
    // something all leave the items as they were. What is new is not imported here: it is handed back as candidates
    public sealed class ExternalReconciler {
        // this many items gone at once from a folder with nothing in it is more likely a drive that is not mounted than a
        // user who deleted them all. One item gone is taken as gone: marking it missing is undone by the next scan that sees it
        public const int MassLoss = 2;

        readonly JsonJournalStore store;
        readonly ExternalReconcilerServices s;

        public ExternalReconciler(JsonJournalStore store, ExternalReconcilerServices services) {
            this.store = store;
            s = services;
        }

        public ExternalReconcileResult Reconcile(string rootId, CancellationToken cancel = default) {
            var result = new ExternalReconcileResult { RootId = rootId };
            var root = store.FindRoot(rootId);
            if (root == null || root.Kind != RootKind.External || string.IsNullOrEmpty(root.Path)) return result;

            if (!s.Probe.IsAvailable(root.Path)) return GoOffline(root, result);
            bool discover = root.Watch && root.Enabled;
            var ops = new List<JournalOp>();
            var now = s.Clock();
            bool incomplete = false;
            if (discover) {
                if (!LibraryScanner.TryScan(root.Path, out var scan, s.Log, s.Seams, ScanOptions.External(root.Recursive))) return GoOffline(root, result);
                result.ScanIncomplete = !scan.Complete;
                incomplete = !scan.Complete;
                ReconcileScan(root, scan, now, result, ops, cancel);
            }
            else ReconcileReferences(root, now, result, ops, cancel);

            // the drive may have gone while it was read: what a listing of a folder that went away says is not trusted
            if (!s.Probe.IsAvailable(root.Path)) return GoOffline(root, result);

            if (root.State == RootState.Offline) result.Reconnected = true;
            var updated = store.FindRoot(rootId) ?? root;
            updated.State = RootState.Online;
            if (discover && !incomplete && !result.SuspectEmpty) updated.LastScanUtc = now;
            ops.Add(JournalOp.ForRoot(updated));
            for (int i = 0; i < ops.Count; i += LibraryIndexer.BatchSize) store.ApplyBatch(ops.Skip(i).Take(LibraryIndexer.BatchSize).ToList());
            return result;
        }

        ExternalReconcileResult GoOffline(LibraryRoot root, ExternalReconcileResult result) {
            result.RootOffline = true;
            result.New.Clear();
            result.Changed.Clear();
            result.Unchanged = result.Restored = result.MarkedMissing = result.Uncertain = result.Known = result.Modified = 0;
            if (root.State != RootState.Offline) {
                root = root.Clone();
                root.State = RootState.Offline;
                store.Apply(JournalOp.ForRoot(root));
            }
            return result;
        }

        static string PathOf(LibraryRoot root, string rel) => Path.Combine(root.Path, rel.Replace('/', Path.DirectorySeparatorChar));

        // ---------------------------------------------------------------- a watched folder: a scan

        void ReconcileScan(LibraryRoot root, ScanResult scan, DateTime now, ExternalReconcileResult result, List<JournalOp> ops, CancellationToken cancel) {
            var cmp = ImportPaths.Comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
            // two items can have one path: the old content of a file that was written over is kept as missing, and the live one
            // is the one the path means
            var known = new Dictionary<string, MediaRecord>(cmp);
            foreach (var item in store.Items.Where(i => i.RootId == root.Id)) {
                if (!known.TryGetValue(item.Rel, out var other) || (other.State == ItemState.Missing && item.State != ItemState.Missing)) known[item.Rel] = item;
            }
            var seen = new HashSet<string>(cmp);
            int stable = Math.Clamp(root.StableSeconds, RootRegistry.MinStableSeconds, RootRegistry.MaxStableSeconds);

            foreach (var entry in scan.Entries) {
                cancel.ThrowIfCancellationRequested();
                seen.Add(entry.Rel);
                string full = PathOf(root, entry.Rel);
                if (known.TryGetValue(entry.Rel, out var item)) {
                    if (item.SizeBytes == entry.Size && item.MtimeUtc == entry.MtimeUtc) {
                        if (item.State == ItemState.Ok) result.Unchanged++;
                        else {
                            var restored = item.Clone();
                            restored.State = ItemState.Ok;
                            restored.StateSinceUtc = now;
                            ops.Add(JournalOp.Upsert(restored));
                            result.Restored++;
                        }
                        continue;
                    }
                    // other size or date: what it is now is decided when it has stopped changing (a file being written over,
                    // a file touched, a new one in the place of the old)
                    result.Changed.Add(Candidate(root, entry, full, stable, item.Id));
                    continue;
                }
                var ledger = store.FindLedger(ImportPaths.Key(full));
                if (ledger != null && ledger.Size == entry.Size && ledger.MtimeUtc == entry.MtimeUtc) {
                    result.Known++;
                    continue;
                }
                result.New.Add(Candidate(root, entry, full, stable, null));
            }

            var live = known.Values.Where(i => !seen.Contains(i.Rel) && i.State != ItemState.Missing).ToList();
            // a listing with nothing in it, where there was something and nothing was left out on purpose, is not taken for proof
            if (live.Count >= MassLoss && scan.Entries.Count == 0 && scan.SkippedFiles.Count == 0 && scan.Complete) {
                result.SuspectEmpty = true;
                s.Log($"The folder '{root.Path}' is empty and it held items: they are left as they were");
                return;
            }
            foreach (var item in live) {
                if (!scan.CoversPath(item.Rel)) {
                    result.Uncertain++;
                    continue;
                }
                var gone = item.Clone();
                gone.State = ItemState.Missing;
                gone.StateSinceUtc = now;
                ops.Add(JournalOp.Upsert(gone));
                result.MarkedMissing++;
            }
        }

        static WatchCandidate Candidate(LibraryRoot root, ScanEntry entry, string full, int stableSeconds, string changedItemId) => new() {
            RootId = root.Id,
            Rel = entry.Rel,
            Path = full,
            Size = entry.Size,
            MtimeUtc = entry.MtimeUtc,
            StableSeconds = stableSeconds,
            ChangedItemId = changedItemId,
        };

        // ---------------------------------------------------------------- a folder that is not watched: its items, one by one

        // the folder of a file brought in by reference can hold anything: it is not walked, each item is looked at
        void ReconcileReferences(LibraryRoot root, DateTime now, ExternalReconcileResult result, List<JournalOp> ops, CancellationToken cancel) {
            var items = store.Items.Where(i => i.RootId == root.Id).ToList();
            var missing = new List<MediaRecord>();
            foreach (var item in items) {
                cancel.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(item.Rel)) continue;
                var stat = s.Files.Stat(PathOf(root, item.Rel));
                switch (stat.Kind) {
                    case ImportEntryKind.File:
                        if (item.SizeBytes == stat.Size && item.MtimeUtc == stat.MtimeUtc && item.State == ItemState.Ok) {
                            result.Unchanged++;
                            break;
                        }
                        var updated = item.Clone();
                        if (item.State != ItemState.Ok) {
                            updated.State = ItemState.Ok;
                            updated.StateSinceUtc = now;
                            result.Restored++;
                        }
                        if (item.SizeBytes != stat.Size || item.MtimeUtc != stat.MtimeUtc) {
                            updated.SizeBytes = stat.Size;
                            updated.MtimeUtc = stat.MtimeUtc;
                            result.Modified++;
                        }
                        ops.Add(JournalOp.Upsert(updated));
                        break;
                    case ImportEntryKind.Missing:
                        if (item.State != ItemState.Missing) missing.Add(item);
                        break;
                    default:
                        // a link, a folder where the file was, something that could not be looked at: it is not known to be gone
                        if (item.State != ItemState.Missing) result.Uncertain++;
                        break;
                }
            }
            if (missing.Count >= MassLoss && missing.Count == items.Count(i => i.State != ItemState.Missing) && FolderLooksEmpty(root)) {
                result.SuspectEmpty = true;
                s.Log($"Nothing of '{root.Path}' is found and the folder is empty: the items are left as they were");
                return;
            }
            foreach (var item in missing) {
                var gone = item.Clone();
                gone.State = ItemState.Missing;
                gone.StateSinceUtc = now;
                ops.Add(JournalOp.Upsert(gone));
                result.MarkedMissing++;
            }
        }

        bool FolderLooksEmpty(LibraryRoot root) {
            try {
                return s.Files.List(root.Path).Count == 0;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                // it cannot be listed: that is not "empty", and not "gone" either, so the caller treats it as suspect
                return true;
            }
        }
    }
}
