using RePlays.Capture;
using Xunit;

namespace RePlays.Tests {
    public class SessionGateTests {
        [Fact]
        public void TheShortcutChoosesItsGameAfterItsOwnStartBegan() {
            Assert.True(SessionGate.CanReplace(recording: false, starting: true, restarting: false, byShortcut: true));
        }

        [Fact]
        public void AGameDetectedMeanwhileDoesNotTakeThePlaceOfTheOneThatStarts() {
            Assert.False(SessionGate.CanReplace(recording: false, starting: true, restarting: false, byShortcut: false));
            Assert.True(SessionGate.CanReplace(recording: false, starting: false, restarting: false, byShortcut: false));
        }

        [Fact]
        public void ARunningRecordingKeepsItsGameUnlessItRestarts() {
            Assert.False(SessionGate.CanReplace(recording: true, starting: false, restarting: false, byShortcut: false));
            Assert.False(SessionGate.CanReplace(recording: true, starting: false, restarting: false, byShortcut: true));
            Assert.True(SessionGate.CanReplace(recording: true, starting: false, restarting: true, byShortcut: false));
        }
    }
}
