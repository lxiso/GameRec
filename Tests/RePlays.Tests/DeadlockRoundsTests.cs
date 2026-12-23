using RePlays.Integrations;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class DeadlockRoundsTests {
        // match 159532542, as its data came
        const int Duration = 1028;
        static readonly int[] Rounds = [60, 195, 69, 119, 196];
        static readonly int[] Destroyed = [1, 1, 1027, 742, 530, 1, 1, 382, 386, 738, 117, 526];

        [Fact]
        public void The_markers_of_a_real_match_are_where_the_video_shows_them() {
            var starts = DeadlockRounds.Starts(Duration, Rounds, Destroyed);
            double pause = DeadlockRounds.BreakSeconds(Rounds.Length, 20);
            Assert.Equal(5, pause);
            // the video starts 89 s before the clock of the match; the moments were read from the picture
            int[] game = [244, 254, 361, 510, 659, 728, 964, 996];
            int[] video = [338, 348, 455, 609, 763, 832, 1073, 1105];
            Assert.Equal(video, game.Select(t => (int)(89 + t + DeadlockRounds.Delay(t, starts, pause))));
        }

        [Fact]
        public void The_first_round_is_not_moved() {
            var starts = DeadlockRounds.Starts(Duration, Rounds, Destroyed);
            Assert.Equal(0, DeadlockRounds.Delay(104, starts, 5));
        }

        [Fact]
        public void A_match_without_rounds_is_left_as_it_was() {
            var starts = DeadlockRounds.Starts(1800, [], [900, 1799]);
            Assert.Empty(starts);
            Assert.Equal(0, DeadlockRounds.BreakSeconds(0, 20));
            Assert.Equal(0, DeadlockRounds.Delay(1500, starts, 5));
        }

        [Theory]
        [InlineData(null)]
        [InlineData(-30.0)]
        [InlineData(400.0)]
        public void A_drift_that_cannot_be_the_breaks_gives_the_usual_one(double? drift) {
            Assert.Equal(DeadlockRounds.UsualBreakS, DeadlockRounds.BreakSeconds(5, drift));
        }

        [Fact]
        public void Without_objectives_the_starts_are_estimated_and_never_negative() {
            var starts = DeadlockRounds.Starts(400, [100, 100, 100], null);
            Assert.Equal([0, 110, 300], starts);
        }
    }
}
