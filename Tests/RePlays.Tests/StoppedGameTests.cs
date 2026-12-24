using RePlays.Capture;
using Xunit;

namespace RePlays.Tests {
    public class StoppedGameTests {
        const string Exe = @"C:\Games\game.exe";

        [Fact]
        public void AStoppedGameDoesNotStartByItselfWhileItIsOpen() {
            var stopped = new StoppedGame();
            Assert.False(stopped.Holds(10, Exe));
            stopped.Stop(10, Exe);
            Assert.True(stopped.Holds(10, Exe));
            Assert.True(stopped.Holds(10, Exe.ToUpperInvariant()));
            Assert.True(stopped.Holds(10, ""));
        }

        [Fact]
        public void AnotherGameOrTheSameOneOpenedAgainStarts() {
            var stopped = new StoppedGame();
            stopped.Stop(10, Exe);
            Assert.False(stopped.Holds(11, Exe));
            Assert.True(stopped.Holds(10, Exe));
            stopped.Closed(11);
            Assert.True(stopped.Holds(10, Exe));
            stopped.Closed(10);
            Assert.False(stopped.Holds(10, Exe));
        }

        [Fact]
        public void AnIdGivenToAnotherProgramIsNotTheGame() {
            var stopped = new StoppedGame();
            stopped.Stop(10, Exe);
            Assert.False(stopped.Holds(10, @"C:\Games\other.exe"));
            Assert.False(stopped.Holds(10, Exe));
        }

        [Fact]
        public void StartingByHandForgetsIt() {
            var stopped = new StoppedGame();
            stopped.Stop(10, Exe);
            stopped.Clear();
            Assert.False(stopped.Holds(10, Exe));
        }

        [Fact]
        public void TheDesktopIsNoGame() {
            var stopped = new StoppedGame();
            stopped.Stop(0, null);
            Assert.False(stopped.Holds(0, ""));
        }
    }
}
