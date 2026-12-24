using System;
using System.IO;
using RePlays.Identity;
using Xunit;

namespace RePlays.Tests {
    public class UpdatePolicyTests {
        [Theory]
        [InlineData("automatic", UpdateAction.Install)]
        [InlineData("prompt", UpdateAction.Tell)]
        [InlineData("off", UpdateAction.Nothing)]
        [InlineData("none", UpdateAction.Nothing)]
        public void TheSettingDecidesWhatANewVersionDoes(string setting, UpdateAction expected) {
            Assert.Equal(expected, UpdatePolicy.ForNewVersion(setting, UpdateRequest.Background));
            Assert.Equal(UpdateAction.Install, UpdatePolicy.ForNewVersion(setting, UpdateRequest.Install));
        }

        // looking never installs what the setting would not, and never ends without an answer
        [Theory]
        [InlineData("automatic", UpdateAction.Install)]
        [InlineData("prompt", UpdateAction.Tell)]
        [InlineData("off", UpdateAction.Tell)]
        [InlineData("none", UpdateAction.Tell)]
        public void LookingForAVersionIsAlwaysAnswered(string setting, UpdateAction expected) {
            Assert.Equal(expected, UpdatePolicy.ForNewVersion(setting, UpdateRequest.Look));
        }

        // an install only finds its next version while the package keeps the same id, and the release
        // only carries the files whose names follow from it
        [Fact]
        public void ThePackageAndTheReleaseHaveTheSameName() {
            string root = AppContext.BaseDirectory;
            while (!File.Exists(Path.Combine(root, "RePlays.csproj"))) root = Path.GetDirectoryName(root);
            Assert.Contains("--packId ReClutch --packTitle ReClutch ", File.ReadAllText(Path.Combine(root, "RePlays.csproj")));
            string release = File.ReadAllText(Path.Combine(root, ".github/workflows/release.yml"));
            Assert.Contains("Releases/ReClutch-win-Setup.exe", release);
            Assert.Contains("Releases/ReClutch-${{needs.prep.outputs.version}}-full.nupkg", release);
            Assert.Contains("Releases/releases.win.json", release);
        }
    }
}
