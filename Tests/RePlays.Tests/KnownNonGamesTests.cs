using RePlays.Capture;
using Xunit;

namespace RePlays.Tests {
    public class KnownNonGamesTests {
        [Theory]
        [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\wallpaper_engine\bin\wallpaperui.exe", true)]
        [InlineData("d:/steamlibrary/steamapps/common/Wallpaper_Engine/wallpaper64.exe", true)]
        [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Steamworks Shared\_CommonRedist\vcredist\2022\VC_redist.x64.exe", true)]
        [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Deadlock\game\bin\win64\deadlock.exe", false)]
        // only the whole folder name counts, and only under steamapps/common
        [InlineData(@"C:\Steam\steamapps\common\wallpaper_engine_game\game.exe", false)]
        [InlineData(@"C:\Games\wallpaper_engine\game.exe", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void Contains(string path, bool expected) {
            Assert.Equal(expected, KnownNonGames.Contains(path));
        }
    }
}
