using RePlays.Capture;
using System;
using System.Collections.Generic;

namespace RePlays.Library {
    // the permanent deletion of a video and the files next to it (thumbnail, metadata). It only ever acts on paths
    // that went through the guard, and goes through it again right before each file is removed
    public static class MediaDeleter {
        public static readonly string[] SidecarExtensions = [".png", ".jpg", ".webp", ".metadata"];

        // MediaPathException when the video, or the path to it, is not what it was when it was resolved. In that case
        // nothing has been deleted
        public static void Delete(GuardedPath media, IFileOps fs, Action<string> log = null) {
            int slash = media.Relative.LastIndexOf('/');
            string directory = slash < 0 ? "" : media.Relative.Substring(0, slash + 1);
            string name = media.Relative.Substring(slash + 1);
            int dot = name.LastIndexOf('.');
            string stem = dot < 0 ? name : name.Substring(0, dot);

            // the sidecars are named, not searched for: a file name can hold what a search pattern reads as a wildcard.
            // A .thumbs that is a link (to a folder outside the root) takes its files out of the root: they are left alone
            var sidecars = new List<GuardedPath>();
            foreach (string ext in SidecarExtensions) {
                var rejection = media.TryResolveUnderRoot(directory + ".thumbs/" + stem + ext, out var sidecar, out string detail);
                if (rejection != PathRejection.None) {
                    log?.Invoke($"Not deleting the {ext} of '{media.Relative}': {rejection} ({detail})");
                    continue;
                }
                if (fs.Exists(sidecar.FullPath)) sidecars.Add(sidecar);
            }

            // the guard again, right before: a link could have been put in the way since the path was resolved
            string videoPath = media.Revalidate().FullPath;
            // and for the sidecars before the video goes, so that a refusal leaves everything where it was
            var checkedSidecars = new List<string>();
            foreach (var sidecar in sidecars) checkedSidecars.Add(sidecar.Revalidate().FullPath);

            log?.Invoke($"Deleting file: {videoPath}");
            fs.Delete(videoPath);
            foreach (string sidecarPath in checkedSidecars) {
                log?.Invoke($"Deleting file: {sidecarPath}");
                fs.Delete(sidecarPath);
            }
        }
    }
}
