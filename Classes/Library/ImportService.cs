using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace RePlays.Library {
    // everything the import needs from outside, so that it can be run on a temporary folder with a probe that does not need
    // ffprobe, a volume of any size and a recorder that starts and stops when the test says
    public sealed class ImportServices {
        public IImportFiles Files { get; set; } = DiskImportFiles.Instance;
        // what says whether a folder on the way to a file, or in the recordings folder, is a link
        public IPathInspector Inspector { get; set; } = DiskPathInspector.Instance;
        public IFileOps FileOps { get; set; } = DiskFileOps.Instance;
        public IImportProbe Probe { get; set; }
        public IVolumeProbe Volumes { get; set; } = new DiskVolumeProbe();
        // the recordings folder: where a copy goes, and what a reference may not be made of
        public Func<string> LibraryFolder { get; set; }
        public Func<ImportSettings> Settings { get; set; } = () => new ImportSettings();
        public Func<bool> IsRecording { get; set; } = () => false;
        public Func<string, bool> IsBeingRecorded { get; set; } = _ => false;
        public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
        public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;
        public Action<string> Log { get; set; } = _ => { };
        // how long to wait between two looks at the recorder, and how: the tests do not sleep
        public TimeSpan PausePoll { get; set; } = TimeSpan.FromSeconds(2);
        public Action<TimeSpan, CancellationToken> Wait { get; set; } = (time, cancel) => {
            cancel.WaitHandle.WaitOne(time);
            cancel.ThrowIfCancellationRequested();
        };
        public int CopyChunk { get; set; } = 1024 * 1024;
        // up to this size two files with the same fingerprint are compared whole, above it they are only probably the same
        public long ExactLimit { get; set; } = ImportFingerprint.ExactLimit;
    }

    // the part of the library that brings in what the user has recorded elsewhere. Core only: it is asked with paths and gives
    // plans and reports; the picker, the drop and the screens come after (E3.5b)
    public sealed partial class ImportService {
        public const string NoGame = "Sem jogo";
        public const int MaxRows = 5000;
        public const string PartSuffix = ".part";
        const long Gib = 1024L * 1024 * 1024;

        readonly JsonJournalStore store;
        readonly ImportServices s;
        // what writes in the recordings folder (the .part, its rename, its removal) goes through this: it refuses a folder the
        // library only reads, whatever the rest of the code decides
        readonly LibraryFileOps writer;
        // one commit at a time: not a lock (a second call from the same thread would walk in), a flag
        int running;

        public ImportService(JsonJournalStore store, ImportServices services) {
            this.store = store;
            s = services;
            writer = new LibraryFileOps(services.FileOps, () => store.Roots);
        }

        sealed class Candidate {
            public string Raw;
            public string Full;
            public string Key;
            public string FileName;
            public string Stem;
            public string Extension;
            public ImportStat Stat;
            public ImportRejection Rejection;
            public string Detail;
            public string Fp;
        }

        // a row of the list that is not in the store yet: another row of the same preview
        sealed class BatchEntry {
            public Candidate Candidate;
        }

        // ---------------------------------------------------------------- preview

        public ImportPlan Preview(ImportPreviewRequest request, CancellationToken cancel = default) {
            var plan = new ImportPlan();
            var paths = new List<string>();
            foreach (string raw in request?.Paths ?? new List<string>()) {
                cancel.ThrowIfCancellationRequested();
                if (paths.Count >= MaxRows) {
                    plan.Truncated = true;
                    break;
                }
                if (IsFolder(raw)) Expand(raw, request.IncludeSubfolders, paths, plan, cancel);
                else paths.Add(raw);
            }

            var batch = new List<BatchEntry>();
            foreach (string raw in paths) {
                cancel.ThrowIfCancellationRequested();
                var candidate = Inspect(raw);
                var row = RowOf(candidate);
                plan.Rows.Add(row);
                if (candidate.Rejection != ImportRejection.None) {
                    Reject(row, candidate.Rejection, candidate.Detail);
                    continue;
                }
                row.SuggestedGame = SuggestGame(candidate, request?.GameFrom, request?.FixedGame);
                row.SuggestedTitle = TitleOf(candidate.Stem);
                row.CapturedAtUtc = CapturedAt.Resolve(candidate.Stem, candidate.Stat.CreatedUtc, candidate.Stat.MtimeUtc, s.Zone);
                var duplicate = FindDuplicate(candidate, batch, out var kind, out string ofId, out string ofPath, out var rejection);
                if (rejection != ImportRejection.None) {
                    Reject(row, rejection, candidate.Detail);
                    continue;
                }
                row.Duplicate = kind;
                row.DuplicateOfId = ofId;
                row.DuplicateOfPath = ofPath;
                if (duplicate) {
                    row.Status = ImportRowStatus.Duplicate;
                    row.NeedsConfirmation = true;
                }
                // a path the user took out of the library once (RemovedBefore) is said in Duplicate and does not need a yes
                else row.Status = ImportRowStatus.Ready;
                // what a later row of the list is compared with
                batch.Add(new BatchEntry { Candidate = candidate });
            }
            return plan;
        }

        bool IsFolder(string raw) {
            if (string.IsNullOrWhiteSpace(raw) || raw.IndexOf('\0') >= 0) return false;
            try {
                if (!Path.IsPathFullyQualified(raw)) return false;
                return s.Files.Stat(Path.GetFullPath(raw)).Kind == ImportEntryKind.Directory;
            }
            catch (ArgumentException) {
                return false;
            }
        }

        // the videos of a folder, and of its subfolders when asked. A link is not followed, in a folder or as a file
        void Expand(string directory, bool includeSubfolders, List<string> paths, ImportPlan plan, CancellationToken cancel) {
            string full = Path.GetFullPath(directory);
            IReadOnlyList<ImportDirEntry> entries;
            try {
                entries = s.Files.List(full);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                plan.UnreadFolders.Add(full);
                s.Log($"Could not read the folder '{full}': {e.Message}");
                return;
            }
            foreach (var entry in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Name, StringComparer.Ordinal)) {
                cancel.ThrowIfCancellationRequested();
                if (paths.Count >= MaxRows) {
                    plan.Truncated = true;
                    return;
                }
                if (entry.Kind == ImportEntryKind.Link) continue;
                string child = Path.Combine(full, entry.Name);
                if (entry.Kind == ImportEntryKind.Directory) {
                    if (includeSubfolders && Array.IndexOf(LibraryScanner.AppFolders, entry.Name) < 0) Expand(child, true, paths, plan, cancel);
                    continue;
                }
                // a folder is full of other things: only what looks like a video is a row
                if (entry.Kind == ImportEntryKind.File && IsVideoName(entry.Name)) paths.Add(child);
            }
        }

        static bool IsVideoName(string name) => MediaKinds.VideoExtensions.Contains(Path.GetExtension(name).ToLowerInvariant());

        static ImportPlanRow RowOf(Candidate c) => new() {
            Path = c.Full ?? c.Raw,
            FileName = c.FileName ?? "",
            Status = ImportRowStatus.Ready,
            SizeBytes = c.Stat?.Size ?? 0,
            MtimeUtc = c.Stat?.MtimeUtc ?? default,
        };

        static void Reject(ImportPlanRow row, ImportRejection why, string detail) {
            row.Status = ImportRowStatus.Rejected;
            row.Rejection = why;
            row.Detail = detail;
        }

        string SuggestGame(Candidate c, string from, string fixedGame) {
            switch (from) {
                case "unassigned": return NoGame;
                case "fixed": return GameNames.Sanitize(fixedGame) ?? NoGame;
                default:
                    // the folder the file is in, when it has a name (a drive root has none)
                    return GameNames.Sanitize(Path.GetFileName(Path.GetDirectoryName(c.Full) ?? "")) ?? NoGame;
            }
        }

        // ---------------------------------------------------------------- what the host decides about a path, whatever the interface said

        Candidate Inspect(string raw) {
            var c = new Candidate { Raw = raw };
            if (string.IsNullOrWhiteSpace(raw)) return Fail(c, ImportRejection.Empty, "no path");
            if (raw.IndexOf('\0') >= 0) return Fail(c, ImportRejection.InvalidName, "null character");
            bool windows = OperatingSystem.IsWindows();
            // only a full path: a relative one is relative to a folder that the interface does not choose
            if (!Path.IsPathFullyQualified(raw)) return Fail(c, ImportRejection.NotAbsolute, "the path is not a full path");
            // \\.\ and \\?\ are the way to the devices and around the rules of the names
            if (windows && (raw.StartsWith(@"\\.\", StringComparison.Ordinal) || raw.StartsWith(@"\\?\", StringComparison.Ordinal) || raw.StartsWith("//./", StringComparison.Ordinal) || raw.StartsWith("//?/", StringComparison.Ordinal)))
                return Fail(c, ImportRejection.InvalidName, "device path");
            string root = Path.GetPathRoot(raw) ?? "";
            string rest = raw.Substring(root.Length);
            foreach (string part in rest.Split(windows ? ['/', '\\'] : ['/'], StringSplitOptions.RemoveEmptyEntries)) {
                var bad = MediaPathGuard.ValidateComponent(part, windows, out string detail);
                if (bad != PathRejection.None) return Fail(c, ImportRejection.InvalidName, detail);
            }
            try {
                c.Full = Path.GetFullPath(raw);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
                return Fail(c, ImportRejection.InvalidName, e.Message);
            }
            c.Key = ImportPaths.Key(c.Full);
            c.FileName = Path.GetFileName(c.Full);
            c.Stem = Path.GetFileNameWithoutExtension(c.Full);
            c.Extension = Path.GetExtension(c.Full).ToLowerInvariant();

            // a link in any folder above the file takes it somewhere else, and an alias of the recordings folder would pass as
            // a file from outside: the file's own kind (Stat) says nothing of the folders. The root of the volume is the
            // user's choice and is not looked at
            var ancestor = AncestorLink(c.Full, root, out string ancestorDetail);
            if (ancestor == ImportRejection.Link) return Fail(c, ImportRejection.Link, ancestorDetail);
            if (ancestor != ImportRejection.None) return Fail(c, ancestor, ancestorDetail);

            c.Stat = s.Files.Stat(c.Full);
            switch (c.Stat.Kind) {
                case ImportEntryKind.Missing: return Fail(c, ImportRejection.NotFound, "there is no such file");
                case ImportEntryKind.Link: return Fail(c, ImportRejection.Link, "the file is a link (or something that is not known to be the file itself)");
                case ImportEntryKind.Directory:
                case ImportEntryKind.Other: return Fail(c, ImportRejection.NotARegularFile, "not a regular file");
            }
            if (!MediaKinds.VideoExtensions.Contains(c.Extension)) return Fail(c, ImportRejection.Extension, "not one of " + string.Join(" ", MediaKinds.VideoExtensions));
            if (c.Stat.Size <= 0) return Fail(c, ImportRejection.ZeroSize, "the file is empty");
            string library = LibraryFull();
            if (library != null && ImportPaths.IsUnder(c.Full, library)) return Fail(c, ImportRejection.InsideLibrary, "it is already in the recordings folder");
            if (s.IsBeingRecorded(c.Full)) return Fail(c, ImportRejection.BeingRecorded, "it is the recording in progress");
            // it has to be readable: a file held by another program or a folder without permission is told here, not half way
            try {
                using var probe = s.Files.OpenRead(c.Full);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return Fail(c, ImportRejection.Unreadable, e.Message);
            }
            return c;
        }

        // each folder between the root of the volume and the file; a folder that is not there yet is not a link
        ImportRejection AncestorLink(string full, string root, out string detail) {
            detail = null;
            string directory = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(directory) || directory.Length <= root.Length) return ImportRejection.None;
            string current = root;
            foreach (string part in directory.Substring(root.Length).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)) {
                current = Path.Combine(current, part);
                PathEntryKind kind;
                try {
                    kind = s.Inspector.Inspect(current);
                }
                catch (Exception e) {
                    detail = $"could not look at a folder of the path: {e.Message}";
                    return ImportRejection.Unreadable;
                }
                if (kind == PathEntryKind.Link) {
                    detail = $"a folder of the path is a link ('{current}')";
                    return ImportRejection.Link;
                }
                if (kind == PathEntryKind.Missing) break;
            }
            return ImportRejection.None;
        }

        static Candidate Fail(Candidate c, ImportRejection why, string detail) {
            c.Rejection = why;
            c.Detail = detail;
            return c;
        }

        string LibraryFull() {
            string folder = s.LibraryFolder?.Invoke();
            return string.IsNullOrWhiteSpace(folder) ? null : Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        // ---------------------------------------------------------------- duplicates

        // true when it is one that has to be confirmed. kind says what was found (RemovedBefore is found and does not count)
        bool FindDuplicate(Candidate c, List<BatchEntry> batch, out DuplicateKind kind, out string ofId, out string ofPath, out ImportRejection rejection) {
            kind = DuplicateKind.None;
            ofId = null;
            ofPath = null;
            rejection = ImportRejection.None;

            var ledger = store.FindLedger(c.Key);
            if (ledger != null && ledger.State == LedgerState.Imported) {
                kind = DuplicateKind.SamePath;
                ofId = ledger.MediaId;
                ofPath = c.Full;
                return true;
            }
            if (batch != null && batch.Any(b => b.Candidate.Key == c.Key)) {
                kind = DuplicateKind.SamePath;
                ofPath = c.Full;
                return true;
            }

            // the content: only what has the same size is worth reading
            long size = c.Stat.Size;
            var items = store.Items.Where(i => i.SizeBytes == size && i.State != ItemState.Missing).ToList();
            var others = store.Ledger.Where(l => l.Size == size && l.Fp != null && l.PathKey != c.Key).ToList();
            var batchSame = batch?.Where(b => b.Candidate.Stat.Size == size).ToList() ?? new List<BatchEntry>();
            if (items.Count + others.Count + batchSame.Count > 0) {
                foreach (var item in items) {
                    string itemPath = PathOf(item);
                    if (itemPath != null && ImportPaths.Key(itemPath) == c.Key) {
                        kind = DuplicateKind.SamePath;
                        ofId = item.Id;
                        ofPath = c.Full;
                        return true;
                    }
                }
                if (!TryFp(c, out rejection)) return false;
                foreach (var item in items) {
                    string itemPath = PathOf(item);
                    string itemFp = item.Fp ?? FpOfItem(item, itemPath);
                    if (itemFp != c.Fp) continue;
                    kind = Settle(c, itemPath);
                    if (kind == DuplicateKind.None) continue;
                    ofId = item.Id;
                    ofPath = itemPath;
                    return true;
                }
                foreach (var other in batchSame) {
                    if (other.Candidate.Fp == null && !TryFp(other.Candidate, out _)) continue;
                    if (other.Candidate.Fp != c.Fp) continue;
                    kind = Settle(c, other.Candidate.Full);
                    if (kind == DuplicateKind.None) continue;
                    ofPath = other.Candidate.Full;
                    return true;
                }
                var compared = items.Select(i => i.Id).ToHashSet();
                foreach (var entry in others) {
                    if (entry.Fp != c.Fp) continue;
                    // the media it made is in the index and was compared byte for byte above: that is the better answer
                    if (entry.MediaId != null && compared.Contains(entry.MediaId)) continue;
                    // what the ledger remembers is a path that may be gone, and the media taken out of the library: the
                    // fingerprint says it was seen, the bytes are not here to be compared
                    kind = DuplicateKind.ProbableContent;
                    ofId = entry.MediaId;
                    ofPath = entry.PathKey;
                    return true;
                }
            }
            kind = ledger != null && ledger.State == LedgerState.Ignored ? DuplicateKind.RemovedBefore : DuplicateKind.None;
            return false;
        }

        // same size, same fingerprint: the whole of both when they are not too large to read (and can be read), else probable
        DuplicateKind Settle(Candidate c, string otherPath) {
            if (c.Stat.Size > s.ExactLimit) return DuplicateKind.ProbableContent;
            try {
                if (otherPath == null || s.Files.Stat(otherPath).Kind != ImportEntryKind.File) return DuplicateKind.ProbableContent;
                string mine, theirs;
                using (var a = s.Files.OpenRead(c.Full)) mine = ImportFingerprint.Full(a);
                using (var b = s.Files.OpenRead(otherPath)) theirs = ImportFingerprint.Full(b);
                return mine == theirs ? DuplicateKind.ExactContent : DuplicateKind.None;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                // not readable now: the fingerprint is what there is
                return DuplicateKind.ProbableContent;
            }
        }

        // the fingerprint of the file as it is, and the file the same size and date after it was read (a file that grew or was
        // replaced while it was read is not one to take)
        bool TryFp(Candidate c, out ImportRejection rejection) {
            rejection = ImportRejection.None;
            if (c.Fp != null) return true;
            try {
                using (var stream = s.Files.OpenRead(c.Full)) c.Fp = ImportFingerprint.Partial(stream, c.Stat.Size);
            }
            catch (EndOfStreamException) {
                rejection = ImportRejection.BeingWritten;
                c.Detail = "the file got shorter while it was read";
                return false;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                rejection = ImportRejection.Unreadable;
                c.Detail = e.Message;
                return false;
            }
            var after = s.Files.Stat(c.Full);
            if (after.Kind != ImportEntryKind.File || after.Size != c.Stat.Size || after.MtimeUtc != c.Stat.MtimeUtc) {
                c.Fp = null;
                rejection = ImportRejection.BeingWritten;
                c.Detail = "the file changed while it was read";
                return false;
            }
            return true;
        }

        // an item's own fingerprint is worked out when it is wanted, and kept in the index (only there: it writes no file)
        string FpOfItem(MediaRecord item, string path) {
            if (path == null) return null;
            try {
                var stat = s.Files.Stat(path);
                if (stat.Kind != ImportEntryKind.File || stat.Size != item.SizeBytes) return null;
                string fp;
                using (var stream = s.Files.OpenRead(path)) fp = ImportFingerprint.Partial(stream, stat.Size);
                store.Update(item.Id, r => {
                    if (r.Fp != null) return false;
                    r.Fp = fp;
                    return true;
                });
                return fp;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return null;
            }
        }

        // where a media is on the disk now, null when it cannot be told (its root is not known or has no path)
        string PathOf(MediaRecord item) {
            var root = store.FindRoot(item.RootId);
            string basePath = root?.Path ?? (root?.Kind == RootKind.Library ? s.LibraryFolder?.Invoke() : null);
            if (string.IsNullOrEmpty(basePath)) return null;
            if (root.State == RootState.Offline) return null;
            return Path.Combine(basePath, item.Rel.Replace('/', Path.DirectorySeparatorChar));
        }

        // ---------------------------------------------------------------- commit

        sealed class Tracker {
            readonly Action<ImportProgress> sink;
            public int Done;
            public int Total;
            public string Current;
            public long BytesCopied;
            public long BytesTotal;
            public Tracker(Action<ImportProgress> sink) {
                this.sink = sink;
            }
            public void Say(ImportPhase phase, bool paused = false) {
                sink?.Invoke(new ImportProgress { Done = Done, Total = Total, Current = Current, Phase = phase, Paused = paused, BytesCopied = BytesCopied, BytesTotal = BytesTotal });
            }
        }

        // one commit at a time. The report says, for each row, what was done: nothing stops the rows that come after a
        // failure, and a row cancelled is left as it was
        public ImportReport Commit(ImportCommitRequest request, Action<ImportProgress> progress = null, CancellationToken cancel = default) =>
            CommitAs(request, MediaOrigin.Imported, progress, cancel);

        // The origin is the caller's, never the request's (which comes from the interface): only the watcher asks for Watched, and
        // only for a reference, which is what lets a later merge tell what the watcher made from what the user imported
        internal ImportReport CommitAs(ImportCommitRequest request, MediaOrigin origin, Action<ImportProgress> progress = null, CancellationToken cancel = default) {
            var report = new ImportReport();
            if (request == null || request.Rows == null) {
                report.Refused = "NoRows";
                return report;
            }
            if (request.Rows.Count > MaxRows) {
                report.Refused = "TooManyRows";
                return report;
            }
            if (Interlocked.CompareExchange(ref running, 1, 0) != 0) {
                report.Refused = ImportFailure.Busy;
                return report;
            }
            try {
                var tracker = new Tracker(progress) { Total = request.Rows.Count };
                bool stopped = false;
                foreach (var row in request.Rows) {
                    ImportItemReport item;
                    if (stopped || cancel.IsCancellationRequested) {
                        stopped = true;
                        item = new ImportItemReport { Path = row?.Path, Outcome = ImportOutcome.Cancelled, Mode = request.Mode };
                    }
                    else {
                        tracker.Current = row?.Path;
                        try {
                            item = CommitRow(row, request.Mode, origin, tracker, cancel);
                        }
                        catch (OperationCanceledException) {
                            stopped = true;
                            item = new ImportItemReport { Path = row?.Path, Outcome = ImportOutcome.Cancelled, Mode = request.Mode };
                        }
                        catch (Exception e) {
                            // one that fails in a way nobody planned does not stop the others
                            s.Log($"Import of '{row?.Path}' failed: {e}");
                            item = new ImportItemReport { Path = row?.Path, Outcome = ImportOutcome.Failed, Code = "Unexpected", Message = e.Message, Mode = request.Mode };
                        }
                    }
                    report.Items.Add(item);
                    switch (item.Outcome) {
                        case ImportOutcome.Imported: report.Imported++; break;
                        case ImportOutcome.SkippedDuplicate: report.Duplicates++; break;
                        case ImportOutcome.Cancelled: report.Cancelled++; break;
                        default: report.Failed++; break;
                    }
                    tracker.Done++;
                    tracker.BytesCopied = 0;
                    tracker.BytesTotal = 0;
                }
                tracker.Current = null;
                tracker.Say(ImportPhase.Registering);
                return report;
            }
            finally {
                Interlocked.Exchange(ref running, 0);
            }
        }

        static ImportItemReport Failed(ImportCommitRow row, ImportMode mode, string code, string message, bool offerReference = false) =>
            new() { Path = row?.Path, Outcome = ImportOutcome.Failed, Code = code, Message = message, Mode = mode, OfferReference = offerReference };

        ImportItemReport CommitRow(ImportCommitRow row, ImportMode mode, MediaOrigin origin, Tracker tracker, CancellationToken cancel) {
            if (row == null) return Failed(null, mode, ImportRejection.Empty.ToString(), "no row");
            tracker.Say(ImportPhase.Checking);
            // what the interface said about this path was said some time ago and by something that is not trusted: it is all
            // looked at again, here
            var c = Inspect(row.Path);
            if (c.Rejection != ImportRejection.None) return Failed(row, mode, c.Rejection.ToString(), c.Detail);

            bool duplicate = FindDuplicate(c, null, out var kind, out string ofId, out string ofPath, out var rejection);
            if (rejection != ImportRejection.None) return Failed(row, mode, rejection.ToString(), c.Detail);
            if (duplicate && !row.ImportAnyway)
                return new ImportItemReport { Path = c.Full, Outcome = ImportOutcome.SkippedDuplicate, Code = kind.ToString(), MediaId = ofId, Message = ofPath, Mode = mode };
            string warning = kind == DuplicateKind.RemovedBefore ? "It was taken out of the library before." : null;

            // reading the file is what competes with the recorder: that is what waits. Registering a reference does not
            WaitWhileRecording(tracker, ImportPhase.Probing, cancel);
            tracker.Say(ImportPhase.Probing);
            var probe = s.Probe.Probe(c.Full, cancel);
            cancel.ThrowIfCancellationRequested();
            switch (probe.Outcome) {
                case ProbeOutcome.Ok: break;
                case ProbeOutcome.TimedOut: return Failed(row, mode, ImportFailure.ProbeTimedOut, probe.Message);
                case ProbeOutcome.ToolMissing: return Failed(row, mode, ImportFailure.ProbeUnavailable, probe.Message);
                default: return Failed(row, mode, ImportFailure.NotPlayable, probe.Message);
            }
            if (!TryFp(c, out rejection)) return Failed(row, mode, rejection.ToString(), c.Detail);

            ImportItemReport result = mode == ImportMode.Copy ? CopyAndRegister(row, c, probe, tracker, cancel) : RegisterReference(row, c, probe, tracker, origin);
            if (result.Outcome == ImportOutcome.Imported) result.Warning = warning;
            return result;
        }

        // true when it had to wait. It does not return while a recording goes on, unless it is cancelled
        bool WaitWhileRecording(Tracker tracker, ImportPhase phase, CancellationToken cancel) {
            if (!(s.Settings()?.pauseWhileRecording ?? true) || !s.IsRecording()) return false;
            tracker.Say(ImportPhase.Waiting, paused: true);
            while (s.IsRecording()) {
                cancel.ThrowIfCancellationRequested();
                s.Wait(s.PausePoll, cancel);
            }
            tracker.Say(phase);
            return true;
        }

        // ---------------------------------------------------------------- reference

        ImportItemReport RegisterReference(ImportCommitRow row, Candidate c, ImportProbeResult probe, Tracker tracker, MediaOrigin origin) {
            tracker.Say(ImportPhase.Registering);
            var now = s.Clock();
            var after = s.Files.Stat(c.Full);
            if (after.Kind != ImportEntryKind.File || after.Size != c.Stat.Size || after.MtimeUtc != c.Stat.MtimeUtc)
                return Failed(row, ImportMode.Reference, ImportFailure.SourceChanged, "the file changed while it was checked");

            var ops = new List<JournalOp>();
            var root = ReferenceRoot(c.Full, out string refusal);
            if (root == null) return Failed(row, ImportMode.Reference, ImportRejection.OverlapsLibrary.ToString(), refusal);
            if (store.FindRoot(root.Id) == null) ops.Add(JournalOp.ForRoot(root));
            string rel = Path.GetRelativePath(root.Path, c.Full).Replace(Path.DirectorySeparatorChar, '/');

            string game = GameNames.Sanitize(row.Game) ?? NoGame;
            var item = new MediaRecord {
                Id = Guid.NewGuid().ToString("N"),
                RootId = root.Id,
                Rel = rel,
                Kind = MediaKind.Import,
                Game = game,
                Title = TitleOf(row.Title),
                CapturedAtUtc = DateOf(row.CapturedAtUtc, c, now),
                SizeBytes = c.Stat.Size,
                MtimeUtc = c.Stat.MtimeUtc,
                Fp = c.Fp,
                DurationSec = probe.DurationSec,
                Fps = probe.Fps,
                Origin = origin,
                ImportMode = "reference",
                State = ItemState.Ok,
                StateSinceUtc = now,
                AddedAtUtc = now,
                Probe = ProbeState.Done,
            };
            ops.Add(JournalOp.Upsert(item));
            ops.Add(JournalOp.ForLedger(LedgerOf(c, item.Id, now)));
            try {
                store.ApplyBatch(ops);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                // nothing was changed on the disk by a reference: the index did not take it, and that is all
                return Failed(row, ImportMode.Reference, ImportFailure.JournalFailed, e.Message);
            }
            return new ImportItemReport { Path = c.Full, Outcome = ImportOutcome.Imported, MediaId = item.Id, Rel = rel, Mode = ImportMode.Reference };
        }

        // the root a reference lives under: one that is registered and holds the file, else the folder of the file as a root of
        // its own. A folder that holds the recordings folder cannot be one: it would make the library's own files read only
        LibraryRoot ReferenceRoot(string full, out string refusal) {
            refusal = null;
            var roots = store.Roots.Where(r => r.Kind == RootKind.External && !string.IsNullOrEmpty(r.Path) && ImportPaths.IsUnder(full, r.Path))
                .OrderByDescending(r => r.Path.Length).ToList();
            if (roots.Count > 0) return roots[0];
            string folder = Path.GetDirectoryName(full);
            string library = LibraryFull();
            if (library != null && (ImportPaths.SameFolder(folder, library) || ImportPaths.IsUnder(library, folder))) {
                refusal = "The folder of this file holds the recordings folder, so it cannot be kept as a read only folder. Copy it instead.";
                return null;
            }
            string key = ImportPaths.Key(folder);
            return new LibraryRoot {
                Id = "ext_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8].ToLowerInvariant(),
                Kind = RootKind.External,
                State = RootState.Online,
                Path = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            };
        }

        // ---------------------------------------------------------------- copy

        ImportItemReport CopyAndRegister(ImportCommitRow row, Candidate c, ImportProbeResult probe, Tracker tracker, CancellationToken cancel) {
            string library = LibraryFull();
            var main = store.FindRoot(LibraryIndexer.MainRootId);
            if (library == null || main == null || s.Files.Stat(library).Kind != ImportEntryKind.Directory)
                return Failed(row, ImportMode.Copy, ImportFailure.DestinationUnavailable, "the recordings folder is not available");

            // room for it and for what the recorder needs, before anything is made
            long reserve = (long)Math.Max(0, s.Settings()?.copyReserveGb ?? 2) * Gib;
            var volume = s.Volumes.Of(library);
            if (volume.Known && volume.FreeBytes < c.Stat.Size + reserve)
                return Failed(row, ImportMode.Copy, ImportFailure.InsufficientSpace,
                    $"{volume.FreeBytes} bytes free, {c.Stat.Size + reserve} needed (the file and a reserve)", offerReference: true);

            string game = GameNames.Sanitize(row.Game) ?? NoGame;
            string stem = SafeStem(c.Stem);
            string part = null, final = null, rel = null;
            Stream destination = null;
            for (int n = 1; n <= 99 && destination == null; n++) {
                string name = stem + (n == 1 ? "" : "_" + n) + "-imp" + c.Extension;
                string candidateRel = game + "/" + name;
                var rejection = MediaPathGuard.TryResolve(library, candidateRel, out var guarded, out string detail, s.Inspector);
                if (rejection != PathRejection.None) return Failed(row, ImportMode.Copy, ImportFailure.DestinationUnavailable, detail);
                if (s.Files.Stat(guarded.FullPath).Kind != ImportEntryKind.Missing || s.Files.Stat(guarded.FullPath + PartSuffix).Kind != ImportEntryKind.Missing) continue;
                try {
                    writer.EnsureWritable(guarded.FullPath + PartSuffix);
                    // a link put where a folder was between the first check and now: looked at again right before the folder is
                    // made, and again before the file is, since the folder that was just made may have been swapped too
                    guarded = guarded.Revalidate();
                    string directory = Path.GetDirectoryName(guarded.FullPath);
                    if (s.Files.Stat(directory).Kind == ImportEntryKind.Missing) s.Files.CreateDirectory(directory);
                    guarded = guarded.Revalidate();
                    destination = s.Files.CreateNew(guarded.FullPath + PartSuffix);
                    final = guarded.FullPath;
                    part = final + PartSuffix;
                    rel = candidateRel;
                }
                catch (IOException) when (s.Files.Stat(guarded.FullPath + PartSuffix).Kind != ImportEntryKind.Missing) {
                    // someone made it first: the next name
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or MediaPathException) {
                    return Failed(row, ImportMode.Copy, ImportFailure.DestinationUnavailable, e.Message);
                }
            }
            if (destination == null) return Failed(row, ImportMode.Copy, ImportFailure.DestinationUnavailable, "no free name for the copy");

            bool done = false;
            try {
                tracker.BytesTotal = c.Stat.Size;
                tracker.BytesCopied = 0;
                tracker.Say(ImportPhase.Copying);
                using (destination) {
                    long written;
                    try {
                        written = CopyBytes(c, destination, tracker, cancel);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                        // the disk filled, the source went away, the drive was pulled
                        s.Log($"Copy of '{c.Full}' failed: {e.Message}");
                        return Failed(row, ImportMode.Copy, ImportFailure.CopyFailed, e.Message, offerReference: true);
                    }
                    destination.Flush();
                    if (written != c.Stat.Size) return Failed(row, ImportMode.Copy, ImportFailure.CopyFailed, $"{written} bytes were written, the file has {c.Stat.Size}");
                }
                var after = s.Files.Stat(c.Full);
                if (after.Kind != ImportEntryKind.File || after.Size != c.Stat.Size || after.MtimeUtc != c.Stat.MtimeUtc)
                    return Failed(row, ImportMode.Copy, ImportFailure.SourceChanged, "the file changed while it was copied");

                try {
                    writer.Move(part, final, overwrite: false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    return Failed(row, ImportMode.Copy, ImportFailure.CopyFailed, e.Message);
                }
                done = true;
            }
            finally {
                // whatever way out it was (cancelled, failed, thrown): what is left of the copy is not kept
                if (!done) RemovePart(part);
            }

            tracker.Say(ImportPhase.Registering);
            var now = s.Clock();
            var written2 = s.Files.Stat(final);
            // a scan may have found the file between the rename and here: it is the same media, it keeps the identity it was given
            var existing = store.Items.FirstOrDefault(i => i.RootId == main.Id && string.Equals(i.Rel, rel, ImportPaths.Comparison));
            var item = existing ?? new MediaRecord { Id = Guid.NewGuid().ToString("N"), RootId = main.Id, Rel = rel };
            item.Kind = MediaKind.Import;
            // null: the folder it is in, as for everything in the recordings folder
            item.Game = null;
            item.Title = TitleOf(row.Title);
            item.CapturedAtUtc = DateOf(row.CapturedAtUtc, c, now);
            item.SizeBytes = written2.Size;
            item.MtimeUtc = written2.MtimeUtc;
            item.Fp = c.Fp;
            item.DurationSec = probe.DurationSec;
            item.Fps = probe.Fps;
            item.Origin = MediaOrigin.Imported;
            item.ImportMode = "copy";
            item.State = ItemState.Ok;
            item.StateSinceUtc = now;
            if (existing == null) item.AddedAtUtc = now;
            // the sidecar and the picture are made by the queue, as for anything in the recordings folder
            item.Probe = ProbeState.Pending;
            try {
                store.ApplyBatch([JournalOp.Upsert(item), JournalOp.ForLedger(LedgerOf(c, item.Id, now))]);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                // the copy is ours, made a moment ago and known to nobody: it is taken back rather than left as a file the
                // index does not have a reason for
                string again = null;
                try {
                    writer.Delete(final);
                }
                catch (Exception removal) when (removal is IOException or UnauthorizedAccessException) {
                    again = " The copy could not be removed either: the next scan of the recordings folder will find it.";
                }
                return Failed(row, ImportMode.Copy, ImportFailure.JournalFailed, e.Message + again);
            }
            return new ImportItemReport { Path = c.Full, Outcome = ImportOutcome.Imported, MediaId = item.Id, Rel = rel, Mode = ImportMode.Copy };
        }

        // the bytes, a chunk at a time: between two chunks it can be stopped, and it waits while a recording goes on
        long CopyBytes(Candidate c, Stream destination, Tracker tracker, CancellationToken cancel) {
            var buffer = new byte[Math.Max(4096, s.CopyChunk)];
            long total = 0;
            using var source = s.Files.OpenRead(c.Full);
            while (true) {
                cancel.ThrowIfCancellationRequested();
                if (s.IsRecording() && (s.Settings()?.pauseWhileRecording ?? true)) {
                    // what is written is on the disk before it waits, so that "paused" is what the file says too
                    destination.Flush();
                    WaitWhileRecording(tracker, ImportPhase.Copying, cancel);
                }
                int read = source.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                destination.Write(buffer, 0, read);
                total += read;
                tracker.BytesCopied = total;
                tracker.Say(ImportPhase.Copying);
            }
            return total;
        }

        void RemovePart(string part) {
            if (part == null) return;
            try {
                if (s.Files.Stat(part).Kind != ImportEntryKind.Missing) writer.Delete(part);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                s.Log($"Could not remove '{part}': {e.Message}");
            }
        }

        // ---------------------------------------------------------------- taking a reference out of the library

        // the media goes out of the library and the path is remembered as taken out, so that a later scan does not bring it
        // back. The file is never touched (nothing here writes to a file): only references can be taken out this way, the
        // rest goes to the trash. Null when it was done, else a code
        public string ForgetReference(string mediaId) {
            var item = store.Find(mediaId);
            if (item == null) return ImportFailure.NotFound;
            var root = store.FindRoot(item.RootId);
            if (root == null || root.Kind != RootKind.External || item.ImportMode != "reference" || string.IsNullOrEmpty(root.Path)) return ImportFailure.NotAReference;

            var now = s.Clock();
            var ops = new List<JournalOp>();
            AddForgetOps(ops, item, root, store.Ledger.Where(l => l.MediaId == mediaId).ToList(), now);
            foreach (var album in store.Albums.Where(a => a.MediaIds.Contains(mediaId))) {
                album.MediaIds.Remove(mediaId);
                ops.Add(JournalOp.ForAlbum(album));
            }
            store.ApplyBatch(ops);
            return null;
        }

        // the removal of one reference and the note that its paths were taken out (the albums are the caller's)
        void AddForgetOps(List<JournalOp> ops, MediaRecord item, LibraryRoot root, List<LedgerEntry> entries, DateTime now) {
            string source = Path.Combine(root.Path, item.Rel.Replace('/', Path.DirectorySeparatorChar));
            // every path this media was brought in from (a relink leaves the old one in the ledger): all are "taken out"
            if (entries.Count == 0) entries.Add(new LedgerEntry { PathKey = ImportPaths.Key(source), Size = item.SizeBytes, MtimeUtc = item.MtimeUtc, Fp = item.Fp, MediaId = item.Id });
            ops.Add(JournalOp.Remove(item.Id));
            foreach (var ledger in entries) {
                ledger.State = LedgerState.Ignored;
                ledger.SinceUtc = now;
                ops.Add(JournalOp.ForLedger(ledger));
            }
        }

        // every reference a folder holds goes out of the library together, as ForgetReference does for one: the same ledger note
        // (a later scan does not bring it back), the albums lose it, and nothing writes to a file or to the folder. What is in the
        // folder and is not a reference is left (Kept). The folder need not be there: only the index is read and written
        public RootForgetReport ForgetRoot(string rootId) {
            var report = new RootForgetReport();
            var root = store.FindRoot(rootId);
            if (root == null || root.Kind != RootKind.External || string.IsNullOrEmpty(root.Path)) {
                report.Code = ImportFailure.NotFound;
                return report;
            }
            var now = s.Clock();
            var byMedia = store.Ledger.Where(l => l.MediaId != null).ToLookup(l => l.MediaId, StringComparer.Ordinal);
            var targets = new List<MediaRecord>();
            foreach (var item in store.Items.Where(i => i.RootId == rootId).ToList()) {
                if (item.ImportMode == "reference") targets.Add(item);
                else report.Kept++;
            }
            var gone = new HashSet<string>(targets.Select(i => i.Id), StringComparer.Ordinal);
            var ops = new List<JournalOp>();
            foreach (var item in targets) AddForgetOps(ops, item, root, byMedia[item.Id].ToList(), now);
            foreach (var album in store.Albums.Where(a => a.MediaIds.Any(gone.Contains)).ToList()) {
                album.MediaIds.RemoveAll(gone.Contains);
                ops.Add(JournalOp.ForAlbum(album));
            }
            try {
                for (int i = 0; i < ops.Count; i += LibraryIndexer.BatchSize) store.ApplyBatch(ops.Skip(i).Take(LibraryIndexer.BatchSize).ToList());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                s.Log($"The items of a folder could not all be taken out of the library: {e.Message}");
                report.Code = ImportFailure.JournalFailed;
            }
            // what the index says now is what was done (a batch that failed leaves the rest where it was)
            foreach (var item in targets) {
                if (store.Find(item.Id) == null) report.ForgottenIds.Add(item.Id);
                else report.Failed++;
            }
            return report;
        }

        // ---------------------------------------------------------------- small rules

        LedgerEntry LedgerOf(Candidate c, string mediaId, DateTime now) => new() {
            PathKey = c.Key,
            Size = c.Stat.Size,
            MtimeUtc = c.Stat.MtimeUtc,
            Fp = c.Fp,
            MediaId = mediaId,
            State = LedgerState.Imported,
            SinceUtc = now,
        };

        static string TitleOf(string title) => LibraryTitles.TryNormalize(title, out string normalized) ? normalized : null;

        // the date the user gave, when it is one that can be a date of a video; else the one worked out from the file
        DateTime DateOf(DateTime? given, Candidate c, DateTime now) {
            if (given is DateTime d) {
                var utc = d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d.ToUniversalTime();
                if (utc.Year >= 1980 && utc <= now.AddDays(1)) return utc;
            }
            return CapturedAt.Resolve(c.Stem, c.Stat.CreatedUtc, c.Stat.MtimeUtc, s.Zone);
        }

        // the name of the source as the stem of a file name that any system takes: what cannot be in a name becomes '_'
        static string SafeStem(string stem) {
            var text = new StringBuilder();
            var invalid = Path.GetInvalidFileNameChars();
            foreach (char ch in stem) text.Append(Array.IndexOf(invalid, ch) >= 0 || ch == ':' || char.IsControl(ch) ? '_' : ch);
            string result = text.ToString().Trim().TrimEnd('.', ' ');
            if (result.Length > 120) result = result.Substring(0, 120).TrimEnd('.', ' ');
            if (result.Length == 0 || result[0] == '.') result = "video" + result;
            return result;
        }
    }
}
