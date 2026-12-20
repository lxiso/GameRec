using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RePlays.Library {
    public sealed class ExternalRootReadOnlyException : IOException {
        public ExternalRootReadOnlyException(string path) : base("the folder is only read by the library: " + path) { }
    }

    // the third layer of the protection of what is outside the recordings folder: whatever the planner and the executor say,
    // a file operation that would write, move, copy over or delete something under a folder the library only reads is refused
    // here. Everything that changes the media goes through it
    public sealed class LibraryFileOps : IFileOps {
        readonly IFileOps inner;
        readonly Func<IReadOnlyList<LibraryRoot>> roots;

        public LibraryFileOps(IFileOps inner, Func<IReadOnlyList<LibraryRoot>> roots) {
            this.inner = inner;
            this.roots = roots;
        }

        // throws when the path is under a folder the library only reads. For what writes without going through IFileOps (a stream)
        public void EnsureWritable(string path) => Writable(path);

        void Writable(string path) {
            if (string.IsNullOrEmpty(path)) return;
            string full;
            try {
                full = Path.GetFullPath(path);
            }
            catch (Exception) {
                // a path that cannot be told is not written
                throw new ExternalRootReadOnlyException(path);
            }
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var root in roots().Where(r => r.Kind == RootKind.External && !string.IsNullOrEmpty(r.Path))) {
                string rootFull = Path.GetFullPath(root.Path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, rootFull, cmp) || full.StartsWith(rootFull + Path.DirectorySeparatorChar, cmp)) throw new ExternalRootReadOnlyException(path);
            }
        }

        public bool Exists(string path) => inner.Exists(path);
        public string ReadAllText(string path) => inner.ReadAllText(path);
        public void WriteAllText(string path, string content) {
            Writable(path);
            inner.WriteAllText(path, content);
        }
        public void Move(string source, string destination, bool overwrite) {
            Writable(source);
            Writable(destination);
            inner.Move(source, destination, overwrite);
        }
        public void Replace(string source, string destination) {
            Writable(source);
            Writable(destination);
            inner.Replace(source, destination);
        }
        public void Copy(string source, string destination, bool overwrite) {
            Writable(destination);
            inner.Copy(source, destination, overwrite);
        }
        public void Delete(string path) {
            Writable(path);
            inner.Delete(path);
        }
    }

    public interface IVolumeProbe {
        VolumeInfo Of(string path);
    }

    public sealed class DiskVolumeProbe : IVolumeProbe {
        public VolumeInfo Of(string path) {
            try {
                var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path)));
                return new VolumeInfo { Known = true, TotalBytes = drive.TotalSize, FreeBytes = drive.AvailableFreeSpace };
            }
            catch (Exception) {
                // a network path, a mount point, a drive that is gone: "not available", never an error
                return VolumeInfo.Unknown;
            }
        }
    }

    public sealed class RootOverview {
        public string Id { get; set; }
        public string Kind { get; set; }
        public string State { get; set; }
        public string Path { get; set; }
        public int Items { get; set; }
        // Items and Bytes are what is on the disk now (Availability.Effective is neither Offline nor Missing): what is offline or missing is
        // counted in its own two numbers and is never part of the local space
        public long Bytes { get; set; }
        public CountAndBytes Offline { get; set; } = new();
        public CountAndBytes Missing { get; set; } = new();
        public Dictionary<string, long> BytesByKind { get; set; } = new();
        public bool Known { get; set; }
        public long VolumeFree { get; set; }
        public long VolumeTotal { get; set; }
    }

    public sealed class CountAndBytes {
        public int Items { get; set; }
        public long Bytes { get; set; }
    }

    public sealed class StorageOverview {
        public List<RootOverview> Roots { get; set; } = new();
        // the trash is counted apart: it uses the disk and is not in the bytes of any root
        public CountAndBytes Trash { get; set; } = new();
        public CountAndBytes Protected { get; set; } = new();
        public CountAndBytes Offline { get; set; } = new();
        public CountAndBytes Missing { get; set; } = new();
        public bool LowDisk { get; set; }
        public long FreeAfterEmptyingTrash { get; set; }

        // less than the larger of 5 GB and 5% of the volume
        public static bool IsLow(VolumeInfo volume) {
            if (!volume.Known) return false;
            long threshold = Math.Max(5L * 1024 * 1024 * 1024, volume.TotalBytes / 20);
            return volume.FreeBytes < threshold;
        }

        public static StorageOverview Build(IReadOnlyList<MediaRecord> items, IReadOnlyList<LibraryRoot> roots, IReadOnlyList<TrashEntry> trash, IVolumeProbe volumes, string libraryRootPath) {
            var overview = new StorageOverview();
            foreach (var root in roots) {
                // every item is seen once, as Availability.Effective sees it: a root that is offline makes all of its items offline,
                // the ones marked missing included (the root cannot say whether they are there)
                // every item is seen once, as Availability.Effective sees it: a root that is offline makes all of its items offline,
                // the ones marked missing included (the root cannot say whether they are there)
                var ofRoot = items.Where(i => i.RootId == root.Id).ToLookup(i => Availability.Effective(i, roots));
                var away = ofRoot[ItemState.Offline].ToList();
                var gone = ofRoot[ItemState.Missing].ToList();
                // what is there but cannot be opened (unreadable, still arriving) is on the disk, so it stays in the local space
                var mine = ofRoot.Where(g => g.Key is not (ItemState.Offline or ItemState.Missing)).SelectMany(g => g).ToList();
                var volume = root.Path != null ? volumes.Of(root.Path) : VolumeInfo.Unknown;
                var row = new RootOverview {
                    Id = root.Id,
                    Kind = root.Kind.ToString(),
                    State = root.State.ToString(),
                    Path = root.Path,
                    Items = mine.Count,
                    Bytes = mine.Sum(i => i.SizeBytes),
                    Offline = new CountAndBytes { Items = away.Count, Bytes = away.Sum(i => i.SizeBytes) },
                    Missing = new CountAndBytes { Items = gone.Count, Bytes = gone.Sum(i => i.SizeBytes) },
                    Known = volume.Known,
                    VolumeFree = volume.FreeBytes,
                    VolumeTotal = volume.TotalBytes,
                };
                foreach (var group in mine.GroupBy(i => (i.KindOverride ?? i.Kind).ToString())) row.BytesByKind[group.Key] = group.Sum(i => i.SizeBytes);
                overview.Roots.Add(row);
            }
            var inTrash = trash.Where(t => t.State == TrashState.InTrash).ToList();
            overview.Trash = new CountAndBytes { Items = inTrash.Count, Bytes = inTrash.Sum(t => t.SizeBytes) };
            var protectedItems = items.Where(i => i.Favorite && Availability.Effective(i, roots) is not (ItemState.Offline or ItemState.Missing)).ToList();
            overview.Protected = new CountAndBytes { Items = protectedItems.Count, Bytes = protectedItems.Sum(i => i.SizeBytes) };
            var offline = items.Where(i => Availability.Effective(i, roots) == ItemState.Offline).ToList();
            overview.Offline = new CountAndBytes { Items = offline.Count, Bytes = offline.Sum(i => i.SizeBytes) };
            // an item marked missing under a root that is offline is offline (the root says nothing of it): it is counted once
            var missing = items.Where(i => Availability.Effective(i, roots) == ItemState.Missing).ToList();
            overview.Missing = new CountAndBytes { Items = missing.Count, Bytes = missing.Sum(i => i.SizeBytes) };
            var main = libraryRootPath != null ? volumes.Of(libraryRootPath) : VolumeInfo.Unknown;
            overview.LowDisk = IsLow(main);
            overview.FreeAfterEmptyingTrash = main.Known ? main.FreeBytes + overview.Trash.Bytes : 0;
            return overview;
        }
    }

    public sealed class RetentionRunResult {
        public int Trashed { get; set; }
        public int Deleted { get; set; }
        public int Purged { get; set; }
        public long BytesMoved { get; set; }
        public long BytesFreed { get; set; }
        public List<string> Skipped { get; set; } = new();
        public List<string> Failed { get; set; } = new();
    }

    // does what a plan says, and nothing the plan did not say: every item is looked at again right before it is acted on (the
    // second layer of the protection), and the operations go through the file layer that refuses the folders the library reads
    public static class RetentionExecutor {
        public static RetentionRunResult Execute(RetentionPlan plan, JsonJournalStore store, TrashService trash, IFileOps fs, string rootFull, RetentionPolicy policy,
            ProtectionContext protect, DateTime nowUtc, Action<string> log, Action<int, int> progress = null) {
            var result = new RetentionRunResult();
            int total = plan.Items.Count + plan.TrashPurges.Count;
            int done = 0;
            // the trash first: what it gives back is counted as it is really freed, and the sessions that the plan marked for the
            // pressure are deleted only while that is not enough
            foreach (string trashId in plan.TrashPurges) {
                progress?.Invoke(done++, total);
                var entry = store.FindTrash(trashId);
                var purged = trash.Purge(trashId, rootFull);
                if (purged.Ok) {
                    result.Purged++;
                    result.BytesFreed += entry?.SizeBytes ?? 0;
                    log($"Cleanup purged {trashId} from the trash");
                }
                else {
                    result.Failed.Add(trashId + ": " + purged.Code);
                }
            }
            // then what is removed by age or by the limit, then what the pressure asks for
            foreach (var planned in plan.Items.Where(p => p.Reason != "pressure").Concat(plan.Items.Where(p => p.Reason == "pressure"))) {
                progress?.Invoke(done++, total);
                if (planned.Reason == "pressure" && plan.PressureNeedBytes > 0 && result.BytesFreed >= plan.PressureNeedBytes) {
                    result.Skipped.Add(planned.Item.Id + ": the pressure is over");
                    continue;
                }
                // what the store says now, not what the plan was made from
                var current = store.Find(planned.Item.Id);
                var roots = store.Roots;
                if (current == null) {
                    result.Skipped.Add(planned.Item.Id + ": gone");
                    continue;
                }
                if (!RetentionPlanner.IsCandidate(current, roots, policy, protect, nowUtc, out var reason)) {
                    log($"Cleanup skipped {current.Rel}: {reason} (it changed since the plan was made)");
                    result.Skipped.Add(current.Id + ": " + reason);
                    continue;
                }
                try {
                    if (planned.Action == PlannedAction.Trash) {
                        var sent = trash.Send(current, rootFull, planned.Reason == "pressure" ? TrashReason.Pressure : TrashReason.Retention);
                        if (!sent.Ok) {
                            log($"Cleanup could not move {current.Rel} to the trash: {sent.Code} {sent.Message}");
                            result.Failed.Add(current.Id + ": " + sent.Code);
                            continue;
                        }
                        result.Trashed++;
                        result.BytesMoved += current.SizeBytes;
                        log($"Cleanup moved {current.Rel} to the trash ({planned.Reason})");
                    }
                    else {
                        DeleteForGood(current, store, fs, rootFull);
                        result.Deleted++;
                        result.BytesFreed += current.SizeBytes;
                        log($"Cleanup deleted {current.Rel} ({planned.Reason})");
                    }
                }
                catch (Exception e) {
                    log($"Cleanup could not act on {current.Rel}: {e.Message}");
                    result.Failed.Add(current.Id + ": " + e.GetType().Name);
                }
            }
            progress?.Invoke(total, total);
            return result;
        }

        // what the cleanup has always done under pressure: the video and the files next to it, for good; the library forgets it
        public static void DeleteForGood(MediaRecord item, JsonJournalStore store, IFileOps fs, string rootFull) {
            string full = Path.Combine(rootFull, item.Rel.Replace('/', Path.DirectorySeparatorChar));
            var media = MediaPathGuard.ResolveFull(rootFull, full);
            // the library forgets it first: when that cannot be written nothing is deleted, and the file and the index agree
            var ops = new List<JournalOp> { JournalOp.Remove(item.Id) };
            var undo = new List<JournalOp> { JournalOp.Upsert(store.Find(item.Id) ?? item) };
            foreach (var album in store.Albums.Where(a => a.MediaIds.Contains(item.Id))) {
                undo.Add(JournalOp.ForAlbum(album.Clone()));
                album.MediaIds.Remove(item.Id);
                ops.Add(JournalOp.ForAlbum(album));
            }
            store.ApplyBatch(ops);
            try {
                MediaDeleter.Delete(media, fs);
            }
            catch (Exception) {
                // the video is deleted first: when it is still there the library gets back what it knew of it
                if (fs.Exists(media.FullPath)) {
                    try {
                        store.ApplyBatch(undo);
                    }
                    catch (Exception) {
                        // the next scan finds the file again, as a new one
                    }
                }
                throw;
            }
        }
    }
}
