using RePlays.Capture;
using RePlays.Highlights;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    internal sealed class FakeHost : IHighlightHost {
        public static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0);

        public DateTime Now { get; set; } = Start;
        public DateTime RecordingStart { get; set; } = Start;
        public bool IsRecording { get; set; } = true;
        public string GameTitle => HighlightGames.CounterStrike2;
        public bool ReplayBufferActive { get; set; } = true;
        public int ReplayBufferDurationSec { get; set; } = 30;
        public int ReplayBufferSizeMb { get; set; } = 500;
        public HighlightSettings Settings { get; } = new();
        public long? FreeBytes { get; set; } = 10L * 1024 * 1024 * 1024;

        // what the fake libobs does
        public double SavedLength { get; set; } = 30;
        public bool SaveSucceeds { get; set; } = true;
        public ClipFileInfo InspectResult { get; set; }
        public TimeSpan SaveTime { get; set; } = TimeSpan.Zero;
        // a save (1-based) that only finishes when the task is completed
        public Dictionary<int, TaskCompletionSource> HoldSave { get; } = new();
        // the clock reading a save is requested at (the fake libobs reads Now when the save starts)
        public Dictionary<int, DateTime> RequestedAtOverride { get; } = new();

        public List<string> SavedPaths { get; } = new();
        public List<string> Deleted { get; } = new();
        public List<(string Path, IReadOnlyList<ClipMarker> Markers, AutoClipInfo Info)> Published { get; } = new();
        public List<(ClipMarker Marker, DateTime At)> SessionMarkers { get; } = new();
        public List<HighlightNotice> Notices { get; } = new();
        // "save-start:1", "save-end:1", "publish:clip1.mp4": the order things happened in
        public List<string> Journal { get; } = new();
        public int SaveCalls;
        public int MaxConcurrentSaves;
        private int concurrent;

        public FakeHost() {
            Settings.autoClipsEnabled = true;
            Settings.games[HighlightGames.CounterStrike2].enabled = true;
        }

        public long? GetFreeBytes() => FreeBytes;

        public async Task<ReplaySaveResult> SaveReplayBufferAsync() {
            int now = Interlocked.Increment(ref concurrent);
            int seen;
            while ((seen = MaxConcurrentSaves) < now && Interlocked.CompareExchange(ref MaxConcurrentSaves, now, seen) != seen) { }
            try {
                int call = Interlocked.Increment(ref SaveCalls);
                var requestedAt = RequestedAtOverride.TryGetValue(call, out var forced) ? forced : Now;
                lock (Journal) Journal.Add($"save-start:{call}");
                if (SaveTime > TimeSpan.Zero) await Task.Delay(SaveTime);
                if (HoldSave.TryGetValue(call, out var hold)) await hold.Task;
                lock (Journal) Journal.Add($"save-end:{call}");
                if (!SaveSucceeds) return ReplaySaveResult.Fail("disk is on fire", requestedAt);
                string path = $"clip{call}.mp4";
                lock (SavedPaths) SavedPaths.Add(path);
                return new ReplaySaveResult(true, path, requestedAt, null);
            }
            finally {
                Interlocked.Decrement(ref concurrent);
            }
        }

        public Task<ClipFileInfo> InspectClipAsync(string path) {
            return Task.FromResult(InspectResult ?? new ClipFileInfo(true, 1_000_000, SavedLength));
        }

        public void DeleteClipFile(string path) => Deleted.Add(path);

        // null: the cut fails, which is also how the tests that are not about it see the whole file
        public Func<TrimPlan, Task<double?>> Trim { get; set; }
        public List<(string Path, TrimPlan Cut)> Trims { get; } = new();

        public Task<double?> TrimClipAsync(string path, TrimPlan cut) {
            lock (Trims) Trims.Add((path, cut));
            return Trim == null ? Task.FromResult<double?>(null) : Trim(cut);
        }

        public void PublishClip(string path, IReadOnlyList<ClipMarker> markers, AutoClipInfo info) {
            lock (Published) Published.Add((path, markers, info));
            lock (Journal) Journal.Add("publish:" + path);
        }

        public void AddSessionMarker(ClipMarker marker, DateTime observedAt) => SessionMarkers.Add((marker, observedAt));

        public void Notify(HighlightNotice notice) {
            lock (Notices) Notices.Add(notice);
        }

        public void Log(string message) { }

        public DateTime At(double r) => Start.AddSeconds(r);
    }

    public class HighlightCoordinatorTests {
        private const string Game = HighlightGames.CounterStrike2;

        // an event observed "at r": the clock is there too
        private static EventOutcome Kill(HighlightCoordinator c, FakeHost h, double r, int n) {
            h.Now = h.At(r);
            return c.OnEvent(Game, HighlightEventTypes.Kill, $"cs2:m0:Kill#{n}", h.At(r));
        }

        private static async Task At(HighlightCoordinator c, FakeHost h, double r) {
            h.Now = h.At(r);
            await c.ProcessDueAsync();
        }

        [Fact]
        public void EverythingIsOffByDefault() {
            var defaults = new HighlightSettings();
            Assert.False(defaults.autoClipsEnabled);
            Assert.All(defaults.games.Values, g => Assert.False(g.enabled));

            var host = new FakeHost();
            host.Settings.autoClipsEnabled = false;
            var c = new HighlightCoordinator(host);
            Assert.Equal(EventOutcome.NotHandled, Kill(c, host, 600, 1));
            Assert.False(c.HasPending);
        }

        [Theory]
        [InlineData("Assist")]
        [InlineData("Death")]
        public void EventTypesThatAreNotSelectedAreNotHandled(string type) {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Assert.Equal(EventOutcome.NotHandled, c.OnEvent(Game, type, "x#1", host.At(600)));
        }

        [Fact]
        public void AGameWithoutSettingsIsNotHandled() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Assert.Equal(EventOutcome.NotHandled, c.OnEvent("Counter-Strike Global Offensive", HighlightEventTypes.Kill, "x#1", host.At(600)));
        }

        [Fact]
        public void NothingIsHandledWhenNotRecording() {
            var host = new FakeHost { IsRecording = false };
            var c = new HighlightCoordinator(host);
            Assert.Equal(EventOutcome.NotHandled, Kill(c, host, 600, 1));
        }

        [Fact]
        public void WithoutReplayBufferTheEventIsASessionMarkerAndNothingIsSaved() {
            var host = new FakeHost { ReplayBufferActive = false };
            var c = new HighlightCoordinator(host);

            Assert.Equal(EventOutcome.SessionMarker, Kill(c, host, 600, 1));
            Assert.Equal(EventOutcome.Duplicate, Kill(c, host, 601, 1));

            var marker = Assert.Single(host.SessionMarkers);
            Assert.Equal(600, marker.Marker.Time);
            Assert.Equal("auto", marker.Marker.Source);
            Assert.Equal(host.At(600), marker.At);
            Assert.False(c.HasPending);
            Assert.Equal(0, host.SaveCalls);
        }

        [Fact]
        public async Task ALoneEventIsSavedWhenNoOtherEventCanStillJoinIt() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Assert.Equal(EventOutcome.Scheduled, Kill(c, host, 600, 1));

            // 605 would be the end of the post-roll, but the group still waits for a joiner
            await At(c, host, 605);
            await At(c, host, 612.9);
            Assert.Equal(0, host.SaveCalls);

            await At(c, host, 613);

            Assert.Equal(1, host.SaveCalls);
            var published = Assert.Single(host.Published);
            Assert.Equal("clip1.mp4", published.Path);
            // the file holds [583, 613]
            Assert.Equal(17, published.Markers.Single().Time);
            Assert.Equal("Kill", published.Markers.Single().Type);
            Assert.Equal(10, published.Info.requestedBefore);
            Assert.Equal(5, published.Info.requestedAfter);
            Assert.Equal(30, published.Info.actualLength);
            Assert.False(published.Info.shortened);
            Assert.Null(published.Info.droppedEvents);
            Assert.Equal(HighlightNoticeKind.ClipSaved, Assert.Single(host.Notices).Kind);
            Assert.False(c.HasPending);
        }

        [Fact]
        public async Task TheSaveNeverComesAfterTheCapThatKeepsThePreRoll() {
            // whatever joins, the file must still start before the first event's pre-roll (590)
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            Kill(c, host, 608, 2);
            Kill(c, host, 613, 3);
            await At(c, host, 618);

            var published = Assert.Single(host.Published);
            // cap = 618: the file is [588, 618], 590 is inside it
            Assert.Equal(new[] { 12.0, 20.0, 25.0 }, published.Markers.Select(m => m.Time).ToArray());
            Assert.True(published.Markers[0].Time >= 10);
        }

        [Fact]
        public async Task ARepeatedEventMakesOneClipAndOneMarker() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            Assert.Equal(EventOutcome.Duplicate, Kill(c, host, 600.5, 1));

            await At(c, host, 620);

            Assert.Single(host.Published);
            Assert.Single(host.Published[0].Markers);
        }

        [Fact]
        public async Task Example3_TwoEventsWithOverlappingWindowsMakeOneFileWithTwoMarkers() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            Kill(c, host, 612, 2);

            await At(c, host, 616.9);
            await At(c, host, 613);
            Assert.Equal(0, host.SaveCalls);

            await At(c, host, 617);

            Assert.Equal(1, host.SaveCalls);
            var published = Assert.Single(host.Published);
            // the file is [587, 617]
            Assert.Equal(new[] { 13.0, 25.0 }, published.Markers.Select(m => m.Time).ToArray());
            Assert.Equal(new[] { "auto", "auto" }, published.Markers.Select(m => m.Source).ToArray());
            Assert.False(published.Info.shortened);
            Assert.Equal(HighlightNoticeKind.ClipSaved, Assert.Single(host.Notices).Kind);
        }

        [Fact]
        public async Task AnEventThatCannotShareTheBufferMakesASecondClipThatAlsoMarksTheEarlierOne() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            // 614 is past the point where both would still fit one 30s buffer
            Assert.Equal(EventOutcome.Scheduled, Kill(c, host, 614, 2));
            await At(c, host, 614);
            Assert.Equal(1, host.SaveCalls);
            // the first group is saved at its deadline (613); the file is [584, 614] and also holds the later event
            Assert.Equal(new[] { 16.0, 30.0 }, host.Published[0].Markers.Select(m => m.Time).ToArray());

            // the second group: first 614, cap 632, saved at 627. File [597, 627]
            await At(c, host, 626.9);
            Assert.Equal(1, host.SaveCalls);
            await At(c, host, 627);
            Assert.Equal(2, host.SaveCalls);
            Assert.Equal(new[] { 3.0, 17.0 }, host.Published[1].Markers.Select(m => m.Time).ToArray());
        }

        [Fact]
        public async Task SavesNeverOverlap() {
            var host = new FakeHost { SaveTime = TimeSpan.FromMilliseconds(40) };
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            Kill(c, host, 640, 2);
            Kill(c, host, 680, 3);
            host.Now = host.At(720);

            // the timer, the hotkey and the end of the game all arrive at once
            await Task.WhenAll(
                c.ProcessDueAsync(),
                c.ProcessDueAsync(),
                c.FlushAsync(FlushReason.Stopped),
                c.SaveManualAsync(host.At(720), []));

            Assert.Equal(1, host.MaxConcurrentSaves);
            Assert.False(c.HasPending);
        }

        // ---- the manual hotkey --------------------------------------------------------

        [Fact]
        public async Task TheManualHotkeySavesTheWaitingEventsAndItsOwnMarkerInOneClip() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);

            host.Now = host.At(602);
            Assert.True(await c.SaveManualAsync(host.Now, []));

            Assert.Equal(1, host.SaveCalls);
            var published = Assert.Single(host.Published);
            Assert.Equal(new[] { "auto", "manual" }, published.Markers.Select(m => m.Source).ToArray());
            Assert.Equal(new[] { 28.0, 30.0 }, published.Markers.Select(m => m.Time).ToArray());
            Assert.True(published.Info.shortened);
            Assert.Equal("manual_flush", published.Info.reason);
            Assert.False(c.HasPending);
        }

        [Fact]
        public async Task TheManualHotkeyAloneMakesAPlainClipEvenWithTheFeatureOff() {
            var host = new FakeHost();
            host.Settings.autoClipsEnabled = false;
            host.SavedLength = 20;
            var c = new HighlightCoordinator(host);

            // 10s into the recording: far below the minimum clip length of an auto clip, and no
            // window applies: the hotkey saves what there is
            host.Now = host.At(8);
            Assert.True(await c.SaveManualAsync(host.Now, []));

            var published = Assert.Single(host.Published);
            Assert.Null(published.Info);
            var marker = Assert.Single(published.Markers);
            Assert.Equal("manual", marker.Source);
            Assert.Equal(HighlightEventTypes.Manual, marker.Type);
            Assert.Empty(host.Notices);
            Assert.Empty(host.Deleted);
        }

        [Fact]
        public async Task ABookmarkThatWaitedForASaveIsRebasedIntoTheNewFile() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            host.Now = host.At(602);

            Assert.True(await c.SaveManualAsync(host.Now, [("Death", 590.0), ("Kill", 100.0)]));

            var published = Assert.Single(host.Published);
            // the file is [572, 602]: 590 is 18s in; the one from 100s is long gone
            Assert.Equal(new[] { 18.0, 30.0 }, published.Markers.Select(m => m.Time).ToArray());
            Assert.Equal(new[] { "legacy", "manual" }, published.Markers.Select(m => m.Source).ToArray());
        }

        [Fact]
        public async Task AFailedManualSaveReportsFalseSoTheBookmarksCanWaitForTheNextOne() {
            var host = new FakeHost { SaveSucceeds = false };
            var c = new HighlightCoordinator(host);
            host.Now = host.At(100);
            Assert.False(await c.SaveManualAsync(host.Now, []));
            Assert.Empty(host.Published);
            Assert.Equal(HighlightNoticeKind.SaveFailed, Assert.Single(host.Notices).Kind);
        }

        [Fact]
        public async Task ASecondSaveStartsOnlyAfterTheFirstFileWasConfirmedAndPublished() {
            // the first save finishes after the second one was requested; the second must wait
            // for it, and each file gets only the markers of its own request
            var host = new FakeHost();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.HoldSave[1] = release;
            var c = new HighlightCoordinator(host);

            host.Now = host.At(104);
            var first = c.SaveManualAsync(host.At(100), []);
            await WaitUntil(() => host.SaveCalls == 1);
            var second = c.SaveManualAsync(host.At(103), [("Death", 101.0)]);
            await Task.Delay(100);

            // the first file is not confirmed yet, so the second request has not started a save
            Assert.Equal(1, host.SaveCalls);
            Assert.Empty(host.Published);

            release.SetResult();
            await Task.WhenAll(first, second);

            // strictly one after the other, publish included
            Assert.Equal(
                new[] { "save-start:1", "save-end:1", "publish:clip1.mp4", "save-start:2", "save-end:2", "publish:clip2.mp4" },
                host.Journal.Take(6).ToArray());
            Assert.Equal(1, host.MaxConcurrentSaves);

            // clip1 belongs to the first press only (it has no 103 or 101 marker)
            var clip1 = host.Published.Single(p => p.Path == "clip1.mp4");
            Assert.Equal(new[] { "manual:" + host.At(100).Ticks }, clip1.Markers.Select(m => m.EventId).ToArray());
            // clip2 carries the second press and the bookmark taken with it
            var clip2 = host.Published.Single(p => p.Path == "clip2.mp4");
            Assert.Contains(clip2.Markers, m => m.EventId == "manual:" + host.At(103).Ticks);
            Assert.Contains(clip2.Markers, m => m.Source == "legacy");
            Assert.DoesNotContain(clip2.Markers, m => m.EventId == "manual:" + host.At(100).Ticks);
        }

        [Fact]
        public async Task TwoPressesWhileAnAutoSaveRunsMakeTwoClipsEachWithItsOwnMarker() {
            var host = new FakeHost();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.HoldSave[1] = release;
            var c = new HighlightCoordinator(host);

            Kill(c, host, 600, 1);
            host.Now = host.At(613);
            var auto = c.ProcessDueAsync();
            await WaitUntil(() => host.SaveCalls == 1);

            var m1 = c.SaveManualAsync(host.At(614), []);
            var m2 = c.SaveManualAsync(host.At(616), []);
            host.Now = host.At(617);
            release.SetResult();
            await Task.WhenAll(auto, m1, m2);

            Assert.Equal(3, host.Published.Count);
            Assert.Equal(1, host.MaxConcurrentSaves);
            var manualIds = host.Published.Skip(1).Select(p => Assert.Single(p.Markers.Where(m => m.Source == "manual")).EventId).ToArray();
            Assert.Equal(new[] { "manual:" + host.At(614).Ticks, "manual:" + host.At(616).Ticks }, manualIds);
            // the auto file has no manual marker
            Assert.DoesNotContain(host.Published[0].Markers, m => m.Source == "manual");
        }

        // ---- flushing -----------------------------------------------------------------

        [Fact]
        public async Task TheGameClosingInTheWindowSavesAShortenedClip() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);

            host.Now = host.At(602);
            await c.FlushAsync(FlushReason.GameClosed, closeIntake: true);

            var published = Assert.Single(host.Published);
            Assert.Equal("game_closed", published.Info.reason);
            Assert.Equal(HighlightNoticeKind.ClipShortened, Assert.Single(host.Notices).Kind);
        }

        [Fact]
        public async Task AFlushWithNothingWaitingSavesNothing() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            host.Now = host.At(100);
            Assert.False(await c.FlushAsync(FlushReason.Restart));
            Assert.Equal(0, host.SaveCalls);
        }

        [Fact]
        public async Task GroupsFurtherApartThanTheBufferAreNotMergedAndTheLostOneIsReported() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            // a long save kept the group of 100 from being saved; by 205 it is gone from the buffer
            Kill(c, host, 100, 1);
            Kill(c, host, 200, 2);

            host.Now = host.At(205);
            await c.FlushAsync(FlushReason.GameClosed, closeIntake: true);

            var published = Assert.Single(host.Published);
            Assert.Equal(1, host.SaveCalls);
            // only the event that is in the file, never the one that could not be recovered
            Assert.Equal(new[] { 25.0 }, published.Markers.Select(m => m.Time).ToArray());
            Assert.Null(published.Info.droppedEvents);

            var discarded = Assert.Single(host.Notices, n => n.Kind == HighlightNoticeKind.ClipDiscarded);
            Assert.Contains("1 auto highlight event", discarded.Message);
            Assert.Contains("could not be saved", discarded.Message);
            var saved = Assert.Single(host.Notices, n => n.Kind != HighlightNoticeKind.ClipDiscarded);
            Assert.Contains("1 event", saved.Message);
            Assert.DoesNotContain("2 events", saved.Message);
        }

        [Fact]
        public async Task AFlushWhereNoGroupIsRecoverableSavesNothing() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 100, 1);
            Kill(c, host, 200, 2);

            host.Now = host.At(400);
            Assert.False(await c.FlushAsync(FlushReason.Restart));

            Assert.Equal(0, host.SaveCalls);
            Assert.Equal(2, host.Notices.Count(n => n.Kind == HighlightNoticeKind.ClipDiscarded));
        }

        [Fact]
        public async Task TheHotkeyAtTheEndSavesTheRecoverableGroupAndItsOwnMarkerAndReportsTheOldOne() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 100, 1);
            Kill(c, host, 200, 2);

            host.Now = host.At(205);
            Assert.True(await c.SaveManualAsync(host.Now, []));

            var published = Assert.Single(host.Published);
            Assert.Equal(new[] { "auto", "manual" }, published.Markers.Select(m => m.Source).ToArray());
            Assert.Equal(new[] { 25.0, 30.0 }, published.Markers.Select(m => m.Time).ToArray());
            Assert.Single(host.Notices, n => n.Kind == HighlightNoticeKind.ClipDiscarded);
        }

        [Fact]
        public async Task EventsLostInsideASavedGroupAreCountedAndNeverClaimed() {
            // 600 and 612 share a group (saved at 617) but the save only ran at 635: the buffer
            // then starts at 605, so the first event is not in the file
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            Kill(c, host, 612, 2);

            await At(c, host, 635);

            var published = Assert.Single(host.Published);
            Assert.Equal(new[] { 7.0 }, published.Markers.Select(m => m.Time).ToArray());
            Assert.Equal(1, published.Info.droppedEvents);
            var notice = Assert.Single(host.Notices);
            Assert.Equal(HighlightNoticeKind.ClipShortened, notice.Kind);
            Assert.Contains("1 more could not be included", notice.Message);
            Assert.Contains("1 event", notice.Message);
        }

        // ---- the end of a recording ---------------------------------------------------

        [Fact]
        public async Task AfterTheFinalFlushNoEventIsScheduledUntilTheNextRecording() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            host.Now = host.At(602);
            await c.FlushAsync(FlushReason.GameClosed, closeIntake: true);

            // the integration is still posting while the recorder stops
            Assert.Equal(EventOutcome.Closed, Kill(c, host, 603, 2));
            Assert.False(c.HasPending);
            Assert.False(await c.SaveManualAsync(host.At(604), []));
            Assert.Equal(1, host.SaveCalls);

            c.ResetSession();
            Assert.Equal(EventOutcome.Scheduled, Kill(c, host, 5, 1));
        }

        [Fact]
        public async Task AnEventThatArrivesWhileTheFinalFlushWaitsIsSavedByIt() {
            var host = new FakeHost();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.HoldSave[1] = release;
            var c = new HighlightCoordinator(host);

            Kill(c, host, 600, 1);
            host.Now = host.At(613);
            var running = c.ProcessDueAsync();
            await WaitUntil(() => host.SaveCalls == 1);

            var flush = c.FlushAsync(FlushReason.Stopped, closeIntake: true);
            // not closed yet (the flush is still queued behind the running save): scheduled, and drained by the flush
            Assert.Equal(EventOutcome.Scheduled, Kill(c, host, 620, 2));
            release.SetResult();
            await Task.WhenAll(running, flush);

            Assert.Equal(2, host.SaveCalls);
            Assert.Contains(host.Published[1].Markers, m => m.EventId == "cs2:m0:Kill#2");
            Assert.False(c.HasPending);
            Assert.Equal(EventOutcome.Closed, Kill(c, host, 621, 3));
        }

        // ---- failures -----------------------------------------------------------------

        [Fact]
        public async Task ARecordingYoungerThanTheMinimumLengthIsNotSaved() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 1, 1);

            host.Now = host.At(2);
            await c.FlushAsync(FlushReason.GameClosed);

            Assert.Equal(0, host.SaveCalls);
            Assert.Empty(host.Published);
            Assert.Equal(HighlightNoticeKind.ClipDiscarded, Assert.Single(host.Notices).Kind);
        }

        [Fact]
        public async Task AYoungBufferIsSavedAndReportedAsShorter() {
            var host = new FakeHost { SavedLength = 11 };
            var c = new HighlightCoordinator(host);
            Kill(c, host, 6, 1);

            // 11s into the recording: the clip is the whole recording
            await At(c, host, 11);
            Assert.Empty(host.Published);
            await c.FlushAsync(FlushReason.Stopped);

            var published = Assert.Single(host.Published);
            Assert.Equal(6, published.Markers.Single().Time);
            Assert.True(published.Info.shortened);
            Assert.Equal("buffer_short", published.Info.reason);
        }

        [Fact]
        public async Task WithoutRoomOnTheDiskNothingIsSavedOrPublished() {
            var host = new FakeHost { FreeBytes = 100L * 1024 * 1024 };
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);

            await At(c, host, 620);

            Assert.Equal(0, host.SaveCalls);
            Assert.Empty(host.Published);
            Assert.Equal(HighlightNoticeKind.NoSpace, Assert.Single(host.Notices).Kind);
        }

        [Fact]
        public async Task AnUnknownFreeSpaceDoesNotBlockTheSave() {
            var host = new FakeHost { FreeBytes = null };
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            await At(c, host, 620);
            Assert.Single(host.Published);
        }

        [Fact]
        public async Task AFailedSaveIsNotPublished() {
            var host = new FakeHost { SaveSucceeds = false };
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);

            await At(c, host, 620);

            Assert.Equal(1, host.SaveCalls);
            Assert.Empty(host.Published);
            var notice = Assert.Single(host.Notices);
            Assert.Equal(HighlightNoticeKind.SaveFailed, notice.Kind);
            Assert.Contains("disk is on fire", notice.Message);
        }

        [Theory]
        [InlineData(0, 30)]
        [InlineData(1000, 0)]
        public async Task AFinishedFileThatIsUnusableIsDeletedAndNeverPublished(long size, double duration) {
            var host = new FakeHost { InspectResult = new ClipFileInfo(true, size, duration) };
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);

            await At(c, host, 620);

            Assert.Empty(host.Published);
            Assert.Equal(new[] { "clip1.mp4" }, host.Deleted.ToArray());
            Assert.Equal(HighlightNoticeKind.SaveFailed, Assert.Single(host.Notices).Kind);
        }

        [Theory]
        [InlineData(false, 0)]
        [InlineData(true, 1000)]
        public async Task AFileThatNeverAppearedOrIsStillBeingWrittenIsNotPublishedNorDeleted(bool exists, long size) {
            // the writer may still be active, so nothing is removed on an absence that may be transient
            var host = new FakeHost { InspectResult = new ClipFileInfo(exists, size, 0, Settled: false) };
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);

            await At(c, host, 620);

            Assert.Empty(host.Published);
            Assert.Empty(host.Deleted);
            Assert.Equal(HighlightNoticeKind.SaveFailed, Assert.Single(host.Notices).Kind);
        }

        // ---- the hotkey registered before the save runs ------------------------------

        [Fact]
        public async Task AHotkeyPressedJustBeforeStopIsSavedByTheFinalFlush() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            host.Now = host.At(104);

            // the press is registered, but its save has not entered the queue yet
            var request = c.RegisterManual(host.At(100), []);
            Assert.True(c.HasPending);
            await c.FlushAsync(FlushReason.Stopped, closeIntake: true);

            Assert.True(await request.Completion);
            var published = Assert.Single(host.Published);
            // the file is [74, 104]; the press was at 100
            Assert.Equal(new[] { 26.0 }, published.Markers.Select(m => m.Time).ToArray());
            Assert.Equal("manual", published.Markers[0].Source);

            // the queued save of the same press finds it done: no second clip
            Assert.True(await c.RunManualAsync(request));
            Assert.Equal(1, host.SaveCalls);
        }

        [Fact]
        public async Task AHotkeyPressedWhileAnAutoSaveRunsIsDrainedByTheStopThatFollows() {
            var host = new FakeHost();
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            host.HoldSave[1] = release;
            var c = new HighlightCoordinator(host);

            Kill(c, host, 600, 1);
            host.Now = host.At(613);
            var auto = c.ProcessDueAsync();
            await WaitUntil(() => host.SaveCalls == 1);

            // F8, then the stop right after it: both reach the queue behind the running save
            host.Now = host.At(614);
            var request = c.RegisterManual(host.At(614), []);
            var stop = c.FlushAsync(FlushReason.GameClosed, closeIntake: true);
            var run = c.RunManualAsync(request);
            await Task.Delay(50);
            Assert.Equal(1, host.SaveCalls);

            host.Now = host.At(615);
            release.SetResult();
            await Task.WhenAll(auto, stop, run);

            Assert.True(await request.Completion);
            Assert.Equal(2, host.SaveCalls);
            Assert.Equal(2, host.Published.Count);
            Assert.DoesNotContain(host.Published[0].Markers, m => m.Source == "manual");
            Assert.Contains(host.Published[1].Markers, m => m.EventId == "manual:" + host.At(614).Ticks);
            Assert.Equal(1, host.MaxConcurrentSaves);
        }

        [Fact]
        public async Task ThePressKeepsItsTimeEvenIfTheRecordingClockChangesBeforeItsSaveRuns() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            host.Now = host.At(104);
            var request = c.RegisterManual(host.At(100), []);

            // a restart: flush first (it drains the press), then the new file starts counting from 0
            await c.FlushAsync(FlushReason.Restart, closeIntake: true);
            host.RecordingStart = host.At(104);
            c.ResetSession();

            Assert.True(await request.Completion);
            Assert.Equal(new[] { 26.0 }, host.Published.Single().Markers.Select(m => m.Time).ToArray());
        }

        [Fact]
        public async Task AHotkeyAfterTheFinalFlushIsRefusedAndReported() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            host.Now = host.At(100);
            await c.FlushAsync(FlushReason.Stopped, closeIntake: true);

            var request = c.RegisterManual(host.At(101), []);

            Assert.False(await request.Completion);
            Assert.Equal(0, host.SaveCalls);
            Assert.Contains(host.Notices, n => n.Message.Contains("recording is ending"));
        }

        [Fact]
        public async Task AFailedManualSaveKeepsTheMarkerForTheNextSaveWhileTheBufferHoldsIt() {
            var host = new FakeHost { SaveSucceeds = false };
            var c = new HighlightCoordinator(host);
            host.Now = host.At(105);
            Assert.False(await c.SaveManualAsync(host.At(100), []));
            Assert.Empty(host.Published);
            Assert.Single(host.Notices, n => n.Kind == HighlightNoticeKind.SaveFailed);

            host.SaveSucceeds = true;
            host.Now = host.At(108);
            Assert.True(await c.SaveManualAsync(host.At(108), []));

            // the file is [78, 108]: the press that failed is in it too
            var published = Assert.Single(host.Published);
            Assert.Equal(new[] { 22.0, 30.0 }, published.Markers.Select(m => m.Time).ToArray());
            Assert.Equal(2, published.Markers.Count(m => m.Source == "manual"));
        }

        [Fact]
        public async Task AMarkerKeptByAFailedSaveRidesAlongWithTheNextAutoClip() {
            var host = new FakeHost { SaveSucceeds = false };
            var c = new HighlightCoordinator(host);
            host.Now = host.At(596);
            Assert.False(await c.SaveManualAsync(host.At(595), []));

            host.SaveSucceeds = true;
            Kill(c, host, 600, 1);
            await At(c, host, 613);

            var published = Assert.Single(host.Published);
            // the file is [583, 613]
            Assert.Equal(new[] { 12.0, 17.0 }, published.Markers.Select(m => m.Time).ToArray());
            Assert.Equal(new[] { "manual", "auto" }, published.Markers.Select(m => m.Source).ToArray());
        }

        [Fact]
        public async Task AMarkerThatLeftTheBufferAfterAFailedSaveIsReportedNotSilentlyDropped() {
            var host = new FakeHost { SaveSucceeds = false };
            var c = new HighlightCoordinator(host);
            host.Now = host.At(105);
            Assert.False(await c.SaveManualAsync(host.At(100), []));

            host.SaveSucceeds = true;
            host.Now = host.At(300);
            Assert.True(await c.SaveManualAsync(host.At(300), []));

            var published = Assert.Single(host.Published);
            Assert.Single(published.Markers);
            Assert.Contains(host.Notices, n => n.Kind == HighlightNoticeKind.ClipDiscarded && n.Message.Contains("manual bookmark"));
        }

        [Fact]
        public async Task AFailedManualSaveWhileTheRecordingEndsIsReported() {
            var host = new FakeHost { SaveSucceeds = false };
            var c = new HighlightCoordinator(host);
            host.Now = host.At(104);
            var request = c.RegisterManual(host.At(100), []);
            await c.FlushAsync(FlushReason.Stopped, closeIntake: true);

            Assert.False(await request.Completion);
            Assert.Contains(host.Notices, n => n.Message.Contains("recording ended"));
        }

        // ---- a manual clip must contain the marker ------------------------------------

        [Fact]
        public async Task AManualClipWhoseMarkerFellOutOfTheBufferIsRejectedNotPublished() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            // registered at 100, but the save only happens at 200: the file is [170, 200]
            var request = c.RegisterManual(host.At(100), []);
            host.Now = host.At(200);

            Assert.False(await c.RunManualAsync(request));

            Assert.Empty(host.Published);
            Assert.Equal(new[] { "clip1.mp4" }, host.Deleted.ToArray());
            Assert.Contains(host.Notices, n => n.Kind == HighlightNoticeKind.ClipDiscarded && n.Message.Contains("not in the saved replay"));
        }

        [Fact]
        public async Task AManualMarkerStillInTheBufferButMissedByTheFileIsKeptForTheNextTry() {
            // the save is requested before the press moment as far as the file goes (the clock the
            // recorder read is earlier than the press): the marker is not in the file, but the
            // buffer still holds that moment
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            host.Now = host.At(120);
            var request = c.RegisterManual(host.At(120), []);
            host.RequestedAtOverride[1] = host.At(110);

            Assert.False(await c.RunManualAsync(request));
            Assert.Empty(host.Published);

            host.Now = host.At(125);
            Assert.True(await c.SaveManualAsync(host.At(125), []));
            var published = Assert.Single(host.Published);
            Assert.Equal(2, published.Markers.Count(m => m.Source == "manual"));
        }

        [Fact]
        public async Task AMixedClipThatMissesTheManualMarkerIsPublishedWithAWarning() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 195, 1);
            var request = c.RegisterManual(host.At(100), []);
            host.Now = host.At(200);

            Assert.True(await c.FlushAsync(FlushReason.Stopped));

            var published = Assert.Single(host.Published);
            Assert.Equal(new[] { "auto" }, published.Markers.Select(m => m.Source).ToArray());
            Assert.Contains(host.Notices, n => n.Kind == HighlightNoticeKind.ClipDiscarded && n.Message.Contains("manual bookmark could not be saved"));
            Assert.False(await request.Completion);
        }

        [Fact]
        public async Task AClipWhoseEventsFellOutOfTheBufferIsDiscarded() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);

            await At(c, host, 660);

            Assert.Empty(host.Published);
            Assert.Equal(new[] { "clip1.mp4" }, host.Deleted.ToArray());
            Assert.Equal(HighlightNoticeKind.ClipDiscarded, Assert.Single(host.Notices).Kind);
        }

        [Fact]
        public async Task ABufferTooSmallForTheWindowIsReducedNotRejected() {
            var host = new FakeHost { ReplayBufferDurationSec = 12, SavedLength = 12 };
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);

            // after is kept (5s), before shrinks to 12 - 2 - 5 = 5s; nothing can join, so 605
            await At(c, host, 604.9);
            Assert.Empty(host.Published);
            await At(c, host, 605);

            var published = Assert.Single(host.Published);
            Assert.Equal(10, published.Info.requestedBefore);
            Assert.Equal(7, published.Markers.Single().Time);
        }

        [Fact]
        public async Task IdsStartOverAfterAFlushAndReset() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            host.Now = host.At(601);
            await c.FlushAsync(FlushReason.Restart, closeIntake: true);
            c.ResetSession();

            Assert.Equal(EventOutcome.Scheduled, Kill(c, host, 2, 1));
        }

        [Fact]
        public async Task ASealedGroupStillSavesAtItsDeadline() {
            var host = new FakeHost();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            c.SealOpenGroup();
            Kill(c, host, 602, 2);

            await At(c, host, 640);

            Assert.Equal(2, host.SaveCalls);
        }

        private static async Task WaitUntil(Func<bool> condition) {
            for (int i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
            Assert.True(condition(), "condition not reached");
        }
    }

    public class ClipFileWaiterTests {
        private sealed class Disk {
            public long Clock;
            public FileSnapshot State = new(false, 0);
            public readonly List<(long At, FileSnapshot To)> Changes = new();
            public double Duration = 30;
            public Action OnProbe;

            public FileSnapshot Snapshot() => State;
            public double Probe() {
                OnProbe?.Invoke();
                return Duration;
            }
            public Task Delay(int ms) {
                Clock += ms;
                foreach (var c in Changes.Where(c => c.At <= Clock).ToList()) {
                    Changes.Remove(c);
                    State = c.To;
                }
                return Task.CompletedTask;
            }
            public Task<ClipFileInfo> Run() => ClipFileWaiter.WaitAsync(Snapshot, Probe, Delay, () => Clock);
        }

        [Fact]
        public async Task AFileThatAppearsAfterASmallWaitIsMeasuredOnceStable() {
            var d = new Disk();
            d.Changes.Add((1000, new FileSnapshot(true, 500)));
            d.Changes.Add((1250, new FileSnapshot(true, 4000)));
            d.Changes.Add((1500, new FileSnapshot(true, 9000)));
            var info = await d.Run();
            Assert.True(info.Exists);
            Assert.True(info.Settled);
            Assert.Equal(9000, info.SizeBytes);
            Assert.Equal(30, info.DurationSec);
            Assert.True(d.Clock >= 1750 && d.Clock < ClipFileWaiter.TimeoutMs);
        }

        [Fact]
        public async Task AFileThatNeverAppearsEndsAfterTheTimeoutAsMissing() {
            var d = new Disk();
            var info = await d.Run();
            Assert.False(info.Exists);
            Assert.False(info.Settled);
            Assert.True(d.Clock >= ClipFileWaiter.TimeoutMs);
        }

        [Fact]
        public async Task AFileThatVanishesWhileWaitingStartsTheStabilityCheckOver() {
            var d = new Disk();
            d.Changes.Add((0, new FileSnapshot(true, 100)));
            d.Changes.Add((250, new FileSnapshot(false, 0)));
            d.Changes.Add((1000, new FileSnapshot(true, 700)));
            var info = await d.Run();
            Assert.True(info.Exists);
            Assert.Equal(700, info.SizeBytes);
            Assert.True(d.Clock >= 1000);
        }

        [Fact]
        public async Task AFileThatKeepsGrowingIsReportedAsNotSettled() {
            var d = new Disk();
            for (long t = 0; t <= 30000; t += 250) d.Changes.Add((t, new FileSnapshot(true, 1000 + t)));
            var info = await d.Run();
            Assert.True(info.Exists);
            Assert.False(info.Settled);
            Assert.Equal(0, info.DurationSec);
        }

        [Fact]
        public async Task AFileRemovedWhileItIsProbedCountsAsMissing() {
            var d = new Disk { State = new FileSnapshot(true, 100) };
            d.OnProbe = () => d.State = new FileSnapshot(false, 0);
            var info = await d.Run();
            Assert.False(info.Exists);
        }

        [Fact]
        public async Task AStableFileWithoutADurationIsReturnedForTheCallerToJudge() {
            var d = new Disk { State = new FileSnapshot(true, 100), Duration = 0 };
            var info = await d.Run();
            Assert.True(info.Exists);
            Assert.True(info.Settled);
            Assert.Equal(0, info.DurationSec);
        }
    }

    public class ReplaySaveConfirmerTests {
        // a fake libobs: the path reported and the signals arrive on a virtual clock
        private sealed class Script {
            public long Clock;
            public string Path;
            public readonly List<(long At, Action Do)> Steps = new();
            public TaskCompletionSource Signal = new();

            public Task Arm() {
                Signal = new TaskCompletionSource();
                return Signal.Task;
            }

            public Task Delay(int ms) {
                Clock += ms;
                foreach (var step in Steps.Where(s => s.At <= Clock).ToList()) {
                    Steps.Remove(step);
                    step.Do();
                }
                return Task.CompletedTask;
            }

            public Task<string> Run(string previous) => ReplaySaveConfirmer.WaitForNewFileAsync(() => Path, previous, Arm, Delay, () => Clock);
        }

        [Fact]
        public async Task ReturnsThePathOnceTheSignalAndTheNewPathArrive() {
            var s = new Script { Path = "a.mp4" };
            s.Steps.Add((500, () => { s.Path = "b.mp4"; s.Signal.TrySetResult(); }));
            Assert.Equal("b.mp4", await s.Run("a.mp4"));
        }

        [Fact]
        public async Task ASignalOfAnEarlierSaveIsNotTakenForTheFile() {
            // the first save's signal shows up late, right after the second save was requested
            var s = new Script { Path = "b.mp4" };
            s.Steps.Add((100, () => s.Signal.TrySetResult()));
            s.Steps.Add((900, () => { s.Path = "c.mp4"; s.Signal.TrySetResult(); }));
            Assert.Equal("c.mp4", await s.Run("b.mp4"));
            Assert.True(s.Clock >= 900);
        }

        [Fact]
        public async Task WithoutASignalAChangedPathIsTakenAfterTheFallbackWait() {
            var s = new Script { Path = "a.mp4" };
            s.Steps.Add((300, () => s.Path = "b.mp4"));
            Assert.Equal("b.mp4", await s.Run("a.mp4"));
            Assert.True(s.Clock > ReplaySaveConfirmer.FallbackAfterMs);
        }

        [Fact]
        public async Task TimesOutWhenThePathNeverChanges() {
            var s = new Script { Path = "a.mp4" };
            s.Steps.Add((100, () => s.Signal.TrySetResult()));
            Assert.Null(await s.Run("a.mp4"));
            Assert.True(s.Clock > ReplaySaveConfirmer.TimeoutMs);
        }

        [Fact]
        public async Task ASignalThatComesBeforeThePathUpdatesStillEndsWithTheNewPath() {
            var s = new Script { Path = "a.mp4" };
            s.Steps.Add((200, () => s.Signal.TrySetResult()));
            s.Steps.Add((600, () => s.Path = "b.mp4"));
            Assert.Equal("b.mp4", await s.Run("a.mp4"));
        }
    }
}
