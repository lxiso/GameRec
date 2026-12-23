using System;

namespace RePlays.Capture {
    // programs that a store installs next to the games and that are not games. The detections take everything under
    // steamapps/common for a game, and the downloaded list of non games is replaced by the one of the server, so what
    // it does not know is kept here. An entry of the user (Settings > Detection) still wins over this
    public static class KnownNonGames {
        // folders of steamapps/common
        private static readonly string[] SteamFolders = ["wallpaper_engine", "steamworks shared"];

        public static bool Contains(string executablePath) {
            string path = ExecutableMatcher.Normalize(executablePath);
            foreach (string folder in SteamFolders) {
                if (path.Contains("/steamapps/common/" + folder + "/", StringComparison.Ordinal)) return true;
            }
            return false;
        }
    }
}
