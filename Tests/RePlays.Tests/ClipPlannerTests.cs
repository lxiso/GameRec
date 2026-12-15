using RePlays.Highlights;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    // the numbers are the worked examples of the design (section 5): B=10, A=5, D=30, margin=2
    public class ClipPlannerTests {
        private static ClipWindow Window => ClipPlanner.Resolve(10, 5, 2, 30);

        private static HighlightEvent Kill(double r, int n = 1) =>
            new("Counter-Strike 2", HighlightEventTypes.Kill, $"cs2:m0:Kill#{n}", r);

        [Fact]
        public void Resolve_KeepsAWindowThatFits() {
            var w = Window;
            Assert.Equal(10, w.Before);
            Assert.Equal(5, w.After);
            Assert.False(w.Reduced);
        }

        [Fact]
        public void Resolve_ReducesBeforeFirstAndKeepsAfter() {
            var w = ClipPlanner.Resolve(40, 5, 2, 30);
            Assert.Equal(5, w.After);
            Assert.Equal(23, w.Before);
            Assert.True(w.Reduced);
            Assert.Equal(40, w.RequestedBefore);
        }

        [Fact]
        public void Resolve_ReducesAfterWhenItAloneDoesNotFit() {
            var w = ClipPlanner.Resolve(10, 60, 2, 30);
            Assert.Equal(28, w.After);
            Assert.Equal(0, w.Before);
            Assert.True(w.Reduced);
        }

        [Fact]
        public void Resolve_HandlesAnEmptyBuffer() {
            var w = ClipPlanner.Resolve(10, 5, 2, 0);
            Assert.Equal(0, w.After);
            Assert.Equal(0, w.Before);
            Assert.Equal(0, w.Margin);
        }

        [Fact]
        public void Deadline_LoneEventWaitsForAPossibleJoinerWithinTheBuffer() {
            // post-roll alone would be 605, but an event until 613 still fits the 30s buffer
            // together with this one (613 + 5 = 618 is the cap), so the save waits for it
            Assert.Equal(618, ClipPlanner.Cap(600, Window));
            Assert.Equal(613, ClipPlanner.JoinLimit(600, 600, Window));
            Assert.Equal(613, ClipPlanner.Deadline(600, 600, Window));
        }

        [Fact]
        public void Deadline_Example3_TheJoinedEventSetsTheSaveAfterItsPostRoll() {
            Assert.Equal(617, ClipPlanner.Deadline(600, 612, Window));
        }

        [Fact]
        public void Deadline_NeverPastTheCapThatKeepsThePreRollOfTheFirstEvent() {
            foreach (var w in new[] { Window, ClipPlanner.Resolve(0, 0, 0, 30), ClipPlanner.Resolve(25, 2, 2, 30), ClipPlanner.Resolve(3, 20, 2, 30), ClipPlanner.Resolve(10, 5, 2, 12) }) {
                double last = 600;
                // every event that is allowed to join, one after another
                while (true) {
                    double deadline = ClipPlanner.Deadline(600, last, w);
                    Assert.True(deadline <= ClipPlanner.Cap(600, w) + 1e-9, $"deadline {deadline} past cap for {w}");
                    Assert.True(deadline >= last + w.After - 1e-9);
                    double next = last + 1;
                    if (!ClipPlanner.CanJoin(600, last, next, w)) break;
                    last = next;
                }
            }
        }

        [Fact]
        public void Deadline_ASmallBufferDoesNotWaitAtAll() {
            // 12s buffer: the window shrinks to 5 before / 5 after and the cap is 605
            var w = ClipPlanner.Resolve(10, 5, 2, 12);
            Assert.Equal(605, ClipPlanner.Deadline(600, 600, w));
        }

        [Theory]
        [InlineData(612, true)]
        [InlineData(613, true)]
        [InlineData(613.5, false)]
        public void CanJoin_UntilTheUnionNoLongerFitsTheBuffer(double eventR, bool expected) {
            Assert.Equal(expected, ClipPlanner.CanJoin(600, 600, eventR, Window));
        }

        [Fact]
        public void Deadline_NeverPrecedesTheEventEvenWithTheLargestWindow() {
            var w = ClipPlanner.Resolve(300, 300, 2, 30);
            Assert.True(ClipPlanner.Deadline(600, 600, w) >= 600);
        }

        [Fact]
        public void Plan_Example1_MarkerIs25sIntoTheClip() {
            var plan = ClipPlanner.Plan([Kill(600)], 605, 30, Window, 3, FlushReason.Deadline);
            Assert.True(plan.Valid);
            Assert.Equal(575, plan.ClipStart);
            Assert.Equal(25, plan.Markers.Single().Time);
            Assert.False(plan.Shortened);
        }

        [Fact]
        public void Plan_Example2_YoungBufferIsSavedButShortened() {
            // recording for 11s when the clip is saved: the whole recording is the clip
            var plan = ClipPlanner.Plan([Kill(6)], 11, 11, Window, 3, FlushReason.Deadline);
            Assert.True(plan.Valid);
            Assert.Equal(0, plan.ClipStart);
            Assert.Equal(6, plan.Markers.Single().Time);
            Assert.True(plan.Shortened);
            Assert.Equal("buffer_short", plan.ShortenedReason);
        }

        [Fact]
        public void Plan_Example3_TwoEventsInOneClip() {
            var plan = ClipPlanner.Plan([Kill(600, 1), Kill(612, 2)], 617, 30, Window, 3, FlushReason.Deadline);
            Assert.True(plan.Valid);
            Assert.Equal(new[] { 13.0, 25.0 }, plan.Markers.Select(m => m.Time).ToArray());
            Assert.False(plan.Shortened);
        }

        [Fact]
        public void Plan_AnEventOfAnotherGroupInsideTheFileGetsAMarkerToo() {
            var plan = ClipPlanner.Plan([Kill(612, 2)], 617, 30, Window, 3, FlushReason.Deadline, [Kill(600, 1), Kill(612, 2), Kill(500, 9)]);
            Assert.Equal(new[] { 13.0, 25.0 }, plan.Markers.Select(m => m.Time).ToArray());
            Assert.False(plan.Shortened);
        }

        [Fact]
        public void Plan_AnEventOfAnotherGroupAloneDoesNotMakeTheClipValid() {
            var plan = ClipPlanner.Plan([Kill(500, 2)], 617, 30, Window, 3, FlushReason.Deadline, [Kill(600, 1)]);
            Assert.False(plan.Valid);
        }

        [Fact]
        public void Plan_KeepsEveryMarkerOfEventsAtTheSameInstant() {
            var plan = ClipPlanner.Plan([Kill(600, 1), Kill(600, 2)], 605, 30, Window, 3, FlushReason.Deadline);
            Assert.Equal(2, plan.Markers.Count);
            Assert.All(plan.Markers, m => Assert.Equal(25, m.Time));
        }

        [Fact]
        public void Plan_DropsEventsOutsideTheSavedClip() {
            // the first event is older than the 30s the buffer holds
            var plan = ClipPlanner.Plan([Kill(580, 1), Kill(612, 2)], 617, 30, Window, 3, FlushReason.Deadline);
            Assert.True(plan.Valid);
            Assert.Single(plan.Markers);
            Assert.Equal(25, plan.Markers[0].Time);
            Assert.Single(plan.Dropped);
        }

        [Fact]
        public void Plan_IsInvalidWhenNoEventIsInsideTheClip() {
            var plan = ClipPlanner.Plan([Kill(500)], 640, 30, Window, 3, FlushReason.Deadline);
            Assert.False(plan.Valid);
            Assert.Empty(plan.Markers);
        }

        [Fact]
        public void Plan_IsInvalidBelowTheMinimumLength() {
            var plan = ClipPlanner.Plan([Kill(1)], 2, 2, Window, 3, FlushReason.GameClosed);
            Assert.False(plan.Valid);
        }

        [Fact]
        public void Plan_AllowsTheBufferToStartSlightlyBeforeTheRecordingClock() {
            // the output starts a moment before startTime is taken, so the file can be a little
            // longer than the time since the start
            var plan = ClipPlanner.Plan([Kill(6)], 11, 11.4, Window, 3, FlushReason.Deadline);
            Assert.True(plan.Valid);
            Assert.Equal(6.4, plan.Markers.Single().Time, 3);
        }

        [Fact]
        public void Plan_EarlyFlushReportsWhyThePostRollIsShort() {
            // the game closed 2s after the kill: 2s of post-roll instead of 5
            var plan = ClipPlanner.Plan([Kill(600)], 602, 30, Window, 3, FlushReason.GameClosed);
            Assert.True(plan.Valid);
            Assert.True(plan.Shortened);
            Assert.Equal("game_closed", plan.ShortenedReason);
        }

        [Fact]
        public void Plan_AToleranceOfOneSecondIsNotShortened() {
            var plan = ClipPlanner.Plan([Kill(600)], 604.2, 30, Window, 3, FlushReason.Manual);
            Assert.False(plan.Shortened);
        }

        [Fact]
        public void Plan_ManualMarkerIsLabelledManual() {
            var manual = new HighlightEvent("Counter-Strike 2", HighlightEventTypes.Manual, "manual:1", 603);
            var plan = ClipPlanner.Plan([Kill(600), manual], 603, 30, Window, 3, FlushReason.Manual);
            Assert.Equal(new[] { "auto", "manual" }, plan.Markers.Select(m => m.Source).ToArray());
        }

        [Theory]
        [InlineData(700, 500, true)]
        [InlineData(600, 500, true)]
        [InlineData(599, 500, false)]
        [InlineData(0, 500, false)]
        public void HasRoom_NeedsTheBufferSizePlusSlack(long freeMb, long bufferMb, bool expected) {
            Assert.Equal(expected, ClipPlanner.HasRoom(freeMb * 1024 * 1024, bufferMb));
        }

        [Theory]
        [InlineData(100, 30, 30)]
        [InlineData(8, 30, 8)]
        [InlineData(-1, 30, 0)]
        public void ExpectedLength_IsTheBufferOrTheRecordingWhicheverIsShorter(double saveR, double buffer, double expected) {
            Assert.Equal(expected, ClipPlanner.ExpectedLength(saveR, buffer));
        }
    }
}
