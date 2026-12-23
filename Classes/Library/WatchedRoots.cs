using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RePlays.Library {
    public enum RootRejection {
        None,
        Empty,
        NotAbsolute,
        InvalidName,
        NotFound,
        NotADirectory,
        // the folder, or a folder on the way to it, is a link (or any reparse point)
        Link,
        // the root of a volume: everything on the drive
        TooBroad,
        // the folder is the recordings folder, holds it, or is inside it
        OverlapsRecordings,
        // the folder is, holds or is inside another folder that is watched
        OverlapsRoot,
        // it is the folder of the application's own files
        OverlapsReserved,
        BadId,
        BadSettings,
        // the id is one that exists with another folder: its items are relative to the old one
        PathChanged,
        // the recordings folder or a root that cannot be watched
        NotWatchable,
        Unreadable,
    }

    public sealed class RootValidation {
        public RootRejection Rejection { get; set; }
        public string Detail { get; set; }
        // the folder as the library will keep it: full, without a trailing separator
        public string CanonicalPath { get; set; }
        // the root that is in the way
        public string ConflictRootId { get; set; }
        public string RootId { get; set; }
        // the folder was already a root that only reads (the folder of files imported by reference): it is the same root now, with
        // its items, and starts to be watched
        public bool Promoted { get; set; }
        // the folder is not there now, and it is one that was registered before: it is kept (a drive that was pulled)
        public bool Offline { get; set; }
        // watched roots whose scan would reach this folder (kept with watching off): with suspendConflicting they were set to not
        // watched, so what the user turned off explicitly wins over what would import from it
        public List<string> Suspended { get; set; }
        public bool Ok => Rejection == RootRejection.None;
    }

    public sealed class RootRegistryServices {
        public IPathInspector Inspector { get; set; } = DiskPathInspector.Instance;
        // the recordings folder, which no watched folder may overlap
        public Func<string> LibraryFolder { get; set; }
        // other folders that belong to the application (its settings, the trash): not to be watched either
        public Func<IEnumerable<string>> ReservedFolders { get; set; } = () => [];
        public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
    }

    // which folders are watched, and what is said about each. Only what the library keeps in its own store: no file is
    // touched, and a folder that stops being watched is not forgotten, it goes on as a root that only reads
    public sealed class RootRegistry {
        public const int MinStableSeconds = 1;
        public const int MaxStableSeconds = 3600;
        public const int MaxLabelLength = 100;
        static readonly Regex IdPattern = new("\\A[A-Za-z0-9_-]{1,64}\\z", RegexOptions.CultureInvariant);
        static readonly string[] GameFromValues = ["parentFolder", "fixed", "unassigned"];

        readonly JsonJournalStore store;
        readonly RootRegistryServices s;
        readonly object gate = new();

        public RootRegistry(JsonJournalStore store, RootRegistryServices services) {
            this.store = store;
            s = services;
        }

        // what registering this would do, without doing it
        public RootValidation Validate(LibraryRootSetting setting, bool keepKnownOffline = false) {
            lock (gate) return Check(setting, keepKnownOffline);
        }

        // validates, then keeps it in the store (one operation). With keepKnownOffline, a root that is already registered
        // with this id and this folder is accepted when the folder is not there (a drive that is pulled, a share that is down):
        // its settings can still be changed, and it is the scan that says it is offline
        // With suspendConflicting (the settings being applied, where watch=false was asked for explicitly) a watched root whose scan
        // would reach this kept folder is not the one that wins: it is set to not watched (kept, nothing removed, no file touched)
        // and listed in Suspended; the same folder asked to be watched is then refused on its own turn, with the reason
        public RootValidation Register(LibraryRootSetting setting, bool keepKnownOffline = false, bool suspendConflicting = false) {
            lock (gate) {
                var result = Check(setting, keepKnownOffline, suspendConflicting ? new List<string>() : null);
                if (!result.Ok) return result;
                try {
                    foreach (string id in result.Suspended ?? []) {
                        var watched = store.FindRoot(id);
                        if (watched == null) continue;
                        watched.Watch = false;
                        watched.Configured = true;
                        store.Apply(JournalOp.ForRoot(watched));
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    return new RootValidation { Rejection = RootRejection.Unreadable, Detail = "the index could not be written: " + e.Message, CanonicalPath = result.CanonicalPath, RootId = result.RootId };
                }
                var existing = store.FindRoot(result.RootId);
                var root = existing ?? new LibraryRoot { Id = result.RootId, Kind = RootKind.External, State = RootState.Online };
                root.Kind = RootKind.External;
                root.Path = result.CanonicalPath;
                // what the setting says, nothing more: a folder that is not asked to be watched is only looked at (is it there?),
                // never walked for new videos and never imported from
                root.Watch = setting.watch;
                root.Configured = true;
                root.Enabled = setting.enabled;
                root.Recursive = setting.recursive;
                root.GameFrom = setting.gameFrom ?? "parentFolder";
                root.FixedGame = root.GameFrom == "fixed" ? GameNames.Sanitize(setting.fixedGame) : null;
                root.StableSeconds = setting.stableSeconds;
                root.Label = string.IsNullOrWhiteSpace(setting.label) ? null : setting.label.Trim();
                try {
                    store.Apply(JournalOp.ForRoot(root));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    return new RootValidation { Rejection = RootRejection.Unreadable, Detail = "the index could not be written: " + e.Message, CanonicalPath = result.CanonicalPath, RootId = result.RootId };
                }
                return result;
            }
        }

        // the id a setting stands for: the one it carries, or else the root already kept for that folder, or the one a new
        // root of that folder would get. Null when the setting has no usable full path
        public string IdFor(LibraryRootSetting setting) {
            if (setting == null) return null;
            if (!string.IsNullOrEmpty(setting.id)) return setting.id;
            if (string.IsNullOrWhiteSpace(setting.path) || setting.path.Contains('\0') || !Path.IsPathFullyQualified(setting.path)) return null;
            string canonical;
            try {
                canonical = Path.GetFullPath(setting.path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
                return null;
            }
            // "/" with its separator cut off: the check that follows refuses it for being too broad
            if (canonical.Length == 0) return null;
            var same = store.Roots.FirstOrDefault(r => r.Kind == RootKind.External && !string.IsNullOrEmpty(r.Path) && ImportPaths.SameFolder(r.Path, canonical));
            return same?.Id ?? NewId(canonical);
        }

        // stops watching. What the root holds stays in the library and is still looked at to say whether it is there
        public bool Unwatch(string rootId) {
            lock (gate) {
                var root = store.FindRoot(rootId);
                if (root == null || root.Kind != RootKind.External || (!root.Watch && !root.Configured)) return false;
                root.Watch = false;
                // out of the settings: it is a folder that only reads, like the one a reference import makes
                root.Configured = false;
                store.Apply(JournalOp.ForRoot(root));
                return true;
            }
        }

        RootValidation Check(LibraryRootSetting setting, bool keepKnownOffline, List<string> suspend = null) {
            if (setting == null) return Fail(RootRejection.Empty, "no folder");
            string raw = setting.path;
            if (string.IsNullOrWhiteSpace(raw)) return Fail(RootRejection.Empty, "no folder");
            if (raw.Contains('\0')) return Fail(RootRejection.InvalidName, "null character");
            bool windows = OperatingSystem.IsWindows();
            if (!Path.IsPathFullyQualified(raw)) return Fail(RootRejection.NotAbsolute, "the path is not a full path");
            if (windows && (raw.StartsWith(@"\\.\", StringComparison.Ordinal) || raw.StartsWith(@"\\?\", StringComparison.Ordinal) || raw.StartsWith("//./", StringComparison.Ordinal) || raw.StartsWith("//?/", StringComparison.Ordinal)))
                return Fail(RootRejection.InvalidName, "device path");
            string volume = Path.GetPathRoot(raw) ?? "";
            string rest = raw.Substring(volume.Length);
            foreach (string part in rest.Split(windows ? ['/', '\\'] : ['/'], StringSplitOptions.RemoveEmptyEntries)) {
                var bad = MediaPathGuard.ValidateComponent(part, windows, out string detail);
                if (bad != PathRejection.None) return Fail(RootRejection.InvalidName, detail);
            }
            string canonical;
            try {
                canonical = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
                return Fail(RootRejection.InvalidName, e.Message);
            }
            // the root of a drive ("D:\" or "/"), or of a share, is everything on it
            string pathRoot = (Path.GetPathRoot(canonical) ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (canonical.Length == 0 || string.Equals(canonical, pathRoot, ImportPaths.Comparison))
                return Fail(RootRejection.TooBroad, "the root of a drive is too much to watch", canonical);

            var settingsProblem = CheckSettings(setting);
            if (settingsProblem != null) return Fail(RootRejection.BadSettings, settingsProblem, canonical);

            // on the way: no link in any folder, and the folder itself is one that exists
            string canonicalVolume = Path.GetPathRoot(canonical) ?? "";
            string current = canonicalVolume;
            bool offline = false;
            foreach (string part in canonical.Substring(canonicalVolume.Length).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)) {
                current = Path.Combine(current, part);
                PathEntryKind kind;
                try {
                    kind = s.Inspector.Inspect(current);
                }
                catch (Exception e) {
                    if (IsKnownRoot(setting, canonical, keepKnownOffline)) {
                        offline = true;
                        break;
                    }
                    return Fail(RootRejection.Unreadable, $"could not look at '{current}': {e.Message}", canonical);
                }
                bool last = string.Equals(current, canonical, ImportPaths.Comparison);
                if (kind == PathEntryKind.Link) return Fail(RootRejection.Link, $"'{current}' is a link", canonical);
                if (kind == PathEntryKind.Missing) {
                    if (IsKnownRoot(setting, canonical, keepKnownOffline)) {
                        offline = true;
                        break;
                    }
                    return Fail(RootRejection.NotFound, "there is no such folder", canonical);
                }
                if (last && kind != PathEntryKind.Directory) return Fail(RootRejection.NotADirectory, "not a folder", canonical);
            }

            // the recordings folder, as the settings say it is and as the library last saw it
            foreach (string library in LibraryFolders()) {
                if (Overlaps(canonical, library)) return Fail(RootRejection.OverlapsRecordings, $"it overlaps the recordings folder ('{library}')", canonical);
            }
            foreach (string reserved in s.ReservedFolders?.Invoke() ?? []) {
                if (!string.IsNullOrWhiteSpace(reserved) && Overlaps(canonical, reserved)) return Fail(RootRejection.OverlapsReserved, "it overlaps a folder of the application", canonical);
            }

            string id = setting.id;
            if (!string.IsNullOrEmpty(id) && !IdPattern.IsMatch(id)) return Fail(RootRejection.BadId, "the id is not valid", canonical);
            var roots = store.Roots;
            LibraryRoot target = string.IsNullOrEmpty(id) ? null : roots.FirstOrDefault(r => r.Id == id);
            if (target != null && target.Kind != RootKind.External) return Fail(RootRejection.NotWatchable, "that is the recordings folder", canonical);

            // overlap among what the user watches: the same file would have two owners. A folder that only reads (the folder of
            // something imported by reference) is not in the way, its files are known by their paths (the ledger).
            // A folder kept on purpose with watching off promises that nothing new comes from it, so no scan of a watched folder
            // may reach its files, whichever of the two is registered first
            LibraryRoot samePath = null;
            foreach (var other in roots.Where(r => r.Kind == RootKind.External && !string.IsNullOrEmpty(r.Path))) {
                if (target != null && other.Id == target.Id) continue;
                bool same = ImportPaths.SameFolder(other.Path, canonical);
                if (other.Watch && setting.watch) {
                    if (same || Overlaps(canonical, other.Path)) return new RootValidation { Rejection = RootRejection.OverlapsRoot, Detail = $"it overlaps the watched folder '{other.Path}'", CanonicalPath = canonical, ConflictRootId = other.Id };
                }
                else if (same && target == null) samePath = other;
                else if (setting.watch && other.Configured && !other.Watch && ScanReaches(canonical, setting.recursive, other.Path, other.Recursive))
                    return new RootValidation { Rejection = RootRejection.OverlapsRoot, Detail = $"it would bring in files from the folder '{other.Path}', which is kept with watching off", CanonicalPath = canonical, ConflictRootId = other.Id };
                else if (!setting.watch && other.Watch && ScanReaches(other.Path, other.Recursive, canonical, setting.recursive)) {
                    if (suspend != null) suspend.Add(other.Id);
                    else return new RootValidation { Rejection = RootRejection.OverlapsRoot, Detail = $"the watched folder '{other.Path}' would bring in files from it", CanonicalPath = canonical, ConflictRootId = other.Id };
                }
            }

            if (target != null) {
                if (!string.IsNullOrEmpty(target.Path) && !ImportPaths.SameFolder(target.Path, canonical))
                    return Fail(RootRejection.PathChanged, "a folder that is watched cannot be pointed somewhere else: stop watching it and add the new one", canonical);
                return new RootValidation { CanonicalPath = canonical, RootId = target.Id, Promoted = setting.watch && !target.Watch, Offline = offline, Suspended = suspend };
            }
            if (samePath != null) return new RootValidation { CanonicalPath = canonical, RootId = samePath.Id, Promoted = setting.watch, Suspended = suspend };
            return new RootValidation { CanonicalPath = canonical, RootId = NewId(canonical), Suspended = suspend };
        }

        static string CheckSettings(LibraryRootSetting setting) {
            string from = setting.gameFrom ?? "parentFolder";
            if (!GameFromValues.Contains(from)) return "gameFrom is not one of " + string.Join(", ", GameFromValues);
            if (from == "fixed" && GameNames.Sanitize(setting.fixedGame) == null) return "a fixed game needs a name that can be a folder name";
            if (setting.stableSeconds < MinStableSeconds || setting.stableSeconds > MaxStableSeconds) return $"stableSeconds is between {MinStableSeconds} and {MaxStableSeconds}";
            if (setting.label != null && setting.label.Length > MaxLabelLength) return "the label is too long";
            return null;
        }

        // the same id, the same folder as what is registered: a folder that cannot be seen now is not a reason to forget it
        bool IsKnownRoot(LibraryRootSetting setting, string canonical, bool keepKnownOffline) {
            if (!keepKnownOffline || string.IsNullOrEmpty(setting.id)) return false;
            var known = store.FindRoot(setting.id);
            return known != null && known.Kind == RootKind.External && !string.IsNullOrEmpty(known.Path) && ImportPaths.SameFolder(known.Path, canonical);
        }

        List<string> LibraryFolders() {
            var folders = new List<string>();
            string current = null;
            try {
                current = s.LibraryFolder?.Invoke();
            }
            catch (Exception) {
                // a settings read that fails: what the library last saw is still checked
            }
            if (!string.IsNullOrWhiteSpace(current)) folders.Add(current);
            var main = store.FindRoot(LibraryIndexer.MainRootId);
            if (main != null && !string.IsNullOrWhiteSpace(main.Path)) folders.Add(main.Path);
            return folders;
        }

        // would the scan of a watched folder reach files that the other folder keeps without importing? A scan that is not
        // recursive stays in its own folder; a kept folder that is not recursive speaks only for its own files
        static bool ScanReaches(string watched, bool watchedRecursive, string kept, bool keptRecursive) {
            if (ImportPaths.SameFolder(watched, kept)) return true;
            if (ImportPaths.IsUnder(kept, watched)) return watchedRecursive;
            if (ImportPaths.IsUnder(watched, kept)) return keptRecursive;
            return false;
        }

        // equal, one holds the other
        public static bool Overlaps(string a, string b) =>
            ImportPaths.SameFolder(a, b) || ImportPaths.IsUnder(a, b) || ImportPaths.IsUnder(b, a);

        public static string NewId(string canonicalPath) =>
            "ext_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(ImportPaths.Key(canonicalPath))))[..8].ToLowerInvariant();

        static RootValidation Fail(RootRejection why, string detail, string canonical = null) => new() { Rejection = why, Detail = detail, CanonicalPath = canonical };
    }
}
