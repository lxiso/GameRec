using System.Collections.Generic;

namespace RePlays.Highlights {
    // Ignored: the update had no usable phase (a partial game state) and changed nothing.
    // Previous is the baseline the update was compared with, before any reset; Current is the
    // reading of a live update of the player, null otherwise
    public sealed record Cs2Observation(
        bool Ignored,
        bool PhaseChanged,
        bool NewMatch,
        int MatchSeq,
        Cs2Stats? Previous,
        Cs2Stats? Current,
        IReadOnlyList<Cs2StatEvent> Events,
        IReadOnlyList<string> Anomalies);

    // the identity of the match behind the event ids, and the events themselves, from the
    // sequence of game state updates. No IO and no clock.
    //
    // assumptions about the game state (not checked against a running game): map.phase goes
    // warmup, live, intermission (half time), live, gameover; match_stats counts for the whole
    // match and starts over with the next one, possibly already in a post that is not live.
    //
    //  - Events only come from "live" updates of the player (the stats of a spectated player or
    //    of another phase are not read), so a phase change alone never produces an event.
    //  - Every live period after one that ended starts a new identity (matchSeq), whether the
    //    counters were reset or not: it is only an id, and two periods of one match just get
    //    different ids for different counters. This is what keeps "Kill#1" of two consecutive
    //    games apart even when the counters were already zeroed by a post outside "live".
    //  - A counter that went down inside a live period also means a new match; when the period
    //    just began it is the same change and the identity moves only once.
    //  - After a reset the first reading is only a baseline.
    public sealed class Cs2MatchTracker {
        private string phase;
        private bool liveSeen;
        private Cs2Stats? baseline;

        public int MatchSeq { get; private set; }

        public Cs2Observation Observe(string newPhase, Cs2Stats? liveStats) {
            if (string.IsNullOrEmpty(newPhase)) {
                return new Cs2Observation(true, false, false, MatchSeq, baseline, null, [], []);
            }

            bool phaseChanged = newPhase != phase;
            bool enteredLive = newPhase == "live" && phase != "live";
            bool newMatch = false;
            if (enteredLive && liveSeen) {
                MatchSeq++;
                newMatch = true;
            }
            if (newPhase == "live") liveSeen = true;
            phase = newPhase;

            if (newPhase != "live" || liveStats == null) {
                return new Cs2Observation(false, phaseChanged, newMatch, MatchSeq, baseline, null, [], []);
            }

            var current = liveStats.Value;
            var previous = baseline;
            var events = new List<Cs2StatEvent>();
            List<string> anomalies = [];
            if (Cs2StatDiff.IsNewMatch(previous, current)) {
                // the counters went down: a new match, counted once even if the period just began
                if (!newMatch) MatchSeq++;
                newMatch = true;
            }
            else {
                events = Cs2StatDiff.Diff(previous, current, out anomalies);
            }
            baseline = current;
            return new Cs2Observation(false, phaseChanged, newMatch, MatchSeq, previous, current, events, anomalies);
        }
    }
}
