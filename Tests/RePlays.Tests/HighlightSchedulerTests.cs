using RePlays.Highlights;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class HighlightSchedulerTests {
        private static readonly ClipWindow Window = ClipPlanner.Resolve(10, 5, 2, 30);

        private static HighlightEvent Kill(double r, int n) =>
            new("Counter-Strike 2", HighlightEventTypes.Kill, $"cs2:m0:Kill#{n}", r);

        [Fact]
        public void Offer_OpensAGroupThatWaitsForAPossibleJoiner() {
            var s = new HighlightScheduler();
            Assert.Equal(OfferResult.OpenedGroup, s.Offer(Kill(600, 1), Window));
            Assert.Equal(613, s.NextDeadline);
        }

        [Fact]
        public void Offer_SameEventTwiceIsIgnored() {
            var s = new HighlightScheduler();
            s.Offer(Kill(600, 1), Window);
            Assert.Equal(OfferResult.Duplicate, s.Offer(Kill(601, 1), Window));
            Assert.Equal(1, s.PendingCount);
            Assert.Single(s.TakeAllGroups()[0].Events);
        }

        [Fact]
        public void Offer_Example3_OverlappingWindowsThatFitTheBufferShareOneGroup() {
            // [590,605] and [602,617] overlap and the union (27s) fits the 28s that are usable
            var s = new HighlightScheduler();
            s.Offer(Kill(600, 1), Window);
            Assert.Equal(OfferResult.JoinedGroup, s.Offer(Kill(612, 2), Window));
            Assert.Equal(1, s.PendingCount);
            Assert.Equal(617, s.NextDeadline);
            Assert.Empty(s.TakeDue(616.9));
            var due = s.TakeDue(617);
            Assert.Equal(new[] { 600.0, 612.0 }, due.Single().Events.Select(e => e.R).ToArray());
        }

        [Fact]
        public void Offer_AnEventTooLateForTheUnionToFitStartsAnotherGroup() {
            var s = new HighlightScheduler();
            s.Offer(Kill(600, 1), Window);
            Assert.Equal(OfferResult.OpenedGroup, s.Offer(Kill(614, 2), Window));
            Assert.Equal(2, s.PendingCount);
            // the first group is still saved at its own deadline, with the pre-roll of its event
            var due = s.TakeDue(613);
            Assert.Equal(600, due.Single().FirstR);
            Assert.Equal(627, s.NextDeadline);
        }

        [Fact]
        public void Offer_AnEventWithoutOverlapStartsAnotherGroup() {
            // a large window would let far events join in time, so use a small one: 3s each side
            var w = ClipPlanner.Resolve(3, 3, 2, 30);
            var s = new HighlightScheduler();
            s.Offer(Kill(600, 1), w);
            Assert.Equal(606, s.NextDeadline);
            Assert.Equal(OfferResult.OpenedGroup, s.Offer(Kill(607, 2), w));
        }

        [Fact]
        public void Offer_ARunOfKillsStopsGrowingWhereTheBufferEnds() {
            var s = new HighlightScheduler();
            int n = 1;
            for (double r = 600; r <= 612; r += 4) s.Offer(Kill(r, n++), Window);
            Assert.Equal(1, s.PendingCount);
            Assert.Equal(617, s.NextDeadline);

            Assert.Equal(OfferResult.OpenedGroup, s.Offer(Kill(616, n++), Window));
            Assert.Equal(2, s.PendingCount);
        }

        [Fact]
        public void TakeDue_ReturnsNothingBeforeTheDeadline() {
            var s = new HighlightScheduler();
            s.Offer(Kill(600, 1), Window);
            Assert.Empty(s.TakeDue(612.9));
            Assert.Single(s.TakeDue(613));
            Assert.False(s.HasPending);
        }

        [Fact]
        public void TakeDue_ReturnsGroupsOldestFirst() {
            var s = new HighlightScheduler();
            s.Offer(Kill(600, 1), Window);
            s.Offer(Kill(630, 2), Window);
            var due = s.TakeDue(650);
            Assert.Equal(new[] { 600.0, 630.0 }, due.Select(g => g.FirstR).ToArray());
        }

        [Fact]
        public void TakeAllGroups_KeepsGroupsSeparate() {
            var s = new HighlightScheduler();
            s.Offer(Kill(100, 1), Window);
            s.Offer(Kill(200, 2), Window);
            var all = s.TakeAllGroups();
            Assert.Equal(2, all.Count);
            Assert.All(all, g => Assert.Single(g.Events));
            Assert.False(s.HasPending);
        }

        [Fact]
        public void Combine_JoinsGroupsIntoOne() {
            var s = new HighlightScheduler();
            s.Offer(Kill(600, 1), Window);
            s.Offer(Kill(630, 2), Window);
            var merged = EventGroup.Combine(s.TakeAllGroups());
            Assert.Equal(2, merged.Events.Count);
            Assert.Equal(600, merged.FirstR);
            Assert.Equal(630, merged.LastR);
        }

        [Fact]
        public void SealOpen_MakesTheNextEventStartANewGroup() {
            var s = new HighlightScheduler();
            s.Offer(Kill(600, 1), Window);
            s.SealOpen();
            Assert.Equal(OfferResult.OpenedGroup, s.Offer(Kill(602, 2), Window));
            Assert.Equal(2, s.PendingCount);
            // the sealed one still keeps its own deadline
            Assert.Single(s.TakeDue(613));
        }

        [Fact]
        public void ResetDedup_AllowsAnIdToComeBackInANewSession() {
            var s = new HighlightScheduler();
            Assert.True(s.TryMarkSeen("a"));
            Assert.False(s.TryMarkSeen("a"));
            s.ResetDedup();
            Assert.True(s.TryMarkSeen("a"));
        }
    }

    public class Cs2StatDiffTests {
        [Fact]
        public void Diff_FirstReadingIsOnlyABaseline() {
            Assert.Empty(Cs2StatDiff.Diff(null, new Cs2Stats(3, 1, 2)));
        }

        [Fact]
        public void Diff_AJumpOfTwoYieldsTwoEventsWithTheirCounters() {
            var events = Cs2StatDiff.Diff(new Cs2Stats(4, 0, 0), new Cs2Stats(6, 0, 0));
            Assert.Equal(new[] { 5, 6 }, events.Select(e => e.Counter).ToArray());
            Assert.All(events, e => Assert.Equal(HighlightEventTypes.Kill, e.Type));
        }

        [Fact]
        public void Diff_ReportsEachTypeSeparately() {
            var events = Cs2StatDiff.Diff(new Cs2Stats(1, 1, 1), new Cs2Stats(2, 1, 2));
            Assert.Equal(new[] { HighlightEventTypes.Kill, HighlightEventTypes.Death }, events.Select(e => e.Type).ToArray());
        }

        [Fact]
        public void Diff_NothingChangedMeansNoEvents() {
            Assert.Empty(Cs2StatDiff.Diff(new Cs2Stats(1, 1, 1), new Cs2Stats(1, 1, 1)));
        }

        [Fact]
        public void IsNewMatch_WhenACounterGoesDown() {
            Assert.True(Cs2StatDiff.IsNewMatch(new Cs2Stats(10, 2, 8), new Cs2Stats(0, 0, 0)));
            Assert.False(Cs2StatDiff.IsNewMatch(new Cs2Stats(10, 2, 8), new Cs2Stats(11, 2, 8)));
            Assert.False(Cs2StatDiff.IsNewMatch(null, new Cs2Stats(0, 0, 0)));
        }

        [Fact]
        public void EventId_IsStableAndTellsMatchesApart() {
            Assert.Equal("cs2:m0:Kill#17", Cs2StatDiff.EventId(0, HighlightEventTypes.Kill, 17));
            Assert.NotEqual(Cs2StatDiff.EventId(0, HighlightEventTypes.Kill, 1), Cs2StatDiff.EventId(1, HighlightEventTypes.Kill, 1));
        }
    }
}
