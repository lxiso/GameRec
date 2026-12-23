using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Integrations {
    // Street Brawl is played in rounds, and the game clock stands still for a few seconds between one and the next. The times of
    // the match data are on that clock, so an event of the fifth round is four breaks later in the video than its time says.
    // Measured on a real match (159532542): 20 s over four breaks, and each marker came 5 s early for each round before its own.
    public static class DeadlockRounds {
        // for when the log of the game does not have both ends of the match to measure it
        public const double UsualBreakS = 5;
        const double LongestBreakS = 15;
        // the wait and the shop between two rounds, for a round with no objective destroyed in the data
        const int UsualGapS = 90;

        // the game time each round starts at. The data only says how long each one was: the last ends with the match, and each one
        // before it ends when the last objective falls before the next one starts. Empty for a match without rounds
        public static IReadOnlyList<int> Starts(int matchDurationS, IReadOnlyList<int> roundDurationsS, IEnumerable<int> objectivesDestroyedS) {
            if (matchDurationS <= 0 || roundDurationsS == null || roundDurationsS.Count == 0) return [];
            var destroyed = (objectivesDestroyedS ?? []).Where(t => t > 0).ToList();
            var starts = new int[roundDurationsS.Count];
            int end = matchDurationS;
            for (int i = starts.Length - 1; i >= 0; i--) {
                starts[i] = Math.Max(0, end - roundDurationsS[i]);
                int next = starts[i];
                end = destroyed.Where(t => t <= next).DefaultIfEmpty(Math.Max(0, next - UsualGapS)).Max();
            }
            return starts;
        }

        // seconds each break holds the clock: what the match lasted beyond its own clock, shared by the breaks. A share that cannot
        // be a break (the log was cut, the anchor is of something else) is not used
        public static double BreakSeconds(int rounds, double? driftS) {
            if (rounds < 2) return 0;
            if (driftS is not double drift) return UsualBreakS;
            double share = drift / (rounds - 1);
            return share >= 0 && share <= LongestBreakS ? share : UsualBreakS;
        }

        // how much later than its game time an event is
        public static double Delay(int gameTimeS, IReadOnlyList<int> starts, double breakS) =>
            breakS * starts.Skip(1).Count(start => start <= gameTimeS);
    }
}
