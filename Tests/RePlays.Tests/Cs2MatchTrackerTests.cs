using RePlays.Highlights;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class Cs2MatchTrackerTests {
        private static Cs2Stats S(int k, int a = 0, int d = 0) => new(k, a, d);

        private static string[] Ids(Cs2Observation o) =>
            o.Events.Select(e => Cs2StatDiff.EventId(o.MatchSeq, e.Type, e.Counter)).ToArray();

        [Fact]
        public void AKillInALiveMatchGetsTheFirstIdentityAndTheFirstReadingIsOnlyABaseline() {
            var t = new Cs2MatchTracker();
            Assert.Empty(t.Observe("warmup", null).Events);
            Assert.Empty(t.Observe("live", S(0)).Events);
            var kill = t.Observe("live", S(1));
            Assert.Equal(new[] { "cs2:m0:Kill#1" }, Ids(kill));
        }

        [Fact]
        public void TheSamePostTwiceOrAnUnchangedOneYieldsNoEventTheSecondTime() {
            var t = new Cs2MatchTracker();
            t.Observe("live", S(0));
            Assert.Single(t.Observe("live", S(1)).Events);
            Assert.Empty(t.Observe("live", S(1)).Events);
            Assert.Empty(t.Observe("live", S(1)).Events);
        }

        [Fact]
        public void APhaseChangeAloneNeverMakesAnEvent() {
            var t = new Cs2MatchTracker();
            t.Observe("live", S(4, 1, 2));
            foreach (var phase in new[] { "intermission", "live", "gameover", "warmup", "live" }) {
                var o = t.Observe(phase, phase == "live" ? S(4, 1, 2) : null);
                Assert.Empty(o.Events);
            }
        }

        [Fact]
        public void StatsOutsideLiveAreNotRead() {
            var t = new Cs2MatchTracker();
            t.Observe("live", S(2));
            // a warmup post with other numbers neither makes events nor moves the baseline
            Assert.Empty(t.Observe("warmup", S(9)).Events);
            var back = t.Observe("live", S(3));
            Assert.Equal(new[] { "cs2:m1:Kill#3" }, Ids(back));
        }

        [Fact]
        public void HalfTimeStartsANewPeriodWithoutLosingTheCountersOrMakingEvents() {
            var t = new Cs2MatchTracker();
            t.Observe("live", S(0));
            t.Observe("live", S(5));
            Assert.Empty(t.Observe("intermission", null).Events);
            var second = t.Observe("live", S(5));
            Assert.Empty(second.Events);
            Assert.Equal(1, second.MatchSeq);
            Assert.Equal(new[] { "cs2:m1:Kill#6" }, Ids(t.Observe("live", S(6))));
        }

        [Fact]
        public void TwoGamesInARowEachGetTheirOwnKill1EvenWhenTheCountersWereZeroedOutsideLive() {
            var t = new Cs2MatchTracker();
            t.Observe("warmup", null);
            t.Observe("live", S(0));
            var firstGame = Ids(t.Observe("live", S(1)));
            t.Observe("live", S(3));
            // the game ends; the next posts already carry zeroed stats but are not live
            t.Observe("gameover", S(0));
            t.Observe("warmup", S(0));
            var entered = t.Observe("live", S(0));
            Assert.Empty(entered.Events);
            var secondGame = Ids(t.Observe("live", S(1)));

            Assert.Equal(new[] { "cs2:m0:Kill#1" }, firstGame);
            Assert.Equal(new[] { "cs2:m1:Kill#1" }, secondGame);
            Assert.NotEqual(firstGame[0], secondGame[0]);
        }

        [Fact]
        public void TwoGamesWithNoStatsBeforeTheFirstKillStillGetDifferentIdentities() {
            // nothing but zeros the whole time: only the new period tells the games apart
            var t = new Cs2MatchTracker();
            t.Observe("live", S(0));
            t.Observe("gameover", null);
            t.Observe("live", S(0));
            Assert.Equal(new[] { "cs2:m1:Kill#1" }, Ids(t.Observe("live", S(1))));
        }

        [Fact]
        public void ACounterThatGoesDownWhenALivePeriodBeginsMovesTheIdentityOnlyOnce() {
            var t = new Cs2MatchTracker();
            t.Observe("live", S(3));
            t.Observe("gameover", null);
            var entered = t.Observe("live", S(0));
            Assert.Equal(1, entered.MatchSeq);
            Assert.True(entered.NewMatch);
            Assert.Empty(entered.Events);
            Assert.Equal(new[] { "cs2:m1:Kill#1" }, Ids(t.Observe("live", S(1))));
        }

        [Fact]
        public void ACounterThatGoesDownInsideALivePeriodIsANewMatchOnce() {
            var t = new Cs2MatchTracker();
            t.Observe("live", S(7, 2, 3));
            var reset = t.Observe("live", S(0));
            Assert.Equal(1, reset.MatchSeq);
            Assert.Empty(reset.Events);
            Assert.Equal(new[] { "cs2:m1:Kill#1" }, Ids(t.Observe("live", S(1))));
        }

        [Fact]
        public void APostWithoutAPhaseIsIgnoredAndChangesNothing() {
            var t = new Cs2MatchTracker();
            t.Observe("live", S(2));
            var partial = t.Observe(null, S(9));
            Assert.True(partial.Ignored);
            Assert.Empty(partial.Events);
            Assert.Empty(t.Observe("", null).Events);
            // the next real post compares with the last real one
            Assert.Equal(new[] { "cs2:m0:Kill#3" }, Ids(t.Observe("live", S(3))));
        }

        [Fact]
        public void ASpectatedPlayerMakesNoEventsButTheStateKeepsFollowingThePhase() {
            var t = new Cs2MatchTracker();
            t.Observe("live", S(1));
            var spectating = t.Observe("live", null);
            Assert.Empty(spectating.Events);
            Assert.Null(spectating.Current);
            Assert.False(spectating.PhaseChanged);
        }

        [Fact]
        public void PhaseChangesAreReportedSoTheOpenGroupCanBeSealed() {
            var t = new Cs2MatchTracker();
            Assert.True(t.Observe("live", S(0)).PhaseChanged);
            Assert.False(t.Observe("live", S(0)).PhaseChanged);
            Assert.True(t.Observe("intermission", null).PhaseChanged);
        }

        [Fact]
        public void ARepeatedPostOfTheSameKillIsDeduplicatedByTheCoordinator() {
            // the whole path: the tracker's ids into the coordinator
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            var t = new Cs2MatchTracker();
            const string game = HighlightGames.CounterStrike2;

            EventOutcome Offer(Cs2Observation o) {
                var ev = o.Events.Single();
                return c.OnEvent(game, ev.Type, Cs2StatDiff.EventId(o.MatchSeq, ev.Type, ev.Counter), host.At(600));
            }

            t.Observe("live", S(0));
            var kill = t.Observe("live", S(1));
            Assert.Equal(EventOutcome.Scheduled, Offer(kill));
            // the game state is posted again with the same numbers: no event is even produced
            Assert.Empty(t.Observe("live", S(1)).Events);
            // and had the same event been produced twice, the coordinator would drop it
            Assert.Equal(EventOutcome.Duplicate, Offer(kill));

            // the second game starts with a Kill#1 of its own
            t.Observe("gameover", S(0));
            t.Observe("live", S(0));
            var secondKill = t.Observe("live", S(1));
            Assert.Equal(EventOutcome.Scheduled, Offer(secondKill));
        }
    }

    public class Cs2StatDiffLimitTests {
        [Fact]
        public void ANormalJumpOfTwoYieldsTwoEvents() {
            var events = Cs2StatDiff.Diff(new Cs2Stats(4, 0, 0), new Cs2Stats(6, 0, 0), out var anomalies);
            Assert.Equal(new[] { 5, 6 }, events.Select(e => e.Counter).ToArray());
            Assert.Empty(anomalies);
        }

        [Fact]
        public void TheLimitItselfIsStillPlay() {
            var events = Cs2StatDiff.Diff(new Cs2Stats(0, 0, 0), new Cs2Stats(Cs2StatDiff.MaxEventsPerUpdate, 0, 0), out var anomalies);
            Assert.Equal(Cs2StatDiff.MaxEventsPerUpdate, events.Count);
            Assert.Empty(anomalies);
        }

        [Theory]
        [InlineData(Cs2StatDiff.MaxEventsPerUpdate + 1)]
        [InlineData(1_000_000)]
        [InlineData(int.MaxValue)]
        public void AnAbnormalJumpMakesNoEventsAndIsReported(int newKills) {
            var events = Cs2StatDiff.Diff(new Cs2Stats(0, 0, 0), new Cs2Stats(newKills, 0, 0), out var anomalies);
            Assert.Empty(events);
            Assert.Single(anomalies);
            Assert.Contains("Kill", anomalies[0]);
        }

        [Fact]
        public void AnAnomalyInOneCounterDoesNotHideARealEventInAnother() {
            var events = Cs2StatDiff.Diff(new Cs2Stats(1, 0, 0), new Cs2Stats(2_000_000_000, 0, 1), out var anomalies);
            Assert.Equal(new[] { HighlightEventTypes.Death }, events.Select(e => e.Type).ToArray());
            Assert.Single(anomalies);
        }

        [Fact]
        public void TheDifferenceOfTwoIntsCannotOverflow() {
            var events = Cs2StatDiff.Diff(new Cs2Stats(int.MinValue, 0, 0), new Cs2Stats(int.MaxValue, 0, 0), out var anomalies);
            Assert.Empty(events);
            Assert.Single(anomalies);
        }

        [Fact]
        public void TheTrackerReportsTheAnomalyAndTakesItAsTheNewBaseline() {
            var t = new Cs2MatchTracker();
            t.Observe("live", new Cs2Stats(0, 0, 0));
            var huge = t.Observe("live", new Cs2Stats(5_000_000, 0, 0));
            Assert.Empty(huge.Events);
            Assert.Single(huge.Anomalies);
            // later updates are compared with it, so play goes on normally
            var next = t.Observe("live", new Cs2Stats(5_000_001, 0, 0));
            Assert.Single(next.Events);
            Assert.Empty(next.Anomalies);
        }
    }
}
