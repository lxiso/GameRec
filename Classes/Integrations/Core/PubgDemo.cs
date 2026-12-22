using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace RePlays.Integrations {
    public sealed record PubgMatch(long StartUnixMs, string Player);
    public sealed record PubgEvent(string By, string Victim, int AtMs);

    // the texts of a PUBG replay folder: PUBG.replayinfo and events\groggy*, events\kill*. Null for what cannot be read
    public static class PubgDemo {
        public static PubgMatch ReadMatch(string text) => Try(() => {
            using var doc = JsonDocument.Parse(Json(text));
            string player = doc.RootElement.GetProperty("RecordUserNickName").GetString();
            long start = doc.RootElement.GetProperty("Timestamp").GetInt64();
            return string.IsNullOrEmpty(player) || start <= 0 ? null : new PubgMatch(start, player);
        });

        public static PubgEvent ReadEvent(string text) => Try(() => {
            using var doc = JsonDocument.Parse(Json(text));
            int at = doc.RootElement.GetProperty("time1").GetInt32();
            using var data = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(doc.RootElement.GetProperty("data").GetString())));
            // by position: the names of the fields change with every patch of the game
            var fields = data.RootElement.EnumerateObject().Select(p => p.Value).ToList();
            return fields.Count < 4 ? null : new PubgEvent(fields[1].ToString(), fields[3].ToString(), at);
        });

        // the moments the player brought somebody down. Who was knocked down first is counted there and not again at the kill
        public static List<DateTime> Moments(PubgMatch match, IEnumerable<PubgEvent> downs, IEnumerable<PubgEvent> kills) {
            var moments = new List<DateTime>();
            var downed = new HashSet<string>();
            bool Mine(PubgEvent e) => e.By == match.Player && e.Victim != match.Player;
            foreach (var down in downs.Where(Mine)) {
                downed.Add(down.Victim);
                moments.Add(At(match, down));
            }
            foreach (var kill in kills.Where(Mine)) {
                if (downed.Add(kill.Victim)) moments.Add(At(match, kill));
            }
            moments.Sort();
            return moments;
        }

        static DateTime At(PubgMatch match, PubgEvent e) => DateTimeOffset.FromUnixTimeMilliseconds(match.StartUnixMs + e.AtMs).LocalDateTime;

        // the files have a few bytes before and after the json
        static string Json(string text) {
            int start = text.IndexOf('{'), end = text.LastIndexOf('}');
            return start < 0 || end < start ? throw new FormatException() : text[start..(end + 1)];
        }

        static T Try<T>(Func<T> read) where T : class {
            try {
                return read();
            }
            catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or KeyNotFoundException or ArgumentException or NullReferenceException) {
                return null;
            }
        }
    }
}
