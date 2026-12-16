using System;
using System.IO;

namespace RePlays.Library {
    public enum PathRejection {
        None,
        Empty,
        Absolute,
        Traversal,
        AlternateStream,
        ReservedName,
        InvalidName,
        OutsideRoot,
        Link,
        Unreadable,
    }

    public enum PathEntryKind { Missing, File, Directory, Link }

    // what the guard needs to know about the disk, so the link rules can be tested with a fake as well as
    // with real symlinks and junctions
    public interface IPathInspector {
        // Link is a symbolic link or a junction (or any other directory reparse point). A dangling link is a Link
        PathEntryKind Inspect(string fullPath);
    }

    public sealed class DiskPathInspector : IPathInspector {
        public static readonly DiskPathInspector Instance = new();

        public PathEntryKind Inspect(string fullPath) {
            FileAttributes attributes;
            try {
                attributes = File.GetAttributes(fullPath);
            }
            catch (FileNotFoundException) {
                return DanglingLink(fullPath);
            }
            catch (DirectoryNotFoundException) {
                return DanglingLink(fullPath);
            }
            bool isDirectory = (attributes & FileAttributes.Directory) != 0;
            FileSystemInfo info = isDirectory ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
            return Classify(attributes, info.LinkTarget != null);
        }

        // a link by its target, or any reparse point at all (see above)
        public static PathEntryKind Classify(FileAttributes attributes, bool hasLinkTarget) {
            bool isDirectory = (attributes & FileAttributes.Directory) != 0;
            return ClassifyCore(attributes, hasLinkTarget, isDirectory);
        }

        static PathEntryKind ClassifyCore(FileAttributes attributes, bool hasLinkTarget, bool isDirectory) {
            // LinkTarget is read from the link itself, it does not follow it. Every other reparse point, of a directory
            // or of a file, is refused as well: nothing here tells a harmless one (a cloud placeholder) from one that
            // takes the path somewhere else, and refusing is the side that loses nothing
            if (hasLinkTarget) return PathEntryKind.Link;
            if ((attributes & FileAttributes.ReparsePoint) != 0) return PathEntryKind.Link;
            return isDirectory ? PathEntryKind.Directory : PathEntryKind.File;
        }

        // File.GetAttributes follows nothing but a link whose target is gone can still be reported as missing
        static PathEntryKind DanglingLink(string fullPath) {
            try {
                if (new FileInfo(fullPath).LinkTarget != null) return PathEntryKind.Link;
            }
            catch (Exception) {
                // not a link, or not readable: missing either way
            }
            return PathEntryKind.Missing;
        }
    }

    public sealed class MediaPathException : Exception {
        public PathRejection Reason { get; }
        public MediaPathException(PathRejection reason, string message) : base(message) {
            Reason = reason;
        }
    }

    // a path inside a root that passed the guard. Revalidate has to be called right before the operation that
    // changes the disk: a link can be swapped in between the check and the use
    public sealed class GuardedPath {
        public string Root { get; }
        public string Relative { get; }
        public string FullPath { get; }
        readonly IPathInspector inspector;
        readonly bool windows;

        internal GuardedPath(string root, string relative, string fullPath, IPathInspector inspector, bool windows) {
            Root = root;
            Relative = relative;
            FullPath = fullPath;
            this.inspector = inspector;
            this.windows = windows;
        }

        public GuardedPath Revalidate() {
            return MediaPathGuard.ResolveOrThrow(Root, Relative, inspector, windows);
        }

        // another path under the same root, held to the same rules and looked at the same way
        public PathRejection TryResolveUnderRoot(string relative, out GuardedPath resolved, out string detail) {
            return MediaPathGuard.TryResolve(Root, relative, out resolved, out detail, inspector, windows);
        }

        public override string ToString() => FullPath;
    }

    // the one place that turns something that came from the interface into a path on disk. The interface is not
    // trusted: a relative path under a root, no '..', no absolute path, no alternate data stream or reserved device
    // name on Windows, and no link (symbolic link, junction) in any component under the root, the directories on
    // the way as much as the file itself
    public static class MediaPathGuard {
        static readonly string[] ReservedNames = [
            "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
        ];

        static readonly char[] WindowsInvalidChars = ['<', '>', '"', '|', '?', '*'];

        // what the legacy messages send: url encoded, with either kind of separator. Decoding happens exactly once;
        // what the decoding produces is checked as any other input, so "%2e%2e" is a "..", and "%252e%252e" is a
        // harmless file name that happens to hold percent signs
        public static string NormalizeFromUi(string raw) {
            if (raw == null) return null;
            return System.Net.WebUtility.UrlDecode(raw).Replace('\\', '/');
        }

        public static GuardedPath ResolveUiPath(string root, string rawFromUi, IPathInspector inspector = null, bool? windows = null) {
            return ResolveOrThrow(root, NormalizeFromUi(rawFromUi), inspector, windows);
        }

        public static GuardedPath ResolveOrThrow(string root, string relative, IPathInspector inspector = null, bool? windows = null) {
            var result = TryResolve(root, relative, out var guarded, out string detail, inspector, windows);
            if (result != PathRejection.None) throw new MediaPathException(result, detail);
            return guarded;
        }

        // the path of a file the app knows by its full path (a session found by the scan): it must be under the root
        // and pass every rule a relative path does
        public static PathRejection TryResolveFull(string root, string fullPath, out GuardedPath guarded, out string detail, IPathInspector inspector = null, bool? windows = null) {
            guarded = null;
            detail = null;
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(fullPath)) return Reject(PathRejection.Empty, "empty path", out detail);
            bool win = windows ?? OperatingSystem.IsWindows();
            string rootFull = TrimEnd(Path.GetFullPath(root));
            string full = Path.GetFullPath(fullPath);
            var cmp = win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, cmp)) return Reject(PathRejection.OutsideRoot, "path is outside the root", out detail);
            return TryResolve(root, full.Substring(rootFull.Length + 1).Replace(Path.DirectorySeparatorChar, '/'), out guarded, out detail, inspector, win);
        }

        public static GuardedPath ResolveFull(string root, string fullPath, IPathInspector inspector = null, bool? windows = null) {
            bool win = windows ?? OperatingSystem.IsWindows();
            if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(fullPath))
                throw new MediaPathException(PathRejection.Empty, "empty path");
            string rootFull = TrimEnd(Path.GetFullPath(root));
            string full = Path.GetFullPath(fullPath);
            var cmp = win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, cmp))
                throw new MediaPathException(PathRejection.OutsideRoot, "path is outside the root");
            string relative = full.Substring(rootFull.Length + 1).Replace('\\', '/');
            return ResolveOrThrow(root, relative, inspector, win);
        }

        public static PathRejection TryResolve(string root, string relative, out GuardedPath guarded, out string detail,
            IPathInspector inspector = null, bool? windows = null) {
            guarded = null;
            detail = null;
            inspector ??= DiskPathInspector.Instance;
            bool win = windows ?? OperatingSystem.IsWindows();

            if (string.IsNullOrWhiteSpace(root)) return Reject(PathRejection.Empty, "no root", out detail);
            if (string.IsNullOrWhiteSpace(relative)) return Reject(PathRejection.Empty, "empty path", out detail);
            if (relative.IndexOf('\0') >= 0) return Reject(PathRejection.InvalidName, "null character", out detail);

            // a rooted path, a drive, a UNC path or a device path: all of them start with a separator or hold ':' in
            // the first component. (':' anywhere else is an alternate data stream, checked per component below)
            if (relative[0] == '/' || relative[0] == '\\') return Reject(PathRejection.Absolute, "absolute path", out detail);
            if (win && relative.Length >= 2 && relative[1] == ':') return Reject(PathRejection.Absolute, "drive path", out detail);
            if (!win && Path.IsPathRooted(relative)) return Reject(PathRejection.Absolute, "absolute path", out detail);

            char[] separators = win ? ['/', '\\'] : ['/'];
            string[] parts = relative.Split(separators);
            foreach (string part in parts) {
                var rejection = ValidateComponent(part, win, out detail);
                if (rejection != PathRejection.None) return rejection;
            }

            string rootFull = TrimEnd(Path.GetFullPath(root));
            string full = Path.GetFullPath(Path.Join(rootFull, string.Join(Path.DirectorySeparatorChar.ToString(), parts)));
            var cmp = win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!full.StartsWith(rootFull + Path.DirectorySeparatorChar, cmp))
                return Reject(PathRejection.OutsideRoot, "path is outside the root", out detail);
            // the system may have rewritten the name (trailing dots, 8.3 names, normalization): what is checked has
            // to be what is used, so a name that did not survive GetFullPath untouched is refused
            string expected = rootFull + Path.DirectorySeparatorChar + string.Join(Path.DirectorySeparatorChar.ToString(), parts);
            if (!string.Equals(full, expected, cmp))
                return Reject(PathRejection.Traversal, "path changed when normalized", out detail);

            // every component under the root, the directories on the way as well as the file: a link in a directory
            // takes the file out of the root as well as a link in the file. The root itself, and what is above it,
            // is the user's choice and is not looked at
            string current = rootFull;
            foreach (string part in parts) {
                current = current + Path.DirectorySeparatorChar + part;
                PathEntryKind kind;
                try {
                    kind = inspector.Inspect(current);
                }
                catch (Exception e) {
                    // it cannot be told what it is: it is not trusted
                    return Reject(PathRejection.Unreadable, $"could not inspect a path component: {e.Message}", out detail);
                }
                if (kind == PathEntryKind.Link) return Reject(PathRejection.Link, "a component of the path is a link", out detail);
                if (kind == PathEntryKind.Missing) break; // nothing below a missing component exists yet
            }

            guarded = new GuardedPath(rootFull, string.Join("/", parts), full, inspector, win);
            return PathRejection.None;
        }

        public static PathRejection ValidateComponent(string part, bool windowsRules, out string detail) {
            detail = null;
            if (string.IsNullOrEmpty(part)) return Reject(PathRejection.InvalidName, "empty path component", out detail);
            if (part == "." || part == "..") return Reject(PathRejection.Traversal, "relative component", out detail);
            foreach (char c in part) {
                if (c < ' ') return Reject(PathRejection.InvalidName, "control character in a name", out detail);
            }
            if (!windowsRules) return PathRejection.None;

            if (part.IndexOf(':') >= 0) return Reject(PathRejection.AlternateStream, "':' in a name (alternate data stream or drive)", out detail);
            if (part.IndexOfAny(WindowsInvalidChars) >= 0) return Reject(PathRejection.InvalidName, "character not allowed in a Windows name", out detail);
            // Windows drops trailing dots and spaces, so "..." or "a. " are not what they look like
            if (part[^1] == '.' || part[^1] == ' ') return Reject(PathRejection.InvalidName, "name ends with a dot or a space", out detail);

            // CON, CON.txt and "CON .txt" are all the console: what counts is the name before the first dot
            string stem = part;
            int dot = stem.IndexOf('.');
            if (dot >= 0) stem = stem.Substring(0, dot);
            stem = stem.TrimEnd(' ');
            foreach (string reserved in ReservedNames) {
                if (string.Equals(stem, reserved, StringComparison.OrdinalIgnoreCase))
                    return Reject(PathRejection.ReservedName, "reserved device name", out detail);
            }
            return PathRejection.None;
        }

        static PathRejection Reject(PathRejection reason, string text, out string detail) {
            detail = text;
            return reason;
        }

        static string TrimEnd(string path) {
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
