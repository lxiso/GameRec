using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RePlays.Library {
    public enum ItemState { Ok, Offline, Missing, Unreadable, Incoming }
    public enum ProbeState { Pending, Done, Failed }
    public enum RootState { Online, Offline }

    public sealed class LibraryRoot {
        public string Id { get; set; }
        public RootKind Kind { get; set; }
        public RootState State { get; set; } = RootState.Online;
        public DateTime? LastScanUtc { get; set; }
        // the folder this root is, as it was when it was last looked at
        public string Path { get; set; }

        // what the user said about a folder watched for new videos (E3.6). A root that nobody asked to watch (the folder of a
        // file imported by reference, the old recordings folder) keeps Watch false: it is only looked at to say whether
        // what it holds is still there. A snapshot from before reads with these defaults
        public string Label { get; set; }
        public bool Watch { get; set; }
        // the user asked for this folder in the settings (watched, or kept with watching off). What tells a folder kept on
        // purpose, which promises that nothing new is brought from it, from the one a reference import made on its own
        public bool Configured { get; set; }
        // watching can be paused without forgetting the folder
        public bool Enabled { get; set; } = true;
        public bool Recursive { get; set; } = true;
        // parentFolder | fixed | unassigned
        public string GameFrom { get; set; } = "parentFolder";
        public string FixedGame { get; set; }
        public int StableSeconds { get; set; } = 5;

        public LibraryRoot Clone() => (LibraryRoot)MemberwiseClone();
    }

    public static class Availability {
        // what an item is, seen from the interface: an item whose root is offline is offline whatever the item itself says
        // (the item is not rewritten when the volume goes: one line for the root instead of one for each item), and
        // it is not available for anything that acts on the file, the cleanup included
        public static ItemState Effective(MediaRecord item, IEnumerable<LibraryRoot> roots) {
            return EffectiveIn(item, roots.FirstOrDefault(r => r.Id == item.RootId));
        }

        // the same answer when the root of the item is already known (null: the library has no such root), for the callers that
        // look at many items and index the roots once instead of searching them for each item
        public static ItemState EffectiveIn(MediaRecord item, LibraryRoot root) {
            if (root != null && root.State == RootState.Offline) return ItemState.Offline;
            if (item.State != ItemState.Ok) return item.State;
            return root == null ? ItemState.Offline : ItemState.Ok;
        }
    }

    // what the library knows about one file. Identified by Id, never by path: Rel is where it is now
    public sealed class MediaRecord {
        public string Id { get; set; }
        public string RootId { get; set; }
        public string Rel { get; set; }
        public MediaKind Kind { get; set; }
        public MediaKind? KindOverride { get; set; }
        // null: the name of the folder it is in
        public string Game { get; set; }
        public string Title { get; set; }
        public List<string> Tags { get; set; } = new();
        public bool Favorite { get; set; }
        public DateTime CapturedAtUtc { get; set; }
        public long SizeBytes { get; set; }
        public DateTime MtimeUtc { get; set; }
        public string Fp { get; set; }
        public double? DurationSec { get; set; }
        public double? Fps { get; set; }
        public MediaOrigin Origin { get; set; } = MediaOrigin.Recorded;
        public string ImportMode { get; set; }
        public ItemState State { get; set; } = ItemState.Ok;
        public DateTime StateSinceUtc { get; set; }
        public string ParentId { get; set; }
        // the file name of the session this clip came from, as the producer of the clip wrote it in the clip's sidecar
        public string ParentFile { get; set; }
        // ParentId was worked out from the time, not written by the producer: it is a guess, and never used to decide on a deletion
        public bool ParentInferred { get; set; }
        public DateTime AddedAtUtc { get; set; }
        public ProbeState Probe { get; set; } = ProbeState.Pending;
        // set when the sidecar next to the file could not be read: it is left as it is and said here
        public string SidecarIssue { get; set; }

        public MediaRecord Clone() {
            var copy = (MediaRecord)MemberwiseClone();
            copy.Tags = new List<string>(Tags ?? new List<string>());
            return copy;
        }
    }

    // Restoring: the intent to bring it back is written before anything moves, so that a crash or a failed write can be told apart
    public enum TrashState { Pending, InTrash, Restored, Purged, Lost, Aborted, Restoring }
    public enum TrashReason { User, Retention, Pressure }

    // a media taken out of the library and kept in the trash of its root, until it is restored or purged. It keeps what the
    // library knew of it (the snapshot), so that restoring it gives back the same identity and what the user had said
    public sealed class TrashEntry {
        public string TrashId { get; set; }
        public string MediaId { get; set; }
        public string RootId { get; set; }
        public string OriginalRel { get; set; }
        public string OriginalGame { get; set; }
        public DateTime TrashedUtc { get; set; }
        public TrashReason Reason { get; set; }
        public long SizeBytes { get; set; }
        // where the video is, relative to the root: .trash/<trashId>/<file>
        public string TrashRel { get; set; }
        // the files next to it, relative to the root, and where each of them was
        public List<TrashedFile> Sidecars { get; set; } = new();
        public MediaRecord Snapshot { get; set; }
        // where it is being brought back to, written with the intent (state Restoring)
        public string RestoreRel { get; set; }
        public TrashState State { get; set; }
        public DateTime StateSinceUtc { get; set; }

        public TrashEntry Clone() {
            var copy = (TrashEntry)MemberwiseClone();
            copy.Sidecars = (Sidecars ?? new List<TrashedFile>()).Select(s => new TrashedFile { Rel = s.Rel, OriginalRel = s.OriginalRel }).ToList();
            copy.Snapshot = Snapshot?.Clone();
            return copy;
        }
    }

    public sealed class TrashedFile {
        public string Rel { get; set; }
        public string OriginalRel { get; set; }
    }

    public enum LedgerState { Imported, Ignored }

    // what the import has done with a path on the user's disk: brought in, or taken out of the library again by the user. A path
    // that is in the ledger is not offered a second time as something new. Keyed by the normalized full path of the source
    public sealed class LedgerEntry {
        public string PathKey { get; set; }
        public long Size { get; set; }
        public DateTime MtimeUtc { get; set; }
        public string Fp { get; set; }
        public string MediaId { get; set; }
        public LedgerState State { get; set; }
        public DateTime SinceUtc { get; set; }

        public LedgerEntry Clone() => (LedgerEntry)MemberwiseClone();
    }

    public sealed class LibraryState {
        public const int CurrentSchemaVersion = 1;
        public int SchemaVersion { get; set; } = CurrentSchemaVersion;
        // the number of the last operation in this snapshot: the journal operations at or below it are already in it
        public long Revision { get; set; }
        public List<LibraryRoot> Roots { get; set; } = new();
        public List<MediaRecord> Items { get; set; } = new();
        public List<LibraryAlbum> Albums { get; set; } = new();
        public List<TrashEntry> Trash { get; set; } = new();
        // absent in a snapshot made before the import existed: it reads as empty
        public List<LedgerEntry> Ledger { get; set; } = new();
        public Dictionary<string, string> Meta { get; set; } = new();
    }

    public sealed class JournalOp {
        public const string UpsertItem = "upsertItem";
        public const string RemoveItem = "removeItem";
        public const string UpsertRoot = "upsertRoot";
        public const string SetMeta = "setMeta";
        public const string UpsertTrash = "upsertTrash";
        public const string UpsertAlbum = "upsertAlbum";
        public const string RemoveAlbum = "removeAlbum";
        public const string LedgerPut = "ledgerPut";

        public long Seq { get; set; }
        public string Op { get; set; }
        public MediaRecord Item { get; set; }
        public LibraryRoot Root { get; set; }
        public LibraryAlbum Album { get; set; }
        public TrashEntry Trash { get; set; }
        public LedgerEntry Ledger { get; set; }
        public string Id { get; set; }
        public string Key { get; set; }
        public string Value { get; set; }

        public static JournalOp Upsert(MediaRecord item) => new() { Op = UpsertItem, Item = item };
        public static JournalOp Remove(string id) => new() { Op = RemoveItem, Id = id };
        public static JournalOp ForRoot(LibraryRoot root) => new() { Op = UpsertRoot, Root = root };
        public static JournalOp ForTrash(TrashEntry entry) => new() { Op = UpsertTrash, Trash = entry };
        public static JournalOp ForLedger(LedgerEntry entry) => new() { Op = LedgerPut, Ledger = entry };
        public static JournalOp ForAlbum(LibraryAlbum album) => new() { Op = UpsertAlbum, Album = album };
        public static JournalOp RemoveAlbumOp(string id) => new() { Op = RemoveAlbum, Id = id };
        public static JournalOp Meta(string key, string value) => new() { Op = SetMeta, Key = key, Value = value };
    }

    public static class LibraryJson {
        public static readonly JsonSerializerOptions Options = Make();

        static JsonSerializerOptions Make() {
            var options = new JsonSerializerOptions {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                WriteIndented = false,
            };
            options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
            return options;
        }
    }
}
