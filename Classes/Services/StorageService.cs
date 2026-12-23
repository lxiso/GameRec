using RePlays.Library;
using RePlays.Utils;
using System;
using System.IO;
using static RePlays.Utils.Functions;

namespace RePlays.Services {
    public static class StorageService {
        // the cleanup that runs after a recording and at start: the library decides what goes (the settings the user has had
        // all along, and the trash that now stands between a session and its deletion) and carries it out
        public static void ManageStorage() {
            try {
                var result = GetLibraryService().RunRetention();
                Logger.WriteLine($"Managing space finished: {result.Trashed} moved to the trash, {result.Deleted} deleted, {result.Purged} purged");
            }
            catch (Exception e) {
                Logger.WriteLine($"Managing space failed: {e.Message}");
            }
        }

        public static double DirectorySize(DirectoryInfo d) {
            double size = 0;
            // Add file sizes.
            FileInfo[] fis = d.GetFiles();
            foreach (FileInfo fi in fis) {
                size += fi.Length;
            }
            // Add subdirectory sizes.
            DirectoryInfo[] dis = d.GetDirectories();
            foreach (DirectoryInfo di in dis) {
                size += DirectorySize(di);
            }
            return size;
        }
    }
}
