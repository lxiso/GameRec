using RePlays.Capture;

namespace RePlays.Library {
    // a video swapped for another one made from it (the compressed copy). Both ends are checked again right before, the
    // destination as well as the source, and the original is overwritten by the move: if the move fails the original is
    // still there (it used to be deleted first)
    public static class MediaReplacer {
        public static void Replace(GuardedPath original, GuardedPath replacement, IFileOps fs) {
            string source = replacement.Revalidate().FullPath;
            string target = original.Revalidate().FullPath;
            fs.Move(source, target, overwrite: true);
        }
    }
}
