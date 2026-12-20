using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace RePlays.Library {
    public enum TrashOutcome { Done, OriginUnavailable, Lost, NotInTrash, Refused, Failed }

    public sealed class TrashResult {
        public TrashOutcome Outcome { get; set; }
        public string TrashId { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
        // the media came back under another name because its own was taken, or into a folder that had to be made again
        public bool Renamed { get; set; }
        public bool FolderRecreated { get; set; }
        public string RestoredRel { get; set; }
        public bool Ok => Outcome == TrashOutcome.Done;
    }

    // the library's own trash: <root>/.trash/<trashId>/<file> and .thumbs/ beside it, on the same volume as the original, so
    // that sending to it is a rename (nothing is copied and no space is freed). Every path it touches is one the guard has
    // resolved, and a path read back from the ledger is trusted only as far as it is where the ledger says the trash is
    public sealed class TrashService {
        public const string FolderName = ".trash";
        static readonly Regex TrashIdPattern = new("^t_[0-9a-f]{8}$", RegexOptions.CultureInvariant);

        readonly JsonJournalStore store;
        readonly IFileOps fs;
        readonly Func<DateTime> clock;
        readonly Action<string> log;

        public TrashService(JsonJournalStore store, IFileOps fs, Func<DateTime> clock, Action<string> log = null) {
            this.store = store;
            this.fs = fs;
            this.clock = clock;
            this.log = log ?? (_ => { });
        }

        public static bool IsTrashId(string id) => id != null && TrashIdPattern.IsMatch(id);

        // ---- send

        public TrashResult Send(MediaRecord item, string rootFull, TrashReason reason) {
            string full = Path.Combine(rootFull, item.Rel.Replace('/', Path.DirectorySeparatorChar));
            var rejection = MediaPathGuard.TryResolveFull(rootFull, full, out var media, out string detail);
            if (rejection != PathRejection.None) return Fail(TrashOutcome.Refused, "PathRefused", detail);
            if (!fs.Exists(media.FullPath)) return Fail(TrashOutcome.Failed, "NotThere", "the file is not there");

            string trashId = "t_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            int slash = media.Relative.LastIndexOf('/');
            string directory = slash < 0 ? "" : media.Relative.Substring(0, slash + 1);
            string fileName = media.Relative.Substring(slash + 1);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string trashBase = FolderName + "/" + trashId + "/";

            var plan = new List<(GuardedPath from, GuardedPath to, string fromRel, string toRel)>();
            foreach (string ext in MediaMover.SidecarExtensions) {
                string fromRel = directory + ".thumbs/" + stem + ext;
                if (media.TryResolveUnderRoot(fromRel, out var from, out _) != PathRejection.None) continue; // a .thumbs that is a link: left alone
                if (!fs.Exists(from.FullPath)) continue;
                string toRel = trashBase + ".thumbs/" + stem + ext;
                if (media.TryResolveUnderRoot(toRel, out var to, out string toDetail) != PathRejection.None) return Fail(TrashOutcome.Refused, "PathRefused", toDetail);
                plan.Add((from, to, fromRel, toRel));
            }
            string mediaToRel = trashBase + fileName;
            if (media.TryResolveUnderRoot(mediaToRel, out var mediaTo, out string mediaDetail) != PathRejection.None) return Fail(TrashOutcome.Refused, "PathRefused", mediaDetail);
            long size = new FileInfo(media.FullPath).Length;

            var entry = new TrashEntry {
                TrashId = trashId,
                MediaId = item.Id,
                RootId = item.RootId,
                OriginalRel = item.Rel,
                OriginalGame = item.Game ?? MediaKinds.GameOf(item.Rel, Path.GetFileName(rootFull)),
                TrashedUtc = clock(),
                Reason = reason,
                SizeBytes = size,
                TrashRel = mediaToRel,
                Sidecars = plan.Select(p => new TrashedFile { Rel = p.toRel, OriginalRel = p.fromRel }).ToList(),
                Snapshot = item.Clone(),
                State = TrashState.Pending,
                StateSinceUtc = clock(),
            };
            // written before anything moves: a crash in the middle leaves a pending entry that says what was going on
            store.Apply(JournalOp.ForTrash(entry));

            var done = new List<(GuardedPath from, GuardedPath to)>();
            try {
                if (!GuardedSidecar.EnsureDirectory(media.Root, Path.GetDirectoryName(mediaTo.FullPath), log)) throw new IOException("the trash folder cannot be used");
                if (plan.Count > 0 && !GuardedSidecar.EnsureDirectory(media.Root, Path.Combine(Path.GetDirectoryName(mediaTo.FullPath), ".thumbs"), log)) throw new IOException("the trash folder cannot be used");
                foreach (var step in plan.Select(p => (p.from, p.to)).Append((media, mediaTo))) {
                    string source = step.Item1.Revalidate().FullPath;
                    string target = step.Item2.Revalidate().FullPath;
                    if (fs.Exists(target)) throw new IOException("the destination exists");
                    fs.Move(source, target, overwrite: false);
                    done.Add(step);
                }
            }
            catch (Exception e) {
                bool stuck = false;
                foreach (var (from, to) in Enumerable.Reverse(done)) {
                    try {
                        fs.Move(to.FullPath, from.FullPath, overwrite: false);
                    }
                    catch (Exception back) {
                        stuck = true;
                        log($"Could not put back '{to.Relative}': {back.Message}");
                    }
                }
                entry.State = stuck ? TrashState.Pending : TrashState.Aborted;
                entry.StateSinceUtc = clock();
                store.Apply(JournalOp.ForTrash(entry));
                return Fail(e is MediaPathException ? TrashOutcome.Refused : TrashOutcome.Failed, e is MediaPathException ? "PathRefused" : "IoError", e.Message + (stuck ? " (some files could not be put back)" : ""));
            }

            entry.State = TrashState.InTrash;
            entry.StateSinceUtc = clock();
            // the entry and the removal from the library are one write
            store.ApplyBatch([JournalOp.ForTrash(entry), JournalOp.Remove(item.Id)]);
            return new TrashResult { Outcome = TrashOutcome.Done, TrashId = trashId };
        }

        // ---- restore

        // back where it was; when its folder is gone the folder is made, when its name is taken it comes back under another
        // (never over it), when the root is not there it stays in the trash (OriginUnavailable)
        public TrashResult Restore(string trashId, string rootFull) {
            var entry = store.FindTrash(trashId);
            if (entry == null || (entry.State != TrashState.InTrash && entry.State != TrashState.Restoring)) return Fail(TrashOutcome.NotInTrash, "NotInTrash", "that is not in the trash");
            string targetRoot = rootFull;
            if (string.IsNullOrEmpty(rootFull) || !Directory.Exists(rootFull)) return Fail(TrashOutcome.OriginUnavailable, "OriginUnavailable", "the folder it came from is not available");

            // what the ledger says is where it is, and only there
            if (!TryLedgerPaths(entry, rootFull, out var source, out string problem)) return Fail(TrashOutcome.Refused, "LedgerRefused", problem);
            if (!fs.Exists(source.media.FullPath)) {
                entry.State = TrashState.Lost;
                entry.StateSinceUtc = clock();
                RecordLost(entry);
                return Fail(TrashOutcome.Lost, "Lost", "the file is no longer in the trash");
            }

            string originalRel = entry.OriginalRel;
            int slash = originalRel.LastIndexOf('/');
            string directoryRel = slash < 0 ? "" : originalRel.Substring(0, slash + 1);
            string fileName = originalRel.Substring(slash + 1);
            // a media that was in a folder that is not there any more: the folder is made again
            var probe = MediaPathGuard.TryResolve(targetRoot, originalRel, out var wanted, out string detail);
            if (probe != PathRejection.None) return Fail(TrashOutcome.Refused, "PathRefused", detail);
            string destinationDirectory = Path.GetDirectoryName(wanted.FullPath);
            bool folderRecreated = !Directory.Exists(destinationDirectory);
            if (!GuardedSidecar.EnsureDirectory(targetRoot, destinationDirectory, log)) return Fail(TrashOutcome.Refused, "PathRefused", "the folder cannot be used");

            string newName = RestoredName.Next(fileName, n => fs.Exists(Path.Combine(destinationDirectory, n)));
            string newStem = Path.GetFileNameWithoutExtension(newName);
            string oldStem = Path.GetFileNameWithoutExtension(fileName);
            bool renamed = newName != fileName;

            var plan = new List<(GuardedPath from, GuardedPath to)>();
            foreach (var sidecar in source.sidecars) {
                string ext = sidecar.file.OriginalRel.Substring(sidecar.file.OriginalRel.LastIndexOf('/') + 1).Substring(oldStem.Length);
                if (!MediaPathGuard.TryResolve(targetRoot, directoryRel + ".thumbs/" + newStem + ext, out var to, out string toDetail).Equals(PathRejection.None))
                    return Fail(TrashOutcome.Refused, "PathRefused", toDetail);
                plan.Add((sidecar.guarded, to));
            }
            if (!MediaPathGuard.TryResolve(targetRoot, directoryRel + newName, out var mediaTo, out string mediaDetail).Equals(PathRejection.None))
                return Fail(TrashOutcome.Refused, "PathRefused", mediaDetail);
            if (plan.Count > 0 && !GuardedSidecar.EnsureDirectory(targetRoot, Path.Combine(destinationDirectory, ".thumbs"), log)) return Fail(TrashOutcome.Refused, "PathRefused", "the thumbs folder cannot be used");
            plan.Add((source.media, mediaTo));

            string restoredRel = directoryRel + newName;
            // the intent first: when it cannot be written nothing has moved, and when a crash comes after it the start can tell
            // where the files are and finish or undo the restoring
            entry.State = TrashState.Restoring;
            entry.RestoreRel = restoredRel;
            entry.StateSinceUtc = clock();
            try {
                store.Apply(JournalOp.ForTrash(entry));
            }
            catch (Exception e) {
                log($"Not restoring {trashId}, the journal cannot be written: {e.Message}");
                return Fail(TrashOutcome.Failed, "JournalFailed", "the library could not write what it was about to do: " + e.Message);
            }

            var done = new List<(GuardedPath from, GuardedPath to)>();
            bool PutBack() {
                bool stuck = false;
                foreach (var (from, to) in Enumerable.Reverse(done)) {
                    try {
                        fs.Move(to.FullPath, from.FullPath, overwrite: false);
                    }
                    catch (Exception back) {
                        stuck = true;
                        log($"Could not put back '{to.Relative}': {back.Message}");
                    }
                }
                done.Clear();
                return !stuck;
            }
            void BackToTrash() {
                // the entry says "in the trash" again; when even that cannot be written the start does it (it finds the video in the trash)
                entry.State = TrashState.InTrash;
                entry.RestoreRel = null;
                entry.StateSinceUtc = clock();
                try {
                    store.Apply(JournalOp.ForTrash(entry));
                }
                catch (Exception) {
                    log($"The entry {trashId} stays as 'restoring' until the next start");
                }
            }
            try {
                foreach (var (from, to) in plan) {
                    string src = from.Revalidate().FullPath;
                    string dst = to.Revalidate().FullPath;
                    if (fs.Exists(dst)) throw new IOException("the destination exists");
                    fs.Move(src, dst, overwrite: false);
                    done.Add((from, to));
                }
            }
            catch (Exception e) {
                bool whole = PutBack();
                if (whole) BackToTrash();
                return Fail(e is MediaPathException ? TrashOutcome.Refused : TrashOutcome.Failed, e is MediaPathException ? "PathRefused" : "IoError", e.Message + (whole ? "" : " (some files could not be put back)"));
            }

            // the same identity and what the user had said: the snapshot, where it is now
            var returned = entry.Snapshot.Clone();
            returned.Rel = restoredRel;
            returned.State = ItemState.Ok;
            returned.StateSinceUtc = clock();
            entry.State = TrashState.Restored;
            entry.StateSinceUtc = clock();
            try {
                store.ApplyBatch([JournalOp.ForTrash(entry), JournalOp.Upsert(returned)]);
            }
            catch (Exception e) {
                // the files are not left where the index does not know them
                log($"Could not record the restoring of {trashId}: {e.Message}");
                bool whole = PutBack();
                if (whole) BackToTrash();
                return Fail(TrashOutcome.Failed, "JournalFailed", "the library could not record it, and the files were put back in the trash: " + e.Message);
            }
            TryRemoveEmpty(rootFull, entry);
            return new TrashResult { Outcome = TrashOutcome.Done, TrashId = trashId, Renamed = renamed, FolderRecreated = folderRecreated, RestoredRel = restoredRel };
        }


        // ---- purge: the only permanent deletion of the library besides the pressure mode

        public TrashResult Purge(string trashId, string rootFull) {
            var entry = store.FindTrash(trashId);
            if (entry == null || (entry.State != TrashState.InTrash && entry.State != TrashState.Lost)) return Fail(TrashOutcome.NotInTrash, "NotInTrash", "that is not in the trash");
            if (!Directory.Exists(rootFull)) return Fail(TrashOutcome.OriginUnavailable, "OriginUnavailable", "the root is not available");
            if (!TryLedgerPaths(entry, rootFull, out var paths, out string problem)) {
                // a ledger that points outside its own trash folder is not followed anywhere
                log($"Not purging {trashId}: {problem}");
                return Fail(TrashOutcome.Refused, "LedgerRefused", problem);
            }
            try {
                foreach (var sidecar in paths.sidecars) {
                    string path = sidecar.guarded.Revalidate().FullPath;
                    if (fs.Exists(path)) fs.Delete(path);
                }
                string media = paths.media.Revalidate().FullPath;
                if (fs.Exists(media)) fs.Delete(media);
            }
            catch (Exception e) {
                return Fail(e is MediaPathException ? TrashOutcome.Refused : TrashOutcome.Failed, e is MediaPathException ? "PathRefused" : "IoError", e.Message);
            }
            entry.State = TrashState.Purged;
            entry.StateSinceUtc = clock();
            var ops = new List<JournalOp> { JournalOp.ForTrash(entry) };
            // what is gone for good leaves the albums
            foreach (var album in store.Albums.Where(a => a.MediaIds.Contains(entry.MediaId))) {
                album.MediaIds.Remove(entry.MediaId);
                ops.Add(JournalOp.ForAlbum(album));
            }
            try {
                store.ApplyBatch(ops);
            }
            catch (Exception e) {
                // the files are gone and cannot be brought back: said as it is. The entry is marked lost at the next start, when
                // its video is not found where the ledger says it is
                log($"Purged the files of {trashId} but could not record it: {e.Message}");
                return Fail(TrashOutcome.Failed, "JournalFailed", "the files were deleted, the library could not record it: " + e.Message);
            }
            TryRemoveEmpty(rootFull, entry);
            return new TrashResult { Outcome = TrashOutcome.Done, TrashId = trashId };
        }

        // ---- at start: what a crash left half done

        // a pending entry: when the video is still where it was, whatever was moved goes back and the entry is aborted; when
        // it is in the trash, the sending is finished. A restoring entry: when the video is back, the restoring is finished with
        // the same identity; when it is still in the trash, whatever came back goes in again. An entry that says "in the trash"
        // while its video is not there is marked lost
        public int ReconcilePending(string rootFull) {
            // a recordings folder that is not there (a disk that is unplugged) says nothing about what is in its trash
            if (string.IsNullOrEmpty(rootFull) || !Directory.Exists(rootFull)) return 0;
            int fixedCount = 0;
            foreach (var entry in store.Trash.Where(t => t.State is TrashState.Pending or TrashState.Restoring or TrashState.InTrash)) {
                try {
                    if (entry.State == TrashState.Pending) fixedCount += ReconcileSending(entry, rootFull);
                    else if (entry.State == TrashState.Restoring) fixedCount += ReconcileRestoring(entry, rootFull);
                    else if (IsTrashId(entry.TrashId) && MediaPathGuard.TryResolve(rootFull, entry.TrashRel ?? "", out var inTrash, out _) == PathRejection.None && !fs.Exists(inTrash.FullPath)) {
                        entry.State = TrashState.Lost;
                        entry.StateSinceUtc = clock();
                        RecordLost(entry);
                        fixedCount++;
                    }
                }
                catch (Exception e) {
                    log($"Could not finish the pending trash entry {entry.TrashId}: {e.Message}");
                }
            }
            // a video that was lost before this was done together with its albums (a purge whose record could not be written) is
            // still named by them: only what the index does not hold either is taken out
            foreach (var entry in store.Trash.Where(t => t.State == TrashState.Lost && store.Find(t.MediaId) == null && InAnAlbum(t.MediaId)).ToList()) {
                try {
                    RecordLost(entry);
                    fixedCount++;
                }
                catch (Exception e) {
                    log($"Could not take the lost {entry.TrashId} out of the albums: {e.Message}");
                }
            }
            return fixedCount;
        }

        bool InAnAlbum(string mediaId) => store.Albums.Any(a => a.MediaIds.Contains(mediaId));

        // an entry that is lost has no video to bring back: it is written together with the albums that still name it, in one go
        void RecordLost(TrashEntry entry) {
            var ops = new List<JournalOp> { JournalOp.ForTrash(entry) };
            foreach (var album in store.Albums.Where(a => a.MediaIds.Contains(entry.MediaId))) {
                album.MediaIds.Remove(entry.MediaId);
                ops.Add(JournalOp.ForAlbum(album));
            }
            store.ApplyBatch(ops);
        }

        int ReconcileSending(TrashEntry entry, string rootFull) {
            string original = Path.Combine(rootFull, entry.OriginalRel.Replace('/', Path.DirectorySeparatorChar));
            bool videoInTrash = MediaPathGuard.TryResolve(rootFull, entry.TrashRel, out var inTrash, out _) == PathRejection.None && fs.Exists(inTrash.FullPath);
            if (videoInTrash) {
                entry.State = TrashState.InTrash;
                entry.StateSinceUtc = clock();
                store.ApplyBatch([JournalOp.ForTrash(entry), JournalOp.Remove(entry.MediaId)]);
            }
            else {
                // not (or no longer) in the trash: the sidecars that did get there go back to their place
                foreach (var sidecar in entry.Sidecars) {
                    if (MediaPathGuard.TryResolve(rootFull, sidecar.Rel, out var from, out _) != PathRejection.None || !fs.Exists(from.FullPath)) continue;
                    if (MediaPathGuard.TryResolve(rootFull, sidecar.OriginalRel, out var to, out _) != PathRejection.None || fs.Exists(to.FullPath)) continue;
                    fs.Move(from.FullPath, to.FullPath, overwrite: false);
                }
                entry.State = fs.Exists(original) ? TrashState.Aborted : TrashState.Lost;
                entry.StateSinceUtc = clock();
                store.Apply(JournalOp.ForTrash(entry));
            }
            return 1;
        }

        int ReconcileRestoring(TrashEntry entry, string rootFull) {
            bool inTrash = MediaPathGuard.TryResolve(rootFull, entry.TrashRel ?? "", out var trashed, out _) == PathRejection.None && fs.Exists(trashed.FullPath);
            bool atTarget = !string.IsNullOrEmpty(entry.RestoreRel) && MediaPathGuard.TryResolve(rootFull, entry.RestoreRel, out var target, out _) == PathRejection.None && fs.Exists(target.FullPath);
            if (inTrash) {
                // the video never left (the sidecars are moved first and may have): they go back into the trash folder
                if (!string.IsNullOrEmpty(entry.RestoreRel)) {
                    string oldStem = Path.GetFileNameWithoutExtension(entry.OriginalRel);
                    foreach (var sidecar in entry.Sidecars) {
                        string rel = SidecarTarget(entry, sidecar, oldStem);
                        if (rel == null) continue;
                        if (MediaPathGuard.TryResolve(rootFull, rel, out var from, out _) != PathRejection.None || !fs.Exists(from.FullPath)) continue;
                        if (MediaPathGuard.TryResolve(rootFull, sidecar.Rel, out var to, out _) != PathRejection.None || fs.Exists(to.FullPath)) continue;
                        fs.Move(from.FullPath, to.FullPath, overwrite: false);
                    }
                }
                entry.State = TrashState.InTrash;
                entry.RestoreRel = null;
            }
            else if (atTarget) {
                var returned = entry.Snapshot.Clone();
                returned.Rel = entry.RestoreRel;
                returned.State = ItemState.Ok;
                returned.StateSinceUtc = clock();
                entry.State = TrashState.Restored;
                entry.StateSinceUtc = clock();
                store.ApplyBatch([JournalOp.ForTrash(entry), JournalOp.Upsert(returned)]);
                TryRemoveEmpty(rootFull, entry);
                return 1;
            }
            else {
                entry.State = TrashState.Lost;
                entry.StateSinceUtc = clock();
                RecordLost(entry);
                return 1;
            }
            entry.StateSinceUtc = clock();
            store.Apply(JournalOp.ForTrash(entry));
            return 1;
        }

        // where the sidecar of an entry goes when it is restored to entry.RestoreRel: beside it, under the name it has now
        static string SidecarTarget(TrashEntry entry, TrashedFile sidecar, string oldStem) {
            string name = sidecar.OriginalRel.Substring(sidecar.OriginalRel.LastIndexOf('/') + 1);
            if (name.Length < oldStem.Length) return null;
            string ext = name.Substring(oldStem.Length);
            int slash = entry.RestoreRel.LastIndexOf('/');
            string directory = slash < 0 ? "" : entry.RestoreRel.Substring(0, slash + 1);
            return directory + ".thumbs/" + Path.GetFileNameWithoutExtension(entry.RestoreRel) + ext;
        }

        // ---- reading

        // the paths of an entry, as the ledger gives them, each resolved by the guard and each required to be inside the
        // trash folder of this entry: a ledger that was edited to point elsewhere gets nothing deleted or moved
        bool TryLedgerPaths(TrashEntry entry, string rootFull, out (GuardedPath media, List<(TrashedFile file, GuardedPath guarded)> sidecars) paths, out string problem) {
            paths = default;
            problem = null;
            if (!IsTrashId(entry.TrashId)) {
                problem = "the trash id is not one this application makes";
                return false;
            }
            string prefix = FolderName + "/" + entry.TrashId + "/";
            if (entry.TrashRel == null || !entry.TrashRel.StartsWith(prefix, StringComparison.Ordinal) || entry.TrashRel.Length == prefix.Length) {
                problem = "the video is not inside its trash folder";
                return false;
            }
            var rejection = MediaPathGuard.TryResolve(rootFull, entry.TrashRel, out var media, out string detail);
            if (rejection != PathRejection.None) {
                problem = detail;
                return false;
            }
            var sidecars = new List<(TrashedFile, GuardedPath)>();
            foreach (var sidecar in entry.Sidecars ?? new List<TrashedFile>()) {
                if (sidecar.Rel == null || !sidecar.Rel.StartsWith(prefix, StringComparison.Ordinal)) {
                    problem = "a file is not inside its trash folder";
                    return false;
                }
                rejection = MediaPathGuard.TryResolve(rootFull, sidecar.Rel, out var guarded, out detail);
                if (rejection != PathRejection.None) {
                    problem = detail;
                    return false;
                }
                sidecars.Add((sidecar, guarded));
            }
            paths = (media, sidecars);
            return true;
        }

        // the folder of an entry, when nothing is left in it
        void TryRemoveEmpty(string rootFull, TrashEntry entry) {
            try {
                if (!IsTrashId(entry.TrashId)) return;
                foreach (string rel in new[] { FolderName + "/" + entry.TrashId + "/.thumbs", FolderName + "/" + entry.TrashId }) {
                    if (MediaPathGuard.TryResolve(rootFull, rel, out var folder, out _) != PathRejection.None) return;
                    if (Directory.Exists(folder.FullPath) && !Directory.EnumerateFileSystemEntries(folder.FullPath).Any()) Directory.Delete(folder.FullPath);
                }
            }
            catch (Exception e) {
                log($"Could not remove the empty trash folder of {entry.TrashId}: {e.Message}");
            }
        }

        static TrashResult Fail(TrashOutcome outcome, string code, string message) => new() { Outcome = outcome, Code = code, Message = message };
    }
}
