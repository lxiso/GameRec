using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    public class SettingsMigrationTests {
        private static JsonObject Parse(string json) => JsonNode.Parse(json).AsObject();

        // what a file from before stage 1 looks like: no highlightSettings, no schemaVersion
        private const string V0 = """
        { "captureSettings": { "frameRate": 144, "captureHdr": true, "encoder": "Hardware (Nonexistent)", "useReplayBuffer": true, "replayBufferDuration": 45 },
          "keybindSettings": { "CreateBookmark": { "disabled": false, "keys": ["F8"] }, "StartStopRecording": { "disabled": false, "keys": ["LeftControl","F9"] } } }
        """;

        [Fact]
        public void FileWithoutVersionIsV1AndOnlyGetsTheVersionStamp() {
            var root = Parse(V0);
            Assert.Equal(1, SettingsMigration.VersionOf(root));
            var before = root.ToJsonString();
            var result = SettingsMigration.Apply(root);
            Assert.True(result.Changed);
            Assert.Equal(1, result.FromVersion);
            Assert.Equal(SettingsMigration.CurrentVersion, root["schemaVersion"].GetValue<int>());
            // nothing else moved, renamed or dropped: the unverified values stay as the user had them
            Assert.Equal(144, root["captureSettings"]["frameRate"].GetValue<int>());
            Assert.True(root["captureSettings"]["captureHdr"].GetValue<bool>());
            Assert.Equal("Hardware (Nonexistent)", root["captureSettings"]["encoder"].GetValue<string>());
            Assert.Equal(root["captureSettings"].ToJsonString(), Parse(before)["captureSettings"].ToJsonString());
        }

        [Fact]
        public void CurrentVersionIsLeftAlone() {
            var root = Parse("""{ "schemaVersion": 3 }""");
            Assert.False(SettingsMigration.Apply(root).Changed);
            Assert.False(SettingsMigration.Apply(Parse("""{ "schemaVersion": 4 }""")).Changed);
        }

        [Fact]
        public void UiUpdateWithoutTheNewSectionsDoesNotEraseThem() {
            var current = Parse("""{ "gameProfiles": { "Game A": { "overrides": { "frameRate": 30 } } }, "clipHotkeys": [ { "id": "clip-30", "seconds": 30 } ], "highlightSettings": { "enabled": true } }""");
            // a settings page of an older build sends everything it knows and nothing else
            var incoming = Parse("""{ "captureSettings": { "frameRate": 60 } }""");
            int kept = SettingsMigration.PreserveAbsent(incoming, current);
            Assert.Equal(3, kept);
            Assert.Equal(30, incoming["gameProfiles"]["Game A"]["overrides"]["frameRate"].GetValue<int>());
            Assert.Equal("clip-30", incoming["clipHotkeys"][0]["id"].GetValue<string>());
            Assert.True(incoming["highlightSettings"]["enabled"].GetValue<bool>());
        }

        [Fact]
        public void SectionsTheUiDoesSendWinAndAnEmptyOneIsAnEdit() {
            var current = Parse("""{ "clipHotkeys": [ { "id": "clip-30", "seconds": 30 } ] }""");
            var incoming = Parse("""{ "clipHotkeys": [] }""");
            Assert.Equal(0, SettingsMigration.PreserveAbsent(incoming, current));
            Assert.Empty(incoming["clipHotkeys"].AsArray());
        }

        [Fact]
        public void TrailingJunkAfterTheLastBracketIsDropped() {
            Assert.Equal("{\"a\":1}", SettingsMigration.TrimTrailingJunk("{\"a\":1}\0\0 junk"));
        }

        [Fact]
        public void FileNamesForTheBackupAndForACorruptFile() {
            Assert.EndsWith("userSettings.v1.bak", SettingsMigration.BackupFileName(Path.Combine("c", "userSettings.json"), 1));
            Assert.EndsWith(".corrupt-20261215-201103", SettingsMigration.CorruptFileName("userSettings.json", new DateTime(2026, 12, 15, 20, 11, 3)));
        }

        [Fact]
        public void OverridesAreSparseInJson() {
            var json = JsonSerializer.Serialize(new GameProfile { overrides = new ProfileOverrides { frameRate = 30 } });
            Assert.Contains("\"frameRate\":30", json);
            Assert.DoesNotContain("encoder", json);
            Assert.DoesNotContain("matchExe", json);
            var back = JsonSerializer.Deserialize<GameProfile>("""{ "overrides": { "resolution": 720, "somethingNew": 1 } }""");
            Assert.Equal(720, back.overrides.resolution);
            Assert.Null(back.overrides.frameRate);
        }
    }

    public class ProfileResolverTests {
        private static readonly CaptureProfile Global = new() {
            UseReplayBuffer = true, ReplayBufferDuration = 30, ReplayBufferSizeMb = 4000, Encoder = "Hardware (NVENC)",
            RateControl = "VBR", Resolution = 1080, FrameRate = 60, BitRate = 20,
        };

        private static ResolveContext Ctx(CapabilityReport report = null, bool windows = true, bool backendGate = false) =>
            new(report ?? CapabilityReport.Empty("fp"), 1440, windows, false, backendGate, null);

        private static ClipHotkey Clip(string id, int seconds, params string[] keys) => new() { id = id, seconds = seconds, keys = keys };

        [Fact]
        public void NoOverridesGivesTheGlobalProfile() {
            var r = ProfileResolver.Resolve(Global, [], null, Ctx());
            Assert.False(r.UsesOverrides);
            Assert.Equal(Global.Encoder, r.Profile.Encoder);
            Assert.Equal(60, r.Profile.FrameRate);
        }

        [Fact]
        public void OverrideReplacesOnlyWhatIsPresent() {
            var o = new ProfileOverrides { frameRate = 30, replayBufferDuration = 120 };
            var r = ProfileResolver.Resolve(Global, [], o, Ctx());
            Assert.True(r.UsesOverrides);
            Assert.Equal(30, r.Profile.FrameRate);
            Assert.Equal(1080, r.Profile.Resolution);
            Assert.Equal(120, r.Profile.ReplayBufferDuration);
            Assert.Equal("Hardware (NVENC)", r.Profile.Encoder);
        }

        [Fact]
        public void ClipShortcutsOfAGameReplaceTheGlobalListInsteadOfMerging() {
            var global = new List<ClipHotkey> { Clip("clip-30", 30, "F10"), Clip("clip-60", 60, "F11") };
            var o = new ProfileOverrides { clipHotkeys = [Clip("clip-15", 15, "F10")] };
            var r = ProfileResolver.Resolve(Global, global, o, Ctx());
            Assert.Equal(["clip-15"], r.Profile.ClipHotkeys.Select(c => c.id).ToArray());
            var plain = ProfileResolver.Resolve(Global, global, null, Ctx());
            Assert.Equal(2, plain.Profile.ClipHotkeys.Count);
        }

        [Fact]
        public void BufferIsMadeForTheLongestShortcutNotOnlyTheConfiguredDuration() {
            var clips = new List<ClipHotkey> { Clip("a", 15, "F10"), Clip("b", 120, "F11") };
            var r = ProfileResolver.Resolve(Global, clips, null, Ctx());
            Assert.Equal(120, r.ReplayBufferMaxTimeSec);
            Assert.True(r.Buffer.PromisesLongestClip);
        }

        [Fact]
        public void ShortcutsWithoutAKeyOrDisabledDoNotStretchTheBuffer() {
            var clips = new List<ClipHotkey> { Clip("a", 300), new() { id = "b", seconds = 300, keys = ["F11"], disabled = true } };
            var r = ProfileResolver.Resolve(Global, clips, null, Ctx());
            Assert.Equal(30, r.ReplayBufferMaxTimeSec);
        }

        [Fact]
        public void SizeThatCannotHoldTheLongestShortcutIsReportedNotHidden() {
            var small = Global with { ReplayBufferSizeMb = 500, BitRate = 50, ReplayBufferSizeMode = "manual" };
            var r = ProfileResolver.Resolve(small, [Clip("a", 120, "F10")], null, Ctx());
            Assert.False(r.Buffer.PromisesLongestClip);
            Assert.Contains(r.Warnings, w => w.Code == "size_limits_buffer");
            Assert.Equal(500, r.ReplayBufferMaxSizeMb);

            var auto = small with { ReplayBufferSizeMode = "auto" };
            var fixedUp = ProfileResolver.Resolve(auto, [Clip("a", 120, "F10")], null, Ctx());
            Assert.True(fixedUp.Buffer.PromisesLongestClip);
            Assert.True(fixedUp.ReplayBufferMaxSizeMb > 500);
        }

        [Fact]
        public void ClipShortcutsWithoutAReplayBufferWarn() {
            var r = ProfileResolver.Resolve(Global with { UseReplayBuffer = false }, [Clip("a", 30, "F10")], null, Ctx());
            Assert.Contains(r.Warnings, w => w.Code == "clip_hotkeys_need_replay_buffer");
        }

        [Fact]
        public void ClipIdsAreMadeUniqueAndSecondsClamped() {
            var list = ProfileResolver.Normalize([Clip("x", 30), Clip("x", 99999), Clip(null, 0), Clip("", -5)]);
            Assert.Equal(list.Count, list.Select(c => c.id).Distinct().Count());
            Assert.Equal(ProfileResolver.MaxClipSeconds, list[1].seconds);
            Assert.Equal(0, list[3].seconds);
            Assert.All(list, c => Assert.False(string.IsNullOrWhiteSpace(c.label)));
        }

        [Fact]
        public void DiskBackendIsCoercedToRamWhileTheGateIsClosed() {
            var o = new ProfileOverrides { bufferBackend = "disk" };
            var r = ProfileResolver.Resolve(Global, [], o, Ctx());
            Assert.Equal("ram", r.Profile.BufferBackend);
            Assert.Contains(r.Warnings, w => w.Code == "backend_gate_closed");
            Assert.False(ReplayBackendGate.SelectionEnabled);

            var open = ProfileResolver.Resolve(Global, [], o, Ctx(backendGate: true));
            Assert.Equal("disk", open.Profile.BufferBackend);
        }

        [Fact]
        public void UnverifiedSourceModesFallBackToGameWithAReason() {
            var window = ProfileResolver.Resolve(Global, [], new ProfileOverrides { sourceMode = "window" }, Ctx());
            Assert.Equal("game", window.Profile.SourceMode);
            Assert.Contains(window.Warnings, w => w.Code == "source_mode_unavailable");

            var monitor = ProfileResolver.Resolve(Global, [], new ProfileOverrides { sourceMode = "monitor" }, Ctx());
            Assert.Equal("monitor", monitor.Profile.SourceMode);

            var linuxMonitor = ProfileResolver.Resolve(Global, [], new ProfileOverrides { sourceMode = "monitor" }, Ctx(windows: false));
            Assert.Equal("game", linuxMonitor.Profile.SourceMode);

            var exp = ProfileResolver.Resolve(Global, [], new ProfileOverrides { sourceMode = "window" }, Ctx() with { ExperimentalWindowCapture = true });
            Assert.Equal("window", exp.Profile.SourceMode);
        }

        [Fact]
        public void OldProfileWith144FpsIsKeptAndFlaggedNotRewritten() {
            var old = Global with { FrameRate = 144, CaptureHdr = false };
            var r = ProfileResolver.Resolve(old, [], null, Ctx());
            Assert.Equal(144, r.Profile.FrameRate);
            Assert.Contains(r.Warnings, w => w.Code == "capture_not_verified");
        }

        [Fact]
        public void AFailedCombinationStepsDownTheLadderAndSaysSo() {
            var report = CapabilityReport.Empty("fp");
            report.Record(new CapabilityEntry { Encoder = "Hardware (NVENC)", Path = "replay_buffer", Resolution = 1080, Fps = 60, Status = CapabilityStatus.Failed });
            var r = ProfileResolver.Resolve(Global, [], null, Ctx(report));
            Assert.Contains(r.Warnings, w => w.Code == "fallback_applied");
            Assert.NotEqual((1080, 60, "Hardware (NVENC)"), (r.Profile.Resolution, r.Profile.FrameRate, r.Profile.Encoder));
            Assert.Equal(30, r.Profile.FrameRate);
        }

        [Fact]
        public void HdrIsNeverSelectableWhileThePipelineIsMissing() {
            var hdr = Global with { CaptureHdr = true };
            var r = ProfileResolver.Resolve(hdr, [], null, Ctx());
            Assert.Contains(r.Warnings, w => w.Code == "capture_not_available" && w.Detail == "hdr_pipeline_missing");
        }
    }

    public class CapabilityTests {
        private static CapabilityReport Report(params CapabilityEntry[] entries) {
            var r = CapabilityReport.Empty("fp");
            foreach (var e in entries) r.Record(e);
            return r;
        }

        private static CapabilityEntry Entry(string enc, int res, int fps, CapabilityStatus s, string path = "replay_buffer") =>
            new() { Encoder = enc, Path = path, Resolution = res, Fps = fps, Status = s };

        [Fact]
        public void BaselineIsSelectableButNeverCalledVerified() {
            var e = CapabilityGate.Evaluate(CapabilityReport.Empty("fp"), "Hardware (NVENC)", "replay_buffer", 1080, 60, false, 1440);
            Assert.Equal(ExposureState.Unverified, e.State);
            Assert.True(e.Selectable);
        }

        [Fact]
        public void AboveBaselineNeedsEvidence() {
            var none = CapabilityReport.Empty("fp");
            Assert.Equal(ExposureState.NeedsProbe, CapabilityGate.Evaluate(none, "Software (x264)", "replay_buffer", 2160, 60, false, 2160).State);
            // 1440p at 60 fps is what the page always offered on a monitor that has it
            Assert.Equal(ExposureState.Unverified, CapabilityGate.Evaluate(none, "Software (x264)", "replay_buffer", 1440, 60, false, 1440).State);
            Assert.Equal(ExposureState.NeedsProbe, CapabilityGate.Evaluate(none, "Software (x264)", "replay_buffer", 1080, 144, false, 1440).State);
            // unless the user chose to see the tiers nobody verified: still not called verified
            Assert.Equal(ExposureState.Unverified, CapabilityGate.Evaluate(none, "Software (x264)", "replay_buffer", 1080, 144, false, 1440, unlockTiers: true).State);
            Assert.Equal(ExposureState.Blocked, CapabilityGate.Evaluate(none, "Software (x264)", "replay_buffer", 1080, 60, true, 1440, unlockTiers: true).State);
            var proven = Report(Entry("Software (x264)", 1080, 144, CapabilityStatus.Verified));
            var e = CapabilityGate.Evaluate(proven, "Software (x264)", "replay_buffer", 1080, 144, false, 1440);
            Assert.Equal(ExposureState.Verified, e.State);
            // proof for the replay buffer does not carry over to the session file
            Assert.Equal(ExposureState.NeedsProbe, CapabilityGate.Evaluate(proven, "Software (x264)", "session_file", 1080, 144, false, 1440).State);
        }

        [Fact]
        public void ResolutionAboveTheMonitorIsBlocked() {
            var e = CapabilityGate.Evaluate(Report(Entry("Software (x264)", 2160, 60, CapabilityStatus.Verified)), "Software (x264)", "replay_buffer", 2160, 60, false, 1440);
            Assert.Equal(ExposureState.Blocked, e.State);
        }

        [Fact]
        public void HdrStaysBlockedEvenWithAnEntry() {
            var rep = Report(new CapabilityEntry { Encoder = "Hardware (NVENC)", Path = "replay_buffer", Resolution = 1080, Fps = 60, Hdr = true, Status = CapabilityStatus.Verified });
            Assert.Equal(ExposureState.Blocked, CapabilityGate.Evaluate(rep, "Hardware (NVENC)", "replay_buffer", 1080, 60, true, 1440).State);
        }

        [Fact]
        public void ReportFromAnotherMachineStateIsDiscarded() {
            var rep = Report(Entry("Software (x264)", 1440, 60, CapabilityStatus.Verified));
            Assert.Same(rep, rep.ForFingerprint("fp"));
            var other = rep.ForFingerprint("fp-new-driver");
            Assert.Empty(other.Entries);
            Assert.Equal("fp-new-driver", other.Fingerprint);
        }

        [Fact]
        public void ReportSurvivesJson() {
            var rep = Report(Entry("Hardware (NVENC)", 1080, 60, CapabilityStatus.Verified));
            rep.Entries[0].Evidence = new CapabilityEvidence { Seconds = 4, AchievedFps = 59.9, DroppedRatio = 0.0 };
            var back = JsonSerializer.Deserialize<CapabilityReport>(JsonSerializer.Serialize(rep));
            Assert.Equal(CapabilityStatus.Verified, back.Entries[0].Status);
            Assert.Equal(59.9, back.Entries[0].Evidence.AchievedFps);
        }

        [Fact]
        public void CatalogCoversWhatTheRecorderListsAndFillsTheMissingRateControls() {
            Assert.Equal("jim_hevc_nvenc", EncoderCatalog.ByLabel("Hardware (NVENC HEVC)").LibObsId);
            Assert.Equal("hevc", EncoderCatalog.CodecOf("Hardware (AMD HEVC)"));
            Assert.NotEmpty(EncoderCatalog.RateControlsFor("Hardware (NVENC HEVC)"));
            Assert.NotEmpty(EncoderCatalog.RateControlsFor("Hardware (NVENC AV1)"));
            Assert.Equal(EncoderCatalog.All.Count, EncoderCatalog.All.Select(e => e.Label).Distinct().Count());
            Assert.Equal(EncoderCatalog.All.Count, EncoderCatalog.All.Select(e => e.LibObsId).Distinct().Count());
        }

        [Fact]
        public void LadderGoesFromAv1ToHevcToH264ToSoftware() {
            var rep = Report(
                Entry("Hardware (AMD AV1)", 1080, 60, CapabilityStatus.Failed),
                Entry("Hardware (AMD AV1)", 1080, 30, CapabilityStatus.Failed),
                Entry("Hardware (AMD AV1)", 720, 60, CapabilityStatus.Failed),
                Entry("Hardware (AMD HEVC)", 1080, 60, CapabilityStatus.Failed));
            var steps = FallbackPlanner.Plan(rep, "replay_buffer", "Hardware (AMD AV1)", 1080, 60, EncoderCatalog.All.Select(e => e.Label).ToArray(), 1440);
            var firstOlder = EncoderCatalog.ByLabel(steps.First(s => s.Reason.StartsWith("older_codec")).Encoder);
            Assert.Equal("h264", firstOlder.Codec);
            Assert.Equal("amd", firstOlder.Vendor);
            Assert.DoesNotContain(steps, s => s.Encoder == "Hardware (AMD AV1)" && s.Fps == 60 && s.Resolution == 1080);
            Assert.DoesNotContain(steps, s => s.Encoder == "Hardware (AMD HEVC)" && s.Fps == 60 && s.Resolution == 1080);
            Assert.Equal("Software (x264)", steps.Last().Encoder);
        }

        [Fact]
        public void LadderOnlyOffersEncodersThatExist() {
            var steps = FallbackPlanner.Plan(CapabilityReport.Empty("fp"), "replay_buffer", "Hardware (NVENC)", 1080, 60, ["Hardware (NVENC)", "Software (x264)"], 1440);
            Assert.All(steps, s => Assert.Contains(s.Encoder, new[] { "Hardware (NVENC)", "Software (x264)" }));
            // nothing above the tier is offered as a fallback
            Assert.All(steps, s => Assert.True(s.Resolution <= 1080 && s.Fps <= 60));
        }

        [Fact]
        public void PresetsAreFilteredByWhatTheHardwareHasShown() {
            var none = Presets.Visible(CapabilityReport.Empty("fp"), "Software (x264)", "replay_buffer", 1440).Select(p => p.Preset.Id).ToArray();
            Assert.Contains("high", none);
            // 1080p120 is offered only as something to test, never as selectable
            var p120 = Presets.Visible(CapabilityReport.Empty("fp"), "Software (x264)", "replay_buffer", 1080).First(p => p.Preset.Id == "1080p120");
            Assert.False(p120.Exposure.Selectable);
            Assert.Contains("1440p60", none);
            Assert.DoesNotContain("2160p60", none);

            var proven = Report(Entry("Software (x264)", 1080, 120, CapabilityStatus.Verified));
            var ok = Presets.Visible(proven, "Software (x264)", "replay_buffer", 1080).First(p => p.Preset.Id == "1080p120");
            Assert.True(ok.Exposure.Selectable);
        }

        [Fact]
        public void PresetIsInferredFromTheValuesLikeTheSettingsPageDid() {
            Assert.Equal("low", Presets.Infer(480, 15, 5, 1080));
            Assert.Equal("ultra", Presets.Infer(1080, 60, 50, 1080));
            Assert.Equal("ultra", Presets.Infer(1440, 60, 50, 1440));
            Assert.Equal("custom", Presets.Infer(1080, 60, 12, 1080));
        }

        [Theory]
        [InlineData(60, 59.9, 0.0, true, true, CapabilityStatus.Verified)]
        [InlineData(60, 56.0, 0.0, true, true, CapabilityStatus.Failed)]
        [InlineData(60, 60.0, 0.02, true, true, CapabilityStatus.Failed)]
        [InlineData(60, 60.0, 0.0, false, true, CapabilityStatus.Failed)]
        [InlineData(60, 60.0, 0.0, true, false, CapabilityStatus.Failed)]
        public void ProbeCriteriaDecideTheStatus(int target, double fps, double dropped, bool decodable, bool props, CapabilityStatus expected) {
            Assert.Equal(expected, ProbeCriteria.Evaluate(target, fps, dropped, decodable, props));
        }
    }

    public class SourceSwitchTests {
        [Fact]
        public void SwitchRunsToActiveAndATimeoutKeepsTheOldSource() {
            var s = SourceState.Active;
            s = SourceStateMachine.Next(s, SourceEvent.SwitchRequested).Value;
            Assert.Equal(SourceState.Switching, s);
            Assert.Equal(SourceState.Active, SourceStateMachine.Next(s, SourceEvent.SwitchReady));
            Assert.Equal(SourceState.Active, SourceStateMachine.Next(s, SourceEvent.SwitchTimeout));
        }

        [Fact]
        public void WindowClosingWithTheProcessAliveDegradesAndTheProcessEndingStops() {
            Assert.Equal(SourceState.Degraded, SourceStateMachine.Next(SourceState.Active, SourceEvent.WindowClosed));
            Assert.Equal(SourceState.Active, SourceStateMachine.Next(SourceState.Degraded, SourceEvent.FallbackApplied));
            Assert.Equal(SourceState.Ending, SourceStateMachine.Next(SourceState.Degraded, SourceEvent.ProcessEnded));
            // closed in the middle of a switch: the switch is given up
            Assert.Equal(SourceState.Degraded, SourceStateMachine.Next(SourceState.Switching, SourceEvent.WindowClosed));
        }

        [Fact]
        public void LateOrRepeatedEventsAreIgnored() {
            Assert.Null(SourceStateMachine.Next(SourceState.NoSession, SourceEvent.SwitchReady));
            Assert.Null(SourceStateMachine.Next(SourceState.Active, SourceEvent.SwitchReady));
            Assert.Null(SourceStateMachine.Next(SourceState.Switching, SourceEvent.SwitchRequested));
            Assert.Null(SourceStateMachine.Next(SourceState.Ending, SourceEvent.WindowClosed));
        }

        [Fact]
        public void IdleDesktopStartsOnlyWhenAsked() {
            Assert.Equal(SourceState.Idle, SourceStateMachine.Next(SourceState.NoSession, SourceEvent.AppStarted, idleCapture: true));
            Assert.Equal(SourceState.NoSession, SourceStateMachine.Next(SourceState.NoSession, SourceEvent.AppStarted, idleCapture: false));
            Assert.Equal(SourceState.Preparing, SourceStateMachine.Next(SourceState.Idle, SourceEvent.GameDetected, transitionToGame: true));
            Assert.Equal(SourceState.Idle, SourceStateMachine.Next(SourceState.Idle, SourceEvent.GameDetected, transitionToGame: false));
        }

        [Fact]
        public void GameDetectedWhileIdleSwitchesInPlaceOnlyWithTheSceneGraphAndOtherwiseRestarts() {
            Assert.Equal(GameDetectedAction.SwitchInPlace, TransitionPolicy.OnGameDetected(true, true, true, true));
            Assert.Equal(GameDetectedAction.RestartOnGame, TransitionPolicy.OnGameDetected(true, true, true, false));
            Assert.Equal(GameDetectedAction.RegisterOnly, TransitionPolicy.OnGameDetected(true, true, false, true));
            // a second game while a game is recorded is only remembered
            Assert.Equal(GameDetectedAction.RegisterOnly, TransitionPolicy.OnGameDetected(true, false, true, true));
            Assert.Equal(GameDetectedAction.StartSession, TransitionPolicy.OnGameDetected(false, false, true, false));
        }

        private static CaptureTarget Game(int pid, string name) => new(CaptureSourceKind.Game, pid, name + ".exe", name, "cls", GameName: name);
        private static readonly CaptureTarget Monitor = new(CaptureSourceKind.Monitor, MonitorId: "m1");

        [Fact]
        public void SwitchShortcutCyclesMonitorThenNewestGameThenOlderOnes() {
            var reg = new GameCandidateRegistry();
            reg.Add(Game(1, "A"));
            reg.Add(Game(2, "B"));
            var a = reg.Next(Monitor, Monitor);
            Assert.Equal(2, a.Pid);
            var b = reg.Next(a, Monitor);
            Assert.Equal(1, b.Pid);
            Assert.Equal(Monitor.Key, reg.Next(b, Monitor).Key);
        }

        [Fact]
        public void SingleCandidateGivesNothingToSwitchTo() {
            var reg = new GameCandidateRegistry();
            Assert.Null(reg.Next(Monitor, Monitor));
            reg.Add(Game(1, "A"));
            // monitor and one game are two
            Assert.NotNull(reg.Next(Monitor, Monitor));
            Assert.Null(reg.Next(Game(1, "A"), null));
        }

        [Fact]
        public void ClosedGameLeavesTheCycle() {
            var reg = new GameCandidateRegistry();
            reg.Add(Game(1, "A"));
            reg.Add(Game(2, "B"));
            reg.Remove(2);
            Assert.Equal(1, reg.Next(Monitor, Monitor).Pid);
            Assert.Equal(Monitor.Key, reg.Next(Game(1, "A"), Monitor).Key);
        }

        [Fact]
        public void AClipIsGivenToTheGameThatWasOnAtTheMomentOfThePress() {
            var log = new SourceSegmentLog();
            log.Record(0, CaptureSourceKind.Monitor, "Desktop");
            log.Record(612.4, CaptureSourceKind.Game, "Counter-Strike 2");
            Assert.Equal("Desktop", log.GameAt(600));
            Assert.Equal("Counter-Strike 2", log.GameAt(612.4));
            Assert.Equal("Counter-Strike 2", log.GameAt(700));
            // a clip of [600; 630] sees both, the second one 12.4 s in
            var seg = log.ForClip(600, 30);
            Assert.Equal(2, seg.Count);
            Assert.Equal(0, seg[0].t);
            Assert.Equal(12.4, seg[1].t, 3);
        }

        [Fact]
        public void RepeatedSegmentIsNotRecordedTwice() {
            var log = new SourceSegmentLog();
            log.Record(0, CaptureSourceKind.Game, "A");
            log.Record(5, CaptureSourceKind.Game, "A");
            Assert.Single(log.Snapshot());
        }

        [Fact]
        public void SourceIdsPerPlatform() {
            Assert.Equal("game_capture", SourceIds.For(CaptureSourceKind.Game, true));
            Assert.Equal("xcomposite_input", SourceIds.For(CaptureSourceKind.Game, false));
            // no verified id for a Linux monitor: nothing is promised
            Assert.Null(SourceIds.For(CaptureSourceKind.Monitor, false));
            Assert.Equal("title#3Apart:cls:g.exe", new CaptureTarget(CaptureSourceKind.Window, 1, "g.exe", "title:part", "cls").WindowString);
        }
    }

    [Collection("Real FFmpeg")]
    public class BenchTests {
        private static List<PacketInfo> Frames(int count, double fps, params int[] skip) {
            var list = new List<PacketInfo>();
            for (int i = 0; i < count; i++) {
                if (skip.Contains(i)) continue;
                list.Add(new PacketInfo(i / fps, 1 / fps, i % 30 == 0));
            }
            return list;
        }

        [Fact]
        public void CleanStreamPassesContinuity() {
            var r = ContinuityAnalyzer.Analyze(Frames(600, 30), 30, 20, 0.02);
            Assert.True(r.Passed, string.Join("; ", r.Failures));
        }

        [Fact]
        public void DroppedFramesAreAGapAndAWrongFrameCount() {
            var r = ContinuityAnalyzer.Analyze(Frames(600, 30, 100, 101, 102, 103), 30, 20, 0);
            Assert.False(r.Passed);
            Assert.Equal(1, r.GapsOverThreshold);
            Assert.Contains(r.Failures, f => f.Contains("frames, expected"));
        }

        [Fact]
        public void DuplicatedTimestampIsNotMonotonic() {
            var frames = Frames(600, 30);
            frames[200] = frames[199];
            Assert.False(ContinuityAnalyzer.Analyze(frames, 30, 20, 0).PtsMonotonic);
        }

        [Fact]
        public void AudioVideoOffsetBeyondTheLimitFails() {
            Assert.False(ContinuityAnalyzer.Analyze(Frames(600, 30), 30, 20, 0.25).Passed);
        }

        [Fact]
        public void PercentilesUseTheNearestRank() {
            var s = Stats.Latency(Enumerable.Range(1, 100).Select(x => (double)x));
            Assert.Equal(50, s.P50);
            Assert.Equal(95, s.P95);
            Assert.Equal(100, s.Max);
            Assert.Equal(0, Stats.Latency([]).Count);
        }

        [Fact]
        public void SlopeFindsALeak() {
            var flat = Enumerable.Range(0, 10).Select(i => ((double)i, 100.0)).ToList();
            var leak = Enumerable.Range(0, 10).Select(i => ((double)i, 100.0 + 5 * i)).ToList();
            Assert.Equal(0, Stats.Slope(flat), 6);
            Assert.Equal(5, Stats.Slope(leak), 6);
        }

        [Fact]
        public void RunThatWasNotMeasuredIsNeverApproved() {
            var run = new BenchRun("ram", 30, 60, 20000, new LatencyStats(0, 0, 0, 0), null, null, null, null, false, "no libobs");
            var verdict = BenchVerdict.Evaluate(run, 500);
            Assert.Single(verdict);
            Assert.StartsWith("not measured", verdict[0]);
        }

        [Fact]
        public void VerdictCatchesSlowSavesAndHeavyWrites() {
            var run = new BenchRun("disk", 30, 30, 4000, new LatencyStats(30, 1, 4.2, 5), null, 100e6, 4000 * 1000 / 8.0 * 60 * 2, 1e6, true, "");
            var failures = BenchVerdict.Evaluate(run, 500);
            Assert.Contains(failures, f => f.StartsWith("save p95"));
            Assert.Contains(failures, f => f.Contains("writes above the bitrate"));
        }

        [Fact]
        public void SegmentRingKeepsTheCapacityPlusTheSpareAndLeavesOutTheOpenSegment() {
            var ring = new SegmentRing(2, 10, 2);
            Assert.Equal(7, ring.MaxSegments);
            for (int i = 0; i < 12; i++) ring.Add(new SegmentInfo(i, "s" + i, 100));
            var expired = ring.TakeExpired();
            Assert.Equal([0, 1, 2, 3, 4], expired.Select(e => e.Index).ToArray());
            Assert.Equal(7, ring.Count);
            Assert.Equal(700, ring.FootprintBytes);
            // 10 s of footage is 5 closed segments, and segment 11 (the newest) is still open
            var save = ring.ForSave(10);
            Assert.Equal([6, 7, 8, 9, 10], save.Select(s => s.Index).ToArray());
        }

        // the real thing, with ffmpeg: a rolling segment recorder, a save by concatenation and the
        // continuity of what it saved. Takes about twenty seconds because the source runs in real time
        [Fact]
        public async Task DiskPrototypeSavesAContinuousFileAndKeepsItsFootprint() {
            var tools = TestFfmpeg.Find();
            if (tools == null) return;
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gamerec-bench-" + Guid.NewGuid().ToString("N"))).FullName;
            try {
                var runs = await ReplayBench.RunAsync(tools, dir, bufferSec: 6, runSec: 16, saves: 2, fps: 30, videoKbps: 2000, segmentSec: 1);
                Assert.False(runs[0].Measured);
                var disk = runs[1];
                Assert.True(disk.Measured);
                Assert.Equal(2, disk.SaveLatency.Count);
                Assert.True(disk.Continuity.Passed, string.Join("; ", disk.Continuity.Failures));
                Assert.InRange(disk.Continuity.Frames, 5 * 30 - 2, 7 * 30 + 2);
                // the footprint is the capacity plus the spare segments, not what was written
                Assert.True(disk.FootprintBytes < disk.BytesWrittenPerMinute * 2);
                Assert.True(Directory.GetFiles(Path.Combine(dir, "segments"), "seg_*.ts").Length == 0, "segments are removed on dispose");
            }
            finally {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
