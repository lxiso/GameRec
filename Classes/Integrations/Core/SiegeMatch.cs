using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RePlays.Integrations {
    public sealed record SiegeEvent(bool IsKill, DateTime At);

    // the json r6-dissect writes of a match folder
    public static class SiegeMatch {
        const int QuickMatch = 1;

        // a round that cannot be read is left out, with the others kept. Null when the text is not a match at all.
        //
        // the feed counts down from the end of the round, and starts over at 45s when the defuser is planted: the kills after
        // that get a wrong time (https://github.com/redraskal/r6-dissect/issues/102)
        public static List<SiegeEvent> Read(string json, out int unreadableRounds) {
            unreadableRounds = 0;
            try {
                using var doc = JsonDocument.Parse(json);
                var events = new List<SiegeEvent>();
                foreach (var round in doc.RootElement.GetProperty("rounds").EnumerateArray()) {
                    try {
                        events.AddRange(ReadRound(round));
                    }
                    catch (Exception e) when (IsBadData(e)) {
                        unreadableRounds++;
                    }
                }
                return events;
            }
            catch (Exception e) when (IsBadData(e)) {
                return null;
            }
        }

        static List<SiegeEvent> ReadRound(JsonElement round) {
            string profile = Text(round, "recordingProfileID");
            string player = string.IsNullOrEmpty(profile) ? null
                : round.GetProperty("players").EnumerateArray().Where(p => Text(p, "profileID") == profile).Select(p => Text(p, "username")).FirstOrDefault();
            if (string.IsNullOrEmpty(player)) throw new FormatException("the player of the recording is not in the round");

            // the local time of the computer, written as if it were UTC
            var start = DateTime.SpecifyKind(round.GetProperty("timestamp").GetDateTimeOffset().DateTime, DateTimeKind.Unspecified);
            int length = round.GetProperty("matchType").GetProperty("id").GetInt32() == QuickMatch ? 195 : 225;

            var events = new List<SiegeEvent>();
            // a round without any event has null here
            if (!round.TryGetProperty("matchFeedback", out var feed) || feed.ValueKind != JsonValueKind.Array) return events;
            foreach (var entry in feed.EnumerateArray()) {
                if (TypeOf(entry) != "Kill") continue;
                bool kill = Text(entry, "username") == player, death = Text(entry, "target") == player;
                if (!kill && !death) continue;
                events.Add(new SiegeEvent(!death, start.AddSeconds(length - entry.GetProperty("timeInSeconds").GetDouble())));
            }
            return events;
        }

        // { "name": "Kill", "id": 0 } in the versions of today, "Kill" in the older ones
        static string TypeOf(JsonElement entry) {
            if (!entry.TryGetProperty("type", out var type)) return null;
            return type.ValueKind == JsonValueKind.Object ? Text(type, "name") : type.ValueKind == JsonValueKind.String ? type.GetString() : null;
        }

        static string Text(JsonElement of, string field) =>
            of.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        static bool IsBadData(Exception e) => e is JsonException or FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException;
    }

    // steamapps\libraryfolders.vdf: the folders Steam installs to, each with the ids of what is in it
    public static class SteamLibraries {
        public static string FolderWith(string vdf, string appId) {
            if (string.IsNullOrEmpty(vdf)) return null;
            // one piece for each library, so that one without apps does not take the apps of the next
            foreach (string library in Regex.Split(vdf, @"(?=""path""\s+"")").Skip(1)) {
                var path = Regex.Match(library, @"^""path""\s+""([^""]+)""");
                var apps = Regex.Match(library, @"""apps""\s*\{([^}]*)\}");
                if (!path.Success || !apps.Success) continue;
                // pairs of id and size: read as pairs, so that a size is never taken for an id
                if (Regex.Matches(apps.Groups[1].Value, @"""([^""]*)""\s+""[^""]*""").Any(pair => pair.Groups[1].Value == appId)) return path.Groups[1].Value.Replace(@"\\", @"\");
            }
            return null;
        }
    }
}
