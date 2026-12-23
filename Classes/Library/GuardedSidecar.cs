using RePlays.Capture;
using System;
using System.IO;

namespace RePlays.Library {
    // the writes next to a video (.thumbs/<name>.metadata, the thumbnail, the folder itself) go through the guard too:
    // the video can be inside the root while its .thumbs is a link to a folder outside it. Nothing is created, copied or
    // written until the path to the file has been resolved with no link on it, and it is resolved again right before
    public static class GuardedSidecar {
        public static bool TryResolve(string root, string fullPath, out GuardedPath guarded, Action<string> log = null, IPathInspector inspector = null) {
            guarded = null;
            try {
                var rejection = MediaPathGuard.TryResolveFull(root, fullPath, out guarded, out string detail, inspector);
                if (rejection == PathRejection.None) return true;
                log?.Invoke($"Not touching '{Path.GetFileName(fullPath)}': {rejection} ({detail})");
            }
            catch (Exception e) {
                log?.Invoke($"Not touching '{Path.GetFileName(fullPath)}': {e.Message}");
            }
            guarded = null;
            return false;
        }

        // the folder is created only when the way to it is clean, and looked at again after it was created
        public static bool EnsureDirectory(string root, string directoryFullPath, Action<string> log = null, IPathInspector inspector = null) {
            if (Directory.Exists(directoryFullPath)) {
                return TryResolve(root, Path.Combine(directoryFullPath, "x"), out _, log, inspector);
            }
            if (!TryResolve(root, Path.Combine(directoryFullPath, "x"), out var guarded, log, inspector)) return false;
            Directory.CreateDirectory(directoryFullPath);
            try {
                guarded.Revalidate();
                return true;
            }
            catch (MediaPathException e) {
                log?.Invoke($"The folder changed while it was created: {e.Message}");
                return false;
            }
        }

        public static bool Write(string root, string sidecarFullPath, string content, Func<string, bool> isValid, IFileOps fs = null,
            Action<string> log = null, IPathInspector inspector = null) {
            fs ??= DiskFileOps.Instance;
            if (!EnsureDirectory(root, Path.GetDirectoryName(sidecarFullPath), log, inspector)) return false;
            if (!TryResolve(root, sidecarFullPath, out var guarded, log, inspector)) return false;
            try {
                return SidecarFiles.Write(fs, guarded.Revalidate().FullPath, content, isValid, log);
            }
            catch (MediaPathException e) {
                log?.Invoke($"The path of the sidecar changed, it was not written: {e.Message}");
                return false;
            }
        }
    }
}
