using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Library {
    // the settings the application has always had (autoManageSpace, manageSpaceLimit, manageTimeLimit), and what the library adds
    public sealed class RetentionPolicy {
        public bool AutoManageSpace { get; set; } = true;
        // GB of the recordings; <= 0 is off
        public int ManageSpaceLimitGb { get; set; } = -1;
        // days; <= 0 is off
        public int ManageTimeLimitDays { get; set; } = -1;
        public bool ProtectAlbumItems { get; set; }
        public bool IncludeAutoClips { get; set; }
        public int WriteGuardMinutes { get; set; } = 10;
        public double PressurePercent { get; set; } = 90;
        // false: what the cleanup removes is deleted for good, as it always was
        public bool TrashEnabled { get; set; } = true;
        public int TrashRetentionDays { get; set; } = 14;
        public int TrashMaxSizeGb { get; set; } = -1;
    }

    public sealed class VolumeInfo {
        public bool Known { get; set; }
        public long TotalBytes { get; set; }
        public long FreeBytes { get; set; }
        public double UsedPercent => Known && TotalBytes > 0 ? (TotalBytes - FreeBytes) * 100.0 / TotalBytes : 0;
        public static VolumeInfo Unknown => new() { Known = false };
    }

    // whether a project (a montage) holds a media: such a media is not removed. It must answer without any I/O of the network, and
    // when it cannot answer, everything is taken as referenced
    public interface IMediaReferenceProvider {
        bool IsReferenced(string mediaId);
    }

    public sealed class NoReferences : IMediaReferenceProvider {
        public bool IsReferenced(string mediaId) => false;
    }

    public sealed class ProtectionContext {
        public ISet<string> InAlbums { get; set; } = new HashSet<string>();
        public Func<MediaRecord, bool> IsInProgress { get; set; } = _ => false;
        public IMediaReferenceProvider References { get; set; } = new NoReferences();
    }

    public enum SkipReason { Favorite, External, ProtectedImported, InProgress, RecentlyWritten, ReferencedByProject, InAlbum, NotCandidateKind, Offline, Unreadable }

    public enum PlannedAction { Trash, DeletePermanently }

    public sealed class PlannedItem {
        public MediaRecord Item { get; set; }
        public PlannedAction Action { get; set; }
        // age | space | pressure
        public string Reason { get; set; }
    }

    public sealed class RetentionPlan {
        public List<PlannedItem> Items { get; set; } = new();
        public List<(string Id, SkipReason Reason)> Skipped { get; set; } = new();
        // the trash entries to purge: the expired ones, then (under pressure or over the limit of the trash) the oldest
        public List<string> TrashPurges { get; set; } = new();
        // what leaves the library for the trash: it still uses the disk
        public long BytesToMove { get; set; }
        // what the disk gets back at once: what is deleted for good and what is purged from the trash
        public long BytesFreedNow { get; set; }
        // what could not be made up because everything else is protected
        public long ShortfallBytes { get; set; }
        public bool Pressure { get; set; }
        // what the disk needs back to leave the pressure: the executor frees the trash first and deletes sessions only while
        // what it really freed is below this
        public long PressureNeedBytes { get; set; }
    }

    // what the cleanup would do, as a pure function: nothing here reads or changes a disk. The preview and the execution are the
    // same plan
    public static class RetentionPlanner {
        const long Gb = 1024L * 1024 * 1024;

        // may this media be removed by the cleanup at all. The same question is asked again right before it is acted on
        public static bool IsCandidate(MediaRecord item, IReadOnlyList<LibraryRoot> roots, RetentionPolicy policy, ProtectionContext protect, DateTime nowUtc, out SkipReason reason) {
            reason = default;
            // 1: only what is in the recordings folder. What is outside it is never touched, whatever else is true of it
            var root = roots.FirstOrDefault(r => r.Id == item.RootId);
            if (root == null || root.Kind != RootKind.Library) {
                reason = SkipReason.External;
                return false;
            }
            // 2: sessions only (and auto clips, when asked for). Clips of the user, screenshots, what was imported: never
            var kind = item.KindOverride ?? item.Kind;
            bool kindOk = kind == MediaKind.Session || (kind == MediaKind.AutoClip && policy.IncludeAutoClips);
            if (!kindOk) {
                reason = SkipReason.NotCandidateKind;
                return false;
            }
            if (item.Origin != MediaOrigin.Recorded) {
                reason = SkipReason.ProtectedImported;
                return false;
            }
            var effective = Availability.Effective(item, roots);
            if (effective == ItemState.Offline) {
                reason = SkipReason.Offline;
                return false;
            }
            // one that is not read yet or has no duration may be recoverable: the user decides
            if (effective != ItemState.Ok || item.DurationSec is null or <= 0) {
                reason = SkipReason.Unreadable;
                return false;
            }
            if (item.Favorite) {
                reason = SkipReason.Favorite;
                return false;
            }
            if (policy.ProtectAlbumItems && protect.InAlbums.Contains(item.Id)) {
                reason = SkipReason.InAlbum;
                return false;
            }
            if (protect.IsInProgress(item)) {
                reason = SkipReason.InProgress;
                return false;
            }
            if (nowUtc - item.MtimeUtc < TimeSpan.FromMinutes(Math.Max(0, policy.WriteGuardMinutes))) {
                reason = SkipReason.RecentlyWritten;
                return false;
            }
            bool referenced;
            try {
                referenced = protect.References.IsReferenced(item.Id);
            }
            catch (Exception) {
                // it cannot be said: it is taken as referenced
                referenced = true;
            }
            if (referenced) {
                reason = SkipReason.ReferencedByProject;
                return false;
            }
            return true;
        }

        public static RetentionPlan Plan(IReadOnlyList<MediaRecord> items, IReadOnlyList<LibraryRoot> roots, IReadOnlyList<TrashEntry> trash, RetentionPolicy policy,
            VolumeInfo volume, long libraryBytes, DateTime nowUtc, ProtectionContext protect) {
            var plan = new RetentionPlan();
            var candidates = new List<MediaRecord>();
            foreach (var item in items) {
                if (IsCandidate(item, roots, policy, protect, nowUtc, out var reason)) candidates.Add(item);
                else plan.Skipped.Add((item.Id, reason));
            }
            // oldest first, sessions before auto clips, and the id between equal dates
            var ordered = candidates
                .OrderBy(c => (c.KindOverride ?? c.Kind) == MediaKind.Session ? 0 : 1)
                .ThenBy(c => c.CapturedAtUtc)
                .ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToList();

            var marked = new Dictionary<string, PlannedItem>();
            var normalAction = policy.TrashEnabled ? PlannedAction.Trash : PlannedAction.DeletePermanently;
            void Mark(MediaRecord item, PlannedAction action, string reason) {
                marked[item.Id] = new PlannedItem { Item = item, Action = action, Reason = reason };
            }

            // by age: every candidate older than the limit, not only the oldest ones in a row
            if (policy.ManageTimeLimitDays > 0) {
                foreach (var item in ordered) {
                    if ((nowUtc - item.CapturedAtUtc).TotalDays > policy.ManageTimeLimitDays) Mark(item, normalAction, "age");
                }
            }
            // by the space the recordings use
            if (policy.ManageSpaceLimitGb > 0) {
                long limit = policy.ManageSpaceLimitGb * Gb;
                long remaining = libraryBytes - marked.Values.Sum(m => m.Item.SizeBytes);
                foreach (var item in ordered) {
                    if (remaining <= limit) break;
                    if (marked.ContainsKey(item.Id)) continue;
                    Mark(item, normalAction, "space");
                    remaining -= item.SizeBytes;
                }
            }

            // the trash: what is past its days, and what is over its size
            var inTrash = trash.Where(t => t.State == TrashState.InTrash).OrderBy(t => t.TrashedUtc).ThenBy(t => t.TrashId, StringComparer.Ordinal).ToList();
            long freed = 0;
            var purged = new HashSet<string>();
            void Purge(TrashEntry entry) {
                if (purged.Add(entry.TrashId)) {
                    plan.TrashPurges.Add(entry.TrashId);
                    freed += entry.SizeBytes;
                }
            }
            if (policy.TrashRetentionDays > 0) {
                foreach (var entry in inTrash.Where(t => (nowUtc - t.TrashedUtc).TotalDays > policy.TrashRetentionDays)) Purge(entry);
            }
            if (policy.TrashMaxSizeGb > 0) {
                long trashBytes = inTrash.Where(t => !purged.Contains(t.TrashId)).Sum(t => t.SizeBytes);
                foreach (var entry in inTrash.Where(t => !purged.Contains(t.TrashId))) {
                    if (trashBytes <= policy.TrashMaxSizeGb * Gb) break;
                    Purge(entry);
                    trashBytes -= entry.SizeBytes;
                }
            }

            // when the disk is nearly full: the trash first, oldest first, and only then the sessions, for good (it is what
            // the cleanup has always done: moving them to the trash would free nothing)
            if (policy.AutoManageSpace && volume.Known && volume.UsedPercent > policy.PressurePercent) {
                plan.Pressure = true;
                long need = (long)Math.Ceiling((volume.TotalBytes - volume.FreeBytes) - volume.TotalBytes * (policy.PressurePercent / 100.0));
                plan.PressureNeedBytes = Math.Max(0, need);
                // what is already going to be deleted for good (by age or by the limit, with the trash off) gives space back too
                freed += marked.Values.Where(m => m.Action == PlannedAction.DeletePermanently).Sum(m => m.Item.SizeBytes);
                foreach (var entry in inTrash) {
                    if (freed >= need) break;
                    Purge(entry);
                }
                foreach (var item in ordered) {
                    if (freed >= need) break;
                    // sending it to the trash would free nothing
                    if (marked.TryGetValue(item.Id, out var already) && already.Action == PlannedAction.DeletePermanently) continue;
                    Mark(item, PlannedAction.DeletePermanently, "pressure");
                    freed += item.SizeBytes;
                }
                plan.ShortfallBytes = Math.Max(0, need - freed);
            }

            plan.Items = ordered.Where(i => marked.ContainsKey(i.Id)).Select(i => marked[i.Id]).ToList();
            plan.BytesToMove = plan.Items.Where(i => i.Action == PlannedAction.Trash).Sum(i => i.Item.SizeBytes);
            // what is deleted for good counts only once, whether it was marked by age or by pressure
            plan.BytesFreedNow = plan.Items.Where(i => i.Action == PlannedAction.DeletePermanently).Sum(i => i.Item.SizeBytes) + inTrash.Where(t => purged.Contains(t.TrashId)).Sum(t => t.SizeBytes);
            return plan;
        }
    }
}
