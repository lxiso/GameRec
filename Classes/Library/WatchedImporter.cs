using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RePlays.Library {
    public enum WatchOutcome {
        // nothing was due
        Idle,
        // a recording is going on: nothing was read
        Paused,
        // there is work, but it is waiting for its time (a retry, the importer is busy with the user's own import)
        Deferred,
        Imported,
        // a file that was moved came back as the same item: same identity, same favorite, tags and albums
        Relinked,
        // a file that was touched, the same content: the item follows its new size and date
        Touched,
        // same content as something in the library, not imported, not offered again
        Duplicate,
        // gone before it was looked at
        Gone,
        // it changed while it was looked at: the wait starts again
        Unstable,
        // it will not be tried again unless the file changes
        GaveUp,
    }

    public sealed class WatchStepResult {
        public WatchOutcome Outcome { get; set; }
        public string Path { get; set; }
        public string MediaId { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
    }

    public sealed class WatchedServices {
        public IImportFiles Files { get; set; } = DiskImportFiles.Instance;
        public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
        public Func<bool> IsRecording { get; set; } = () => false;
        public Func<string, bool> IsBeingRecorded { get; set; } = _ => false;
        public Func<ImportSettings> Settings { get; set; } = () => new ImportSettings();
        public Action<string> Log { get; set; } = _ => { };
        // how long to wait before trying again a file that could not be brought in: 1, 5 and 15 minutes, then it is given up
        public TimeSpan[] RetryDelays { get; set; } = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15)];
        // a probe that cannot run (no ffprobe) is not the file's fault: it waits this long and is never given up
        public TimeSpan ToolMissingDelay { get; set; } = TimeSpan.FromMinutes(15);
        public TimeSpan BusyDelay { get; set; } = TimeSpan.FromSeconds(30);
        // where what failed is kept between runs (null: only in memory, as before)
        public WatchRetryStore Retries { get; set; }
        // a record older than this is not trusted any more (a file that was deleted while the application was off leaves one behind)
        public TimeSpan RecordLifetime { get; set; } = TimeSpan.FromDays(30);
    }

    // what happens to a video of a watched folder from the time it is seen to the time it is in the library: it is waited for
    // until it is stable (FileStabilizer), then one at a time, when nothing is being recorded, it is recognized (touched,
    // moved, written over) or imported by reference. The disk is only read, and ledger and index are all that is written.
    // Core only: no timer, no thread, no FileSystemWatcher. Whoever runs it (E3.6b) calls Offer, Poll and Step as often as
    // it likes and on the thread and priority it likes
    public sealed class WatchedImporter {
        sealed class Pending {
            public WatchCandidate Candidate;
            public DateTime NotBeforeUtc;
        }

        readonly JsonJournalStore store;
        readonly ImportService import;
        readonly WatchedServices s;
        readonly FileStabilizer stabilizer;
        readonly object gate = new();
        readonly List<Pending> ready = new();
        // ImportPaths.Key of the file -> what failed and what it was like (size, date): a file given up on is not tried again while
        // it is the same, one that changed starts again, and one that waits for its retry goes on from the attempt it was at. This
        // is what WatchRetryStore keeps between runs. At most WatchRetryStore.MaxEntries
        readonly Dictionary<string, RetryRecord> tracked = new(StringComparer.Ordinal);
        readonly object saveGate = new();
        bool dirty;
        bool saveFailing;

        public WatchedImporter(JsonJournalStore store, ImportService import, WatchedServices services) {
            this.store = store;
            this.import = import;
            s = services;
            stabilizer = new FileStabilizer(services.Files, services.Clock, services.IsBeingRecorded);
            Restore();
        }

        // files that failed and were given up on, or that wait for a retry
        public int GivenUp {
            get {
                lock (gate) return tracked.Values.Count(r => r.GaveUp);
            }
        }

        public int Retrying {
            get {
                lock (gate) return tracked.Values.Count(r => !r.GaveUp);
            }
        }

        public RetryRecord RetryOf(string path) {
            lock (gate) return tracked.TryGetValue(KeyOf(path), out var r) ? r.Clone() : null;
        }

        // what the last run left: only what can be trusted is taken, and whatever is out of bounds is brought in. Nothing is read
        // from the folders, and nothing is tried: the files are offered by the next scan, which is what brings them back
        void Restore() {
            if (s.Retries == null) return;
            var now = s.Clock();
            TimeSpan longest = s.RetryDelays.Length == 0 ? TimeSpan.Zero : s.RetryDelays.Max();
            if (s.ToolMissingDelay > longest) longest = s.ToolMissingDelay;
            List<RetryRecord> loaded;
            try {
                loaded = s.Retries.Load();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                s.Log($"Watched folders: the retries of the last run could not be read: {e.Message}");
                return;
            }
            lock (gate) {
                foreach (var r in loaded) {
                    if (r.SinceUtc > now) r.SinceUtc = now;
                    if (now - r.SinceUtc > s.RecordLifetime) {
                        dirty = true;
                        continue;
                    }
                    if (r.GaveUp) r.NotBeforeUtc = default;
                    else {
                        // a retry is a number of attempts and a time: neither may be what stops the file forever
                        if (r.Attempts < 1) r.Attempts = 1;
                        if (r.Attempts > s.RetryDelays.Length) r.Attempts = s.RetryDelays.Length;
                        if (r.NotBeforeUtc > now + longest) r.NotBeforeUtc = now + longest;
                    }
                    tracked[r.PathKey] = r;
                }
                if (s.Retries.Report.Dropped > 0 || loaded.Count > MaxTracked) dirty = true;
            }
            while (tracked.Count > MaxTracked) Evict();
        }

        const int MaxTracked = WatchRetryStore.MaxEntries;

        // the key of a path (the one the ledger uses); a path that cannot be normalized is kept as it is, in memory only
        static string KeyOf(string path) {
            try {
                return ImportPaths.Key(path);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
                return path;
            }
        }

        static bool Same(RetryRecord r, WatchCandidate c) => r.Size == c.Size && r.MtimeUtc == c.MtimeUtc && string.Equals(r.RootId, c.RootId, StringComparison.Ordinal);

        // what the file is now: it is remembered, replacing what was
        RetryRecord Put(WatchCandidate c, string key, string state, string code, int attempts, DateTime notBefore) {
            lock (gate) {
                if (!tracked.ContainsKey(key) && tracked.Count >= MaxTracked) Evict();
                var record = new RetryRecord {
                    PathKey = key,
                    RootId = c.RootId,
                    Size = c.Size,
                    MtimeUtc = c.MtimeUtc,
                    Code = SafeCode(code),
                    Attempts = attempts,
                    NotBeforeUtc = notBefore,
                    State = state,
                    SinceUtc = s.Clock(),
                };
                tracked[key] = record;
                dirty = true;
                return record;
            }
        }

        // a retry goes before a file that was given up on (that one is what stops the same file from coming back as new)
        void Evict() {
            lock (gate) {
                var victim = tracked.Values.OrderBy(r => r.GaveUp).ThenBy(r => r.SinceUtc).ThenBy(r => r.PathKey, StringComparer.Ordinal).FirstOrDefault();
                if (victim == null) return;
                tracked.Remove(victim.PathKey);
                dirty = true;
                s.Log($"Watched folders: too many files that failed, '{victim.PathKey}' is forgotten and may be tried again");
            }
        }

        static string SafeCode(string code) => !string.IsNullOrEmpty(code) && code.Length <= WatchRetryStore.MaxCodeLength && code.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_') ? code : "Unknown";

        void Drop(string key) {
            lock (gate) {
                if (tracked.Remove(key)) dirty = true;
            }
        }

        // the retries go to the disk, once for all that changed since the last time. Not being able to is not a failure of the
        // import: it goes on in memory, says so once, and tries again at the next change
        void Flush() {
            if (s.Retries == null) return;
            lock (saveGate) {
                List<RetryRecord> snapshot;
                lock (gate) {
                    if (!dirty) return;
                    dirty = false;
                    snapshot = tracked.Values.Select(r => r.Clone()).ToList();
                }
                bool ok;
                try {
                    ok = s.Retries.Save(snapshot);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    s.Log($"Watched folders: could not write the retries: {e.Message}");
                    ok = false;
                }
                if (!ok) {
                    lock (gate) dirty = true;
                    if (!saveFailing) s.Log("Watched folders: the retries cannot be kept on disk for now (a restart may try those files again)");
                }
                else if (saveFailing) s.Log("Watched folders: the retries are being kept again");
                saveFailing = !ok;
            }
        }

        // the folders that are not watched (or are not in the library any more) do not keep a thing: whatever the settings did to
        // them, the records go. An offline folder is not one of those: it is watched, and its records wait for it
        public int PruneRetries() {
            int dropped = 0;
            lock (gate) {
                foreach (var r in tracked.Values.ToList()) {
                    var root = store.FindRoot(r.RootId);
                    if (root != null && root.Kind == RootKind.External && root.Watch) continue;
                    tracked.Remove(r.PathKey);
                    dropped++;
                }
                if (dropped > 0) dirty = true;
            }
            Flush();
            return dropped;
        }

        public int Waiting => stabilizer.Count;
        public int Ready {
            get {
                lock (gate) return ready.Count;
            }
        }

        // what a scan found. A path already given up on, with the same size and date, is not taken again
        public int Offer(ExternalReconcileResult found) {
            int taken = 0;
            lock (gate) {
                foreach (var candidate in found.New.Concat(found.Changed)) {
                    string key = KeyOf(candidate.Path);
                    if (tracked.TryGetValue(key, out var was)) {
                        if (Same(was, candidate)) {
                            if (was.GaveUp) continue;
                        }
                        else {
                            // another file than the one that failed: it starts again
                            tracked.Remove(key);
                            dirty = true;
                        }
                    }
                    if (ready.Any(p => string.Equals(p.Candidate.Path, candidate.Path, ImportPaths.Comparison))) continue;
                    if (stabilizer.Observe(candidate)) taken++;
                }
            }
            Flush();
            return taken;
        }

        // a folder that stopped being watched, or that is not there: what waited for it is dropped (a later scan offers it
        // again), and no file of it is looked at, which on a share that does not answer would hold the caller
        public int Forget(string rootId) {
            lock (gate) {
                int dropped = stabilizer.ForgetRoot(rootId);
                dropped += ready.RemoveAll(p => p.Candidate.RootId == rootId);
                return dropped;
            }
        }

        // the references of a folder go out of the library (after Forget: nothing of it waits). Only the index changes
        public RootForgetReport ForgetItems(string rootId) {
            Forget(rootId);
            PruneRetries();
            return import.ForgetRoot(rootId);
        }

        // the second readings that are due: what is stable goes to the queue, what is gone is dropped
        public List<WatchStepResult> Poll() {
            var results = new List<WatchStepResult>();
            lock (gate) {
                foreach (var report in stabilizer.Poll()) {
                    switch (report.Event) {
                        case StabilityEvent.Stable:
                            // one that was waiting for a retry (before a restart) keeps its time
                            var now = s.Clock();
                            var notBefore = now;
                            if (tracked.TryGetValue(KeyOf(report.Candidate.Path), out var waiting) && !waiting.GaveUp && Same(waiting, report.Candidate) && waiting.NotBeforeUtc > now)
                                notBefore = waiting.NotBeforeUtc;
                            ready.Add(new Pending { Candidate = report.Candidate, NotBeforeUtc = notBefore });
                            break;
                        case StabilityEvent.Gone:
                            Drop(KeyOf(report.Candidate.Path));
                            results.Add(new WatchStepResult { Outcome = WatchOutcome.Gone, Path = report.Candidate.Path });
                            break;
                        default:
                            GiveUp(report.Candidate, "Unreadable", "the file could not be opened for reading");
                            results.Add(new WatchStepResult { Outcome = WatchOutcome.GaveUp, Path = report.Candidate.Path, Code = "Unreadable" });
                            break;
                    }
                }
            }
            Flush();
            return results;
        }

        // one file, the oldest that is due. Nothing is read while a recording goes on
        public WatchStepResult Step(CancellationToken cancel = default) {
            Pending next;
            lock (gate) {
                if (ready.Count == 0) return new WatchStepResult { Outcome = WatchOutcome.Idle };
                if (Recording()) return new WatchStepResult { Outcome = WatchOutcome.Paused };
                var now = s.Clock();
                next = ready.Where(p => p.NotBeforeUtc <= now).OrderBy(p => p.NotBeforeUtc).FirstOrDefault();
                if (next == null) return new WatchStepResult { Outcome = WatchOutcome.Deferred };
                ready.Remove(next);
            }
            try {
                var result = Resolve(next, cancel);
                return result;
            }
            catch (OperationCanceledException) {
                lock (gate) ready.Add(next);
                throw;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return Fail(next, "IOError", e.Message);
            }
            finally {
                Flush();
            }
        }

        bool Recording() => (s.Settings()?.pauseWhileRecording ?? true) && s.IsRecording();

        // ---------------------------------------------------------------- what a stable file is

        WatchStepResult Resolve(Pending pending, CancellationToken cancel) {
            var c = pending.Candidate;
            var root = store.FindRoot(c.RootId);
            // the root went offline or stopped being watched while it waited: it is looked at again by the next scan
            if (root == null || root.State == RootState.Offline || !root.Watch || !root.Enabled || string.IsNullOrEmpty(root.Path))
                return new WatchStepResult { Outcome = WatchOutcome.Gone, Path = c.Path, Code = "RootUnavailable" };

            var stat = s.Files.Stat(c.Path);
            if (stat.Kind != ImportEntryKind.File) {
                Drop(KeyOf(c.Path));
                return new WatchStepResult { Outcome = WatchOutcome.Gone, Path = c.Path };
            }
            if (stat.Size != c.Size || stat.MtimeUtc != c.MtimeUtc) return Unstable(c, stat);
            if (s.IsBeingRecorded(c.Path)) return Unstable(c, stat);

            string fp;
            try {
                using var stream = s.Files.OpenRead(c.Path);
                fp = ImportFingerprint.Partial(stream, stat.Size);
            }
            catch (EndOfStreamException) {
                return Unstable(c, s.Files.Stat(c.Path));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return Retry(pending, "Unreadable", e.Message);
            }
            var after = s.Files.Stat(c.Path);
            if (after.Kind != ImportEntryKind.File || after.Size != stat.Size || after.MtimeUtc != stat.MtimeUtc) return Unstable(c, after);

            string key = ImportPaths.Key(c.Path);
            var now = s.Clock();

            // an item at this path, or what the ledger says of it: the same content is the same item, touched
            var onPath = c.ChangedItemId != null ? store.Find(c.ChangedItemId) : null;
            var ledger = store.FindLedger(key);
            MediaRecord previous = onPath ?? (ledger?.MediaId != null ? store.Find(ledger.MediaId) : null);
            string previousFp = onPath != null ? onPath.Fp : ledger?.Fp;
            if (onPath != null || ledger != null) {
                if (previousFp == null || previousFp == fp) return Touch(c, stat, fp, previous, ledger, key, now);
                // another content at the same path: the old item is not this file any more, this one is new
                if (previous != null && previous.State != ItemState.Missing && previous.RootId == c.RootId && string.Equals(previous.Rel, c.Rel, ImportPaths.Comparison)) {
                    var gone = previous.Clone();
                    gone.State = ItemState.Missing;
                    gone.StateSinceUtc = now;
                    store.Apply(JournalOp.Upsert(gone));
                }
                // the path was brought in with the old content: it is not a reason to leave the new one out (an import that
                // finds the path in the ledger as imported calls it a duplicate)
                if (ledger != null && ledger.State == LedgerState.Imported) {
                    ledger.State = LedgerState.Ignored;
                    ledger.SinceUtc = now;
                    store.Apply(JournalOp.ForLedger(ledger));
                }
            }

            var moved = FindMoved(c, stat.Size, fp);
            if (moved != null) return Relink(c, stat, fp, moved, key, now);

            return ImportNew(pending, root, stat, fp, key, cancel);
        }

        WatchStepResult Touch(WatchCandidate c, ImportStat stat, string fp, MediaRecord item, LedgerEntry ledger, string key, DateTime now) {
            var ops = new List<JournalOp>();
            if (item != null) {
                var updated = item.Clone();
                updated.SizeBytes = stat.Size;
                updated.MtimeUtc = stat.MtimeUtc;
                updated.Fp ??= fp;
                if (updated.State != ItemState.Ok) {
                    updated.State = ItemState.Ok;
                    updated.StateSinceUtc = now;
                }
                ops.Add(JournalOp.Upsert(updated));
            }
            if (ledger != null) {
                ledger.Size = stat.Size;
                ledger.MtimeUtc = stat.MtimeUtc;
                ledger.Fp ??= fp;
                ops.Add(JournalOp.ForLedger(ledger));
            }
            if (ops.Count > 0) store.ApplyBatch(ops);
            Drop(key);
            return new WatchStepResult { Outcome = WatchOutcome.Touched, Path = c.Path, MediaId = item?.Id };
        }

        // an item of a folder that is there, that is not at its place any more, and has the content of this file. When more than
        // one fits (the same video brought in twice, on purpose) the one with the same file name is the one, else the one that
        // was in the library first: the content is the same, so what is lost by a wrong guess is only which of the two
        // keeps the favorite. Leaving the file alone instead would make it a "duplicate" of items that are not there
        MediaRecord FindMoved(WatchCandidate c, long size, string fp) {
            var matches = new List<MediaRecord>();
            foreach (var item in store.Items) {
                if (item.Fp != fp || item.SizeBytes != size || item.ImportMode != "reference") continue;
                var root = store.FindRoot(item.RootId);
                if (root == null || root.Kind != RootKind.External || root.State == RootState.Offline || string.IsNullOrEmpty(root.Path)) continue;
                if (string.Equals(item.RootId, c.RootId, StringComparison.Ordinal) && string.Equals(item.Rel, c.Rel, ImportPaths.Comparison)) continue;
                // gone, or about to be marked: the file of the item is not where it was (the move may be seen before the scan marks it)
                if (item.State == ItemState.Ok && s.Files.Stat(Path.Combine(root.Path, item.Rel.Replace('/', Path.DirectorySeparatorChar))).Kind != ImportEntryKind.Missing) continue;
                if (item.State != ItemState.Ok && item.State != ItemState.Missing) continue;
                matches.Add(item);
            }
            if (matches.Count <= 1) return matches.FirstOrDefault();
            string name = Path.GetFileName(c.Rel);
            var chosen = matches
                .OrderByDescending(i => string.Equals(Path.GetFileName(i.Rel), name, ImportPaths.Comparison))
                .ThenBy(i => i.AddedAtUtc)
                .ThenBy(i => i.Id, StringComparer.Ordinal)
                .First();
            s.Log($"'{c.Path}' could be any of {matches.Count} items that are gone: it is linked to {chosen.Id}");
            return chosen;
        }

        WatchStepResult Relink(WatchCandidate c, ImportStat stat, string fp, MediaRecord item, string key, DateTime now) {
            var moved = item.Clone();
            moved.RootId = c.RootId;
            moved.Rel = c.Rel;
            moved.SizeBytes = stat.Size;
            moved.MtimeUtc = stat.MtimeUtc;
            moved.State = ItemState.Ok;
            moved.StateSinceUtc = now;
            var ledger = store.FindLedger(key) ?? new LedgerEntry { PathKey = key };
            ledger.Size = stat.Size;
            ledger.MtimeUtc = stat.MtimeUtc;
            ledger.Fp = fp;
            ledger.MediaId = item.Id;
            ledger.State = LedgerState.Imported;
            ledger.SinceUtc = now;
            try {
                store.ApplyBatch([JournalOp.Upsert(moved), JournalOp.ForLedger(ledger)]);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return Fail(new Pending { Candidate = c }, ImportFailure.JournalFailed, e.Message);
            }
            Drop(key);
            return new WatchStepResult { Outcome = WatchOutcome.Relinked, Path = c.Path, MediaId = item.Id };
        }

        // ---------------------------------------------------------------- a new file

        WatchStepResult ImportNew(Pending pending, LibraryRoot root, ImportStat stat, string fp, string key, CancellationToken cancel) {
            var c = pending.Candidate;
            var request = new ImportCommitRequest {
                Mode = ImportMode.Reference,
                Rows = [new ImportCommitRow { Path = c.Path, Game = WatchedGame.Of(root, c.Rel) }],
            };
            var report = import.CommitAs(request, MediaOrigin.Watched, null, cancel);
            if (report.Refused != null) {
                // the user's own import is running: this one waits its turn
                pending.NotBeforeUtc = s.Clock() + s.BusyDelay;
                lock (gate) ready.Add(pending);
                return new WatchStepResult { Outcome = WatchOutcome.Deferred, Path = c.Path, Code = report.Refused };
            }
            var item = report.Items.Count > 0 ? report.Items[0] : null;
            if (item == null) return Fail(pending, "NoReport", "the import said nothing");
            switch (item.Outcome) {
                case ImportOutcome.Imported:
                    Drop(key);
                    return new WatchStepResult { Outcome = WatchOutcome.Imported, Path = c.Path, MediaId = item.MediaId };
                case ImportOutcome.SkippedDuplicate:
                    // it is the same as something that is in the library: it is not brought in and not offered again
                    Ignore(c, stat, fp, key, item.MediaId);
                    Drop(key);
                    return new WatchStepResult { Outcome = WatchOutcome.Duplicate, Path = c.Path, MediaId = item.MediaId, Code = item.Code, Message = item.Message };
                case ImportOutcome.Cancelled:
                    // Step puts it back in the queue
                    throw new OperationCanceledException(cancel);
            }
            return Classify(pending, item);
        }

        WatchStepResult Classify(Pending pending, ImportItemReport item) {
            var c = pending.Candidate;
            switch (item.Code) {
                // it is not finished or it is the recording of the application: the wait starts again
                case nameof(ImportRejection.BeingWritten):
                case nameof(ImportRejection.BeingRecorded):
                case nameof(ImportRejection.ZeroSize):
                case ImportFailure.SourceChanged:
                    return Unstable(c, s.Files.Stat(c.Path));
                case nameof(ImportRejection.NotFound):
                    Drop(KeyOf(c.Path));
                    return new WatchStepResult { Outcome = WatchOutcome.Gone, Path = c.Path };
                // not the file's fault: wait, and try again with the same file. There is no limit
                case ImportFailure.ProbeUnavailable:
                    pending.NotBeforeUtc = s.Clock() + s.ToolMissingDelay;
                    lock (gate) ready.Add(pending);
                    return new WatchStepResult { Outcome = WatchOutcome.Deferred, Path = c.Path, Code = item.Code, Message = item.Message };
                // what no wait will change
                case nameof(ImportRejection.InsideLibrary):
                case nameof(ImportRejection.Extension):
                case nameof(ImportRejection.Link):
                case nameof(ImportRejection.InvalidName):
                case nameof(ImportRejection.NotARegularFile):
                case nameof(ImportRejection.NotAbsolute):
                case nameof(ImportRejection.OverlapsLibrary):
                    GiveUp(c, item.Code, item.Message);
                    return new WatchStepResult { Outcome = WatchOutcome.GaveUp, Path = c.Path, Code = item.Code, Message = item.Message };
            }
            return Retry(pending, item.Code, item.Message);
        }

        // the file could not be brought in: again after 1, 5 and 15 minutes, then not any more (until the file changes)
        WatchStepResult Retry(Pending pending, string code, string message) {
            var c = pending.Candidate;
            string key = KeyOf(c.Path);
            int n;
            lock (gate) n = tracked.TryGetValue(key, out var was) && !was.GaveUp && Same(was, c) ? was.Attempts : 0;
            if (n >= s.RetryDelays.Length) {
                GiveUp(c, code, message, n);
                return new WatchStepResult { Outcome = WatchOutcome.GaveUp, Path = c.Path, Code = code, Message = message };
            }
            pending.NotBeforeUtc = s.Clock() + s.RetryDelays[n];
            Put(c, key, RetryStates.Retrying, code, n + 1, pending.NotBeforeUtc);
            lock (gate) ready.Add(pending);
            return new WatchStepResult { Outcome = WatchOutcome.Deferred, Path = c.Path, Code = code, Message = message };
        }

        WatchStepResult Fail(Pending pending, string code, string message) => Retry(pending, code, message);

        // changed under us: the wait begins again with what it is now
        WatchStepResult Unstable(WatchCandidate c, ImportStat stat) {
            Drop(KeyOf(c.Path));
            if (stat.Kind == ImportEntryKind.File) {
                c.Size = stat.Size;
                c.MtimeUtc = stat.MtimeUtc;
                lock (gate) stabilizer.Observe(c);
            }
            return new WatchStepResult { Outcome = WatchOutcome.Unstable, Path = c.Path };
        }

        void GiveUp(WatchCandidate c, string code, string message, int attempts = 0) {
            s.Log($"Not importing '{c.Path}' (unless it changes): {code} {message}");
            Put(c, KeyOf(c.Path), RetryStates.GaveUp, code, attempts, default);
        }

        void Ignore(WatchCandidate c, ImportStat stat, string fp, string key, string duplicateOf) {
            var entry = store.FindLedger(key) ?? new LedgerEntry { PathKey = key };
            entry.Size = stat.Size;
            entry.MtimeUtc = stat.MtimeUtc;
            entry.Fp = fp;
            entry.MediaId = duplicateOf;
            entry.State = LedgerState.Ignored;
            entry.SinceUtc = s.Clock();
            try {
                store.Apply(JournalOp.ForLedger(entry));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                s.Log($"Could not remember that '{c.Path}' was left out: {e.Message}");
            }
        }
    }

    // the game of a file in a watched folder, by what the user chose for the folder
    public static class WatchedGame {
        public static string Of(LibraryRoot root, string rel) {
            switch (root.GameFrom) {
                case "fixed": return GameNames.Sanitize(root.FixedGame) ?? ImportService.NoGame;
                case "parentFolder":
                    // the folder straight under the root: a recorder that sorts by game makes one for each, and a file that
                    // is not in one has none
                    int slash = rel.IndexOf('/');
                    return slash < 0 ? ImportService.NoGame : GameNames.Sanitize(rel.Substring(0, slash)) ?? ImportService.NoGame;
                default: return ImportService.NoGame;
            }
        }
    }
}
