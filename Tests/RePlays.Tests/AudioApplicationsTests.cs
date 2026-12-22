using RePlays.Capture;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class AudioApplicationsTests {
        [Theory]
        [InlineData("Discord", "Chrome_WidgetWin_1", "Discord.exe", "Discord:Chrome_WidgetWin_1:Discord.exe")]
        [InlineData("Counter-Strike: Source", "Valve001", "hl2.exe", "Counter-Strike#3A Source:Valve001:hl2.exe")]
        [InlineData("a#3A:b", null, "x.exe", "a#223A#3Ab::x.exe")]
        public void AWindowIsNamedTheWayLibobsReadsIt(string title, string cls, string exe, string expected) {
            Assert.Equal(expected, ObsWindow.Encode(title, cls, exe));
        }

        // how libobs takes the string apart (ms_build_window_strings): split at every ':', the first three parts, unescaped
        private static string[] ReadByLibobs(string window) =>
            window.Split(':').Take(3).Select(p => p.Replace("#3A", ":").Replace("#22", "#")).ToArray();

        [Theory]
        [InlineData("Counter-Strike: Source")]
        [InlineData("NieR:Automata")]
        [InlineData("A: B: C #1")]
        [InlineData("Plain")]
        public void LibobsReadsBackTheTitleTheClassAndTheExecutableOfTheGame(string title) {
            Assert.Equal([title, "Valve001", "hl2.exe"], ReadByLibobs(ObsWindow.Encode(title, "Valve001", "hl2.exe")));
            // the target of a source switch holds the path of the executable, and libobs compares its name
            string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hl2.exe");
            Assert.Equal([title, "Valve001", "hl2.exe"], ReadByLibobs(new CaptureTarget(CaptureSourceKind.Game, 1, path, title, "Valve001").WindowString));
        }

        [Fact]
        public void EachExecutableIsListedOnceByNameWithoutTheApplicationItself() {
            var list = AudioApplicationList.From([
                new("general - Discord", "Chrome", "Discord.exe"),
                new("RePlays", "W", "RePlays.exe"),
                new("Song\u0007", "Chrome", "Spotify.exe"),
                new("other", "Chrome", "discord.EXE"),
                new(" ", "Chrome", "hidden.exe"),
                new("no exe", "Chrome", ""),
                null,
                new("A", "C", "aimp.exe"),
            ], "replays.exe");
            Assert.Equal(["aimp", "Discord", "Spotify"], list.Select(a => a.Name));
            Assert.Equal("general - Discord:Chrome:Discord.exe", list[1].Window);
            Assert.Equal("Song", list[2].Title);
            Assert.Empty(AudioApplicationList.From(null, null));
        }

        [Fact]
        public void TheListAndTheTitlesAreBounded() {
            var list = AudioApplicationList.From(Enumerable.Range(0, 300).Select(i => new OpenWindow(new string('x', 500), "c", $"a{i}.exe")), null);
            Assert.Equal(AudioApplicationList.Max, list.Count);
            Assert.All(list, a => Assert.Equal(120, a.Title.Length));
        }
    }
}
