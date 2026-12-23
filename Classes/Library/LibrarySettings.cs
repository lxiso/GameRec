using System.Collections.Generic;

namespace RePlays.Library {
    // the settings of the library, in userSettings.json under storageSettings.library. Absent means these defaults. The names
    // are lower camel case, as the other settings have them
    public class LibraryRootSetting {
        public string id { get; set; }
        public string path { get; set; }
        public string label { get; set; }
        public bool enabled { get; set; } = true;
        public bool watch { get; set; }
        public bool recursive { get; set; } = true;
        // parentFolder | fixed | unassigned
        public string gameFrom { get; set; } = "parentFolder";
        public string fixedGame { get; set; }
        public int stableSeconds { get; set; } = 5;
    }

    public class TrashSettings {
        public bool enabled { get; set; } = true;
        public int retentionDays { get; set; } = 14;
        // -1: no limit
        public int maxSizeGb { get; set; } = -1;
    }

    public class RetentionSettings {
        public bool protectAlbumItems { get; set; }
        public bool includeAutoClips { get; set; }
        public int writeGuardMinutes { get; set; } = 10;
    }

    public class ImportSettings {
        // reference | copy
        public string defaultMode { get; set; } = "reference";
        public bool pauseWhileRecording { get; set; } = true;
        public int copyReserveGb { get; set; } = 2;
        // how a video that stays where it is (a reference) is given to the interface: server (the local web server, with the
        // token; the default) or file (a file:// address, only in the release build on Windows, where the interface is the
        // application's own webview). See ExternalMediaPolicy
        public string externalMediaUri { get; set; } = ExternalMediaPolicy.ServerMode;
    }

    public class LibrarySettings {
        public List<LibraryRootSetting> roots { get; set; } = new();
        public TrashSettings trash { get; set; } = new();
        public RetentionSettings retention { get; set; } = new();
        public ImportSettings import { get; set; } = new();
        public int watchIntervalMinutes { get; set; } = 5;
    }

    // what the user's settings say, as the policy of the cleanup: the three settings the application has always had, and the
    // library's own (trash, albums, auto clips, how long a new file is left alone)
    public static class RetentionPolicyFactory {
        public static RetentionPolicy From(bool autoManageSpace, int manageSpaceLimitGb, int manageTimeLimitDays, LibrarySettings library) {
            library ??= new LibrarySettings();
            return new RetentionPolicy {
                AutoManageSpace = autoManageSpace,
                ManageSpaceLimitGb = manageSpaceLimitGb,
                ManageTimeLimitDays = manageTimeLimitDays,
                ProtectAlbumItems = library.retention?.protectAlbumItems ?? false,
                IncludeAutoClips = library.retention?.includeAutoClips ?? false,
                WriteGuardMinutes = library.retention?.writeGuardMinutes ?? 10,
                TrashEnabled = library.trash?.enabled ?? true,
                TrashRetentionDays = library.trash?.retentionDays ?? 14,
                TrashMaxSizeGb = library.trash?.maxSizeGb ?? -1,
            };
        }
    }
}
