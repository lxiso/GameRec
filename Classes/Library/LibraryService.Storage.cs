using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RePlays.Library {
    public sealed class TrashRow {
        public string TrashId { get; set; }
        public string MediaId { get; set; }
        public string Name { get; set; }
        public string Game { get; set; }
        public DateTime TrashedUtc { get; set; }
        public long Size { get; set; }
        public string Reason { get; set; }
        public string State { get; set; }
    }

    public sealed class TrashList {
        public List<TrashRow> Items { get; set; } = new();
        public long Bytes { get; set; }
        // said in every place the trash is shown: moving to it frees nothing
        public bool SpaceNotFreed { get; set; } = true;
    }

    public sealed class RetentionPreviewRow {
        public string Id { get; set; }
        public string Name { get; set; }
        public string Game { get; set; }
        public long Size { get; set; }
        public DateTime CapturedAtUtc { get; set; }
        public string Action { get; set; }
        public string Reason { get; set; }
    }

    public sealed class RetentionPreview {
        public List<RetentionPreviewRow> Items { get; set; } = new();
        public int TrashPurges { get; set; }
        public long BytesToMove { get; set; }
        public long BytesFreedNow { get; set; }
        public long ShortfallBytes { get; set; }
        public bool Pressure { get; set; }
        public Dictionary<string, int> Protected { get; set; } = new();
    }

    public sealed partial class LibraryService {
        // the settings are read when they are needed: the user changes them while the application runs
        public Func<RetentionPolicy> PolicyProvider { get; set; } = () => new RetentionPolicy();
        public IVolumeProbe Volumes { get; set; } = new DiskVolumeProbe();
        public IMediaReferenceProvider References { get; set; } = new NoReferences();

        void ReconcileTrashOnce() {
            if (trashReconciled) return;
            trashReconciled = true;
            int n = trash.ReconcilePending(RootFull);
            if (n > 0) services.Log($"{n} trash operation(s) that a crash left half done were finished or undone");
        }

        // ---- sending to the trash (what Delete does now)

        void SendToTrash(List<MediaRecord> records, MutateResult result, Action<int, int> progress, CancellationToken cancel) {
            string rootFull = RootFull;
            int done = 0;
            foreach (var record in records) {
                if (cancel.IsCancellationRequested) {
                    result.Cancelled = true;
                    break;
                }
                progress?.Invoke(done++, records.Count);
                var root = facade.Store.FindRoot(record.RootId);
                // what the library only reads has no trash: nothing of it is moved, and nothing is deleted
                if (root == null || root.Kind != RootKind.Library) {
                    result.Skipped.Add(new MutateSkip { Id = record.Id, Reason = "External" });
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
                if (!PolicyProvider().TrashEnabled) {
                    // the user turned the trash off: deleting is for good, as it has always been
                    try {
                        RetentionExecutor.DeleteForGood(record, facade.Store, files, rootFull);
                        result.Ok++;
                    }
                    catch (Exception e) {
                        result.Failed.Add(new MutateFailure { Id = record.Id, Code = e is MediaPathException ? "PathRefused" : "IoError", Message = e.Message });
                    }
                    continue;
                }
                var sent = trash.Send(record, rootFull, TrashReason.User);
                if (sent.Ok) result.Ok++;
                else result.Failed.Add(new MutateFailure { Id = record.Id, Code = sent.Code, Message = sent.Message });
            }
            progress?.Invoke(records.Count, records.Count);
        }

        MutateResult TrashEntriesOp(MutateRequest request, MutateResult result, Action<int, int> progress, CancellationToken cancel) {
            string rootFull = RootFull;
            List<string> ids;
            if (request.Op == "emptyTrash") {
                ids = facade.Store.Trash.Where(t => t.State == TrashState.InTrash).Select(t => t.TrashId).ToList();
            }
            else {
                ids = (request.Target?.Ids ?? new List<string>()).Where(i => !string.IsNullOrEmpty(i)).Distinct().ToList();
                if (request.Target == null) return Refuse(result, "NoTarget");
            }
            if (ids.Count > MaxBatch) return Refuse(result, "TooMany");
            int done = 0;
            foreach (string trashId in ids) {
                if (cancel.IsCancellationRequested) {
                    result.Cancelled = true;
                    break;
                }
                progress?.Invoke(done++, ids.Count);
                var outcome = request.Op == "restore" ? trash.Restore(trashId, rootFull) : trash.Purge(trashId, rootFull);
                switch (outcome.Outcome) {
                    case TrashOutcome.Done:
                        result.Ok++;
                        break;
                    case TrashOutcome.OriginUnavailable:
                    case TrashOutcome.NotInTrash:
                        result.Skipped.Add(new MutateSkip { Id = trashId, Reason = outcome.Code });
                        break;
                    default:
                        result.Failed.Add(new MutateFailure { Id = trashId, Code = outcome.Code, Message = outcome.Message });
                        break;
                }
            }
            progress?.Invoke(ids.Count, ids.Count);
            if (result.Ok > 0) Changed();
            return result;
        }

        // what Delete does with the list the interface shows: the names are "game/file". A name the index does not know yet (a
        // file made a moment ago) is looked for once the index has been brought up to date
        public MutateResult TrashByKeys(IEnumerable<string> keys) {
            var wanted = keys.Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
            facade.Refresh();
            var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var byRel = new Dictionary<string, MediaRecord>(cmp);
            // the names the interface has are those of the recordings folder: what another root holds under the same path is not it
            var libraryRoots = facade.Store.Roots.Where(r => r.Kind == RootKind.Library).Select(r => r.Id).ToHashSet();
            foreach (var record in facade.Store.Items.Where(i => libraryRoots.Contains(i.RootId))) byRel[record.Rel] = record;
            var result = new MutateResult { Op = "trash" };
            var ids = new List<string>();
            foreach (string key in wanted) {
                if (byRel.TryGetValue((facade.RelOf(key) ?? "").Replace('\\', '/'), out var record)) ids.Add(record.Id);
                else result.Skipped.Add(new MutateSkip { Id = key, Reason = "NotFound" });
            }
            var inner = Mutate(new MutateRequest { Op = "trash", Target = new MutateTarget { Ids = ids } });
            inner.Skipped.AddRange(result.Skipped);
            return inner;
        }

        // ---- reading the trash and the space

        public TrashList ListTrash() {
            var list = new TrashList();
            foreach (var entry in facade.Store.Trash.Where(t => t.State is TrashState.InTrash or TrashState.Restoring).OrderByDescending(t => t.TrashedUtc).ThenBy(t => t.TrashId, StringComparer.Ordinal)) {
                list.Items.Add(new TrashRow {
                    TrashId = entry.TrashId,
                    MediaId = entry.MediaId,
                    Name = entry.OriginalRel.Substring(entry.OriginalRel.LastIndexOf('/') + 1),
                    Game = entry.OriginalGame,
                    TrashedUtc = entry.TrashedUtc,
                    Size = entry.SizeBytes,
                    Reason = entry.Reason.ToString().ToLowerInvariant(),
                    State = entry.State.ToString().ToLowerInvariant(),
                });
                list.Bytes += entry.SizeBytes;
            }
            return list;
        }

        public sealed class StorageInfoResult {
            public StorageOverview Overview { get; set; }
            public TrashList Trash { get; set; }
        }

        // what the storage page shows: the space and the trash in one answer
        public StorageInfoResult StorageInfo() => new() { Overview = Overview(), Trash = ListTrash() };

        public StorageOverview Overview() {
            RefreshIfStale();
            return StorageOverview.Build(facade.Store.Items, facade.Store.Roots, facade.Store.Trash, Volumes, RootFull);
        }

        // ---- the cleanup: the plan, shown or carried out

        RetentionPlan MakePlan(out RetentionPolicy policy, out ProtectionContext protect) {
            RefreshIfStale();
            policy = PolicyProvider();
            var store = facade.Store;
            string rootFull = RootFull;
            protect = new ProtectionContext {
                InAlbums = store.Albums.SelectMany(a => a.MediaIds).ToHashSet(),
                IsInProgress = r => services.IsBeingRecorded(Path.Combine(rootFull, r.Rel.Replace('/', Path.DirectorySeparatorChar))),
                References = References,
            };
            var items = store.Items;
            var roots = store.Roots;
            // what the recordings folder holds, the trash left out (it is counted apart)
            long libraryBytes = items.Where(i => i.State != ItemState.Missing && roots.Any(r => r.Id == i.RootId && r.Kind == RootKind.Library)).Sum(i => i.SizeBytes);
            return RetentionPlanner.Plan(items, roots, store.Trash, policy, Volumes.Of(rootFull), libraryBytes, clock(), protect);
        }

        public RetentionPreview PreviewRetention() {
            var plan = MakePlan(out _, out _);
            var preview = new RetentionPreview {
                TrashPurges = plan.TrashPurges.Count,
                BytesToMove = plan.BytesToMove,
                BytesFreedNow = plan.BytesFreedNow,
                ShortfallBytes = plan.ShortfallBytes,
                Pressure = plan.Pressure,
            };
            string mainName = Path.GetFileName(RootFull);
            foreach (var planned in plan.Items) {
                preview.Items.Add(new RetentionPreviewRow {
                    Id = planned.Item.Id,
                    Name = planned.Item.Rel.Substring(planned.Item.Rel.LastIndexOf('/') + 1),
                    Game = planned.Item.Game ?? MediaKinds.GameOf(planned.Item.Rel, mainName),
                    Size = planned.Item.SizeBytes,
                    CapturedAtUtc = planned.Item.CapturedAtUtc,
                    Action = planned.Action.ToString(),
                    Reason = planned.Reason,
                });
            }
            foreach (var group in plan.Skipped.GroupBy(s => s.Reason)) preview.Protected[group.Key.ToString()] = group.Count();
            return preview;
        }

        // the same plan as the preview, carried out
        public RetentionRunResult RunRetention(Action<int, int> progress = null) {
            lock (mutateGate) {
                var plan = MakePlan(out var policy, out var protect);
                var result = RetentionExecutor.Execute(plan, facade.Store, trash, files, RootFull, policy, protect, clock(), services.Log, progress);
                if (result.Trashed + result.Deleted + result.Purged > 0) Changed();
                services.Log($"Cleanup: {result.Trashed} to the trash ({result.BytesMoved} bytes, not freed yet), {result.Deleted} deleted, {result.Purged} purged from the trash, {result.BytesFreed} bytes freed, {result.Skipped.Count} skipped, {result.Failed.Count} failed");
                return result;
            }
        }
    }
}
