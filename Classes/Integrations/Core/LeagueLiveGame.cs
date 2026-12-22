using RePlays.Highlights;
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace RePlays.Integrations {
    // what one answer of the Live Client Data API says of the player. Win is null while the match goes on
    public sealed record LeagueReading(double GameTime, Cs2Stats Stats, string Champion, bool Ended, bool? Win);

    public static class LeagueLiveGame {
        // null: nothing to take from this answer (still loading, watching a match, or a text that is not what is expected),
        // which says nothing of the next one
        public static LeagueReading Read(string json) {
            try {
                using var doc = JsonDocument.Parse(json);
                return Read(doc.RootElement);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentNullException) {
                return null;
            }
        }

        static LeagueReading Read(JsonElement root) {
            bool started = false, ended = false;
            bool? win = null;
            foreach (var ev in root.GetProperty("events").GetProperty("Events").EnumerateArray()) {
                string name = Text(ev, "EventName");
                if (name == "GameStart") started = true;
                if (name != "GameEnd") continue;
                ended = true;
                win = Text(ev, "Result") switch { "Win" => true, "Lose" => false, _ => null };
            }
            if (!started) return null;

            var active = root.GetProperty("activePlayer");
            foreach (var player in root.GetProperty("allPlayers").EnumerateArray()) {
                if (!SamePlayer(active, player)) continue;
                var scores = player.GetProperty("scores");
                var stats = new Cs2Stats(scores.GetProperty("kills").GetInt32(), scores.GetProperty("assists").GetInt32(), scores.GetProperty("deaths").GetInt32());
                string champion = Text(player, "rawChampionName")?.Replace("game_character_displayname_", "").Replace("FiddleSticks", "Fiddlesticks");
                double time = root.TryGetProperty("gameData", out var data) && data.TryGetProperty("gameTime", out var t) ? t.GetDouble() : 0;
                return new LeagueReading(time, stats, champion, ended, win);
            }
            return null;
        }

        // the documented sample only has summonerName; the game of today also sends riotId (name#tag), which is the one that
        // tells two players of the same name apart
        static bool SamePlayer(JsonElement active, JsonElement player) {
            foreach (string field in new[] { "riotId", "summonerName" }) {
                string a = Text(active, field), b = Text(player, field);
                if (!string.IsNullOrEmpty(a) && !string.IsNullOrEmpty(b)) return a == b;
            }
            return false;
        }

        static string Text(JsonElement of, string field) =>
            of.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    public sealed record LeagueObservation(bool NewMatch, bool JustEnded, int MatchSeq, IReadOnlyList<Cs2StatEvent> Events, IReadOnlyList<string> Anomalies);

    // the events out of the readings of a recording, which may have more than one match. The first reading of a match is only
    // what the next one is compared with: a recording that begins with the match going on has no event for what came before
    public sealed class LeagueMatchTracker {
        // the clock of the match only goes forward; a little less than before is not another match
        const double ClockSlack = 5;

        LeagueReading last;
        int seq;

        public static string EventId(int matchSeq, string type, int counter) => $"lol:m{matchSeq}:{type}#{counter}";

        public LeagueObservation Observe(LeagueReading now) {
            var before = last;
            last = now;
            if (before == null) return new(false, now.Ended, seq, [], []);
            if (now.GameTime < before.GameTime - ClockSlack || Cs2StatDiff.IsNewMatch(before.Stats, now.Stats) || (before.Ended && !now.Ended)) {
                seq++;
                return new(true, now.Ended, seq, [], []);
            }
            var events = Cs2StatDiff.Diff(before.Stats, now.Stats, out var anomalies);
            return new(false, now.Ended && !before.Ended, seq, events, anomalies);
        }
    }
}
