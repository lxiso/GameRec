using RePlays.Capture;
using System;

namespace RePlays.Library {
    public enum SidecarState { Missing, Valid, Invalid }

    // the .metadata files next to the videos. Nothing here deletes a sidecar: one that cannot be read is kept
    // aside under <name>.corrupt before anything is written over it, and when it cannot be kept it is not replaced
    public static class SidecarFiles {
        public const string CorruptSuffix = ".corrupt";

        // reads what is there without touching it. isValid says whether the text is a sidecar the app understands
        public static SidecarState Inspect(IFileOps fs, string path, Func<string, bool> isValid, out string text) {
            text = null;
            if (!fs.Exists(path)) return SidecarState.Missing;
            try {
                text = fs.ReadAllText(path);
                return isValid(text) ? SidecarState.Valid : SidecarState.Invalid;
            }
            catch (Exception) {
                // present but unreadable is as unusable as present but invalid, and is kept the same way
                return SidecarState.Invalid;
            }
        }

        // the sidecar as the parser reads it, or null when it is not there or the parser does not accept it (it throws or
        // gives null). The file is not touched either way
        public static T Read<T>(IFileOps fs, string path, Func<string, T> parse, Action<string> log = null) where T : class {
            if (!fs.Exists(path)) return null;
            try {
                T value = parse(fs.ReadAllText(path));
                if (value == null) log?.Invoke("the metadata file is empty or null, it was left as it is");
                return value;
            }
            catch (Exception e) {
                log?.Invoke($"the metadata file could not be read, it was left as it is: {e.Message}");
                return null;
            }
        }

        // copies the bytes of a sidecar that cannot be used to <path>.corrupt (.corrupt.1, .corrupt.2... when taken
        // by something else), never over an earlier copy. True when the bytes are safe, either copied now or already
        // identical to a copy that is there
        public static bool PreserveCorrupt(IFileOps fs, string path, Action<string> log = null) {
            try {
                string content = null;
                try {
                    content = fs.ReadAllText(path);
                }
                catch (Exception) {
                    // unreadable as text: the copy below is by bytes and does not need it
                }
                for (int i = 0; i < 100; i++) {
                    string aside = path + CorruptSuffix + (i == 0 ? "" : "." + i);
                    if (!fs.Exists(aside)) {
                        fs.Copy(path, aside, overwrite: false);
                        log?.Invoke($"Kept the unreadable sidecar as {aside}");
                        return true;
                    }
                    if (content != null && SameText(fs, aside, content)) return true;
                }
                log?.Invoke($"Too many preserved copies next to {path}, the sidecar was not replaced");
                return false;
            }
            catch (Exception e) {
                log?.Invoke($"Could not keep the unreadable sidecar {path}, it was not replaced: {e.Message}");
                return false;
            }
        }

        // the only way a sidecar is written: whole (atomic) and, when the one there cannot be used, only after its
        // bytes were kept. False when nothing was written; the file that was there is then as it was
        public static bool Write(IFileOps fs, string path, string content, Func<string, bool> isValid, Action<string> log = null) {
            var state = Inspect(fs, path, isValid, out string existing);
            if (state == SidecarState.Invalid && !string.IsNullOrWhiteSpace(existing ?? "x")) {
                if (!PreserveCorrupt(fs, path, log)) return false;
            }
            return SettingsFiles.WriteAtomic(fs, path, content, log);
        }

        static bool SameText(IFileOps fs, string path, string content) {
            try {
                return fs.ReadAllText(path) == content;
            }
            catch (Exception) {
                return false;
            }
        }
    }
}
