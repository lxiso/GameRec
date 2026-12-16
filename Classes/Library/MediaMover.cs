using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RePlays.Library {
    public sealed class MoveResult {
        public bool Ok { get; set; }
        public string NewRel { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
    }

    // a video and the files next to it (picture, metadata, the copies of an unreadable metadata) moved to the folder of
    // another game, inside the same recordings folder. Everything is looked at by the guard before and again right before
    // each move, the sidecars go first and the video last, and a failure puts back what was already moved
    public static class MediaMover {
        static readonly string[] SidecarExtensions = [".jpg", ".webp", ".png", ".metadata", ".metadata.corrupt", ".metadata.corrupt.1", ".metadata.corrupt.2", ".metadata.corrupt.3"];

        public static MoveResult MoveToGame(GuardedPath media, string game, IFileOps fs, Action<string> log = null) {
            string cleanGame = GameNames.Sanitize(game);
            if (cleanGame == null) return Fail("InvalidGame", "that is not a name for a folder");

            int slash = media.Relative.LastIndexOf('/');
            string sourceDirectoryRel = slash < 0 ? "" : media.Relative.Substring(0, slash + 1);
            string fileName = media.Relative.Substring(slash + 1);
            string stem = Path.GetFileNameWithoutExtension(fileName);
            string extension = Path.GetExtension(fileName);

            string destinationDirectoryRel = cleanGame + "/";
            if (!media.TryResolveUnderRoot(cleanGame + "/" + fileName, out var probe, out string detail).Equals(PathRejection.None))
                return Fail("PathRefused", detail);
            string destinationDirectory = Path.GetDirectoryName(probe.FullPath);
            if (!GuardedSidecar.EnsureDirectory(media.Root, destinationDirectory, log)) return Fail("PathRefused", "the folder of the game cannot be used");

            // a name that is taken gets a number before its suffix; the files next to it follow the new name
            string newName = NameCollision.Next(fileName, candidate => File.Exists(Path.Combine(destinationDirectory, candidate)));
            string newStem = Path.GetFileNameWithoutExtension(newName);

            var plan = new List<(GuardedPath from, GuardedPath to)>();
            foreach (string ext in SidecarExtensions) {
                string fromRel = sourceDirectoryRel + ".thumbs/" + stem + ext;
                if (media.TryResolveUnderRoot(fromRel, out var from, out _) != PathRejection.None) continue; // a .thumbs that is a link: left alone
                if (!fs.Exists(from.FullPath)) continue;
                if (media.TryResolveUnderRoot(destinationDirectoryRel + ".thumbs/" + newStem + ext, out var to, out string toDetail) != PathRejection.None)
                    return Fail("PathRefused", toDetail);
                plan.Add((from, to));
            }
            if (plan.Count > 0 && !GuardedSidecar.EnsureDirectory(media.Root, Path.Combine(destinationDirectory, ".thumbs"), log))
                return Fail("PathRefused", "the thumbs folder of the game cannot be used");
            if (media.TryResolveUnderRoot(destinationDirectoryRel + newName, out var mediaTo, out string mediaDetail) != PathRejection.None) return Fail("PathRefused", mediaDetail);
            plan.Add((media, mediaTo)); // the video last

            var done = new List<(GuardedPath from, GuardedPath to)>();
            try {
                foreach (var (from, to) in plan) {
                    string source = from.Revalidate().FullPath;
                    string target = to.Revalidate().FullPath;
                    if (fs.Exists(target)) throw new IOException("the destination appeared");
                    fs.Move(source, target, overwrite: false);
                    done.Add((from, to));
                }
            }
            catch (Exception e) {
                // put back what was moved, the video first if it got that far
                bool stuck = false;
                foreach (var (from, to) in Enumerable.Reverse(done)) {
                    try {
                        fs.Move(to.FullPath, from.FullPath, overwrite: false);
                    }
                    catch (Exception back) {
                        stuck = true;
                        log?.Invoke($"Could not put back '{to.Relative}': {back.Message}");
                    }
                }
                return Fail(e is MediaPathException ? "PathRefused" : "IoError", e.Message + (stuck ? " (some files could not be put back)" : ""));
            }
            return new MoveResult { Ok = true, NewRel = destinationDirectoryRel + newName };
        }

        static MoveResult Fail(string code, string message) => new() { Ok = false, Code = code, Message = message };
    }
}
