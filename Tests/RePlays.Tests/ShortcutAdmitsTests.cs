using RePlays.Capture;
using Xunit;

namespace RePlays.Tests {
    public class ShortcutAdmitsTests {
        [Theory]
        // a game out of the list is recorded: the shortcut does not ask for the mode
        [InlineData(@"D:\Games\game.exe", false, false, true)]
        // an anti-cheat may hide the path
        [InlineData("", false, false, true)]
        [InlineData(null, false, false, true)]
        [InlineData(@"C:\Windows\explorer.exe", false, false, false)]
        [InlineData(@"C:\Windows\explorer.exe", true, false, true)]
        [InlineData(@"C:\Windows Games\game.exe", false, false, true)]
        [InlineData(@"D:\Playreel\RePlays.exe", true, true, false)]
        public void TheShortcutRecordsAnythingButWindowsAndThisApp(string exe, bool listed, bool thisApp, bool expected) {
            Assert.Equal(expected, RecordingModePolicy.ShortcutAdmits(exe, listed, thisApp));
        }
    }
}
