using RePlays.Capture;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class HotkeyTests {
        private static HotkeyBinding B(string id, params string[] keys) => new(id, keys);

        private static string[] Fired(IEnumerable<HotkeyBinding> all, string newKey, params string[] pressed) =>
            HotkeyMatcher.Select(all, new HashSet<string>(pressed), newKey).Select(b => b.Id).OrderBy(x => x).ToArray();

        [Fact]
        public void MostSpecificChordWins() {
            var all = new[] { B("plain", "F9"), B("ctrl", "LeftControl", "F9") };
            Assert.Equal(["ctrl"], Fired(all, "F9", "LeftControl", "F9"));
            // without the modifier only the short chord fires
            Assert.Equal(["plain"], Fired(all, "F9", "F9"));
        }

        [Fact]
        public void AChordNeedsTheKeyJustPressed() {
            var all = new[] { B("f9", "F9"), B("f10", "F10") };
            // F9 is still held when F10 goes down: only F10 fires, F9 does not repeat
            Assert.Equal(["f10"], Fired(all, "F10", "F9", "F10"));
        }

        [Fact]
        public void DisabledAndUnassignedNeverFire() {
            var all = new[] { new HotkeyBinding("off", ["F8"], Disabled: true), B("none"), B("on", "F7") };
            Assert.Empty(Fired(all, "F8", "F8"));
            Assert.Equal(["on"], Fired(all, "F7", "F7"));
        }

        [Fact]
        public void ModifierPressedLastStillFiresTheChord() {
            var all = new[] { B("ctrl", "LeftControl", "F9") };
            Assert.Equal(["ctrl"], Fired(all, "LeftControl", "F9", "LeftControl"));
        }

        [Fact]
        public void DuplicateChordIsBlockedEvenWithLeftRightSpelling() {
            var conflicts = HotkeyConflictChecker.Check([B("a", "LeftControl", "F10"), B("b", "RightControl", "F10")]);
            var dup = Assert.Single(conflicts, c => c.Kind == ConflictKind.Duplicate);
            Assert.Equal(ConflictSeverity.Block, dup.Severity);
            Assert.True(HotkeyConflictChecker.HasBlocking(conflicts));
        }

        [Fact]
        public void ShadowIsAWarningAndSaysWhoWins() {
            var conflicts = HotkeyConflictChecker.Check([B("plain", "F9"), B("ctrl", "LeftControl", "F9")]);
            var shadow = Assert.Single(conflicts, c => c.Kind == ConflictKind.Shadow);
            Assert.Equal(ConflictSeverity.Warning, shadow.Severity);
            Assert.Equal("ctrl", shadow.ActionId);
            Assert.Equal("plain", shadow.OtherActionId);
            Assert.False(HotkeyConflictChecker.HasBlocking(conflicts));
        }

        [Fact]
        public void ReservedChordsWarnAndTheUntouchableOnesBlock() {
            var alt = HotkeyConflictChecker.Check([B("close", "LeftAlt", "F4")]);
            Assert.Contains(alt, c => c.Kind == ConflictKind.Reserved && c.Severity == ConflictSeverity.Block);

            var overlay = HotkeyConflictChecker.Check([B("x", "LeftAlt", "F9")]);
            Assert.Contains(overlay, c => c.Kind == ConflictKind.Reserved && c.Severity == ConflictSeverity.Warning);
            Assert.False(HotkeyConflictChecker.HasBlocking(overlay));
        }

        [Fact]
        public void ASingleKeyAlsoReachesTheGame() {
            var conflicts = HotkeyConflictChecker.Check([B("shot", "F12")]);
            Assert.Contains(conflicts, c => c.Kind == ConflictKind.GameReceivesKey && c.Severity == ConflictSeverity.Info);
            Assert.DoesNotContain(HotkeyConflictChecker.Check([B("shot", "LeftControl", "F12")]), c => c.Kind == ConflictKind.GameReceivesKey);
        }

        [Fact]
        public void EffectiveSetOfAGameReplacesTheSameIdAndIsCheckedOnItsOwn() {
            var global = new List<HotkeyBinding> { B("clip-30", "F10"), B("shot", "F12") };
            // in this game clip-30 is moved onto F12: fine globally, a duplicate in the game
            var perGame = new Dictionary<string, IReadOnlyList<HotkeyBinding>> {
                ["Game A"] = [new HotkeyBinding("clip-30", ["F12"], false, "Game A")],
                ["Game B"] = [new HotkeyBinding("clip-30", ["F11"], false, "Game B")],
            };
            var result = HotkeyConflictChecker.CheckEffectiveSets(global, perGame);
            Assert.False(HotkeyConflictChecker.HasBlocking(result["global"]));
            Assert.True(HotkeyConflictChecker.HasBlocking(result["Game A"]));
            Assert.False(HotkeyConflictChecker.HasBlocking(result["Game B"]));
        }

        [Fact]
        public void NewActionStartsUnassignedWhenItsDefaultIsTaken() {
            var existing = new[] { B("bookmark", "F8") };
            Assert.Empty(HotkeyConflictChecker.DefaultOrUnassigned(["F8"], existing));
            Assert.Equal(["F7"], HotkeyConflictChecker.DefaultOrUnassigned(["F7"], existing));
            // a chord that would shadow an existing one is not taken either
            Assert.Empty(HotkeyConflictChecker.DefaultOrUnassigned(["LeftControl", "F8"], existing));
        }
    }
}
