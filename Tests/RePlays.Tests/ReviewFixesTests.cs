using RePlays.Capture;
using RePlays.Highlights;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // the effective recording mode of a game: what decides the auto start in DetectionService
    public class RecordingModePolicyTests {
        private static Func<string, ProfileOverrides> Profiles(params (string Game, string Mode)[] games) {
            var map = games.ToDictionary(g => g.Game, g => new ProfileOverrides { recordingMode = g.Mode });
            return name => map.TryGetValue(name, out var o) ? o : null;
        }

        // the decision as DetectionService takes it: admitted by the mode, then started by itself or only ready
        private static (bool Admitted, bool Starts) Decide(string global, Func<string, ProfileOverrides> lookup, bool listed, params string[] names) {
            string mode = RecordingModePolicy.Effective(global, lookup, names);
            return (RecordingModePolicy.Admits(mode, listed), RecordingModePolicy.StartsByItself(mode));
        }

        [Fact]
        public void GameOverrideBeatsTheGlobalModeBothWays() {
            var lookup = Profiles(("Game A", "manual"), ("Game B", "automatic"));
            // global automatic, game A says manual: it is seen but does not start
            Assert.Equal((true, false), Decide("automatic", lookup, false, "Game A"));
            // global manual, game B says automatic: it starts
            Assert.Equal((true, true), Decide("manual", lookup, false, "Game B"));
            // a game without a profile follows the global mode
            Assert.Equal((true, false), Decide("manual", lookup, false, "Game C"));
            Assert.Equal((true, true), Decide("automatic", lookup, false, "Game C"));
        }

        [Fact]
        public void WhitelistOverrideAdmitsOnlyListedGamesWhateverTheGlobalModeIs() {
            var lookup = Profiles(("Game A", "whitelist"), ("Game B", "automatic"));
            Assert.False(Decide("automatic", lookup, listed: false, "Game A").Admitted);
            Assert.True(Decide("automatic", lookup, listed: true, "Game A").Admitted);
            // global whitelist, but the game has its own automatic profile: the detections find it
            Assert.True(Decide("whitelist", lookup, listed: false, "Game B").Admitted);
            // an unknown game in global whitelist mode is not admitted
            Assert.False(Decide("whitelist", lookup, listed: false, "Game Unknown").Admitted);
        }

        [Fact]
        public void OffModeNeverStartsByItself() {
            Assert.False(RecordingModePolicy.StartsByItself("off"));
            Assert.False(RecordingModePolicy.StartsByItself("manual"));
            Assert.True(RecordingModePolicy.StartsByItself("automatic"));
            Assert.True(RecordingModePolicy.StartsByItself("whitelist"));
        }

        [Fact]
        public void UnknownOverrideValueIsIgnoredAndTheExecutableNameIsASecondKey() {
            Assert.Equal("automatic", RecordingModePolicy.Effective("automatic", new ProfileOverrides { recordingMode = "banana" }));
            Assert.Equal("automatic", RecordingModePolicy.Effective("automatic", (ProfileOverrides)null));
            // an unknown game is titled by its executable, and the profile is keyed by that title
            var lookup = Profiles(("game", "manual"));
            Assert.Equal("manual", RecordingModePolicy.Effective("automatic", lookup, "Game Unknown", "game"));
        }

        [Fact]
        public void TheModeTheDetectionUsesIsTheOneTheResolvedProfileCarries() {
            var global = new CaptureProfile { RecordingMode = "automatic" };
            var ctx = new ResolveContext(CapabilityReport.Empty("fp"), 1440, true, false, false, null);
            var o = new ProfileOverrides { recordingMode = "manual" };
            var resolved = ProfileResolver.Resolve(global, [], o, ctx);
            Assert.Equal(RecordingModePolicy.Effective("automatic", o), resolved.Profile.RecordingMode);
        }
    }

    // a clip shortcut cannot promise more than the buffer the session was started with
    public class SessionRebaseTests {
        private static readonly CaptureProfile Global = new() {
            UseReplayBuffer = true,
            ReplayBufferDuration = 30,
            ReplayBufferSizeMb = 4000,
            Encoder = "Hardware (NVENC)",
            RateControl = "VBR",
            Resolution = 1080,
            FrameRate = 60,
            BitRate = 20,
        };

        private static ResolveContext Ctx() => new(CapabilityReport.Empty("fp"), 1440, true, false, false, null);
        private static ClipHotkey Clip(string id, int seconds, params string[] keys) => new() { id = id, seconds = seconds, keys = keys };

        private static ResolvedProfile Resolve(CaptureProfile global, params ClipHotkey[] clips) => ProfileResolver.Resolve(global, clips, null, Ctx());

        private static Dictionary<string, bool> Active(ResolvedProfile r) => r.Profile.ClipHotkeys.ToDictionary(c => c.id, c => !c.disabled);

        [Fact]
        public void LongerShortcutsOfTheNewGameAreOffUntilTheNextRecording() {
            // game A started the buffer for its 30 s shortcut
            var a = Resolve(Global, Clip("a30", 30, "F10"));
            Assert.Equal(30, a.ReplayBufferMaxTimeSec);
            Assert.True(a.Staging);

            // game B asks for 300 s, 15 s and the whole buffer
            var b = Resolve(Global, Clip("b300", 300, "F9"), Clip("b15", 15, "F8"), Clip("bfull", 0, "F7"));
            var state = new ProfileSessionState<object>();
            state.Begin("A", a, new object());
            Assert.True(state.Rebase("B", b, out var applied));

            var active = Active(applied);
            Assert.False(active["b300"]);
            Assert.True(active["b15"]);
            Assert.True(active["bfull"]);
            Assert.Contains(applied.Warnings, w => w.Code == "clip_exceeds_session_buffer" && w.Field == "b300");
            // the output keeps what it was made with
            Assert.Equal(30, applied.ReplayBufferMaxTimeSec);
            Assert.Equal(a.Buffer, applied.Buffer);
            Assert.Equal("B", state.Game);
        }

        [Fact]
        public void GoingBackToTheFirstGameRestoresItsShortcuts() {
            var a = Resolve(Global, Clip("a30", 30, "F10"));
            var b = Resolve(Global, Clip("b300", 300, "F9"));
            var state = new ProfileSessionState<object>();
            state.Begin("A", a, new object());
            state.Rebase("B", b, out _);
            state.Rebase("A", a, out var back);
            Assert.True(Active(back)["a30"]);
            Assert.DoesNotContain(back.Warnings, w => w.Code.StartsWith("clip_") && w.Code.Contains("session"));
        }

        [Fact]
        public void BufferLimitedBySizeKeepsThePromiseItCanMeet() {
            // 100 MB at 50 Mbps holds about 15 s: that is all a shortcut may ask for
            var small = Global with { ReplayBufferSizeMb = 100, BitRate = 50 };
            var a = Resolve(small, Clip("a10", 10, "F10"));
            Assert.InRange(a.Buffer.CapacitySec, 14, 16);
            var b = Resolve(small, Clip("b10", 10, "F9"), Clip("b20", 20, "F8"));
            var state = new ProfileSessionState<object>();
            state.Begin("A", a, new object());
            state.Rebase("B", b, out var applied);
            Assert.True(Active(applied)["b10"]);
            Assert.False(Active(applied)["b20"]);
        }

        [Fact]
        public void SessionStartedWithoutShortcutsHasNoStagingSoNewShortcutsStayOff() {
            var a = Resolve(Global);
            Assert.False(a.Staging);
            var b = Resolve(Global, Clip("b15", 15, "F9"));
            var state = new ProfileSessionState<object>();
            state.Begin("A", a, new object());
            state.Rebase("B", b, out var applied);
            Assert.False(Active(applied)["b15"]);
            Assert.Contains(applied.Warnings, w => w.Code == "clip_session_without_staging");
        }

        [Fact]
        public void SessionWithoutReplayBufferKeepsShortcutsOff() {
            var a = Resolve(Global with { UseReplayBuffer = false });
            var b = Resolve(Global, Clip("b15", 15, "F9"));
            var state = new ProfileSessionState<object>();
            state.Begin("A", a, new object());
            state.Rebase("B", b, out var applied);
            Assert.False(Active(applied)["b15"]);
            Assert.Contains(applied.Warnings, w => w.Code == "clip_session_without_buffer");
        }

        [Fact]
        public void ShortcutsAreTheOnlyLivePartOfTheSession() {
            var a = Resolve(Global, Clip("a30", 30, "F10"));
            var b = Resolve(Global with { FrameRate = 144, Encoder = "x264" }, Clip("b15", 15, "F9"));
            var state = new ProfileSessionState<object>();
            state.Begin("A", a, new object());
            state.Rebase("B", b, out var applied);
            Assert.Equal(60, applied.Profile.FrameRate);
            Assert.Equal("Hardware (NVENC)", applied.Profile.Encoder);
        }

        [Fact]
        public void RebaseWithoutASessionChangesNothing() {
            var state = new ProfileSessionState<object>();
            Assert.False(state.Rebase("B", Resolve(Global, Clip("b", 15, "F9")), out _));
            Assert.False(state.Active);
        }
    }

    // a start that fails releases everything, and the next one resolves the profile again
    public class StartAttemptTests {
        [Fact]
        public async Task FailedStartCleansUpAndTheNextAttemptResolvesAgain() {
            var state = new ProfileSessionState<string>();
            var global = new CaptureProfile { UseReplayBuffer = true, FrameRate = 60 };
            var ctx = new ResolveContext(CapabilityReport.Empty("fp"), 1440, true, false, false, null);
            int resolutions = 0;
            int frameRate = 60;
            int cleanups = 0;

            Task<bool> Attempt(bool succeed) => StartAttempt.RunAsync(
                () => {
                    resolutions++;
                    // the settings can change between attempts
                    state.Begin("Game", ProfileResolver.Resolve(global with { FrameRate = frameRate }, [], null, ctx), "settings");
                    return Task.FromResult(succeed);
                },
                () => {
                    cleanups++;
                    state.End();
                });

            Assert.False(await Attempt(false));
            Assert.Equal(1, cleanups);
            Assert.False(state.Active);
            Assert.Null(state.Settings);

            frameRate = 30;
            Assert.True(await Attempt(true));
            Assert.Equal(2, resolutions);
            Assert.Equal(1, cleanups);
            Assert.Equal(30, state.Profile.Profile.FrameRate);
        }

        [Fact]
        public async Task ExceptionIsLoggedCleansUpAndReturnsFalse() {
            var errors = new List<Exception>();
            bool cleaned = false;
            bool started = await StartAttempt.RunAsync(() => throw new InvalidOperationException("encoder missing"), () => cleaned = true, errors.Add);
            Assert.False(started);
            Assert.True(cleaned);
            Assert.Single(errors);
        }

        [Fact]
        public async Task SuccessfulStartIsNotCleanedUp() {
            bool cleaned = false;
            Assert.True(await StartAttempt.RunAsync(() => Task.FromResult(true), () => cleaned = true));
            Assert.False(cleaned);
        }

        [Fact]
        public async Task FailingCleanupIsReportedAndDoesNotHideTheFailedStart() {
            var errors = new List<Exception>();
            bool started = await StartAttempt.RunAsync(() => Task.FromResult(false), () => throw new IOException("busy"), errors.Add);
            Assert.False(started);
            Assert.Single(errors);
        }
    }

    // userSettings.json: nothing is deleted, and a save either lands whole or leaves the old file
    public class SettingsFileTests {
        private sealed class MemoryFs : IFileOps {
            public Dictionary<string, string> Files { get; } = new();
            public HashSet<string> Failing { get; } = [];
            public List<string> Calls { get; } = [];

            private void Hit(string op) {
                Calls.Add(op);
                if (Failing.Contains(op)) throw new IOException(op + " failed");
            }

            public bool Exists(string path) => Files.ContainsKey(path);
            public string ReadAllText(string path) => Files[path];
            public void WriteAllText(string path, string content) {
                Hit("write");
                // a failing disk leaves half of the content behind
                if (Failing.Contains("write-partial")) { Files[path] = content[..(content.Length / 2)]; throw new IOException("disk full"); }
                Files[path] = content;
            }
            public void Move(string source, string destination, bool overwrite) {
                Hit("move");
                if (!overwrite && Files.ContainsKey(destination)) throw new IOException("exists");
                Files[destination] = Files[source];
                Files.Remove(source);
            }
            public void Replace(string source, string destination) {
                Hit("replace");
                Files[destination] = Files[source];
                Files.Remove(source);
            }
            public void Copy(string source, string destination, bool overwrite) {
                Hit("copy");
                Files[destination] = Files[source];
            }
            public void Delete(string path) {
                Calls.Add("delete");
                Files.Remove(path);
            }
        }

        private const string Path1 = "cfg/userSettings.json";

        [Fact]
        public void SaveReplacesTheFileAndLeavesNoTemporaryBehind() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "old";
            Assert.True(SettingsFiles.WriteAtomic(fs, Path1, "new"));
            Assert.Equal("new", fs.Files[Path1]);
            Assert.Equal([Path1], fs.Files.Keys.ToArray());
        }

        [Fact]
        public void SaveCreatesTheFileWhenThereIsNone() {
            var fs = new MemoryFs();
            Assert.True(SettingsFiles.WriteAtomic(fs, Path1, "new"));
            Assert.Equal("new", fs.Files[Path1]);
        }

        [Fact]
        public void FailedWriteOfTheTemporaryKeepsTheOldFileAndCleansUp() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "old";
            fs.Failing.Add("write-partial");
            fs.Failing.Add("write");
            var log = new List<string>();
            Assert.False(SettingsFiles.WriteAtomic(fs, Path1, "a long new content", log.Add));
            Assert.Equal("old", fs.Files[Path1]);
            Assert.Equal([Path1], fs.Files.Keys.ToArray());
            Assert.Single(log);
        }

        [Fact]
        public void ReplaceNotAvailableFallsBackToRenamingOverTheOldFile() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "old";
            fs.Failing.Add("replace");
            Assert.True(SettingsFiles.WriteAtomic(fs, Path1, "new"));
            Assert.Equal("new", fs.Files[Path1]);
            Assert.Equal([Path1], fs.Files.Keys.ToArray());
        }

        [Fact]
        public void NothingCanReplaceTheFileSoTheOldOneIsKept() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "old";
            fs.Failing.Add("replace");
            fs.Failing.Add("move");
            Assert.False(SettingsFiles.WriteAtomic(fs, Path1, "new"));
            Assert.Equal("old", fs.Files[Path1]);
            Assert.Equal([Path1], fs.Files.Keys.ToArray());
        }

        [Fact]
        public void AFileThatAnotherProgramHoldsForAMomentIsStillSaved() {
            string dir = Path.Combine(Path.GetTempPath(), "replays-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                string file = Path.Combine(dir, "userSettings.json");
                File.WriteAllText(file, "old");
                var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                var release = Task.Run(async () => { await Task.Delay(100); held.Dispose(); });
                var log = new List<string>();
                Assert.True(SettingsFiles.WriteAtomic(DiskFileOps.Instance, file, "new", log.Add));
                release.Wait();
                Assert.Equal("new", File.ReadAllText(file));
                Assert.Equal([file], Directory.GetFiles(dir));
                // it was in the way: the first try did not work
                if (OperatingSystem.IsWindows()) Assert.NotEmpty(log);
            }
            finally {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void UnreadableFileIsMovedAsideNotDeleted() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{ broken";
            Assert.Equal(AsideResult.Moved, SettingsFiles.SetAside(fs, Path1, Path1 + ".corrupt"));
            Assert.Equal("{ broken", fs.Files[Path1 + ".corrupt"]);
            Assert.DoesNotContain("delete", fs.Calls);
        }

        [Fact]
        public void WhenTheMoveFailsTheFileIsCopiedAndNeverDeleted() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{ broken";
            fs.Failing.Add("move");
            Assert.Equal(AsideResult.Copied, SettingsFiles.SetAside(fs, Path1, Path1 + ".corrupt"));
            Assert.Equal("{ broken", fs.Files[Path1 + ".corrupt"]);
            Assert.Equal("{ broken", fs.Files[Path1]);
            Assert.DoesNotContain("delete", fs.Calls);
        }

        [Fact]
        public void WhenNothingCanKeepItTheFileStaysWhereItIsAndTheResultSaysSo() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{ broken";
            fs.Failing.Add("move");
            fs.Failing.Add("copy");
            var log = new List<string>();
            Assert.Equal(AsideResult.Failed, SettingsFiles.SetAside(fs, Path1, Path1 + ".corrupt", log.Add));
            Assert.Equal("{ broken", fs.Files[Path1]);
            Assert.DoesNotContain("delete", fs.Calls);
            Assert.Equal(2, log.Count);
        }

        [Fact]
        public void TheDiskImplementationWritesAtomicallyNextToTheFile() {
            string dir = Path.Combine(Path.GetTempPath(), "replays-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                string file = Path.Combine(dir, "userSettings.json");
                Assert.True(SettingsFiles.WriteAtomic(DiskFileOps.Instance, file, "{\"v\":1}"));
                Assert.True(SettingsFiles.WriteAtomic(DiskFileOps.Instance, file, "{\"v\":2}"));
                Assert.Equal("{\"v\":2}", File.ReadAllText(file));
                Assert.Equal([file], Directory.GetFiles(dir));

                string aside = file + ".corrupt";
                Assert.Equal(AsideResult.Moved, SettingsFiles.SetAside(DiskFileOps.Instance, file, aside));
                Assert.True(File.Exists(aside));
                Assert.False(File.Exists(file));
            }
            finally {
                Directory.Delete(dir, true);
            }
        }
    }

    // the three shortcuts of one moment are one save, whenever the worker of the first starts
    public class ClipCoalescingTests {
        private static ClipRequest Req(string shortcut, double seconds, double atR) =>
            new("req-" + shortcut, shortcut, seconds, FakeHost.Start.AddSeconds(atR), "Game A");

        // a coalescing window that only ends when the test says so
        private sealed class Gate {
            private readonly TaskCompletionSource open = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public int Waiters;
            public Task Wait(int ms) {
                System.Threading.Interlocked.Increment(ref Waiters);
                return open.Task;
            }
            public void Open() => open.TrySetResult();
        }

        private static (HighlightCoordinator Coordinator, FakeClipHost Host, Gate Gate) Setup() {
            var host = new FakeClipHost { CapacitySec = 120 };
            host.Now = FakeHost.Start.AddSeconds(600);
            host.Inner.SavedLength = 120;
            var gate = new Gate();
            return (new HighlightCoordinator(host) { ClipDelay = gate.Wait }, host, gate);
        }

        [Fact]
        public async Task PressesRegisteredAfterTheFirstWorkerStartedStillShareItsSave() {
            var (c, host, gate) = Setup();
            var p1 = c.RegisterClip(Req("c15", 15, 599.00));
            // the worker of the first press is already running, inside its window
            var run1 = Task.Run(() => c.RunClipAsync(p1));
            while (gate.Waiters < 1) await Task.Yield();
            Assert.Equal(0, host.Inner.SaveCalls);

            var p2 = c.RegisterClip(Req("c30", 30, 599.04));
            var p3 = c.RegisterClip(Req("c60", 60, 599.08));
            var run2 = Task.Run(() => c.RunClipAsync(p2));
            var run3 = Task.Run(() => c.RunClipAsync(p3));
            while (gate.Waiters < 3) await Task.Yield();
            Assert.Equal(0, host.Inner.SaveCalls);

            gate.Open();
            var outcomes = await Task.WhenAll(run1, run2, run3);

            Assert.Equal(1, host.Inner.SaveCalls);
            Assert.Equal(3, host.Cuts.Count);
            Assert.All(outcomes, o => Assert.True(o.Published));
            // each clip still ends at the instant of its own press
            Assert.Equal(15, host.Cuts.First(x => x.Request.ShortcutId == "c15").Marker, 3);
            Assert.Equal(60, host.Cuts.First(x => x.Request.ShortcutId == "c60").Marker, 3);
        }

        [Fact]
        public async Task PressAfterTheWindowClosedMakesItsOwnSave() {
            var (c, host, gate) = Setup();
            gate.Open();
            var first = await c.RunClipAsync(c.RegisterClip(Req("a", 15, 599)));
            var second = await c.RunClipAsync(c.RegisterClip(Req("b", 15, 599.5)));
            Assert.True(first.Published && second.Published);
            Assert.Equal(2, host.Inner.SaveCalls);
        }

        [Fact]
        public async Task StopDuringTheWindowFlushesAtOnceWithoutWaitingForIt() {
            var (c, host, gate) = Setup();
            var press = c.RegisterClip(Req("a", 30, 599.5));
            var run = Task.Run(() => c.RunClipAsync(press));
            while (gate.Waiters < 1) await Task.Yield();

            // the window never opens: the flush must not depend on it
            Assert.True(await c.FlushAsync(FlushReason.Stopped, closeIntake: true).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True((await run.WaitAsync(TimeSpan.FromSeconds(5))).Published);
            Assert.Equal(1, host.Inner.SaveCalls);
        }

        [Fact]
        public async Task WindowCanBeTurnedOffAndThenNothingIsDelayed() {
            var (c, host, gate) = Setup();
            c.ClipCoalesceMs = 0;
            var outcome = await c.RunClipAsync(c.RegisterClip(Req("a", 15, 599))).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(outcome.Published);
            Assert.Equal(0, gate.Waiters);
        }
    }
}