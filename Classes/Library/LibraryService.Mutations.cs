using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RePlays.Library {
    public sealed class MutateTarget {
        public List<string> Ids { get; set; }
        // "the N results": the query is run again here, and refused when it does not give the number that was on screen
        public LibraryQuery Query { get; set; }
        public int? ExpectedCount { get; set; }
    }

    public sealed class MutateArgs {
        public string Tag { get; set; }
        public List<string> Tags { get; set; }
        public string AlbumId { get; set; }
        public string AlbumName { get; set; }
        public string Game { get; set; }
        public string Title { get; set; }
        // a kind to treat the media as; "auto" goes back to what the name says
        public string Kind { get; set; }
    }

    public sealed class MutateRequest {
        public string RequestId { get; set; }
        public string Op { get; set; }
        public MutateTarget Target { get; set; }
        public MutateArgs Args { get; set; }
    }

    public sealed class MutateSkip {
        public string Id { get; set; }
        public string Reason { get; set; }
    }

    public sealed class MutateFailure {
        public string Id { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
    }

    // one answer for a whole batch: what was done, what was left alone and why, what failed and why. Never all or nothing
    public sealed class MutateResult {
        public string RequestId { get; set; }
        public string Op { get; set; }
        public int Ok { get; set; }
        public List<MutateSkip> Skipped { get; set; } = new();
        public List<MutateFailure> Failed { get; set; } = new();
        // the whole request was turned down before anything was done, and why
        public string Refused { get; set; }
        public bool Cancelled { get; set; }
        public string AlbumId { get; set; }
        public bool UndoAvailable { get; set; }
    }

    public sealed partial class LibraryService {
        public const int MaxBatch = 5000;
        public const int MaxAlbums = 500;
        public const int AlbumNameMax = 60;
        public static readonly string[] TrashOps = ["trash", "restore", "purge", "emptyTrash"];
        // taking a reference out of the library: the file stays where it is and is never touched (see ImportService.ForgetReference)
        public const string RemoveFromLibraryOp = "removeFromLibrary";
        public static readonly string[] MetadataOps = ["favorite", "unfavorite", "tagAdd", "tagRemove", "setTitle", "reclassify", "albumAdd", "albumRemove", "albumCreate", "albumRename", "albumDelete"];

        readonly object mutateGate = new();
        UndoEntry undo;

        sealed class UndoEntry {
            public List<MediaRecord> Records = new();
            public List<LibraryAlbum> Albums = new();
            public List<string> CreatedAlbums = new();
        }

        public MutateResult Mutate(MutateRequest request, Action<int, int> progress = null, CancellationToken cancel = default) {
            // one at a time: two batches over the same items would each see the other's half
            lock (mutateGate) {
                var result = new MutateResult { RequestId = request?.RequestId, Op = request?.Op };
                if (request == null || string.IsNullOrEmpty(request.Op)) return Refuse(result, "UnknownOp");
                bool known = MetadataOps.Contains(request.Op) || request.Op == "setGame" || request.Op == RemoveFromLibraryOp || request.Op == "undo" || TrashOps.Contains(request.Op);
                if (!known) return Refuse(result, "UnknownOp");
                if (request.Op == "undo") return Undo(result);

                // the albums are made and renamed and deleted by name, they have no items to resolve
                if (request.Op is "albumCreate" or "albumRename" or "albumDelete") return AlbumOp(request, result);
                // what is in the trash is not in the index any more: it is told by its trash id
                if (request.Op is "restore" or "purge" or "emptyTrash") return TrashEntriesOp(request, result, progress, cancel);

                var ids = ResolveTarget(request.Target, result);
                if (ids == null) return result;
                var store = facade.Store;
                var records = new List<MediaRecord>();
                foreach (string id in ids) {
                    var record = store.Find(id);
                    if (record == null) result.Skipped.Add(new MutateSkip { Id = id, Reason = "NotFound" });
                    else records.Add(record);
                }

                var args = request.Args ?? new MutateArgs();
                switch (request.Op) {
                    case "setGame":
                        SetGame(records, args, result, progress, cancel);
                        break;
                    case "trash":
                        SendToTrash(records, result, progress, cancel);
                        break;
                    case RemoveFromLibraryOp:
                        RemoveReferences(records, result, progress, cancel);
                        break;
                    default:
                        MetadataBatch(request.Op, records, args, result);
                        break;
                }
                if (result.Ok > 0) Changed();
                return result;
            }
        }

        // a reference leaves the index and its path is remembered as taken out (so that a scan does not bring it back). Nothing here
        // writes to the file or its folder: the only thing deleted is the picture the application made of it. A media that is
        // not a reference (a recording, a copy made by the import) is not touched: those go to the trash
        void RemoveReferences(List<MediaRecord> records, MutateResult result, Action<int, int> progress, CancellationToken cancel) {
            if (Import == null) {
                Refuse(result, "ImportUnavailable");
                return;
            }
            int done = 0;
            foreach (var record in records) {
                if (cancel.IsCancellationRequested) {
                    result.Cancelled = true;
                    break;
                }
                string code;
                try {
                    code = Import.ForgetReference(record.Id);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    services.Log($"A reference could not be removed: {e.Message}");
                    code = ImportFailure.JournalFailed;
                }
                if (code == null) {
                    result.Ok++;
                    services.ExternalThumbnails?.Delete(record.Id);
                }
                else {
                    result.Failed.Add(new MutateFailure { Id = record.Id, Code = code, Message = code == ImportFailure.NotAReference ? "only what was added by reference can be taken out this way" : null });
                }
                progress?.Invoke(++done, records.Count);
            }
        }

        static MutateResult Refuse(MutateResult result, string reason) {
            result.Refused = reason;
            return result;
        }

        List<string> ResolveTarget(MutateTarget target, MutateResult result) {
            if (target == null) {
                Refuse(result, "NoTarget");
                return null;
            }
            List<string> ids;
            if (target.Query != null) {
                target.Query.Unbounded = true;
                var store = facade.Store;
                string mainName = Path.GetFileName(RootFull);
                var page = LibraryQueryEngine.Run(store.ReadOnlyItems(), store.Roots, store.Albums, target.Query, mainName, store.Revision, services.Zone);
                ids = page.Items.Select(i => i.Id).ToList();
                // the list changed between the selection and the click
                if (target.ExpectedCount != null && target.ExpectedCount.Value != ids.Count) {
                    Refuse(result, "CountMismatch");
                    return null;
                }
            }
            else {
                ids = (target.Ids ?? new List<string>()).Where(i => !string.IsNullOrEmpty(i)).Distinct().ToList();
            }
            if (ids.Count > MaxBatch) {
                Refuse(result, "TooMany");
                return null;
            }
            return ids;
        }

        // ---- what is only written in the library's state: one batch in the journal, then the copy next to each file

        void MetadataBatch(string op, List<MediaRecord> records, MutateArgs args, MutateResult result) {
            var store = facade.Store;
            // the arguments are checked before the first item: a bad tag is the request's fault, not each item's
            string tag = null;
            var tagList = new List<string>();
            if (op is "tagAdd" or "tagRemove") {
                foreach (string raw in (args.Tags ?? new List<string>()).Concat(args.Tag != null ? [args.Tag] : [])) {
                    string normalized = LibraryTags.Normalize(raw);
                    if (normalized == null) {
                        Refuse(result, "InvalidTag");
                        return;
                    }
                    if (!tagList.Contains(normalized)) tagList.Add(normalized);
                }
                if (tagList.Count == 0) {
                    Refuse(result, "InvalidTag");
                    return;
                }
                tag = tagList[0];
            }
            string title = null;
            if (op == "setTitle" && !LibraryTitles.TryNormalize(args.Title, out title)) {
                Refuse(result, "InvalidTitle");
                return;
            }
            MediaKind? kind = null;
            if (op == "reclassify" && !(string.Equals(args.Kind, "auto", StringComparison.OrdinalIgnoreCase) || args.Kind == null)) {
                if (!Enum.TryParse<MediaKind>(args.Kind, true, out var parsed) || parsed is MediaKind.Montage or MediaKind.Project) {
                    Refuse(result, "InvalidKind");
                    return;
                }
                kind = parsed;
            }
            LibraryAlbum album = null;
            if (op is "albumAdd" or "albumRemove") {
                album = store.Albums.FirstOrDefault(a => a.Id == args.AlbumId);
                if (album == null) {
                    Refuse(result, "NoSuchAlbum");
                    return;
                }
            }

            var entry = new UndoEntry();
            var ops = new List<JournalOp>();
            var changedRecords = new List<MediaRecord>();
            foreach (var record in records) {
                var updated = record.Clone();
                switch (op) {
                    case "favorite":
                        updated.Favorite = true;
                        break;
                    case "unfavorite":
                        updated.Favorite = false;
                        break;
                    case "tagAdd": {
                            var merged = updated.Tags.Concat(tagList).Distinct().ToList();
                            if (merged.Count > LibraryTags.MaxPerItem) {
                                result.Failed.Add(new MutateFailure { Id = record.Id, Code = "TooManyTags", Message = $"at most {LibraryTags.MaxPerItem} tags" });
                                continue;
                            }
                            updated.Tags = merged;
                            break;
                        }
                    case "tagRemove":
                        updated.Tags = updated.Tags.Where(t => !tagList.Contains(t)).ToList();
                        break;
                    case "setTitle":
                        updated.Title = title;
                        break;
                    case "reclassify": {
                            bool image = Path.GetExtension(record.Rel) == MediaKinds.ScreenshotExtension;
                            if (kind != null && (image != (kind == MediaKind.Screenshot))) {
                                result.Failed.Add(new MutateFailure { Id = record.Id, Code = "KindMismatch", Message = "an image and a video cannot take each other's kind" });
                                continue;
                            }
                            updated.KindOverride = kind;
                            break;
                        }
                    case "albumAdd":
                    case "albumRemove":
                        break; // done on the album, below
                }
                entry.Records.Add(record);
                if (RecordsDiffer(record, updated)) {
                    ops.Add(JournalOp.Upsert(updated));
                    changedRecords.Add(updated);
                }
                result.Ok++;
            }

            if (album != null) {
                entry.Albums.Add(album);
                var members = album.MediaIds.ToList();
                foreach (var record in records) {
                    if (op == "albumAdd" && !members.Contains(record.Id)) members.Add(record.Id);
                    else if (op == "albumRemove") members.Remove(record.Id);
                }
                if (!members.SequenceEqual(album.MediaIds)) {
                    var changed = album.Clone();
                    changed.MediaIds = members;
                    ops.Add(JournalOp.ForAlbum(changed));
                }
                result.Ok = records.Count;
                entry.Records.Clear();
            }

            // the whole batch is one write: either all of it is in the journal or, after a crash, what was written is read back
            if (ops.Count > 0) store.ApplyBatch(ops);
            if (entry.Records.Count > 0 || entry.Albums.Count > 0) {
                undo = entry;
                result.UndoAvailable = true;
            }
            // the copy next to the files is a courtesy: its failure is logged and does not fail the item
            if (op is "favorite" or "unfavorite" or "tagAdd" or "tagRemove" or "setTitle") MirrorToSidecars(changedRecords);
        }

        static bool RecordsDiffer(MediaRecord a, MediaRecord b) =>
            a.Favorite != b.Favorite || a.Title != b.Title || a.KindOverride != b.KindOverride || !a.Tags.SequenceEqual(b.Tags);

        void MirrorToSidecars(List<MediaRecord> records) {
            string rootFull = RootFull;
            foreach (var record in records) {
                var root = facade.Store.FindRoot(record.RootId);
                // only what is in the recordings folder: nothing is written into the folders the library only reads
                if (root == null || root.Kind != RootKind.Library) continue;
                string full = Path.Combine(rootFull, record.Rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full)) continue;
                SidecarMirror.Write(rootFull, full, record, DiskFileOps.Instance, services.Log);
            }
        }

        MutateResult Undo(MutateResult result) {
            if (undo == null) return Refuse(result, "NothingToUndo");
            var entry = undo;
            undo = null;
            var ops = new List<JournalOp>();
            foreach (var record in entry.Records) {
                // only what the library still has: an item that was deleted meanwhile is not brought back by an undo
                if (facade.Store.Find(record.Id) != null) ops.Add(JournalOp.Upsert(record));
            }
            foreach (var album in entry.Albums) ops.Add(JournalOp.ForAlbum(album));
            foreach (string created in entry.CreatedAlbums) ops.Add(JournalOp.RemoveAlbumOp(created));
            if (ops.Count > 0) facade.Store.ApplyBatch(ops);
            result.Ok = ops.Count;
            MirrorToSidecars(entry.Records.Where(r => facade.Store.Find(r.Id) != null).ToList());
            Changed();
            return result;
        }

        // ---- albums

        MutateResult AlbumOp(MutateRequest request, MutateResult result) {
            var store = facade.Store;
            var args = request.Args ?? new MutateArgs();
            var albums = store.Albums;
            string name = args.AlbumName?.Trim();
            var entry = new UndoEntry();

            switch (request.Op) {
                case "albumCreate": {
                        if (!ValidAlbumName(name, albums, null)) return Refuse(result, name != null && name.Length > 0 && albums.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase)) ? "AlbumExists" : "InvalidName");
                        if (albums.Count >= MaxAlbums) return Refuse(result, "TooManyAlbums");
                        var album = new LibraryAlbum { Id = "a_" + Guid.NewGuid().ToString("N").Substring(0, 8), Name = name, CreatedUtc = clock() };
                        // items given with the request go in at once
                        foreach (string id in (request.Target?.Ids ?? new List<string>()).Distinct()) {
                            if (facade.Store.Find(id) != null) album.MediaIds.Add(id);
                        }
                        store.Apply(JournalOp.ForAlbum(album));
                        entry.CreatedAlbums.Add(album.Id);
                        result.AlbumId = album.Id;
                        result.Ok = 1;
                        break;
                    }
                case "albumRename": {
                        var album = albums.FirstOrDefault(a => a.Id == args.AlbumId);
                        if (album == null) return Refuse(result, "NoSuchAlbum");
                        if (!ValidAlbumName(name, albums, album.Id)) return Refuse(result, "InvalidName");
                        entry.Albums.Add(album.Clone());
                        album.Name = name;
                        store.Apply(JournalOp.ForAlbum(album));
                        result.AlbumId = album.Id;
                        result.Ok = 1;
                        break;
                    }
                default: {
                        // the album goes, the media in it stay
                        var album = albums.FirstOrDefault(a => a.Id == args.AlbumId);
                        if (album == null) return Refuse(result, "NoSuchAlbum");
                        entry.Albums.Add(album.Clone());
                        store.Apply(JournalOp.RemoveAlbumOp(album.Id));
                        result.AlbumId = album.Id;
                        result.Ok = 1;
                        break;
                    }
            }
            undo = entry;
            result.UndoAvailable = true;
            return result;
        }

        static bool ValidAlbumName(string name, IReadOnlyList<LibraryAlbum> albums, string exceptId) {
            if (string.IsNullOrWhiteSpace(name) || name.Length > AlbumNameMax || name.Any(char.IsControl)) return false;
            return !albums.Any(a => a.Id != exceptId && string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        // ---- the game of a media: the file moves (inside the recordings folder), or only the label changes (outside)

        void SetGame(List<MediaRecord> records, MutateArgs args, MutateResult result, Action<int, int> progress, CancellationToken cancel) {
            string game = GameNames.Sanitize(args.Game);
            if (game == null) {
                Refuse(result, "InvalidGame");
                return;
            }
            string rootFull = RootFull;
            int done = 0;
            foreach (var record in records) {
                if (cancel.IsCancellationRequested) {
                    result.Cancelled = true;
                    break;
                }
                progress?.Invoke(done++, records.Count);
                var root = facade.Store.FindRoot(record.RootId);
                if (root == null || root.Kind == RootKind.External) {
                    // not the library's to move: only what the library calls it
                    var relabelled = record.Clone();
                    relabelled.Game = game;
                    facade.Store.Apply(JournalOp.Upsert(relabelled));
                    result.Ok++;
                    continue;
                }
                if (record.State != ItemState.Ok) {
                    result.Skipped.Add(new MutateSkip { Id = record.Id, Reason = record.State.ToString() });
                    continue;
                }
                string full = Path.Combine(rootFull, record.Rel.Replace('/', Path.DirectorySeparatorChar));
                if (services.IsBeingRecorded(full)) {
                    result.Skipped.Add(new MutateSkip { Id = record.Id, Reason = "InUse" });
                    continue;
                }
                if (string.Equals(MediaKinds.GameOf(record.Rel, Path.GetFileName(rootFull)), game, StringComparison.Ordinal) && record.Game == null) {
                    result.Skipped.Add(new MutateSkip { Id = record.Id, Reason = "SameGame" });
                    continue;
                }
                var rejection = MediaPathGuard.TryResolveFull(rootFull, full, out var guarded, out string detail);
                if (rejection != PathRejection.None) {
                    result.Failed.Add(new MutateFailure { Id = record.Id, Code = "PathRefused", Message = detail });
                    continue;
                }
                var moved = MediaMover.MoveToGame(guarded, game, files, services.Log);
                if (!moved.Ok) {
                    result.Failed.Add(new MutateFailure { Id = record.Id, Code = moved.Code, Message = moved.Message });
                    continue;
                }
                // written at once, not at the end of the batch: a file that moved and an index that does not know it would
                // be taken for a new file with a new identity
                var updated = record.Clone();
                updated.Rel = moved.NewRel;
                updated.Game = null;
                try {
                    facade.Store.Apply(JournalOp.Upsert(updated));
                }
                catch (Exception e) {
                    // the index cannot be told: the files go back, so that the file and the index say the same thing
                    bool whole = MediaMover.Undo(moved, files, services.Log);
                    services.Log($"Could not record the new game of {record.Rel}: {e.Message}");
                    result.Failed.Add(new MutateFailure { Id = record.Id, Code = "JournalFailed", Message = whole ? e.Message : e.Message + " (the files could not be put back; the next scan finds them where they are)" });
                    continue;
                }
                result.Ok++;
            }
            progress?.Invoke(records.Count, records.Count);
        }
    }
}
