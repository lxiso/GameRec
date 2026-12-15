using System.Collections.Generic;

namespace RePlays.Highlights {
    public readonly record struct Cs2Stats(int Kills, int Assists, int Deaths);

    public readonly record struct Cs2StatEvent(string Type, int Counter);

    // turns two consecutive match_stats readings into events. A reading that went up by n yields n
    // events (the game state can skip a value between two posts), each with the counter it reached
    public static class Cs2StatDiff {
        // more than this for one counter in a single update cannot be play (a round has a handful
        // of kills at most, and updates come several times a second): it is a malformed or hostile
        // post to the local listener, reported as an anomaly and turned into no events at all
        public const int MaxEventsPerUpdate = 10;

        // oldStats is null before the first reading of a recording: that reading is only a baseline
        public static List<Cs2StatEvent> Diff(Cs2Stats? oldStats, Cs2Stats newStats) {
            return Diff(oldStats, newStats, out _);
        }

        public static List<Cs2StatEvent> Diff(Cs2Stats? oldStats, Cs2Stats newStats, out List<string> anomalies) {
            var events = new List<Cs2StatEvent>();
            anomalies = new List<string>();
            if (oldStats == null) return events;
            Add(events, anomalies, HighlightEventTypes.Kill, oldStats.Value.Kills, newStats.Kills);
            Add(events, anomalies, HighlightEventTypes.Assist, oldStats.Value.Assists, newStats.Assists);
            Add(events, anomalies, HighlightEventTypes.Death, oldStats.Value.Deaths, newStats.Deaths);
            return events;
        }

        // the stats are cumulative for a match, so a lower value means a new match began
        public static bool IsNewMatch(Cs2Stats? oldStats, Cs2Stats newStats) {
            return oldStats != null &&
                (newStats.Kills < oldStats.Value.Kills ||
                 newStats.Assists < oldStats.Value.Assists ||
                 newStats.Deaths < oldStats.Value.Deaths);
        }

        public static string EventId(int matchSeq, string type, int counter) {
            return $"cs2:m{matchSeq}:{type}#{counter}";
        }

        private static void Add(List<Cs2StatEvent> events, List<string> anomalies, string type, int oldValue, int newValue) {
            // long: the difference of two ints can overflow an int
            long delta = (long)newValue - oldValue;
            if (delta <= 0) return;
            if (delta > MaxEventsPerUpdate) {
                anomalies.Add($"{type} went from {oldValue} to {newValue} in one update, ignored");
                return;
            }
            for (int counter = oldValue + 1; counter <= newValue; counter++) {
                events.Add(new Cs2StatEvent(type, counter));
            }
        }
    }
}
