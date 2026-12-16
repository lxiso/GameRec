using System;
using System.IO;

namespace RePlays.Web {
    // the folder the local server serves the interface from. When the built interface is not there the answer is an empty
    // folder, never the folder of the recordings: that one is served only under the token
    public static class WebRootPolicy {
        public static string Choose(string interfaceDirectory, Func<string, bool> exists, string emptyDirectory) {
            return exists(interfaceDirectory) ? interfaceDirectory : emptyDirectory;
        }

        public static string EmptyDirectory(string parent) {
            string path = Path.Combine(parent, "empty-webroot");
            Directory.CreateDirectory(path);
            return path;
        }
    }
}
