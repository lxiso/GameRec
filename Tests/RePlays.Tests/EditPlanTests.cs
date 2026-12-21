using RePlays.Editing;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class EditPlanTests {
        private static EditPlan Plan(params (double s, double e)[] segs) => new("media-1", segs.Select(x => new EditSegment(x.s, x.e)).ToList());

        [Fact]
        public void SegmentsAreSortedAndKeptApart() {
            var n = EditPlanner.Normalize(Plan((30, 40), (5, 10), (15, 20)), 60);
            Assert.True(n.Valid);
            Assert.Equal([5.0, 15.0, 30.0], n.Segments.Select(s => s.StartSec));
            Assert.Equal(20, n.TotalSec);
            Assert.Equal(0, n.Merged);
            Assert.Equal("media-1", n.Source);
        }

        [Fact]
        public void OverlappingAndTouchingSegmentsAreFused() {
            // open decision 1: fuse. [5,12] and [10,20] overlap, [20,25] touches the fused one, [40,45] stays apart
            var n = EditPlanner.Normalize(Plan((10, 20), (40, 45), (5, 12), (20, 25)), 60);
            Assert.True(n.Valid);
            Assert.Equal([new EditSegment(5, 25), new EditSegment(40, 45)], n.Segments);
            Assert.Equal(25, n.TotalSec);
            Assert.Equal(2, n.Merged);
        }

        [Fact]
        public void ASegmentInsideAnotherDoesNotShortenIt() {
            var n = EditPlanner.Normalize(Plan((0, 30), (10, 12)), 60);
            Assert.Equal([new EditSegment(0, 30)], n.Segments);
            Assert.Equal(1, n.Merged);
        }

        [Theory]
        [InlineData(double.NaN, 5)]
        [InlineData(1, double.NaN)]
        [InlineData(double.NegativeInfinity, 5)]
        [InlineData(1, double.PositiveInfinity)]
        public void NotFiniteTimesRejectThePlanAndSayWhere(double start, double end) {
            var n = EditPlanner.Normalize(Plan((10, 20), (start, end)), 60);
            Assert.False(n.Valid);
            Assert.Equal(EditReasons.NotFinite, n.Reason);
            Assert.Equal(1, n.BadIndex);
        }

        [Theory]
        [InlineData(double.NaN)]
        [InlineData(0)]
        [InlineData(-5)]
        [InlineData(double.PositiveInfinity)]
        public void ADurationThatWasNotMeasuredRejectsEverything(double duration) {
            Assert.Equal(EditReasons.InvalidDuration, EditPlanner.Normalize(Plan((0, 1)), duration).Reason);
        }

        [Fact]
        public void EndNotPastStartIsRejectedNotSwapped() {
            Assert.Equal(EditReasons.NotIncreasing, EditPlanner.Normalize(Plan((10, 10)), 60).Reason);
            var n = EditPlanner.Normalize(Plan((0, 5), (20, 10)), 60);
            Assert.Equal(EditReasons.NotIncreasing, n.Reason);
            Assert.Equal(1, n.BadIndex);
        }

        [Fact]
        public void SegmentsThatStickOutAreClampedToTheFile() {
            var n = EditPlanner.Normalize(Plan((-5, 10), (50, 90)), 60);
            Assert.True(n.Valid);
            Assert.Equal([new EditSegment(0, 10), new EditSegment(50, 60)], n.Segments);
        }

        [Fact]
        public void SegmentsOutsideTheFileOrLeftTooShortAreRejected() {
            Assert.Equal(EditReasons.OutOfRange, EditPlanner.Normalize(Plan((70, 80)), 60).Reason);
            Assert.Equal(EditReasons.OutOfRange, EditPlanner.Normalize(Plan((-9, -1)), 60).Reason);
            // 0.1 s is inside the file but under the minimum of 0.2 s
            Assert.Equal(EditReasons.TooShort, EditPlanner.Normalize(Plan((1, 1.1)), 60).Reason);
            // clamped to 0.1 s: too short after the clamp, not before it
            Assert.Equal(EditReasons.TooShort, EditPlanner.Normalize(Plan((59.9, 70)), 60).Reason);
            Assert.True(EditPlanner.Normalize(Plan((1, 1.2)), 60).Valid);
        }

        [Fact]
        public void LimitsOnTheNumberOfSegmentsAndOnTheTotal() {
            var many = new EditPlan("m", Enumerable.Range(0, 51).Select(i => new EditSegment(i * 2, i * 2 + 1)).ToList());
            Assert.Equal(EditReasons.TooManySegments, EditPlanner.Normalize(many, 1000).Reason);
            var fifty = new EditPlan("m", many.Segments.Take(50).ToList());
            Assert.True(EditPlanner.Normalize(fifty, 1000).Valid);

            var limits = EditLimits.Default with { MaxTotalSec = 100 };
            Assert.Equal(EditReasons.TooLong, EditPlanner.Normalize(Plan((0, 60), (100, 160)), 1000, limits).Reason);
            Assert.True(EditPlanner.Normalize(Plan((0, 50), (100, 150)), 1000, limits).Valid);
            // the total is of what is left after the fusion, not of what was asked
            Assert.True(EditPlanner.Normalize(Plan((0, 90), (10, 100)), 1000, limits).Valid);
        }

        [Fact]
        public void EmptyAndMissingPlansAreRejected() {
            Assert.Equal(EditReasons.NoSegments, EditPlanner.Normalize(null, 60).Reason);
            Assert.Equal(EditReasons.NoSegments, EditPlanner.Normalize(new EditPlan("m", null), 60).Reason);
            Assert.Equal(EditReasons.NoSegments, EditPlanner.Normalize(new EditPlan("m", []), 60).Reason);
            Assert.Equal(EditReasons.NotFinite, EditPlanner.Normalize(new EditPlan("m", [null]), 60).Reason);
        }

        [Fact]
        public void FloatsFromTheOldMessageDoNotCarryTheirNoise() {
            // 0.1f is 0.10000000149011612 as a double; the clip must start at 0.1
            var seg = EditSegment.FromFloats(0.1f, 0.2f);
            var n = EditPlanner.Normalize(new EditPlan("m", [seg]), 60);
            Assert.Equal(0.1, n.Segments[0].StartSec);
            Assert.Equal(0.3, n.Segments[0].EndSec);
            // 1234.5678f is 1234.5677 as the shortest text of the float
            var big = EditPlanner.Normalize(new EditPlan("m", [EditSegment.FromFloats(1234.5678f, 5f)]), 4000);
            Assert.Equal(1234.5677, big.Segments[0].StartSec);
            Assert.False(EditPlanner.Normalize(new EditPlan("m", [EditSegment.FromFloats(float.NaN, 5f)]), 60).Valid);
        }

        [Fact]
        public void TimesAreRoundedToTheMicrosecond() {
            var n = EditPlanner.Normalize(Plan((0.1 + 0.2, 1.0000004)), 60);
            Assert.Equal(0.3, n.Segments[0].StartSec);
            Assert.Equal(1.0, n.Segments[0].EndSec);
        }

        [Fact]
        public void MarkersAreClampedSortedAndTheirLabelsCleaned() {
            var plan = new EditPlan("m", [new EditSegment(0, 10)], [
                new EditMarker(50, "late"), new EditMarker(-3, "  first\r\nline "), new EditMarker(90, null), new EditMarker(5, new string('x', 300)),
            ]);
            var n = EditPlanner.Normalize(plan, 60);
            Assert.True(n.Valid);
            Assert.Equal([0.0, 5.0, 50.0, 60.0], n.Markers.Select(m => m.TimeSec));
            Assert.Equal("firstline", n.Markers[0].Label);
            Assert.Equal(120, n.Markers[1].Label.Length);
            Assert.Null(n.Markers[3].Label);
        }

        [Fact]
        public void ABadMarkerRejectsThePlan() {
            var plan = new EditPlan("m", [new EditSegment(0, 10)], [new EditMarker(1, "a"), new EditMarker(double.NaN, "b")]);
            var n = EditPlanner.Normalize(plan, 60);
            Assert.Equal(EditReasons.MarkerNotFinite, n.Reason);
            Assert.Equal(1, n.BadIndex);
            var tooMany = new EditPlan("m", [new EditSegment(0, 10)], Enumerable.Range(0, 501).Select(i => new EditMarker(i / 100.0, null)).ToList());
            Assert.Equal(EditReasons.TooManyMarkers, EditPlanner.Normalize(tooMany, 60).Reason);
        }

        [Fact]
        public void ALabelIsNotCutInTheMiddleOfASurrogatePair() {
            string label = new string('a', 119) + "\U0001F600"; // the emoji is two chars: the 120th would be half of it
            var n = EditPlanner.Normalize(new EditPlan("m", [new EditSegment(0, 10)], [new EditMarker(1, label)]), 60);
            Assert.Equal(119, n.Markers[0].Label.Length);
        }
    }
}
