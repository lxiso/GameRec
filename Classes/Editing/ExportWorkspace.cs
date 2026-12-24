using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;

namespace RePlays.Editing {
    public enum WorkspaceFailure {
        None,
        // 8 ids in a row found the name taken: nothing was touched
        WorkspaceUnavailable,
        DestinationNotWritable,
        // from the revalidation of the destination
        DestinationChanged,
        DestinationInvalid,
    }

    public enum PublishFailure {
        None,
        InvalidName,
        // the temporary is not one the workspace knows, or it is gone
        TemporaryMissing,
        DestinationChanged,
        // 99 names taken
        NameExhausted,
        PublishFailed,
        PublishNotSupported,
        Cancelled,
    }

    public readonly record struct PublishResult(PublishFailure Failure, string FinalPath = null, string Detail = null) {
        public bool Ok => Failure == PublishFailure.None;
    }

    public readonly record struct CleanupResult(bool Leftover, IReadOnlyList<string> Errors) {
        public bool Clean => !Leftover && Errors.Count == 0;
    }

    public interface IIdSource {
        // a job id: it becomes part of a folder name
        string Next();
    }

    public sealed class RandomIdSource : IIdSource {
        public static readonly RandomIdSource Instance = new();
        public string Next() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    }

    public sealed class WorkspaceAcquisition {
        public WorkspaceFailure Failure { get; init; }
        public ExportWorkspace Workspace { get; init; }
        public DestinationFailure DestinationFailure { get; init; }
        // what a failed attempt could not take away (marker or folder this call made), so that nothing is left silently
        public IReadOnlyList<string> Leftovers { get; init; } = [];
        public bool Ok => Failure == WorkspaceFailure.None;
    }

    public enum FaultPoint { Enumerate, WriteMarker }

    public sealed class ExportWorkspaceOptions {
        public IIdSource Ids { get; init; } = RandomIdSource.Instance;
        public INoReplaceMover Mover { get; init; } = NoReplaceMover.Default;
        public IPathInspector Inspector { get; init; } = DiskPathInspector.Instance;
        // what waits before the same candidate is tried again after a sharing violation (attempt starts at 1)
        public Action<int> Wait { get; init; } = attempt => Thread.Sleep(50 * attempt);
        public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
        public int MaxAcquireAttempts { get; init; } = 8;
        public int MaxNameCandidates { get; init; } = 99;
        public int MaxSharingRetries { get; init; } = 5;
        // test seam: called after the marker exists; may throw to simulate an I/O failure at that point
        public Action<FaultPoint, string> Fault { get; init; }
    }

    // the exclusive working folder of one export job, INSIDE the confirmed destination folder (never beside the media, so
    // it is on the volume of the final file and the publish is an atomic rename). Owned by a marker created with CreateNew
    // and kept open for the whole job. It deletes only what it registered, and publishes without replacing anything
    public sealed class ExportWorkspace : IDisposable {
        // the former name of the app, kept so that what an interrupted export left on the disk is still found and removed
        public const string FolderPrefix = ".gamerec-export-";
        public const string MarkerName = ".gamerec-export.json";
        public const int MarkerVersion = 1;

        public string JobId { get; }
        public string Directory { get; }
        public string MarkerPath { get; }
        public ResolvedDestination Destination { get; }

        readonly ExportWorkspaceOptions options;
        readonly object gate = new();
        readonly List<string> registered = [];
        FileStream marker;
        bool cleaned;

        ExportWorkspace(string jobId, string directory, FileStream marker, ResolvedDestination destination, ExportWorkspaceOptions options) {
            JobId = jobId;
            Directory = directory;
            MarkerPath = Path.Combine(directory, MarkerName);
            this.marker = marker;
            Destination = destination;
            this.options = options;
        }

        public static bool IsWorkspaceFolderName(string name) =>
            name != null && name.StartsWith(FolderPrefix, StringComparison.Ordinal);

        // Directory.CreateDirectory does not fail when the folder exists, so it proves nothing: the ownership is the marker
        // created by us (CreateNew) in a folder that held nothing else. Whatever was there before is never touched
        public static WorkspaceAcquisition Acquire(ResolvedDestination destination, ExportWorkspaceOptions options = null) {
            options ??= new ExportWorkspaceOptions();
            var leftovers = new List<string>();
            for (int attempt = 0; attempt < options.MaxAcquireAttempts; attempt++) {
                // the destination again, right before anything is created in it
                var again = destination.Revalidate();
                if (again != DestinationFailure.None) {
                    return new WorkspaceAcquisition {
                        Failure = again == DestinationFailure.DestinationChanged ? WorkspaceFailure.DestinationChanged : WorkspaceFailure.DestinationInvalid,
                        DestinationFailure = again,
                    };
                }
                string jobId = options.Ids.Next();
                if (string.IsNullOrEmpty(jobId) || jobId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || jobId.Contains("..")) continue;
                string directory = Path.Combine(destination.Path, FolderPrefix + jobId);

                // an optimization, not a guarantee: the checks below are the guarantee
                if (options.Inspector.Inspect(directory) != PathEntryKind.Missing) continue;

                bool madeByUs = false;
                try {
                    System.IO.Directory.CreateDirectory(directory);
                    madeByUs = true;
                }
                catch (UnauthorizedAccessException) {
                    return new WorkspaceAcquisition { Failure = WorkspaceFailure.DestinationNotWritable };
                }
                catch (IOException) {
                    continue;
                }

                FileStream handle = null;
                bool markerCreated = false, provenOurs = false, foreignSeen = false, handedOver = false;
                string markerPath = Path.Combine(directory, MarkerName);
                try {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue; // not ours: nothing deleted
                    try {
                        handle = new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        markerCreated = true;
                    }
                    catch (UnauthorizedAccessException) {
                        // could not write there; an empty folder that this call made is taken away again (non recursive:
                        // it only goes if it is empty)
                        if (madeByUs) TryRemoveEmptyFolder(directory);
                        return new WorkspaceAcquisition { Failure = WorkspaceFailure.DestinationNotWritable };
                    }
                    catch (IOException) {
                        // there already is a marker (or the folder is in use by someone else): not ours, leave it all
                        continue;
                    }

                    // the folder has to hold nothing but our marker
                    options.Fault?.Invoke(FaultPoint.Enumerate, directory);
                    var entries = System.IO.Directory.EnumerateFileSystemEntries(directory).ToList();
                    if (entries.Any(e => !string.Equals(Path.GetFileName(e), MarkerName, StringComparison.Ordinal)) || entries.Count != 1) {
                        // a folder that was there before us: only the marker we just made goes (in the finally)
                        foreignSeen = true;
                        continue;
                    }
                    // seen with nothing but our marker, and the marker is ours (CreateNew): the folder is ours too
                    provenOurs = madeByUs;

                    var info = new { version = MarkerVersion, jobId, pid = Environment.ProcessId, createdUtc = options.UtcNow().ToString("O") };
                    byte[] json = JsonSerializer.SerializeToUtf8Bytes(info);
                    options.Fault?.Invoke(FaultPoint.WriteMarker, markerPath);
                    handle.Write(json, 0, json.Length);
                    handle.Flush(true);
                    var workspace = new ExportWorkspace(jobId, directory, handle, destination, options);
                    handedOver = true;
                    return new WorkspaceAcquisition { Failure = WorkspaceFailure.None, Workspace = workspace };
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    // something went wrong half way: next id. What was ours (only the marker) is taken away in the finally
                    continue;
                }
                finally {
                    // never a success with a half written marker: anything that did not become a workspace gives back the one
                    // file this call created, and the folder only when it is proven ours and empty
                    if (!handedOver) {
                        handle?.Dispose();
                        if (markerCreated) DiscardMarker(directory, markerPath, madeByUs && !foreignSeen, provenOurs, leftovers);
                    }
                }
            }
            return new WorkspaceAcquisition { Failure = WorkspaceFailure.WorkspaceUnavailable, Leftovers = leftovers };
        }

        // the handle is closed already. Only the marker made by this call goes; whatever cannot be taken away is reported
        static void DiscardMarker(string directory, string markerPath, bool maybeOurs, bool folderProvenOurs, List<string> leftovers) {
            try {
                File.Delete(markerPath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                leftovers.Add($"{markerPath}: {e.Message}");
                return;
            }
            if (!folderProvenOurs) {
                // not shown to be ours and empty: left alone (it may have been there before)
                if (maybeOurs && System.IO.Directory.Exists(directory)) leftovers.Add($"{directory}: not removed, it was not shown to be ours and empty");
                return;
            }
            if (!TryRemoveEmptyFolder(directory)) leftovers.Add($"{directory}: could not be removed");
        }

        static bool TryRemoveEmptyFolder(string directory) {
            try {
                System.IO.Directory.Delete(directory, recursive: false);
                return true;
            }
            catch (Exception) {
                // not empty or not allowed: left as it is
                return false;
            }
        }

        // the path of a file the job (or the process it runs) will create inside the workspace. It is registered, and it
        // must not exist yet
        public string NewTempPath(string name) {
            if (!IsSingleComponent(name, out string why))
                throw new ArgumentException("not a single safe file name: " + why, nameof(name));
            if (string.Equals(name, MarkerName, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("the name of the marker", nameof(name));
            string path = Path.Combine(Directory, name);
            lock (gate) {
                if (cleaned) throw new ObjectDisposedException(nameof(ExportWorkspace));
                var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                if (registered.Contains(path, cmp)) throw new IOException("temporary name already used in this workspace");
                if (options.Inspector.Inspect(path) != PathEntryKind.Missing) throw new IOException("something already has that name in the workspace");
                registered.Add(path);
            }
            return path;
        }

        // the same, created now and exclusive: for the files this code writes itself (the list of the concat)
        public FileStream CreateTempFile(string name) {
            string path = NewTempPath(name);
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }

        public IReadOnlyList<string> RegisteredPaths {
            get {
                lock (gate) return registered.ToList();
            }
        }

        // publishes a finished temporary under the wished name (one file name, extension included), never replacing: each
        // candidate is one atomic call of the mover, and "taken" sends it to " (2)", " (3)"... The temporary is flushed to
        // disk first, and the destination is validated again
        public PublishResult Publish(string tempPath, string desiredFileName, CancellationToken cancel = default) {
            string normalized = NormalizeName(desiredFileName);
            if (normalized == null) return new PublishResult(PublishFailure.InvalidName);
            lock (gate) {
                if (cleaned || !registered.Contains(tempPath, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                    return new PublishResult(PublishFailure.TemporaryMissing);
            }
            if (options.Inspector.Inspect(tempPath) != PathEntryKind.File) return new PublishResult(PublishFailure.TemporaryMissing);

            var changed = Destination.Revalidate();
            if (changed != DestinationFailure.None) return new PublishResult(PublishFailure.DestinationChanged, Detail: changed.ToString());

            try {
                using var flush = new FileStream(tempPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                flush.Flush(flushToDisk: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return new PublishResult(PublishFailure.PublishFailed, Detail: "could not flush the temporary: " + e.Message);
            }

            string stem = Path.GetFileNameWithoutExtension(normalized);
            string extension = Path.GetExtension(normalized);
            for (int number = 1; number <= options.MaxNameCandidates; number++) {
                // Library clips must keep their -clp suffix after a concurrent name collision, or the scanner will not
                // list the published file. Other exports use the ordinary "name (2).ext" form.
                string candidate = number == 1 ? normalized : stem.EndsWith("-clp", StringComparison.Ordinal)
                    ? $"{stem[..^4]} ({number})-clp{extension}"
                    : $"{stem} ({number}){extension}";
                string target = Path.Combine(Destination.Path, candidate);
                // a shortcut only: what decides is the answer of the move itself
                if (options.Inspector.Inspect(target) != PathEntryKind.Missing) continue;
                for (int retry = 0; ; retry++) {
                    if (cancel.IsCancellationRequested) return new PublishResult(PublishFailure.Cancelled);
                    var outcome = options.Mover.TryMove(tempPath, target);
                    if (outcome.Result == MoveStatus.Moved) {
                        // from here on it is published: nothing cancels it
                        lock (gate) {
                            if (options.Inspector.Inspect(tempPath) == PathEntryKind.Missing) registered.Remove(tempPath);
                        }
                        return new PublishResult(PublishFailure.None, target);
                    }
                    if (outcome.Result == MoveStatus.Exists) break;
                    if (outcome.Transient && retry < options.MaxSharingRetries) {
                        options.Wait(retry + 1);
                        continue;
                    }
                    // it never goes to another name, nor to another mode
                    var failure = outcome.Failure == MoveFailure.NotSupported ? PublishFailure.PublishNotSupported : PublishFailure.PublishFailed;
                    return new PublishResult(failure, Detail: $"{outcome.Failure} ({outcome.Code})");
                }
            }
            return new PublishResult(PublishFailure.NameExhausted);
        }

        // the guard checks the rules of a name; that it is ONE name (no separator of either system) is checked here
        static bool IsSingleComponent(string name, out string why) {
            why = null;
            if (name != null && name.IndexOfAny(['/', '\\']) >= 0) {
                why = "separator in a name";
                return false;
            }
            return MediaPathGuard.ValidateComponent(name, windowsRules: true, out why) == PathRejection.None;
        }

        // one component, with an extension, that a Windows and a Unix file system both take as it is
        static string NormalizeName(string name) {
            if (string.IsNullOrWhiteSpace(name)) return null;
            if (!IsSingleComponent(name, out _)) return null;
            if (name.StartsWith(FolderPrefix, StringComparison.Ordinal) || string.Equals(name, MarkerName, StringComparison.OrdinalIgnoreCase)) return null;
            if (name.Length > 150) return null;
            return name;
        }

        // removes what the workspace registered, then the marker, then the folder (never recursive). When something that was not
        // registered is in the folder, the folder and the marker stay (the marker is closed, so that the sweep of orphans can
        // look at it) and Leftover is reported
        public CleanupResult Cleanup() {
            var errors = new List<string>();
            bool leftover = false;
            lock (gate) {
                if (cleaned) return new CleanupResult(false, errors);
                cleaned = true;
                // the folder is looked at first: if it became a link, nothing under it is ours to delete
                var kind = options.Inspector.Inspect(Directory);
                if (kind != PathEntryKind.Directory) {
                    CloseMarker();
                    errors.Add("the workspace folder is not a plain folder any more");
                    return new CleanupResult(true, errors);
                }
                foreach (string path in registered) {
                    try {
                        var entry = options.Inspector.Inspect(path);
                        if (entry == PathEntryKind.File || entry == PathEntryKind.Link) File.Delete(path); // a link goes, its target does not
                        else if (entry == PathEntryKind.Directory) leftover = true; // not something a job registers
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                        errors.Add($"{Path.GetFileName(path)}: {e.Message}");
                    }
                }
                registered.Clear();
                try {
                    var left = System.IO.Directory.EnumerateFileSystemEntries(Directory)
                        .Where(e => !string.Equals(Path.GetFileName(e), MarkerName, StringComparison.Ordinal)).ToList();
                    if (left.Count > 0 || errors.Count > 0) {
                        leftover = leftover || left.Count > 0;
                        CloseMarker();
                        return new CleanupResult(leftover, errors);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    errors.Add(e.Message);
                    CloseMarker();
                    return new CleanupResult(true, errors);
                }
                CloseMarker();
                try {
                    File.Delete(MarkerPath);
                    System.IO.Directory.Delete(Directory, recursive: false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    errors.Add(e.Message);
                    leftover = true;
                }
            }
            return new CleanupResult(leftover, errors);
        }

        void CloseMarker() {
            marker?.Dispose();
            marker = null;
        }

        public void Dispose() => Cleanup();
    }
}
