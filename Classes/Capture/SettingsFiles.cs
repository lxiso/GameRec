using System;
using System.IO;

namespace RePlays.Capture {
    // the file operations the settings need, so that the ways they fail can be tested
    public interface IFileOps {
        bool Exists(string path);
        string ReadAllText(string path);
        void WriteAllText(string path, string content);
        void Move(string source, string destination, bool overwrite);
        // swaps the destination for the source in one step, the destination staying whole if it fails
        void Replace(string source, string destination);
        void Copy(string source, string destination, bool overwrite);
        void Delete(string path);
        // the content as it is on the disk, for what is read as UTF-8 and need not be made into a text first. What has no better
        // way to read it gives the text it reads, as UTF-8
        byte[] ReadAllBytes(string path) => new System.Text.UTF8Encoding(false).GetBytes(ReadAllText(path));
    }

    public sealed class DiskFileOps : IFileOps {
        public static readonly DiskFileOps Instance = new();
        public bool Exists(string path) => File.Exists(path);
        public string ReadAllText(string path) => File.ReadAllText(path);
        public byte[] ReadAllBytes(string path) => File.ReadAllBytes(path);
        public void WriteAllText(string path, string content) => File.WriteAllText(path, content);
        public void Move(string source, string destination, bool overwrite) => File.Move(source, destination, overwrite);
        public void Replace(string source, string destination) => File.Replace(source, destination, null);
        public void Copy(string source, string destination, bool overwrite) => File.Copy(source, destination, overwrite);
        public void Delete(string path) => File.Delete(path);
    }

    public enum AsideResult { Moved, Copied, Failed }

    public static class SettingsFiles {
        // how long to wait before each new try to put a file in place: another program (an antivirus, an indexer) that opens
        // what was just written lets go of it in a moment
        static readonly int[] RetryAfterMs = [40, 120, 300];

        // writes the content next to the file and puts it in place in one step. The file that was there is
        // never deleted first: when anything fails it is still there as it was. Returns false (and says why
        // through log) when the new content could not be put in place
        public static bool WriteAtomic(IFileOps fs, string path, string content, Action<string> log = null) {
            string temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            try {
                fs.WriteAllText(temp, content);
                if (fs.Exists(path)) {
                    for (int attempt = 0; ; attempt++) {
                        try {
                            PutInPlace(fs, temp, path, log);
                            break;
                        }
                        catch (Exception e) when (attempt < RetryAfterMs.Length && (e is IOException or UnauthorizedAccessException) && fs.Exists(temp)) {
                            System.Threading.Thread.Sleep(RetryAfterMs[attempt]);
                        }
                    }
                }
                else {
                    fs.Move(temp, path, overwrite: false);
                }
                return true;
            }
            catch (Exception e) {
                log?.Invoke($"Could not write {path}, the previous file was kept: {e.Message}");
                return false;
            }
            finally {
                try {
                    if (fs.Exists(temp)) fs.Delete(temp);
                }
                catch (Exception) {
                    // a temporary file that stays is only clutter
                }
            }
        }

        static void PutInPlace(IFileOps fs, string temp, string path, Action<string> log) {
            try {
                fs.Replace(temp, path);
            }
            catch (Exception replaceError) {
                // Replace is not available everywhere (some file systems, some network drives): a rename
                // over the old file is the fallback, and it is atomic where it is supported
                log?.Invoke($"Could not replace {path} in one step ({replaceError.Message}), renaming over it");
                fs.Move(temp, path, overwrite: true);
            }
        }

        // keeps an unreadable file under another name; never deletes it. When it can be neither moved nor
        // copied the result is Failed and the file is still where it was
        public static AsideResult SetAside(IFileOps fs, string path, string aside, Action<string> log = null) {
            try {
                fs.Move(path, aside, overwrite: false);
                return AsideResult.Moved;
            }
            catch (Exception moveError) {
                log?.Invoke($"Could not move the unreadable settings aside ({moveError.Message}), trying a copy");
            }
            try {
                fs.Copy(path, aside, overwrite: false);
                return AsideResult.Copied;
            }
            catch (Exception copyError) {
                log?.Invoke($"Could not copy the unreadable settings either ({copyError.Message})");
                return AsideResult.Failed;
            }
        }
    }
}