using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Capture {
    // what the recording mode of a game says about starting by itself. The mode is the one of the profile of
    // the game that was detected (its override when it has one, the global mode otherwise), so it is
    // decided after the game is known and not from the global settings
    public static class RecordingModePolicy {
        public static readonly string[] Modes = ["automatic", "whitelist", "manual", "off"];

        public static bool IsKnown(string mode) => mode != null && Modes.Contains(mode);

        // an override that is not a mode is ignored, like any other value the profile cannot use
        public static string Effective(string globalMode, ProfileOverrides overrides) =>
            IsKnown(overrides?.recordingMode) ? overrides.recordingMode : globalMode;

        // the first name that has a profile decides: the title the detection gave, then the executable name
        // (the title an unknown game ends up with)
        public static string Effective(string globalMode, Func<string, ProfileOverrides> lookup, params string[] names) {
            foreach (string name in names) {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var o = lookup?.Invoke(name);
                if (IsKnown(o?.recordingMode)) return o.recordingMode;
            }
            return globalMode;
        }

        // what the shortcut may record, whatever the mode: anything but this app and the programs of Windows
        // (the desktop, the task manager), unless the user listed one of them
        public static bool ShortcutAdmits(string exe, bool userListed, bool isThisApp) =>
            !isThisApp && (userListed || exe == null || !exe.StartsWith(@"c:\windows\", StringComparison.OrdinalIgnoreCase));

        // whitelist mode only takes the games the user listed
        public static bool Admits(string effectiveMode, bool userWhitelisted) => effectiveMode != "whitelist" || userWhitelisted;

        // the modes that start the capture when the game shows up
        public static bool StartsByItself(string effectiveMode) => effectiveMode is "automatic" or "whitelist";
    }
}