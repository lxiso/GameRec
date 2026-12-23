using RePlays.Library;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace RePlays.Editing {
    public enum SweepOutcome {
        // the folder and what was in it are gone
        Removed,
        // some of it went, some did not (the marker stays so that a later sweep tries again)
        Partial,
        // the marker could not be opened exclusively: a job holds it
        Alive,
        TooRecent,
        // the name has the prefix and is not a plain folder (a file)
        NotDirectory,
        // the name has the prefix and is a link or junction: never entered
        Link,
        NoMarker,
        // not ours: unreadable, too big, not JSON, an unknown version, a marker that is a link or a folder
        InvalidMarker,
        // the marker belongs to another job id than the folder name says
        IdMismatch,
        Unreadable,
        // the managed folder is not what it was when the sweep started: this and the rest of its entries are left alone
        DestinationChanged,
    }

    public sealed record SweepEntry(string Name, SweepOutcome Outcome, string Detail = null);

    public sealed class DestinationSweep {
        public string DestinationId { get; init; }
        // None when the folder passed the policy and was looked at
        public DestinationFailure Destination { get; init; }
        public string Path { get; init; }
        // set when nothing was done for a reason that is not the destination (file locking is turned off)
        public string Blocked { get; init; }
        public IReadOnlyList<SweepEntry> Entries { get; init; } = [];
        public bool Scanned => Destination == DestinationFailure.None && Blocked == null;
        public int Removed => Entries.Count(e => e.Outcome == SweepOutcome.Removed);
    }

    public sealed class SweepResult {
        public IReadOnlyList<DestinationSweep> Destinations { get; init; } = [];
        public int Removed => Destinations.Sum(d => d.Removed);
    }

    public sealed class ExportSweepOptions {
        // a folder younger than this (by the marker's own date AND the marker file's write time) is left alone
        public TimeSpan MinAge { get; init; } = TimeSpan.FromHours(6);
        public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
        public IPathInspector Inspector { get; init; } = DiskPathInspector.Instance;
        // the liveness of a job IS the exclusive marker handle; where the runtime does not enforce it, nothing is deleted
        public Func<bool> LockingEnforced { get; init; } = DefaultLockingEnforced;
        public int MaxDepth { get; init; } = 16;
        public int MaxEntries { get; init; } = 20000;
        // test seam: called with the name of each candidate before it is looked at
        public Action<string> BeforeCandidate { get; init; }

        // Windows always enforces FileShare. On Unix the runtime emulates it with flock(), unless it was turned off
        static bool DefaultLockingEnforced() {
            if (OperatingSystem.IsWindows()) return true;
            if (AppContext.TryGetSwitch("System.IO.DisableFileLocking", out bool off) && off) return false;
            string env = Environment.GetEnvironmentVariable("DOTNET_SYSTEM_IO_DISABLEFILELOCKING");
            return !(string.Equals(env, "1", StringComparison.Ordinal) || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase));
        }
    }

    // removes the working folders that export jobs left behind (crash, kill, a stranger file that stopped the Cleanup).
    // It only ever looks at the FIRST level of a managed folder that the destination policy accepts (the library "Exports"
    // and the folders the host registered; never an external root), and removes a folder only when ALL of this holds:
    //  - the name is ".gamerec-export-<id>" and it is a plain folder (not a link, junction or reparse point);
    //  - it holds a plain-file marker ".gamerec-export.json" that parses, has the known version and "jobId" equal to <id>;
    //  - the marker opens exclusively (FileShare.None): a live job keeps it open, so a failure to open means "alive" and
    //    the folder is left. Windows enforces this by sharing mode, Unix by the flock() the runtime takes for FileShare.None;
    //  - the marker is older than MinAge by its own date and by the file's write time.
    // The contents go entry by entry: a link inside is removed as a link and never followed, nothing is deleted through a
    // path that leaves the folder, there is no recursive delete. The marker goes last, only when nothing else is left
    public sealed class ExportOrphanSweeper {
        const int MaxMarkerBytes = 4096;

        readonly ExportDestinations destinations;
        readonly ExportSweepOptions options;
        readonly StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        public ExportOrphanSweeper(ExportDestinations destinations, ExportSweepOptions options = null) {
            this.destinations = destinations ?? throw new ArgumentNullException(nameof(destinations));
            this.options = options ?? new ExportSweepOptions();
        }

        // every managed folder, once each (two ids that resolve to the same folder are one)
        public SweepResult SweepAll(CancellationToken cancel = default) {
            var done = new List<DestinationSweep>();
            var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (string id in destinations.ManagedIds()) {
                if (cancel.IsCancellationRequested) break;
                var resolved = destinations.Resolve(id, null, createLibraryFolder: false);
                if (resolved.Ok && !seen.Add(resolved.Destination.Path)) continue;
                done.Add(Sweep(id, cancel));
            }
            return new SweepResult { Destinations = done };
        }

        // one managed folder (what "opening a destination" asks for). An id that is not managed is UnknownDestination
        public DestinationSweep Sweep(string destinationId, CancellationToken cancel = default) {
            var resolution = destinations.Resolve(destinationId, null, createLibraryFolder: false);
            if (!resolution.Ok) return new DestinationSweep { DestinationId = destinationId, Destination = resolution.Failure };
            var destination = resolution.Destination;
            if (!options.LockingEnforced()) {
                return new DestinationSweep {
                    DestinationId = destination.Id,
                    Path = destination.Path,
                    Blocked = "file locking is not enforced here, so a live job cannot be told from an orphan",
                };
            }

            var entries = new List<SweepEntry>();
            List<string> candidates;
            try {
                candidates = Directory.EnumerateFileSystemEntries(destination.Path)
                    .Where(p => ExportWorkspace.IsWorkspaceFolderName(Path.GetFileName(p))).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                entries.Add(new SweepEntry(destination.Path, SweepOutcome.Unreadable, e.Message));
                return Report(destination, entries);
            }

            foreach (string path in candidates) {
                if (cancel.IsCancellationRequested) break;
                string name = Path.GetFileName(path);
                options.BeforeCandidate?.Invoke(name);
                // the folder we were given may have been swapped since; nothing is touched through a changed one
                if (destination.Revalidate() != DestinationFailure.None) {
                    entries.Add(new SweepEntry(name, SweepOutcome.DestinationChanged));
                    break;
                }
                entries.Add(Consider(destination, path, name));
            }
            return Report(destination, entries);
        }

        static DestinationSweep Report(ResolvedDestination destination, List<SweepEntry> entries) =>
            new() { DestinationId = destination.Id, Path = destination.Path, Entries = entries };

        SweepEntry Consider(ResolvedDestination destination, string path, string name) {
            var kind = options.Inspector.Inspect(path);
            if (kind == PathEntryKind.Link) return new SweepEntry(name, SweepOutcome.Link);
            if (kind != PathEntryKind.Directory) return new SweepEntry(name, SweepOutcome.NotDirectory);

            string jobId = name.Substring(ExportWorkspace.FolderPrefix.Length);
            if (jobId.Length == 0 || jobId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || jobId.Contains(".."))
                return new SweepEntry(name, SweepOutcome.IdMismatch, "the name does not carry a usable id");

            string markerPath = Path.Combine(path, ExportWorkspace.MarkerName);
            var markerKind = options.Inspector.Inspect(markerPath);
            if (markerKind == PathEntryKind.Missing) return new SweepEntry(name, SweepOutcome.NoMarker);
            if (markerKind != PathEntryKind.File) return new SweepEntry(name, SweepOutcome.InvalidMarker, "the marker is not a plain file");

            FileStream marker;
            try {
                // exclusive: a live job holds the marker open the same way, so this is the "is it alive" question as well
                marker = new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (FileNotFoundException) {
                return new SweepEntry(name, SweepOutcome.NoMarker);
            }
            catch (UnauthorizedAccessException e) {
                return new SweepEntry(name, SweepOutcome.Unreadable, e.Message);
            }
            catch (IOException e) {
                return new SweepEntry(name, SweepOutcome.Alive, e.Message);
            }

            using (marker) {
                var content = ReadMarker(marker, jobId, out DateTime created, out string why);
                if (content == MarkerCheck.Invalid) return new SweepEntry(name, SweepOutcome.InvalidMarker, why);
                if (content == MarkerCheck.IdMismatch) return new SweepEntry(name, SweepOutcome.IdMismatch, why);

                DateTime now = options.UtcNow();
                DateTime written;
                try {
                    written = File.GetLastWriteTimeUtc(markerPath);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    return new SweepEntry(name, SweepOutcome.Unreadable, e.Message);
                }
                if (now - created < options.MinAge || now - written < options.MinAge) return new SweepEntry(name, SweepOutcome.TooRecent);

                // time has passed since the first look
                if (destination.Revalidate() != DestinationFailure.None) return new SweepEntry(name, SweepOutcome.DestinationChanged);
                if (options.Inspector.Inspect(path) != PathEntryKind.Directory) return new SweepEntry(name, SweepOutcome.Link);

                var errors = new List<string>();
                int budget = options.MaxEntries;
                bool emptied = DeleteContents(path, 0, true, errors, ref budget);
                if (!emptied) return new SweepEntry(name, SweepOutcome.Partial, string.Join("; ", errors.Take(5)));
                // the marker goes last, and only when it is all that is left
                if (!OnlyMarkerLeft(path)) return new SweepEntry(name, SweepOutcome.Partial, "something appeared in the folder");
                // closing the marker first is what lets it be deleted on Windows; the lock is gone from then on, and nothing
                // else can use the folder: a job would need a new id, never an existing folder
                marker.Dispose();
                try {
                    ClearReadOnly(markerPath);
                    File.Delete(markerPath);
                    Directory.Delete(path, recursive: false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    return new SweepEntry(name, SweepOutcome.Partial, e.Message);
                }
                return new SweepEntry(name, SweepOutcome.Removed);
            }
        }

        enum MarkerCheck { Valid, Invalid, IdMismatch }

        static MarkerCheck ReadMarker(FileStream marker, string jobId, out DateTime markerCreated, out string why) {
            why = null;
            markerCreated = default;
            byte[] buffer = new byte[MaxMarkerBytes + 1];
            int total = 0;
            try {
                int read;
                while (total < buffer.Length && (read = marker.Read(buffer, total, buffer.Length - total)) > 0) total += read;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                why = "unreadable: " + e.Message;
                return MarkerCheck.Invalid;
            }
            if (total == 0) { why = "empty"; return MarkerCheck.Invalid; }
            if (total > MaxMarkerBytes) { why = "too big"; return MarkerCheck.Invalid; }
            try {
                using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, total));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) { why = "not an object"; return MarkerCheck.Invalid; }
                if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                    || !version.TryGetInt32(out int v) || v != ExportWorkspace.MarkerVersion) {
                    why = "unknown version";
                    return MarkerCheck.Invalid;
                }
                if (!root.TryGetProperty("jobId", out var id) || id.ValueKind != JsonValueKind.String) { why = "no job id"; return MarkerCheck.Invalid; }
                if (!root.TryGetProperty("createdUtc", out var date) || date.ValueKind != JsonValueKind.String
                    || !DateTime.TryParse(date.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                    || parsed.Kind != DateTimeKind.Utc) {
                    why = "no valid date";
                    return MarkerCheck.Invalid;
                }
                if (!string.Equals(id.GetString(), jobId, StringComparison.Ordinal)) {
                    why = "the marker is of another job";
                    return MarkerCheck.IdMismatch;
                }
                markerCreated = parsed;
                return MarkerCheck.Valid;
            }
            catch (JsonException) {
                why = "not JSON";
                return MarkerCheck.Invalid;
            }
        }

        static bool OnlyMarkerLeft(string directory) {
            try {
                return Directory.EnumerateFileSystemEntries(directory).All(e => string.Equals(Path.GetFileName(e), ExportWorkspace.MarkerName, StringComparison.Ordinal));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return false;
            }
        }

        // everything in the folder but (at the top) the marker. One entry at a time: a link is removed as a link, a plain
        // folder is emptied and then removed non recursively. Returns false when something is left
        bool DeleteContents(string directory, int depth, bool top, List<string> errors, ref int budget) {
            if (depth > options.MaxDepth) {
                errors.Add("nested too deep");
                return false;
            }
            List<string> entries;
            try {
                entries = Directory.EnumerateFileSystemEntries(directory).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                errors.Add(e.Message);
                return false;
            }

            bool all = true;
            foreach (string entry in entries) {
                string name = Path.GetFileName(entry);
                if (top && string.Equals(name, ExportWorkspace.MarkerName, StringComparison.Ordinal)) continue;
                if (--budget < 0) {
                    errors.Add("too many entries");
                    return false;
                }
                // a path that is not directly under the folder being emptied is never touched
                if (!string.Equals(Path.GetDirectoryName(entry), directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), cmp)) {
                    errors.Add("an entry outside its folder: " + name);
                    all = false;
                    continue;
                }
                try {
                    switch (options.Inspector.Inspect(entry)) {
                        case PathEntryKind.Missing:
                            break;
                        case PathEntryKind.Link:
                            RemoveLink(entry);
                            break;
                        case PathEntryKind.Directory:
                            if (DeleteContents(entry, depth + 1, false, errors, ref budget)) {
                                ClearReadOnly(entry);
                                Directory.Delete(entry, recursive: false);
                            }
                            else {
                                all = false;
                            }
                            break;
                        default:
                            ClearReadOnly(entry);
                            File.Delete(entry);
                            break;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    errors.Add($"{name}: {e.Message}");
                    all = false;
                }
            }
            return all;
        }

        // the link itself goes, never what it points to. On Windows a directory link (symlink or junction) is a directory
        // entry removed with the non recursive Directory.Delete; on Unix every symlink is unlinked as a file
        static void RemoveLink(string path) {
            if (OperatingSystem.IsWindows()) {
                bool isDirectory;
                try {
                    isDirectory = (File.GetAttributes(path) & FileAttributes.Directory) != 0;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    isDirectory = true;
                }
                if (isDirectory) Directory.Delete(path, recursive: false);
                else File.Delete(path);
                return;
            }
            File.Delete(path);
        }

        // a read-only plain file or folder of the workspace would refuse to be deleted on Windows. Never called on a link
        static void ClearReadOnly(string path) {
            try {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                // the delete that follows reports it
            }
        }
    }
}
