using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RePlays.Library {
    // what the user asked ("Locate...") for an item of the library that is not where it was, and what came of it
    public sealed class RelinkResult {
        public bool Ok { get; set; }
        // null when it was done, else one of ImportRejection (what is wrong with the file chosen), RelinkFailure, or
        // ImportFailure.Busy / JournalFailed
        public string Code { get; set; }
        // for the log and the details of the screen: bounded, never the content of the file
        public string Message { get; set; }
        public string MediaId { get; set; }
        // the item that already has the file chosen (AlreadyInLibrary)
        public string OtherMediaId { get; set; }
        public string Path { get; set; }
    }

    public static class RelinkFailure {
        // the media is not in the index (it was taken out meanwhile)
        public const string UnknownMedia = "UnknownMedia";
        // only a reference is kept by a path of the user's: a recording or a copy lives in the recordings folder
        public const string NotAReference = ImportFailure.NotAReference;
        // the item is there (the file came back, or was never gone): there is nothing to locate
        public const string NotMissing = "NotMissing";
        // its folder (or the folder of the file chosen) is not reachable now: that is not "missing", reconnect it
        public const string RootOffline = "RootOffline";
        // the file chosen is not the one the item is: never linked silently
        public const string DifferentContent = "DifferentContent";
        // the item has no fingerprint to check the file against
        public const string NoFingerprint = "NoFingerprint";
        // another item of the library is already this file
        public const string AlreadyInLibrary = "AlreadyInLibrary";
        public const string SourceChanged = ImportFailure.SourceChanged;
    }

    public sealed partial class ImportService {
        // what takes the turn of the scheduler of the watched folders while the index is rewritten: a scan that read the item
        // as missing must not write it back over the new place. The host sets it (WatchService); without one the work just runs
        public Func<Func<RelinkResult>, RelinkResult> Exclusive { get; set; } = work => work();
        // the same turn, for work that has no RelinkResult to give back
        public Action<Action> ExclusiveTurn { get; set; } = work => work();

        // Points an item that is missing at a file the user chose. The file is only read: nothing is written, moved or deleted
        // there. It is the SAME item afterwards (id, favorite, tags, albums, title, game, date) when and only when the file
        // is, by the fingerprint the import uses, the content the item had. Another content is an error, not a new link
        public RelinkResult Relink(string mediaId, string path) {
            var result = new RelinkResult { MediaId = mediaId };
            try {
                return RelinkCore(mediaId, path, result);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return Refuse(result, ImportFailure.JournalFailed, e.Message);
            }
        }

        static RelinkResult Refuse(RelinkResult result, string code, string message, string other = null) {
            result.Ok = false;
            result.Code = code;
            result.Message = message;
            result.OtherMediaId = other;
            return result;
        }

        // the folder the file was in, for a dialog to start from (null when it cannot be told or the item cannot be located)
        public string FolderOf(string mediaId) {
            var item = store.Find(mediaId ?? "");
            var root = item == null ? null : store.FindRoot(item.RootId);
            if (root == null || root.Kind != RootKind.External || string.IsNullOrEmpty(root.Path) || string.IsNullOrEmpty(item.Rel)) return null;
            return Path.GetDirectoryName(Path.Combine(root.Path, item.Rel.Replace('/', Path.DirectorySeparatorChar)));
        }

        RelinkResult RelinkCore(string mediaId, string path, RelinkResult result) {
            var item = store.Find(mediaId ?? "");
            var refusal = Eligible(item, result);
            if (refusal != null) return refusal;

            // the file, looked at as hard as an import looks at one: a link, a folder, a recording, a file in the recordings
            // folder, a name the system does not take, something that cannot be read
            var c = Inspect(path);
            if (c.Rejection != ImportRejection.None) return Refuse(result, c.Rejection.ToString(), c.Detail);
            if (!TryFp(c, out var unreadable)) return Refuse(result, unreadable.ToString(), c.Detail);

            string expected = item.Fp ?? store.Ledger.FirstOrDefault(l => l.MediaId == mediaId && l.Fp != null)?.Fp;
            if (expected == null) return Refuse(result, RelinkFailure.NoFingerprint, "the item has no fingerprint to check the file against");
            if (c.Fp != expected || c.Stat.Size != item.SizeBytes)
                return Refuse(result, RelinkFailure.DifferentContent, "the file does not have the content of this video");

            return Exclusive(() => Apply(mediaId, c, expected, result));
        }

        // an item that can be located: a reference that is missing, in a folder that is reachable
        RelinkResult Eligible(MediaRecord item, RelinkResult result) {
            if (item == null) return Refuse(result, RelinkFailure.UnknownMedia, "no such media");
            var root = store.FindRoot(item.RootId);
            if (root == null || root.Kind != RootKind.External || item.ImportMode != "reference" || string.IsNullOrEmpty(root.Path))
                return Refuse(result, RelinkFailure.NotAReference, "only a video kept by reference can be pointed at another file");
            if (root.State == RootState.Offline) return Refuse(result, RelinkFailure.RootOffline, "its folder is not reachable right now");
            if (item.State != ItemState.Missing) return Refuse(result, RelinkFailure.NotMissing, "the video is not marked as missing");
            return null;
        }

        RelinkResult Apply(string mediaId, Candidate c, string expected, RelinkResult result) {
            if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return Refuse(result, ImportFailure.Busy, "an import is running");
            try {
                // what was read before is read again: the scan may have restored the item, or taken it out, while the file was
                // being checked
                var item = store.Find(mediaId);
                var refusal = Eligible(item, result);
                if (refusal != null) return refusal;

                var after = s.Files.Stat(c.Full);
                if (after.Kind != ImportEntryKind.File || after.Size != c.Stat.Size || after.MtimeUtc != c.Stat.MtimeUtc)
                    return Refuse(result, RelinkFailure.SourceChanged, "the file changed while it was checked");

                var ops = new List<JournalOp>();
                var root = ReferenceRoot(c.Full, out string overlap);
                if (root == null) return Refuse(result, ImportRejection.OverlapsLibrary.ToString(), overlap);
                var known = store.FindRoot(root.Id);
                if (known != null && known.State == RootState.Offline) return Refuse(result, RelinkFailure.RootOffline, "the folder of the file is marked as not reachable: scan it first");
                if (known == null) ops.Add(JournalOp.ForRoot(root));

                string other = AnotherItemAt(c.Key, mediaId);
                if (other != null) return Refuse(result, RelinkFailure.AlreadyInLibrary, "another video of the library is this file", other);
                var onPath = store.FindLedger(c.Key);
                if (onPath != null && onPath.State == LedgerState.Imported && onPath.MediaId != null && onPath.MediaId != mediaId && store.Find(onPath.MediaId) != null)
                    return Refuse(result, RelinkFailure.AlreadyInLibrary, "another video of the library was brought in from this file", onPath.MediaId);

                var now = s.Clock();
                var moved = item.Clone();
                moved.RootId = root.Id;
                moved.Rel = Path.GetRelativePath(root.Path, c.Full).Replace(Path.DirectorySeparatorChar, '/');
                moved.SizeBytes = c.Stat.Size;
                moved.MtimeUtc = c.Stat.MtimeUtc;
                moved.Fp = expected;
                moved.State = ItemState.Ok;
                moved.StateSinceUtc = now;
                ops.Add(JournalOp.Upsert(moved));
                // the path is the item's now: a later scan or import sees "already brought in" and not a new video. The entry
                // of the old path stays (the item is still what it says), so the file is not offered again if it comes back
                ops.Add(JournalOp.ForLedger(LedgerOf(c, mediaId, now)));
                store.ApplyBatch(ops);
                result.Ok = true;
                result.Path = c.Full;
                return result;
            }
            finally {
                Interlocked.Exchange(ref running, 0);
            }
        }

        // the id of another item that is at this path, in any state (a scan may not have caught up with it)
        string AnotherItemAt(string key, string mediaId) {
            var roots = store.Roots.ToDictionary(r => r.Id, r => r);
            foreach (var item in store.Items) {
                if (item.Id == mediaId || string.IsNullOrEmpty(item.Rel) || !roots.TryGetValue(item.RootId, out var root)) continue;
                string basePath = root.Path ?? (root.Kind == RootKind.Library ? s.LibraryFolder?.Invoke() : null);
                if (string.IsNullOrEmpty(basePath)) continue;
                if (ImportPaths.Key(Path.Combine(basePath, item.Rel.Replace('/', Path.DirectorySeparatorChar))) == key) return item.Id;
            }
            return null;
        }
    }
}
