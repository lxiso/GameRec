using RePlays.Capture;
using Xunit;

namespace RePlays.Tests {
    public class StoppedGamesTests {
        const string Exe = @"C:\Games\game.exe";

        [Fact]
        public void AStoppedGameDoesNotStartByItselfWhileItIsOpen() {
            var stopped = new StoppedGames();
            Assert.False(stopped.Holds(10, Exe));
            stopped.Stop(10, Exe);
            Assert.True(stopped.Holds(10, Exe));
            Assert.True(stopped.Holds(10, Exe.ToUpperInvariant()));
            Assert.True(stopped.Holds(10, ""));
        }

        [Fact]
        public void AnotherGameOrTheSameOneOpenedAgainStarts() {
            var stopped = new StoppedGames();
            stopped.Stop(10, Exe);
            Assert.False(stopped.Holds(11, Exe));
            Assert.True(stopped.Holds(10, Exe));
            stopped.Release(11);
            Assert.True(stopped.Holds(10, Exe));
            stopped.Release(10);
            Assert.False(stopped.Holds(10, Exe));
        }

        [Fact]
        public void EveryStoppedGameIsRememberedUntilItCloses() {
            var stopped = new StoppedGames();
            stopped.Stop(20, @"C:\Games\b.exe");
            stopped.Stop(10, Exe);
            Assert.True(stopped.Holds(20, @"C:\Games\b.exe"));
            stopped.Release(10);
            Assert.False(stopped.Holds(10, Exe));
            Assert.True(stopped.Holds(20, @"C:\Games\b.exe"));
        }

        [Fact]
        public void AnIdGivenToAnotherProgramIsNotTheGame() {
            var stopped = new StoppedGames();
            stopped.Stop(10, Exe);
            Assert.False(stopped.Holds(10, @"C:\Games\other.exe"));
            Assert.False(stopped.Holds(10, Exe));
        }

        [Fact]
        public void StartingByHandForgetsIt() {
            var stopped = new StoppedGames();
            stopped.Stop(10, Exe);
            stopped.Release(10);
            Assert.False(stopped.Holds(10, Exe));
        }

        [Fact]
        public void TheDesktopIsNoGame() {
            var stopped = new StoppedGames();
            stopped.Stop(0, null);
            Assert.False(stopped.Holds(0, ""));
        }
    }
}
