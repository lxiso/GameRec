using System;

namespace RePlays.Integrations {
    // where the game reads the file that makes it report its state, from the path of its executable
    public static class Cs2ConfigPath {
        // the game reads every file of this kind, so the one of RePlays stays next to it. The former name of the app
        // is kept: with another one, a game that already has this file would report everything twice
        const string FileName = "gamestate_integration_gamerec.cfg";

        // null when the path is not one of a Counter-Strike installation
        public static string From(string exe) {
            if (string.IsNullOrWhiteSpace(exe)) return null;
            string path = exe.Replace('/', '\\');
            // CS2 is <game>\bin\win64\cs2.exe with its files in <game>\csgo; CS:GO is <root>\csgo.exe with them in <root>\csgo
            foreach (string tail in new[] { @"\bin\win64\cs2.exe", @"\csgo.exe" }) {
                if (path.EndsWith(tail, StringComparison.OrdinalIgnoreCase)) return path[..^tail.Length] + @"\csgo\cfg\" + FileName;
            }
            return null;
        }
    }
}
