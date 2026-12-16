using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace RePlays.Capture {
    public sealed record MigrationResult(bool Changed, int FromVersion, int ToVersion);

    // the shape of userSettings.json over the versions. v1 is every file written before this
    // field existed (the auto highlights of stage 1 included). v2 adds the per game profiles, the
    // clip shortcuts and the capture policy fields; all of them have defaults that reproduce what
    // v1 did, so the step only stamps the version and nothing is moved or renamed
    public static class SettingsMigration {
        public const int CurrentVersion = 2;
        public const string VersionKey = "schemaVersion";

        // sections that a settings page of an older build does not know about. An update from the UI
        // that lacks them must not turn them back into defaults
        public static readonly string[] PreservedSections = ["gameProfiles", "clipHotkeys", "highlightSettings"];

        public static int VersionOf(JsonObject root) {
            if (root != null && root[VersionKey] is JsonValue v && v.TryGetValue<int>(out int n) && n > 0) return n;
            return 1;
        }

        public static MigrationResult Apply(JsonObject root) {
            int from = VersionOf(root);
            if (from >= CurrentVersion) return new MigrationResult(false, from, from);
            // v1 -> v2: nothing is rewritten, the new sections are created with their defaults on load
            root[VersionKey] = CurrentVersion;
            return new MigrationResult(true, from, CurrentVersion);
        }

        // sections the incoming settings do not carry are taken from what is saved now
        public static int PreserveAbsent(JsonObject incoming, JsonObject current) {
            int kept = 0;
            if (incoming == null || current == null) return 0;
            foreach (string section in PreservedSections) {
                if (incoming.ContainsKey(section) && incoming[section] != null) continue;
                if (current[section] is JsonNode node) {
                    incoming[section] = node.DeepClone();
                    kept++;
                }
            }
            return kept;
        }

        // the junk a file system can leave after the last closing bracket
        public static string TrimTrailingJunk(string content) {
            int end = content?.LastIndexOf('}') ?? -1;
            return end == -1 ? content : content[..(end + 1)];
        }

        public static string CorruptFileName(string path, DateTime now) => path + ".corrupt-" + now.ToString("yyyyMMdd-HHmmss");

        public static string BackupFileName(string path, int fromVersion) {
            int dot = path.LastIndexOf('.');
            return (dot > 0 ? path[..dot] : path) + ".v" + fromVersion + ".bak";
        }
    }
}