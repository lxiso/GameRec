using RePlays.Capture;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class ExecutableMatcherTests {
        [Theory]
        [InlineData(@"C:\Games\Foo\foo.exe", @"c:/games/foo/FOO.EXE", true)]
        [InlineData(@"C:\Games\Foo\foo.exe", @"D:\Other\foo.exe", false)]
        // an entry that is only a name matches that file wherever it is
        [InlineData("foo.exe", @"D:\Other\Foo.exe", true)]
        [InlineData("foo.exe", @"D:\Other\bar.exe", false)]
        [InlineData("", @"D:\Other\bar.exe", false)]
        [InlineData("foo.exe", "", false)]
        [InlineData("\"C:\\Games\\foo.exe\"", @"C:\Games\foo.exe", true)]
        public void Matches(string stored, string candidate, bool expected) {
            Assert.Equal(expected, ExecutableMatcher.Matches(stored, candidate));
        }

        [Fact]
        public void EntryKeepsAFolderAndANameAsTheyWere() {
            Assert.Equal(@"c:\games\foo.exe", ExecutableMatcher.ToEntry(" \"C:\\Games\\Foo.exe\" "));
            Assert.Equal("foo.exe", ExecutableMatcher.ToEntry("Foo.exe"));
            Assert.Equal("", ExecutableMatcher.ToEntry("  "));
            Assert.Equal("Foo.exe", ExecutableMatcher.DisplayName("c:/games/Foo.exe"));
            Assert.Equal("foo.exe", ExecutableMatcher.DisplayName("foo.exe"));
        }
    }

    public class HotkeySetsTests {
        private static ClipHotkey Clip(string id, int seconds, params string[] keys) => new() { id = id, seconds = seconds, keys = keys };
        private static readonly string[] Fixed = ["StartStopRecording", "CreateBookmark"];

        [Fact]
        public void FixedActionsKeepTheirDefaultsAndTheSavedKeysWin() {
            var saved = new Dictionary<string, (string[] Keys, bool Disabled)> { ["CreateBookmark"] = (["F7"], true) };
            var set = HotkeySets.Build(saved, Fixed, [], null);
            Assert.Equal(["LeftControl", "F9"], set.First(b => b.Id == "StartStopRecording").Keys);
            var bookmark = set.First(b => b.Id == "CreateBookmark");
            Assert.Equal(["F7"], bookmark.Keys);
            Assert.True(bookmark.Disabled);
        }

        [Fact]
        public void GameOverrideReplacesTheKeysOfAnActionAndTheClipList() {
            var overrides = new ProfileOverrides {
                keybinds = new Dictionary<string, KeybindOverride> { ["CreateBookmark"] = new() { keys = ["F6"] } },
                clipHotkeys = [Clip("clip-15", 15, "F10")],
            };
            var set = HotkeySets.Build(null, Fixed, [Clip("clip-30", 30, "F10"), Clip("clip-60", 60, "F11")], overrides, "Game A");
            Assert.Equal(["F6"], set.First(b => b.Id == "CreateBookmark").Keys);
            Assert.Equal(["clip-15"], set.Where(b => b.Id.StartsWith("clip")).Select(b => b.Id).ToArray());
            Assert.All(set, b => Assert.Equal("Game A", b.Scope));
        }

        [Fact]
        public void NewActionsAreUnassignedUntilTheUserPicksAKey() {
            var set = HotkeySets.Build(null, ["TakeScreenshot", "SwitchGame"], [], null);
            Assert.All(set, b => Assert.False(b.IsActive));
        }

        [Fact]
        public void ShortcutDefaultsOfStageOneStayWhereTheyWere() {
            var set = HotkeySets.Build(null, Fixed, [], null);
            Assert.Empty(HotkeyConflictChecker.Check(set).Where(c => c.Severity != ConflictSeverity.Info));
            var pressed = new HashSet<string> { "F8" };
            Assert.Equal(["CreateBookmark"], HotkeyMatcher.Select(set, pressed, "F8").Select(b => b.Id).ToArray());
            // F9 alone does not stop the recording, Ctrl+F9 does, as it always did
            Assert.Empty(HotkeyMatcher.Select(set, new HashSet<string> { "F9" }, "F9"));
            Assert.Single(HotkeyMatcher.Select(set, new HashSet<string> { "LeftControl", "F9" }, "F9"));
        }
    }
}
