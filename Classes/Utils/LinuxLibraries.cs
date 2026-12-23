#if !WINDOWS
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

namespace RePlays.Utils {
    // The names that the code imports ("libgtk-3") only exist as such where the development packages are installed. A normal
    // system has the versioned files, and which WebKitGTK it has depends on its age: recent distributions only carry the 4.1,
    // which has the same functions as the 4.0 for what is used here
    public static class LinuxLibraries {
        static readonly Dictionary<string, string[]> Versioned = new() {
            ["libgtk-3"] = ["libgtk-3.so.0"],
            ["libwebkit2gtk-4.0.so"] = ["libwebkit2gtk-4.1.so.0", "libwebkit2gtk-4.0.so.37"],
            ["libayatana-appindicator3"] = ["libayatana-appindicator3.so.1"],
            ["libX11"] = ["libX11.so.6"],
        };

        // asked only when the usual search found nothing
        public static void Register() {
            AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, name) => {
                if (!Versioned.TryGetValue(name, out var files)) return IntPtr.Zero;
                foreach (string file in files) {
                    if (NativeLibrary.TryLoad(file, out IntPtr handle)) return handle;
                }
                return IntPtr.Zero;
            };
        }
    }
}
#endif
