using RePlays.Capture;
using RePlays.Highlights;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // the fake libobs and disk of FakeHost, plus what the clip shortcuts ask of the app
    internal sealed class FakeClipHost : IHighlightHost, ICaptureClipHost {
        public readonly FakeHost Inner = new();
        public double CapacitySec { get; set; } = 120;
        // shortcut ids whose cut fails
        public HashSet<string> FailCut { get; } = [];
        public List<(string Saved, ClipRequest Request, TrimPlan Plan, double Marker, bool Last)> Cuts { get; } = [];
        public List<(string Path, IReadOnlyList<ClipRequest> Failed, string Reason)> Kept { get; } = [];

        public DateTime Now { get => Inner.Now; set => Inner.Now = value; }
        public DateTime RecordingStart => Inner.RecordingStart;
        public bool IsRecording => Inner.IsRecording;
        public string GameTitle => Inner.GameTitle;
        public bool ReplayBufferActive => Inner.ReplayBufferActive;
        public int ReplayBufferDurationSec => Inner.ReplayBufferDurationSec;
        public int ReplayBufferSizeMb => Inner.ReplayBufferSizeMb;
        public HighlightSettings Settings => Inner.Settings;
        public long? GetFreeBytes() => Inner.GetFreeBytes();
        public Task<ReplaySaveResult> SaveReplayBufferAsync() => Inner.SaveReplayBufferAsync();
        public Task<ClipFileInfo> InspectClipAsync(string path) => Inner.InspectClipAsync(path);
        public void DeleteClipFile(string path) => Inner.DeleteClipFile(path);
        public void PublishClip(string path, IReadOnlyList<ClipMarker> markers, AutoClipInfo info) => Inner.PublishClip(path, markers, info);
        public void AddSessionMarker(ClipMarker marker, DateTime observedAt) => Inner.AddSessionMarker(marker, observedAt);
        public void Notify(HighlightNotice notice) => Inner.Notify(notice);
        public void Log(string message) { }

        public double ReplayBufferCapacitySec => CapacitySec;

        public Task<ClipOutcome> CutAndPublishAsync(string savedPath, double fileLength, ClipRequest request, TrimPlan plan, double markerTime, bool lastOfSave) {
            lock (Cuts) Cuts.Add((savedPath, request, plan, markerTime, lastOfSave));
            lock (Inner.Journal) Inner.Journal.Add("cut:" + request.ShortcutId);
            if (FailCut.Contains(request.ShortcutId)) return Task.FromResult(new ClipOutcome(false, null, 0, false, true, "reencode", "duration_off_by_3s"));
            return Task.FromResult(new ClipOutcome(true, request.ShortcutId + "-clp.mp4", plan.Length, plan.Shortened, false, "copy", null));
        }

        public void KeepFullReplay(string savedPath, IReadOnlyList<ClipRequest> failed, string reason) => Kept.Add((savedPath, failed, reason));
    }

    public class ClipRequestTests {
        private static ClipRequest Req(string shortcut, double seconds, double atR, string game = "Game A") =>
            new("req-" + shortcut, shortcut, seconds, FakeHost.Start.AddSeconds(atR), game);

        // the clock is at saveR and the replay buffer holds fileLength seconds
        private static (HighlightCoordinator Coordinator, FakeClipHost Host) Setup(double saveR, double fileLength, double capacity = 120) {
            var host = new FakeClipHost { CapacitySec = capacity };
            host.Now = FakeHost.Start.AddSeconds(saveR);
            host.Inner.SavedLength = fileLength;
            return (new HighlightCoordinator(host), host);
        }

        [Fact]
        public async Task ShortcutsPressedTogetherAreOneSaveAndThreeCuts() {
            var (c, host) = Setup(saveR: 600, fileLength: 120);
            var p15 = c.RegisterClip(Req("clip-15", 15, 598.8));
            var p30 = c.RegisterClip(Req("clip-30", 30, 599.2));
            var p60 = c.RegisterClip(Req("clip-60", 60, 599.2));

            // the first run takes the whole batch; the other two runs find their press done
            var first = await c.RunClipAsync(p15);
            var second = await c.RunClipAsync(p30);
            var third = await c.RunClipAsync(p60);

            Assert.Equal(1, host.Inner.SaveCalls);
            Assert.Equal(3, host.Cuts.Count);
            Assert.All(new[] { first, second, third }, o => Assert.True(o.Published));
            Assert.Equal([15.0, 30.0, 60.0], host.Cuts.Select(x => x.Plan.Length).OrderBy(x => x).ToArray());
            // all of them are cut from the same file, which is deleted once the cuts are done
            Assert.All(host.Cuts, x => Assert.Equal("clip1.mp4", x.Saved));
            Assert.Equal(["clip1.mp4"], host.Inner.Deleted);
        }

        [Fact]
        public async Task EachCutEndsWhereItsOwnPressWas() {
            var (c, host) = Setup(saveR: 600, fileLength: 120);
            // the save is 1.2 s after the first press and 0.8 s after the second
            var a = c.RegisterClip(Req("a", 30, 598.8));
            c.RegisterClip(Req("b", 60, 599.2));
            await c.RunClipAsync(a);

            var cutA = host.Cuts.First(x => x.Request.ShortcutId == "a");
            var cutB = host.Cuts.First(x => x.Request.ShortcutId == "b");
            // file covers [480;600]: a ends at 598.8 -> 118.8 in the file, starts 88.8
            Assert.Equal(88.8, cutA.Plan.Start, 3);
            Assert.Equal(119.2 - 60, cutB.Plan.Start, 3);
            // the press is marked at the end of each clip
            Assert.Equal(30, cutA.Marker, 3);
            Assert.Equal(60, cutB.Marker, 3);
        }

        [Fact]
        public async Task BufferShorterThanAShortcutPublishesWhatThereIsAndSaysSo() {
            var (c, host) = Setup(saveR: 600, fileLength: 45);
            var p = c.RegisterClip(Req("clip-60", 60, 597));
            var outcome = await c.RunClipAsync(p);

            Assert.True(outcome.Published);
            Assert.True(outcome.Shortened);
            Assert.Contains(host.Inner.Notices, n => n.Kind == HighlightNoticeKind.ClipShortened && n.Message.Contains("held less"));
            Assert.DoesNotContain(host.Inner.Notices, n => n.Kind == HighlightNoticeKind.ClipSaved);
        }

        [Fact]
        public async Task FullShortcutGoesLastSoItsFileCanBeMoved() {
            var (c, host) = Setup(saveR: 600, fileLength: 120);
            var full = c.RegisterClip(Req("full", 0, 599));
            var thirty = c.RegisterClip(Req("clip-30", 30, 599));
            await c.RunClipAsync(full);

            Assert.Equal("clip-30", host.Cuts[0].Request.ShortcutId);
            Assert.False(host.Cuts[0].Last);
            Assert.Equal("full", host.Cuts[1].Request.ShortcutId);
            Assert.True(host.Cuts[1].Last);
            Assert.True((await thirty.Completion).Published);
        }

        [Fact]
        public async Task FailedCutKeepsTheFullReplayAndIsNotCalledAClip() {
            var (c, host) = Setup(saveR: 600, fileLength: 120);
            host.FailCut.Add("clip-30");
            var good = c.RegisterClip(Req("clip-15", 15, 599));
            var bad = c.RegisterClip(Req("clip-30", 30, 599));
            await c.RunClipAsync(good);

            Assert.True((await good.Completion).Published);
            var failed = await bad.Completion;
            Assert.False(failed.Published);
            Assert.True(failed.TrimFailed);
            var kept = Assert.Single(host.Kept);
            Assert.Equal("clip1.mp4", kept.Path);
            Assert.Equal("clip-30", Assert.Single(kept.Failed).ShortcutId);
            // the replay is not deleted while it is the only copy of what failed
            Assert.Empty(host.Inner.Deleted);
            Assert.Contains(host.Inner.Notices, n => n.Kind == HighlightNoticeKind.SaveFailed && n.Message.Contains("full replay was kept"));
        }

        [Fact]
        public async Task SaveFailureFailsEveryPressWithAWarning() {
            var (c, host) = Setup(saveR: 600, fileLength: 120);
            host.Inner.SaveSucceeds = false;
            var a = c.RegisterClip(Req("a", 15, 599));
            var b = c.RegisterClip(Req("b", 30, 599));
            Assert.False((await c.RunClipAsync(a)).Published);
            Assert.False((await b.Completion).Published);
            Assert.Empty(host.Cuts);
            Assert.Contains(host.Inner.Notices, n => n.Kind == HighlightNoticeKind.SaveFailed);
        }

        [Fact]
        public async Task NoRoomOnDiskMeansNoSaveAtAll() {
            var (c, host) = Setup(saveR: 600, fileLength: 120);
            host.Inner.FreeBytes = 100L * 1024 * 1024;
            var a = c.RegisterClip(Req("a", 30, 599));
            Assert.False((await c.RunClipAsync(a)).Published);
            Assert.Equal(0, host.Inner.SaveCalls);
            Assert.Contains(host.Inner.Notices, n => n.Kind == HighlightNoticeKind.NoSpace);
        }

        [Fact]
        public async Task PressAfterTheEndOfTheRecordingIsRefused() {
            var (c, host) = Setup(saveR: 600, fileLength: 120);
            await c.FlushAsync(FlushReason.Stopped, closeIntake: true);
            var press = c.RegisterClip(Req("a", 30, 599));
            var outcome = await press.Completion;
            Assert.False(outcome.Published);
            Assert.Equal("refused", outcome.Reason);
            Assert.Equal(0, host.Inner.SaveCalls);
        }

        [Fact]
        public async Task FinalFlushCutsThePressesThatAreStillWaiting() {
            var (c, host) = Setup(saveR: 600, fileLength: 120);
            var press = c.RegisterClip(Req("clip-30", 30, 599.5));
            Assert.True(c.HasPending);
            Assert.True(await c.FlushAsync(FlushReason.Stopped, closeIntake: true));
            Assert.True((await press.Completion).Published);
            Assert.False(c.HasPending);
            // and the run that was queued behind finds its press already done, with no second save
            await c.RunClipAsync(press);
            Assert.Equal(1, host.Inner.SaveCalls);
        }

        [Fact]
        public async Task ClipSavesNeverOverlapWithTheManualHotkeySave() {
            var (c, host) = Setup(saveR: 600, fileLength: 120);
            host.Inner.SaveTime = TimeSpan.FromMilliseconds(40);
            var manual = c.RegisterManual(host.Now, null);
            var press = c.RegisterClip(Req("clip-30", 30, 599));
            await Task.WhenAll(c.RunManualAsync(manual), c.RunClipAsync(press));
            Assert.Equal(1, host.Inner.MaxConcurrentSaves);
            Assert.Equal(2, host.Inner.SaveCalls);
        }

        [Fact]
        public async Task PressMomentOutsideTheFileIsDiscardedNotCut() {
            var (c, host) = Setup(saveR: 600, fileLength: 20);
            // pressed 500 s before the save: the file only holds the last 20 s
            var press = c.RegisterClip(Req("a", 30, 100));
            var outcome = await c.RunClipAsync(press);
            Assert.False(outcome.Published);
            Assert.Equal("moment_not_in_file", outcome.Reason);
            Assert.Empty(host.Cuts);
            Assert.Contains(host.Inner.Notices, n => n.Kind == HighlightNoticeKind.ClipDiscarded);
        }

        [Fact]
        public async Task HostWithoutClipSupportKeepsTheStageOneBehaviour() {
            var plain = new FakeHost();
            var c = new HighlightCoordinator(plain);
            var press = c.RegisterClip(Req("a", 30, 10));
            Assert.False((await press.Completion).Published);
            Assert.False(c.HasPending);
            Assert.Equal(0, plain.SaveCalls);
        }
    }
}
