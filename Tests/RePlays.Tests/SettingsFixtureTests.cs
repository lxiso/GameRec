using RePlays.Capture;
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

namespace RePlays.Tests {
    // settings files as the versions before this stage wrote them: they must load, migrate without any
    // change of behaviour, and keep what they hold even when it is not something that was verified
    public class SettingsFixtureTests {
        private static JsonObject Load(string name) =>
            JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name))).AsObject();

        [Theory]
        [InlineData("userSettings.before-highlights.json")]
        [InlineData("userSettings.stage1.json")]
        [InlineData("userSettings.unverified.json")]
        public void EveryOldFileMigratesToTheCurrentVersionWithoutChangingAnythingElse(string name) {
            var root = Load(name);
            string before = root["captureSettings"].ToJsonString() + root["keybindSettings"].ToJsonString() + root["detectionSettings"].ToJsonString();
            Assert.Equal(1, SettingsMigration.VersionOf(root));

            var result = SettingsMigration.Apply(root);

            Assert.True(result.Changed);
            Assert.Equal(SettingsMigration.CurrentVersion, root["schemaVersion"].GetValue<int>());
            Assert.Equal(before, root["captureSettings"].ToJsonString() + root["keybindSettings"].ToJsonString() + root["detectionSettings"].ToJsonString());
            // running it again does nothing
            Assert.False(SettingsMigration.Apply(root).Changed);
        }

        [Fact]
        public void TheFileThatPredatesTheHighlightsStillHasNoSectionForThem() {
            var root = Load("userSettings.before-highlights.json");
            SettingsMigration.Apply(root);
            Assert.Null(root["highlightSettings"]);
            Assert.Null(root["gameProfiles"]);
            Assert.Null(root["clipHotkeys"]);
        }

        [Fact]
        public void ValuesNobodyVerifiedAreKeptAndFlaggedNotRewritten() {
            var root = Load("userSettings.unverified.json");
            SettingsMigration.Apply(root);
            var capture = root["captureSettings"];
            Assert.Equal(144, capture["frameRate"].GetValue<int>());
            Assert.Equal(1440, capture["resolution"].GetValue<int>());
            Assert.True(capture["captureHdr"].GetValue<bool>());
            Assert.Equal("Hardware (Nonexistent)", capture["encoder"].GetValue<string>());

            // and the resolver says what is unproven about it instead of changing it
            var profile = new CaptureProfile {
                Resolution = 1440, FrameRate = 144, CaptureHdr = true, Encoder = "Hardware (Nonexistent)", RateControl = "VBR", BitRate = 80,
            };
            var resolved = ProfileResolver.Resolve(profile, [], null, new ResolveContext(CapabilityReport.Empty("fp"), 1440, true, false, false, null));
            Assert.Equal(144, resolved.Profile.FrameRate);
            Assert.Equal(1440, resolved.Profile.Resolution);
            Assert.Contains(resolved.Warnings, w => w.Code == "capture_not_available" && w.Detail == "hdr_pipeline_missing");
        }

        [Fact]
        public void OldFileBehavesLikeBeforeWhenResolvedWithoutAnyProfile() {
            var root = Load("userSettings.stage1.json");
            SettingsMigration.Apply(root);
            var c = root["captureSettings"];
            var global = new CaptureProfile {
                UseReplayBuffer = c["useReplayBuffer"].GetValue<bool>(),
                ReplayBufferDuration = c["replayBufferDuration"].GetValue<int>(),
                ReplayBufferSizeMb = c["replayBufferSize"].GetValue<int>(),
                Resolution = c["resolution"].GetValue<int>(),
                FrameRate = c["frameRate"].GetValue<int>(),
                BitRate = c["bitRate"].GetValue<int>(),
                Encoder = c["encoder"].GetValue<string>(),
                RateControl = c["rateControl"].GetValue<string>(),
            };
            var resolved = ProfileResolver.Resolve(global, [], null, new ResolveContext(CapabilityReport.Empty("fp"), 1440, true, false, false, null));
            // no clip shortcut: the buffer is made as it was, with the same duration and size
            Assert.Equal(60, resolved.ReplayBufferMaxTimeSec);
            Assert.Equal(800, resolved.ReplayBufferMaxSizeMb);
            Assert.False(resolved.UsesOverrides);
            Assert.Equal("game", resolved.Profile.SourceMode);
            Assert.Equal("ram", resolved.Profile.BufferBackend);
            Assert.True(resolved.Profile.BookmarkSavesClip);
            Assert.DoesNotContain(resolved.Warnings, w => w.Code.Contains("fallback") || w.Code.Contains("unavailable"));
        }

        [Fact]
        public void UiSendingAnOldShapeKeepsTheProfilesAlreadySaved() {
            var current = Load("userSettings.stage1.json");
            SettingsMigration.Apply(current);
            current["gameProfiles"] = JsonNode.Parse("""{ "Counter-Strike 2": { "overrides": { "frameRate": 120 } } }""");
            current["clipHotkeys"] = JsonNode.Parse("""[ { "id": "clip-30", "seconds": 30, "keys": ["F10"] } ]""");

            // a page cached from before this stage sends the capture settings and the highlights, nothing else
            var incoming = Load("userSettings.before-highlights.json");
            int kept = SettingsMigration.PreserveAbsent(incoming, current);

            Assert.Equal(3, kept);
            Assert.Equal(120, incoming["gameProfiles"]["Counter-Strike 2"]["overrides"]["frameRate"].GetValue<int>());
            Assert.Equal("clip-30", incoming["clipHotkeys"][0]["id"].GetValue<string>());
            Assert.True(incoming["highlightSettings"]["autoClipsEnabled"].GetValue<bool>());
        }

        static JsonObject Settings(string rootsJson, bool ordinary) {
            string roots = rootsJson == null ? "" : "\"roots\": " + rootsJson + ",";
            return JsonNode.Parse("{ \"generalSettings\": { \"launchStartup\": " + (ordinary ? "true" : "false") + " }, \"storageSettings\": { \"maxStorageGB\": 7, \"library\": { " + roots + " \"watchIntervalMinutes\": 5 } } }").AsObject();
        }

        static string RootsOf(JsonObject settings) => settings["storageSettings"]["library"]["roots"].ToJsonString();

        [Fact]
        public void AStaleSaveCannotEraseOrChangeTheFoldersTheHostOwns() {
            const string fresh = """[ { "id": "ext_new", "path": "D:\\Novas", "watch": true } ]""";
            var current = Settings(fresh, false);

            // a copy of the settings from before the folder was added, with an ordinary setting changed
            var stale = Settings("[]", true);
            Assert.True(SettingsMigration.PreserveHostOwned(stale, current));
            Assert.Equal(RootsOf(current), RootsOf(stale));
            Assert.True(stale["generalSettings"]["launchStartup"].GetValue<bool>());
            Assert.Equal(7, stale["storageSettings"]["maxStorageGB"].GetValue<int>());
            Assert.Equal(5, stale["storageSettings"]["library"]["watchIntervalMinutes"].GetValue<int>());

            // a client that sends folders of its own (validation skipped), or a list that is not a list
            var forged = Settings("""[ { "id": "x", "path": "C:\\Windows", "watch": true } ]""", false);
            Assert.True(SettingsMigration.PreserveHostOwned(forged, current));
            Assert.Equal(RootsOf(current), RootsOf(forged));
            var odd = Settings("\"x\"", false);
            Assert.True(SettingsMigration.PreserveHostOwned(odd, current));
            Assert.Equal(RootsOf(current), RootsOf(odd));

            // no list at all, no library at all, a library that is not an object: the saved folders are the ones that stay
            var none = Settings(null, false);
            Assert.True(SettingsMigration.PreserveHostOwned(none, current));
            Assert.Equal(RootsOf(current), RootsOf(none));
            var noLibrary = JsonNode.Parse("""{ "storageSettings": { "maxStorageGB": 7 } }""").AsObject();
            Assert.True(SettingsMigration.PreserveHostOwned(noLibrary, current));
            Assert.Equal(RootsOf(current), RootsOf(noLibrary));
            var notObject = JsonNode.Parse("""{ "storageSettings": { "library": 3 } }""").AsObject();
            Assert.True(SettingsMigration.PreserveHostOwned(notObject, current));
            Assert.Equal(RootsOf(current), RootsOf(notObject));

            // nothing changes when it is already the same, and a section that is absent is for PreserveAbsent
            Assert.False(SettingsMigration.PreserveHostOwned(Settings(fresh, true), current));
            Assert.False(SettingsMigration.PreserveHostOwned(JsonNode.Parse("{}").AsObject(), current));
            Assert.False(SettingsMigration.PreserveHostOwned(null, current));
        }

        [Fact]
        public void WhenTheHostHasNoFoldersAFolderSentByThePageIsDropped() {
            var current = Settings(null, false);
            var forged = Settings("""[ { "id": "x", "path": "C:\\Windows" } ]""", false);
            Assert.True(SettingsMigration.PreserveHostOwned(forged, current));
            Assert.Null(forged["storageSettings"]["library"]["roots"]);
            Assert.Equal(5, forged["storageSettings"]["library"]["watchIntervalMinutes"].GetValue<int>());
        }

        [Fact]
        public void TheShortcutsOfTheOldFileAreStillTheOnesThatFire() {
            var root = Load("userSettings.stage1.json");
            var saved = root["keybindSettings"].AsObject().ToDictionary(
                kv => kv.Key,
                kv => (kv.Value["keys"].AsArray().Select(k => k.GetValue<string>()).ToArray(), kv.Value["disabled"].GetValue<bool>()));
            var set = HotkeySets.Build(saved, ["StartStopRecording", "CreateBookmark"], [], null);
            Assert.Equal(["F8"], set.First(b => b.Id == "CreateBookmark").Keys);
            Assert.Equal(["LeftControl", "F9"], set.First(b => b.Id == "StartStopRecording").Keys);
            Assert.False(HotkeyConflictChecker.HasBlocking(HotkeyConflictChecker.Check(set)));
        }
    }
}
