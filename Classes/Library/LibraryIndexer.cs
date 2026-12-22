using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace RePlays.Library {
    // what the index takes from a sidecar: only what it needs to classify and to skip a probe
    public sealed class SidecarPeek {
        public bool HasAutoClip { get; set; }
        public bool HasClip { get; set; }
        public double? Duration { get; set; }
        public double? Fps { get; set; }
        public string MediaId { get; set; }
        public bool Favorite { get; set; }
        public string Title { get; set; }
        public List<string> Tags { get; set; }
        public string ParentFile { get; set; }
        public string Game { get; set; }
    }

    public sealed class ReconcileResult {
        public int Added { get; set; }
        public int Updated { get; set; }
        public int MarkedMissing { get; set; }
        public int Restored { get; set; }
        public int Unchanged { get; set; }
        public int SidecarIssues { get; set; }
        // known items that were not seen, in a folder that could not be read to the end: left as they were
        public int Uncertain { get; set; }
        public bool RootOffline { get; set; }
        public bool AlreadyDone { get; set; }
    }

    // brings the index in line with the disk, and only ever reads the disk: no file is moved, renamed, written or
    // deleted, a sidecar that cannot be read is left as it is, and nothing is probed (that is queued, see ProbeState)
    public static class LibraryIndexer {
        public const string MigrationKey = "migration";
        public const string MigrationDone = "v1";
        public const string MainRootId = "main";
        public const int BatchSize = 100;

        public static SidecarPeek PeekSidecar(IFileOps fs, string sidecarPath, Action<string> log, out bool issue) {
            issue = false;
            if (!fs.Exists(sidecarPath)) return null;
            var peek = SidecarFiles.Read(fs, sidecarPath, text => {
                using var document = JsonDocument.Parse(text);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                var result = new SidecarPeek {
                    HasAutoClip = root.TryGetProperty("autoClip", out var auto) && auto.ValueKind == JsonValueKind.Object,
                    HasClip = root.TryGetProperty("clip", out var clip) && clip.ValueKind == JsonValueKind.Object,
                };
                if (root.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.Number) result.Duration = duration.GetDouble();
                if (root.TryGetProperty("fps", out var fps) && fps.ValueKind == JsonValueKind.Number) result.Fps = fps.GetDouble();
                if (root.TryGetProperty("favorite", out var favorite) && favorite.ValueKind == JsonValueKind.True) result.Favorite = true;
                if (root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String) result.Title = title.GetString();
                if (root.TryGetProperty("parentFile", out var parentFile) && parentFile.ValueKind == JsonValueKind.String) result.ParentFile = parentFile.GetString();
                if (root.TryGetProperty("game", out var game) && game.ValueKind == JsonValueKind.String) result.Game = GameNames.Sanitize(game.GetString());
                if (root.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array) {
                    result.Tags = tags.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => LibraryTags.Normalize(t.GetString())).Where(t => t != null).Distinct().Take(LibraryTags.MaxPerItem).ToList();
                }
                if (root.TryGetProperty("mediaId", out var id) && id.ValueKind == JsonValueKind.String && IsMediaId(id.GetString())) result.MediaId = id.GetString();
                return result;
            }, log);
            issue = peek == null;
            return peek;
        }

        static string Normalize(string path) => System.IO.Path.GetFullPath(path).TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);

        // the recordings folder is not the one the library was made for (the user chose another, or the drive was gone and the
        // default was used): everything in the old one is kept, as a root of its own that is only ever read. It is not
        // the library's any more, so nothing in it is ever a candidate for the cleanup
        public static bool DemoteMainRootIfMoved(JsonJournalStore store, string currentPath, DateTime nowUtc, Action<string> log = null) {
            var main = store.FindRoot(MainRootId);
            if (main == null || string.IsNullOrEmpty(main.Path)) return false;
            string current = Normalize(currentPath);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (string.Equals(main.Path, current, cmp)) return false;

            string id = FormerMainPrefix + Guid.NewGuid().ToString("N").Substring(0, 8);
            log?.Invoke($"The recordings folder changed, what was in the old one is kept as the read-only root {id}");
            var ops = new List<JournalOp> {
                JournalOp.ForRoot(new LibraryRoot { Id = id, Kind = RootKind.External, State = RootState.Online, Path = main.Path, LastScanUtc = main.LastScanUtc }),
            };
            foreach (var item in store.Items.Where(i => i.RootId == MainRootId)) {
                item.RootId = id;
                item.Origin = MediaOrigin.Imported;
                item.Kind = MediaKind.Import;
                item.KindOverride = null;
                ops.Add(JournalOp.Upsert(item));
            }
            main.Path = current;
            main.LastScanUtc = null;
            ops.Add(JournalOp.ForRoot(main));
            store.ApplyBatch(ops);
            return true;
        }

        const string FormerMainPrefix = "old_";

        // the recordings folder is one that was left before (the user went back to it, or the drive is there again): what was
        // kept of it as a read-only root is the library's again. While that root stood, everything in the folder was refused
        // as read-only, the cleanup and the user's own deletions included. An item the library already has again is only
        // dropped from the old root; the others come back with their id, favourite, tags and albums
        public static bool ReclaimFormerMain(JsonJournalStore store, string currentPath, IFileOps fs = null, Action<string> log = null) {
            string current = Normalize(currentPath);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var former = store.Roots.Where(r => r.Kind == RootKind.External && r.Id.StartsWith(FormerMainPrefix, StringComparison.Ordinal) && !r.Configured
                && !string.IsNullOrEmpty(r.Path) && string.Equals(Normalize(r.Path), current, cmp)).OrderByDescending(r => r.LastScanUtc).ToList();
            if (former.Count == 0) return false;

            fs ??= DiskFileOps.Instance;
            var items = store.Items;
            var taken = new HashSet<string>(items.Where(i => i.RootId == MainRootId).Select(i => i.Rel), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var ops = new List<JournalOp>();
            foreach (var root in former) {
                foreach (var item in items.Where(i => i.RootId == root.Id)) {
                    if (!taken.Add(item.Rel)) {
                        ops.Add(JournalOp.Remove(item.Id));
                        continue;
                    }
                    string file = Path.Combine(current, item.Rel.Replace('/', Path.DirectorySeparatorChar));
                    var peek = PeekSidecar(fs, Path.Combine(Path.GetDirectoryName(file), ".thumbs", Path.GetFileNameWithoutExtension(file) + ".metadata"), null, out _);
                    var back = item.Clone();
                    back.RootId = MainRootId;
                    // what the library had brought in is told by its name, and stays so
                    if (MediaKinds.TryClassify(Path.GetFileName(file), peek?.HasAutoClip ?? false, peek?.HasClip ?? false, RootKind.Library, MediaOrigin.Recorded, out var kind)) back.Kind = kind;
                    back.Origin = back.Kind == MediaKind.Import ? MediaOrigin.Imported : MediaOrigin.Recorded;
                    ops.Add(JournalOp.Upsert(back));
                }
                // a root is never removed from the index: without a path it holds nothing
                var empty = root.Clone();
                empty.Path = null;
                empty.State = RootState.Offline;
                ops.Add(JournalOp.ForRoot(empty));
            }
            log?.Invoke($"The recordings folder is one that was used before: {former.Count} read-only record(s) of it are the library's again");
            store.ApplyBatch(ops);
            return true;
        }

        static bool IsMediaId(string text) => text != null && text.Length == 32 && text.All(Uri.IsHexDigit);

        // the first run over a library that already exists: the root is registered and every file is indexed. Run again it
        // does nothing; interrupted (cancelled between two batches, a crash) it picks up where it was, since a file that
        // is in the index is not looked at again
        public static ReconcileResult V0ToV1(JsonJournalStore store, string rootPath, DateTime nowUtc, TimeZoneInfo local, IFileOps fs = null,
            Action<string> log = null, CancellationToken cancel = default, Action<int> onBatch = null, ScanSeams seams = null) {
            if (store.MetaValue(MigrationKey) == MigrationDone) return new ReconcileResult { AlreadyDone = true };
            var result = Reconcile(store, MainRootId, RootKind.Library, rootPath, nowUtc, local, fs, log, cancel, onBatch, seams);
            if (!result.RootOffline) store.Apply(JournalOp.Meta(MigrationKey, MigrationDone));
            return result;
        }

        public static ReconcileResult Reconcile(JsonJournalStore store, string rootId, RootKind rootKind, string rootPath, DateTime nowUtc, TimeZoneInfo local,
            IFileOps fs = null, Action<string> log = null, CancellationToken cancel = default, Action<int> onBatch = null, ScanSeams seams = null) {
            fs ??= DiskFileOps.Instance;
            var result = new ReconcileResult();
            var root = store.FindRoot(rootId) ?? new LibraryRoot { Id = rootId, Kind = rootKind };

            if (!LibraryScanner.TryScan(rootPath, out var scan, log, seams)) {
                // the folder is not there (a drive that is not connected): nothing in it is gone, so nothing is marked
                result.RootOffline = true;
                if (root.State != RootState.Offline) {
                    root = root.Clone();
                    root.State = RootState.Offline;
                    root.Path ??= System.IO.Path.GetFullPath(rootPath);
                    store.Apply(JournalOp.ForRoot(root));
                }
                return result;
            }

            string rootFull = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string rootName = Path.GetFileName(rootFull);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var known = new Dictionary<string, MediaRecord>(comparer);
            foreach (var item in store.Items.Where(i => i.RootId == rootId)) known[item.Rel] = item;
            var seen = new HashSet<string>(comparer);
            var pending = new List<JournalOp>();
            int done = 0;

            void Flush() {
                if (pending.Count == 0) return;
                store.ApplyBatch(pending);
                done += pending.Count;
                pending.Clear();
                onBatch?.Invoke(done);
                // an interruption is taken between batches: what was written is in the journal
                cancel.ThrowIfCancellationRequested();
            }

            foreach (var entry in scan.Entries) {
                seen.Add(entry.Rel);
                if (known.TryGetValue(entry.Rel, out var existing)) {
                    bool same = existing.SizeBytes == entry.Size && existing.MtimeUtc == entry.MtimeUtc;
                    if (same && existing.State == ItemState.Ok) {
                        result.Unchanged++;
                        continue;
                    }
                    var updated = existing.Clone();
                    if (updated.State == ItemState.Missing || updated.State == ItemState.Offline) {
                        updated.State = ItemState.Ok;
                        updated.StateSinceUtc = nowUtc;
                        result.Restored++;
                    }
                    if (!same) {
                        updated.SizeBytes = entry.Size;
                        updated.MtimeUtc = entry.MtimeUtc;
                        // the file changed under the same name: what was read from it is read again
                        updated.Probe = ProbeState.Pending;
                        updated.DurationSec = null;
                        updated.Fps = null;
                        result.Updated++;
                    }
                    pending.Add(JournalOp.Upsert(updated));
                }
                else {
                    pending.Add(JournalOp.Upsert(NewRecord(entry, rootId, rootKind, rootFull, rootName, nowUtc, local, fs, log, result)));
                    result.Added++;
                }
                if (pending.Count >= BatchSize) Flush();
            }

            foreach (var item in known.Values) {
                if (seen.Contains(item.Rel) || item.State == ItemState.Missing) continue;
                // not seen where the scan could not see: that is not the same as gone
                if (!scan.CoversPath(item.Rel)) {
                    result.Uncertain++;
                    continue;
                }
                var gone = item.Clone();
                gone.State = ItemState.Missing;
                gone.StateSinceUtc = nowUtc;
                pending.Add(JournalOp.Upsert(gone));
                result.MarkedMissing++;
                if (pending.Count >= BatchSize) Flush();
            }

            // clips find their sessions now that all of them are in
            Flush();
            foreach (var linked in ParentLinker.Resolve(store.Items.Where(i => i.RootId == rootId).ToList())) pending.Add(JournalOp.Upsert(linked));

            root = root.Clone();
            root.State = RootState.Online;
            root.Path = rootFull;
            if (scan.Complete) root.LastScanUtc = nowUtc;
            pending.Add(JournalOp.ForRoot(root));
            Flush();
            return result;
        }

        static MediaRecord NewRecord(ScanEntry entry, string rootId, RootKind rootKind, string rootFull, string rootName, DateTime nowUtc, TimeZoneInfo local,
            IFileOps fs, Action<string> log, ReconcileResult result) {
            string fileName = entry.Rel.Substring(entry.Rel.LastIndexOf('/') + 1);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            int slash = entry.Rel.LastIndexOf('/');
            string directory = slash < 0 ? rootFull : Path.Combine(rootFull, entry.Rel.Substring(0, slash).Replace('/', Path.DirectorySeparatorChar));
            string sidecarPath = Path.Combine(directory, ".thumbs", stem + ".metadata");

            var peek = PeekSidecar(fs, sidecarPath, line => log?.Invoke($"Metadata of '{entry.Rel}': {line}"), out bool issue);
            if (issue) result.SidecarIssues++;
            MediaKinds.TryClassify(fileName, peek?.HasAutoClip ?? false, peek?.HasClip ?? false, rootKind, MediaOrigin.Recorded, out var kind);
            bool image = Path.GetExtension(fileName) == MediaKinds.ScreenshotExtension;

            // what the listing asks of a video: a duration and a frame rate. An image has neither
            bool probed = image || (peek?.Duration is > 0 && peek.Fps is > 0);
            return new MediaRecord {
                Id = peek?.MediaId ?? Guid.NewGuid().ToString("N"),
                RootId = rootId,
                Rel = entry.Rel,
                Kind = kind,
                CapturedAtUtc = CapturedAt.Resolve(stem, entry.CreatedUtc, entry.MtimeUtc, local),
                SizeBytes = entry.Size,
                MtimeUtc = entry.MtimeUtc,
                DurationSec = image ? null : peek?.Duration,
                Fps = image ? null : peek?.Fps,
                Origin = rootKind == RootKind.External ? MediaOrigin.Imported : MediaOrigin.Recorded,
                // what the user had said about it, when the sidecar still has a copy (the index was lost)
                Favorite = peek?.Favorite ?? false,
                Title = LibraryTitles.TryNormalize(peek?.Title, out var title) ? title : null,
                Tags = peek?.Tags ?? new List<string>(),
                ParentFile = peek?.ParentFile,
                Game = peek?.Game,
                State = ItemState.Ok,
                StateSinceUtc = nowUtc,
                AddedAtUtc = nowUtc,
                Probe = probed ? ProbeState.Done : ProbeState.Pending,
                SidecarIssue = issue ? "invalid" : null,
            };
        }
    }
}
