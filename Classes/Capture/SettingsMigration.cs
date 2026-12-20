using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace RePlays.Capture {
    public sealed record MigrationResult(bool Changed, int FromVersion, int ToVersion);

    // the shape of userSettings.json over the versions. v1 is every file written before this
    // field existed (the auto highlights of stage 1 included). v2 adds the per game profiles, the
    // clip shortcuts and the capture policy fields; all of them have defaults that reproduce what
    // v1 did, so the step only stamps the version and nothing is moved or renamed. v3 adds storageSettings.library (the
    // library of stage 3): absent it means its defaults, and the folders of the extraVideoSaveDir list, which nothing ever
    // read, become folders the library only reads (extraVideoSaveDir itself stays in the file for the builds before)
    public static class SettingsMigration {
        public const int CurrentVersion = 3;
        public const string VersionKey = "schemaVersion";

        // sections that a settings page of an older build does not know about. An update from the UI
        // that lacks them must not turn them back into defaults
        public static readonly string[] PreservedSections = ["gameProfiles", "clipHotkeys", "highlightSettings"];

        // the same for a section inside another one (the storage settings page does not know the library's)
        public static readonly (string Parent, string Section)[] PreservedNested = [("storageSettings", "library")];

        public static int VersionOf(JsonObject root) {
            if (root != null && root[VersionKey] is JsonValue v && v.TryGetValue<int>(out int n) && n > 0) return n;
            return 1;
        }

        public static MigrationResult Apply(JsonObject root) {
            int from = VersionOf(root);
            if (from >= CurrentVersion) return new MigrationResult(false, from, from);
            // v1 -> v2: nothing is rewritten, the new sections are created with their defaults on load
            // v2 -> v3: the same, plus the extra folders (never read until now) as read-only roots of the library
            if (from < 3) MigrateExtraFolders(root);
            root[VersionKey] = CurrentVersion;
            return new MigrationResult(true, from, CurrentVersion);
        }

        static void MigrateExtraFolders(JsonObject root) {
            if (root["storageSettings"] is not JsonObject storage || storage["library"] != null) return;
            if (storage["extraVideoSaveDir"] is not JsonArray extra) return;
            var roots = new JsonArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonNode node in extra) {
                string path = node is JsonValue v && v.TryGetValue<string>(out var s) ? s?.Trim() : null;
                if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;
                // read only (watch off) because nothing about these folders was ever promised, and a folder that was typed into a
                // list must never become one the application can empty
                roots.Add(new JsonObject {
                    ["id"] = "r_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant()))).Substring(0, 8).ToLowerInvariant(),
                    ["path"] = path,
                    ["label"] = path.TrimEnd('/', '\\').Split('/', '\\').Last(),
                    ["enabled"] = true,
                    ["watch"] = false,
                    ["recursive"] = true,
                    ["gameFrom"] = "parentFolder",
                    ["stableSeconds"] = 5,
                });
            }
            if (roots.Count > 0) storage["library"] = new JsonObject { ["roots"] = roots };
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
            foreach (var (parent, section) in PreservedNested) {
                if (incoming[parent] is not JsonObject incomingParent || current[parent] is not JsonObject currentParent) continue;
                if (incomingParent.ContainsKey(section) && incomingParent[section] != null) continue;
                if (currentParent[section] is JsonNode node) {
                    incomingParent[section] = node.DeepClone();
                    kept++;
                }
            }
            return kept;
        }

        // the watched folders are written only by the Roots* messages (the host checks them): whatever the generic save carries
        // in storageSettings.library.roots, a stale copy or a client that skips the validation, is replaced by what is saved now.
        // Returns true when the incoming settings were changed
        public static bool PreserveHostOwned(JsonObject incoming, JsonObject current) {
            if (incoming == null || current == null) return false;
            if (incoming["storageSettings"] is not JsonObject storage) return false;
            var currentRoots = (current["storageSettings"] as JsonObject)?["library"] is JsonObject currentLibrary ? currentLibrary["roots"] : null;
            if (storage["library"] is not JsonObject library) {
                if (storage["library"] == null && currentRoots == null) return false;
                // not an object: nothing in it can be trusted, so only the host's folders are kept
                library = new JsonObject();
                storage["library"] = library;
            }
            string before = library["roots"]?.ToJsonString();
            string after = currentRoots?.ToJsonString();
            if (before == after) return false;
            if (currentRoots == null) library.Remove("roots");
            else library["roots"] = currentRoots.DeepClone();
            return true;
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