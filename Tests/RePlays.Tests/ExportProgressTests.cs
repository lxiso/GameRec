using RePlays.Editing;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class ExportProgressTests {
        [Fact]
        public void OutTimeBecomesAFractionOfTheExpectedDuration() {
            var p = new ExportProgress([20]);
            Assert.True(p.Feed("out_time_us=5000000"));
            Assert.Equal(0.25, p.Fraction, 6);
            Assert.True(p.Feed("out_time_us=10000000"));
            Assert.Equal(0.5, p.Fraction, 6);
            // out_time_ms holds microseconds too
            Assert.True(p.Feed("out_time_ms=15000000"));
            Assert.Equal(0.75, p.Fraction, 6);
            Assert.True(p.Feed("out_time=00:00:19.000000"));
            Assert.Equal(0.95, p.Fraction, 6);
        }

        [Fact]
        public void TimeGoingBackwardsNeverMovesTheFractionBack() {
            var p = new ExportProgress([20]);
            p.Feed("out_time_us=10000000");
            Assert.False(p.Feed("out_time_us=4000000"));
            Assert.Equal(0.5, p.Fraction, 6);
            Assert.False(p.Feed("out_time_us=10000000"));
            Assert.True(p.Feed("out_time_us=12000000"));
            Assert.Equal(0.6, p.Fraction, 6);
        }

        [Theory]
        [InlineData("out_time_us=N/A")]
        [InlineData("out_time_ms=N/A")]
        [InlineData("out_time=N/A")]
        [InlineData("out_time_us=-9223372036854775807")]
        [InlineData("out_time_us=-1")]
        [InlineData("out_time=-00:00:01.000000")]
        [InlineData("out_time=garbage")]
        [InlineData("out_time_us=")]
        [InlineData("out_time_us=1e9")]
        [InlineData("frame=100")]
        [InlineData("speed=2.5x")]
        [InlineData("progress=continue")]
        [InlineData("no equals sign")]
        [InlineData("=5")]
        [InlineData("")]
        [InlineData(null)]
        public void LinesThatAreNotTimeAreIgnored(string line) {
            var p = new ExportProgress([20]);
            p.Feed("out_time_us=2000000");
            Assert.False(p.Feed(line));
            Assert.Equal(0.1, p.Fraction, 6);
        }

        [Fact]
        public void ItStopsAtTheCapUntilTheJobSaysItIsDone() {
            var p = new ExportProgress([10]);
            p.Feed("out_time_us=99000000");
            Assert.Equal(ExportProgress.Cap, p.Fraction);
            Assert.True(p.Feed("progress=end") || p.Fraction == ExportProgress.Cap);
            Assert.True(p.StepEnded);
            Assert.Equal(0.99, p.Fraction);
            Assert.False(p.Completed);
            p.Complete();
            Assert.Equal(1, p.Fraction);
            Assert.True(p.Completed);
            // nothing moves it afterwards
            Assert.False(p.Feed("out_time_us=1"));
            Assert.Equal(1, p.Fraction);
        }

        [Fact]
        public void ProgressEndOfAStepCountsTheWholeStep() {
            // the encoder can end without a last out_time that reached the expected duration
            var p = new ExportProgress([10, 10]);
            p.Feed("out_time_us=3000000");
            p.Feed("progress=end");
            Assert.Equal(0.5, p.Fraction, 6);
        }

        [Fact]
        public void StepsAreWeightedByTheirExpectedTimeAndEachStartsFromZero() {
            var p = new ExportProgress([10, 30]);
            p.Feed("out_time_us=10000000");
            p.Feed("progress=end");
            Assert.Equal(0.25, p.Fraction, 6);
            p.BeginStep(1);
            Assert.False(p.StepEnded);
            // the second step's clock starts again at zero: nothing yet, and no step back
            Assert.False(p.Feed("out_time_us=0"));
            Assert.Equal(0.25, p.Fraction, 6);
            p.Feed("out_time_us=15000000");
            Assert.Equal(0.25 + 0.75 * 0.5, p.Fraction, 6);
            // time past what was expected for the step does not spill into the whole
            p.Feed("out_time_us=999000000");
            Assert.Equal(ExportProgress.Cap, p.Fraction);
        }

        [Fact]
        public void StepsCannotGoBackOrOutOfRange() {
            var p = new ExportProgress([10, 10]);
            p.BeginStep(1);
            p.BeginStep(0);
            Assert.Equal(1, p.Step);
            Assert.Throws<ArgumentOutOfRangeException>(() => p.BeginStep(2));
            Assert.Throws<ArgumentOutOfRangeException>(() => p.BeginStep(-1));
        }

        [Fact]
        public void PartialChunksAreJoinedBeforeTheyAreRead() {
            var p = new ExportProgress([10]);
            Assert.False(p.FeedChunk("frame=10\nout_time_u"));
            Assert.Equal(0, p.Fraction);
            Assert.True(p.FeedChunk("s=5000000\nspeed"));
            Assert.Equal(0.5, p.Fraction, 6);
            // a line cut in the middle of the number must not be read as a smaller number
            Assert.False(p.FeedChunk("=1x\nout_time_us=700"));
            Assert.Equal(0.5, p.Fraction, 6);
            Assert.True(p.FeedChunk("0000\r\n"));
            Assert.Equal(0.7, p.Fraction, 6);
        }

        [Fact]
        public void AWholeBlockOfFfmpegIsRead() {
            var p = new ExportProgress([8]);
            const string block = "frame=120\nfps=60.00\nstream_0_0_q=-1.0\nbitrate=1234.5kbits/s\ntotal_size=1048576\nout_time_us=2000000\nout_time_ms=2000000\nout_time=00:00:02.000000\ndup_frames=0\ndrop_frames=0\nspeed=2.00x\nprogress=continue\n";
            Assert.True(p.FeedChunk(block));
            Assert.Equal(0.25, p.Fraction, 6);
            Assert.True(p.FeedChunk(block.Replace("out_time_us=2000000", "out_time_us=8000000").Replace("out_time_ms=2000000", "out_time_ms=8000000").Replace("00:00:02", "00:00:08").Replace("continue", "end")));
            Assert.Equal(0.99, p.Fraction);
            Assert.True(p.StepEnded);
        }

        [Fact]
        public void ALineThatNeverEndsDoesNotGrowWithoutBound() {
            var p = new ExportProgress([10]);
            for (int i = 0; i < 100; i++) p.FeedChunk(new string('x', 1000));
            Assert.True(p.FeedChunk("\nout_time_us=5000000\n"));
            Assert.Equal(0.5, p.Fraction, 6);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(double.NaN)]
        [InlineData(-5)]
        [InlineData(double.PositiveInfinity)]
        public void WithoutAUsableDurationTheFractionStaysAtZero(double expected) {
            var p = new ExportProgress([expected]);
            Assert.False(p.Feed("out_time_us=5000000"));
            Assert.Equal(0, p.Fraction);
            Assert.False(new ExportProgress(null).Feed("out_time_us=5"));
            Assert.False(new ExportProgress([]).Feed("progress=end"));
        }

        [Fact]
        public void TheFractionIsMonotonicWhateverTheOrderOfTheLines() {
            var rng = new Random(7);
            var p = new ExportProgress([10, 5, 20]);
            double last = 0;
            for (int i = 0; i < 2000; i++) {
                if (i % 300 == 299 && p.Step < 2) p.BeginStep(p.Step + 1);
                p.Feed(rng.Next(4) switch {
                    0 => $"out_time_us={rng.NextInt64(-5_000_000, 40_000_000)}",
                    1 => "out_time_us=N/A",
                    2 => $"out_time=00:00:{rng.Next(0, 59):D2}.{rng.Next(0, 999999):D6}",
                    _ => rng.Next(9) == 0 ? "progress=end" : "progress=continue",
                });
                Assert.True(p.Fraction >= last, $"went back at {i}: {p.Fraction} < {last}");
                Assert.True(p.Fraction <= ExportProgress.Cap);
                last = p.Fraction;
            }
        }
    }
}
