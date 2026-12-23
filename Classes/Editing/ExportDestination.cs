using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RePlays.Editing {
    public enum DestinationFailure {
        None,
        // the id is not the library and not one the host registered
        UnknownDestination,
        InvalidPath,
        NotFound,
        // a component of the path is a link, a junction or any reparse point
        Link,
        // under (or equal to) a folder the library only reads
        DestinationInsideExternalRoot,
        // the folder of the media being exported, or the media itself
        DestinationIsSource,
        SystemFolder,
        NotWritable,
        // it was fine when the job started and is not any more
        DestinationChanged,
    }

    // a folder the user confirmed in the host (never a path that came from the client)
    public sealed record RegisteredDestination(string Id, string Label, string Path);

    // what the interface may know of a destination: an id the host made, a label, whether it is the default and whether the policy
    // takes it now. Never the path
    public sealed record DestinationInfo(string Id, string Label, bool IsDefault, bool Writable);

    public sealed class ResolvedDestination {
        public string Id { get; }
        public string Path { get; }
        readonly ExportDestinations owner;
        readonly string sourcePath;

        internal ResolvedDestination(string id, string path, ExportDestinations owner, string sourcePath) {
            Id = id;
            Path = path;
            this.owner = owner;
            this.sourcePath = sourcePath;
        }

        // the same rules again, against the disk as it is now. Any difference from what was accepted is DestinationChanged
        public DestinationFailure Revalidate() {
            var again = owner.Resolve(Id, sourcePath, createLibraryFolder: false);
            // anything that was accepted and no longer is, is a change, whatever the rule that now refuses it
            if (again.Failure != DestinationFailure.None) return DestinationFailure.DestinationChanged;
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(again.Destination.Path, Path, cmp) ? DestinationFailure.None : DestinationFailure.DestinationChanged;
        }

        public override string ToString() => Path;
    }

    public readonly record struct DestinationResolution(DestinationFailure Failure, ResolvedDestination Destination, string Detail = null) {
        public bool Ok => Failure == DestinationFailure.None;
    }

    // the policy that turns a destination id into a managed folder an export may write to. Pure policy: it reads the disk
    // (never writes, but the one "Exports" folder of the library) and knows nothing about the host or the UI.
    //  - "library" (the default): the Exports folder of the main library folder, never an external root;
    //  - an id the host registered after the user confirmed the folder.
    // Refused: unknown id, a path under any folder the library only reads (and the folder itself), the media or its folder,
    // a link or reparse point in ANY component, a folder that is not there, a system folder or a volume root
    public sealed class ExportDestinations {
        public const string LibraryId = "library";
        public const string LibraryFolderName = "Exports";

        readonly string libraryRoot;
        readonly Func<IReadOnlyList<RegisteredDestination>> registered;
        readonly Func<IReadOnlyList<LibraryRoot>> roots;
        readonly IPathInspector inspector;
        readonly IReadOnlyList<string> systemFolders;
        readonly bool windows;

        public ExportDestinations(string libraryRoot, Func<IReadOnlyList<RegisteredDestination>> registered, Func<IReadOnlyList<LibraryRoot>> roots,
            IPathInspector inspector = null, IReadOnlyList<string> systemFolders = null, bool? windows = null) {
            this.libraryRoot = libraryRoot;
            this.registered = registered ?? (() => []);
            this.roots = roots ?? (() => []);
            this.inspector = inspector ?? DiskPathInspector.Instance;
            this.systemFolders = systemFolders ?? DefaultSystemFolders();
            this.windows = windows ?? OperatingSystem.IsWindows();
        }

        public static IReadOnlyList<string> DefaultSystemFolders() {
            var list = new List<string>();
            if (OperatingSystem.IsWindows()) {
                foreach (var folder in new[] { Environment.SpecialFolder.Windows, Environment.SpecialFolder.System, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }) {
                    string path = Environment.GetFolderPath(folder);
                    if (!string.IsNullOrEmpty(path)) list.Add(path);
                }
            }
            else {
                list.AddRange(["/bin", "/boot", "/dev", "/etc", "/lib", "/lib64", "/proc", "/sbin", "/sys", "/usr", "/run"]);
            }
            return list;
        }

        // the ids of every managed folder: the library one and each the host registered (the sweep of orphans goes over these
        // and nothing else)
        public IReadOnlyList<string> ManagedIds() {
            var ids = new List<string> { LibraryId };
            foreach (var entry in registered()) {
                if (!string.IsNullOrEmpty(entry?.Id) && !ids.Contains(entry.Id, StringComparer.Ordinal)) ids.Add(entry.Id);
            }
            return ids;
        }

        // the destinations the interface can choose from: the library first (the default), then the ones the host registered.
        // Writable says the policy accepts the folder as it is now (nothing is created to find out); a write that fails later
        // is told by the job (destination_not_writable)
        public IReadOnlyList<DestinationInfo> Describe() {
            var list = new List<DestinationInfo>();
            // the Exports folder is made by the first export: until then the library folder being there is what counts
            bool libraryOk = Resolve(LibraryId, null, createLibraryFolder: false).Ok
                || (!string.IsNullOrWhiteSpace(libraryRoot) && Directory.Exists(libraryRoot) && inspector.Inspect(Path.Combine(libraryRoot, LibraryFolderName)) == PathEntryKind.Missing);
            list.Add(new DestinationInfo(LibraryId, LibraryId, true, libraryOk));
            foreach (var entry in registered()) {
                if (string.IsNullOrEmpty(entry?.Id) || entry.Id == LibraryId || list.Any(d => d.Id == entry.Id)) continue;
                list.Add(new DestinationInfo(entry.Id, entry.Label ?? entry.Id, false, Resolve(entry.Id, null, createLibraryFolder: false).Ok));
            }
            return list;
        }

        public DestinationResolution Resolve(string destinationId, string sourcePath = null, bool createLibraryFolder = true) {
            string id = string.IsNullOrEmpty(destinationId) ? LibraryId : destinationId;
            if (id == LibraryId) return ResolveLibrary(sourcePath, createLibraryFolder);
            var entry = registered().FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
            if (entry == null) return Fail(DestinationFailure.UnknownDestination, "unknown destination");
            return ResolveFolder(id, entry.Path, sourcePath, viaGuard: false);
        }

        DestinationResolution ResolveLibrary(string sourcePath, bool create) {
            if (string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot)) return Fail(DestinationFailure.NotFound, "the library folder is not there");
            // the library folder itself is the user's choice and is not looked at; what is under it is, the way the library
            // looks at everything under its root (no link in a component)
            var rejection = MediaPathGuard.TryResolve(libraryRoot, LibraryFolderName, out var guarded, out string detail, inspector, windows);
            if (rejection != PathRejection.None)
                return Fail(rejection == PathRejection.Link ? DestinationFailure.Link : DestinationFailure.InvalidPath, detail);
            if (create && inspector.Inspect(guarded.FullPath) == PathEntryKind.Missing) {
                // the rules that look at the intended path come BEFORE anything is created: a library folder that sits under
                // a folder the library only reads (or in a system folder) must not get an "Exports" written into it
                string intended;
                try {
                    intended = Path.GetFullPath(guarded.FullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
                    return Fail(DestinationFailure.InvalidPath, e.Message);
                }
                var refused = CheckPolicy(intended, sourcePath);
                if (refused != null) return refused.Value;
                try {
                    // one level, under a parent that exists (checked above): this never creates ancestors
                    Directory.CreateDirectory(guarded.FullPath);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    return Fail(DestinationFailure.NotWritable, e.Message);
                }
                // looked at again: what is there now is what counts
                rejection = MediaPathGuard.TryResolve(libraryRoot, LibraryFolderName, out guarded, out detail, inspector, windows);
                if (rejection != PathRejection.None) return Fail(rejection == PathRejection.Link ? DestinationFailure.Link : DestinationFailure.InvalidPath, detail);
            }
            return ResolveFolder(LibraryId, guarded.FullPath, sourcePath, viaGuard: true);
        }

        DestinationResolution ResolveFolder(string id, string rawPath, string sourcePath, bool viaGuard) {
            if (string.IsNullOrWhiteSpace(rawPath) || rawPath.IndexOf('\0') >= 0) return Fail(DestinationFailure.InvalidPath, "empty path");
            string full;
            try {
                if (!Path.IsPathFullyQualified(rawPath)) return Fail(DestinationFailure.InvalidPath, "the path is not absolute");
                full = Path.GetFullPath(rawPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
                return Fail(DestinationFailure.InvalidPath, e.Message);
            }
            var cmp = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string volumeRoot = Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) ?? "";
            if (full.Length <= volumeRoot.Length) return Fail(DestinationFailure.SystemFolder, "a volume root");

            // every component, from the first one under the volume root: a link anywhere takes the files somewhere else
            if (!viaGuard) {
                string[] parts = full.Substring(volumeRoot.Length).Split([Path.DirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                string current = volumeRoot;
                foreach (string part in parts) {
                    var named = MediaPathGuard.ValidateComponent(part, windows, out string why);
                    if (named != PathRejection.None) return Fail(DestinationFailure.InvalidPath, why);
                    current = current + Path.DirectorySeparatorChar + part;
                    PathEntryKind kind;
                    try {
                        kind = inspector.Inspect(current);
                    }
                    catch (Exception e) {
                        return Fail(DestinationFailure.InvalidPath, "could not inspect a path component: " + e.Message);
                    }
                    if (kind == PathEntryKind.Link) return Fail(DestinationFailure.Link, "a component of the destination is a link");
                    if (kind == PathEntryKind.Missing) return Fail(DestinationFailure.NotFound, "the destination folder is not there");
                    if (kind == PathEntryKind.File) return Fail(DestinationFailure.InvalidPath, "the destination is a file");
                }
            }
            else {
                var kind = inspector.Inspect(full);
                if (kind == PathEntryKind.Missing) return Fail(DestinationFailure.NotFound, "the destination folder is not there");
                if (kind == PathEntryKind.Link) return Fail(DestinationFailure.Link, "the destination is a link");
                if (kind == PathEntryKind.File) return Fail(DestinationFailure.InvalidPath, "the destination is a file");
            }

            var policy = CheckPolicy(full, sourcePath);
            if (policy != null) return policy.Value;

            return new DestinationResolution(DestinationFailure.None, new ResolvedDestination(id, full, this, sourcePath));
        }

        // the rules that read nothing from the folder itself: system folder, folder the library only reads, the media or its
        // folder. null when the path passes. Safe to run on a path that does not exist yet
        DestinationResolution? CheckPolicy(string full, string sourcePath) {
            var cmp = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (string system in systemFolders) {
                if (string.IsNullOrEmpty(system)) continue;
                string systemFull = Path.GetFullPath(system).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (Inside(full, systemFull, cmp)) return Fail(DestinationFailure.SystemFolder, "a system folder");
            }

            foreach (var root in roots().Where(r => r.Kind == RootKind.External && !string.IsNullOrEmpty(r.Path))) {
                foreach (string rootPath in RootSpellings(root.Path)) {
                    if (Inside(full, rootPath, cmp)) return Fail(DestinationFailure.DestinationInsideExternalRoot, "the destination is under a folder the library only reads");
                }
            }

            if (!string.IsNullOrEmpty(sourcePath)) {
                string sourceFull;
                try {
                    sourceFull = Path.GetFullPath(sourcePath);
                }
                catch (Exception) {
                    return Fail(DestinationFailure.InvalidPath, "the source path is not valid");
                }
                string sourceDirectory = Path.GetDirectoryName(sourceFull)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(full, sourceFull.TrimEnd(Path.DirectorySeparatorChar), cmp) || (sourceDirectory != null && string.Equals(full, sourceDirectory, cmp)))
                    return Fail(DestinationFailure.DestinationIsSource, "the destination is the media or its folder");
            }

            return null;
        }

        // the root as written and, when the root itself is a link, where it really is
        static IEnumerable<string> RootSpellings(string rootPath) {
            string full;
            try {
                full = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception) {
                yield break;
            }
            yield return full;
            string real = null;
            try {
                real = new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            }
            catch (Exception) {
                // not a link, or not readable: the written spelling is all there is
            }
            if (real != null) yield return real.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        // equal to the folder or under it
        static bool Inside(string path, string folder, StringComparison cmp) =>
            string.Equals(path, folder, cmp) || path.StartsWith(folder + Path.DirectorySeparatorChar, cmp);

        static DestinationResolution Fail(DestinationFailure failure, string detail) => new(failure, null, detail);
    }
}
