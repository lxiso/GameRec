namespace RePlays.Identity {
    // what makes GameRec an app of its own next to RePlays, the project it was made from: its name, its repository, and
    // everything on the machine that only one app can hold at a time. Both can be installed and open together, so none of
    // these may be the value RePlays uses.
    // The namespaces, the executable (RePlays.exe) and the replays.app host of the interface keep the old name: nobody
    // sees the first, shortcuts point to the second, and what the interface stored is kept under the third
    public static class AppIdentity {
        public const string Name = "GameRec";

        // releases are read from here, so an installed copy can only ever be updated to another GameRec
        public const string RepositoryUrl = "https://github.com/lxiso/GameRec";
        const string DetectionsPath = "Resources/detections/";

        // sent to the services outside. The user agent of the interface is another one (RePlays/WebView, see Messages)
        public const string UserAgent = Name;

        public const string InstanceMutex = @"Global\GameRec";
        // RePlays uses 3333, 3001 and 1337
        public const int InstancePort = 3334;
        // also in ClientApp/src/helpers/messenger.ts
        public const int WebServerPort = 3011;
        // also in Resources/cs2.cfg
        public const int Cs2Port = 1338;

        // the folder inside AppData/Roaming of an installed copy, and the one of an installed RePlays
        public const string DataFolder = "GameRec";
        public const string RePlaysDataFolder = "RePlays";

        public static string DetectionsApiUrl(string file) =>
            "https://api.github.com/repos/lxiso/GameRec/contents/" + DetectionsPath + file;

        public static string DetectionsDownloadUrl(string file) =>
            "https://raw.githubusercontent.com/lxiso/GameRec/main/" + DetectionsPath + file;
    }
}
