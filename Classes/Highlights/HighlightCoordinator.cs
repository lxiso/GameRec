using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static RePlays.Identity.Texts;

namespace RePlays.Highlights {
    public sealed record ReplaySaveResult(bool Success, string Path, DateTime RequestedAt, string Message) {
        public static ReplaySaveResult Fail(string message, DateTime requestedAt = default) => new(false, null, requestedAt, message);
    }

    // Settled: the size stopped changing (and is above zero) before the wait ended
    public sealed record ClipFileInfo(bool Exists, long SizeBytes, double DurationSec, bool Settled = true);

    public enum HighlightNoticeKind {
        ClipSaved,
        ClipShortened,
        ClipDiscarded,
        SaveFailed,
        NoSpace,
    }

    public sealed record HighlightNotice(HighlightNoticeKind Kind, string Message);

    // NotHandled means the highlight feature does not apply to this event, and the caller keeps
    // doing what it always did (a plain bookmark)
    public enum EventOutcome {
        NotHandled,
        Duplicate,
        SessionMarker,
        Scheduled,
        // the recording is ending: a clip can no longer be made, and a plain bookmark would
        // only be left behind for the next recording
        Closed,
    }

    // a press of the manual hotkey, registered at the moment it happens. It already holds its
    // markers, with their time relative to the recording as it was then, so nothing that happens
    // before the save runs (a stop, a restart) can lose or shift them
    public sealed class ManualRequest {
        internal List<HighlightEvent> Events { get; } = new();
        internal TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // true when a clip with the press's marker was published
        public Task<bool> Completion => Done.Task;
    }

    // everything the coordinator needs from the app. The real one wraps libobs, the disk, the
    // metadata files and the UI; tests use a fake
    public interface IHighlightHost {
        DateTime Now { get; }
        DateTime RecordingStart { get; }
        bool IsRecording { get; }
        string GameTitle { get; }
        // the output of this recording is a replay buffer (and not a session file)
        bool ReplayBufferActive { get; }
        int ReplayBufferDurationSec { get; }
        int ReplayBufferSizeMb { get; }
        HighlightSettings Settings { get; }

        // null when the free space cannot be read
        long? GetFreeBytes();
        // saves the replay buffer and returns the new file. It must not return before libobs
        // reports the file as written, and it never returns a file of an earlier save
        Task<ReplaySaveResult> SaveReplayBufferAsync();
        // waits (for a limited time) for the file to exist and stop growing, then measures it
        Task<ClipFileInfo> InspectClipAsync(string path);
        void DeleteClipFile(string path);
        // leaves only that part in the file and returns its new length, or null when it could not be cut (the file is
        // then as it was)
        Task<double?> TrimClipAsync(string path, TrimPlan cut) => Task.FromResult<double?>(null);
        // writes the markers (and the auto clip info, when the clip has auto events) into the
        // metadata and refreshes the library
        void PublishClip(string path, IReadOnlyList<ClipMarker> markers, AutoClipInfo info);
        // a marker for the file of the session being recorded (no replay buffer)
        void AddSessionMarker(ClipMarker marker, DateTime observedAt);
        void Notify(HighlightNotice notice);
        void Log(string message);
    }

    // owns the groups of events of the current recording and turns them into clips. Everything
    // that saves the replay buffer, the auto clips and the manual hotkey alike, goes through one
    // queue and holds it until the new file is confirmed and its metadata written, so a save never
    // starts while another one is still being finished
    public sealed partial class HighlightCoordinator {
        private readonly IHighlightHost host;
        private readonly HighlightScheduler scheduler = new();
        private readonly object sync = new();
        private readonly SemaphoreSlim queue = new(1, 1);
        // the events of this session still young enough to be inside a replay buffer, so a clip
        // also marks an earlier event that its footage happens to contain
        private readonly List<HighlightEvent> recent = new();
        // hotkey presses that are registered but whose save has not run yet
        private readonly List<ManualRequest> manualPending = new();
        // markers of a save that failed, kept for the next one while the buffer still holds them
        private readonly List<HighlightEvent> carry = new();
        // clips that are saved and still being cut. That runs outside the queue: the next save has a deadline to meet,
        // and would lose the start of its clip if it waited for this
        private readonly List<Task> cutting = new();
        // set when the recording is ending, until the next one starts
        private bool closed;
        private int legacyCounter;

        public HighlightCoordinator(IHighlightHost host) {
            this.host = host;
        }

        public bool HasPending {
            get { lock (sync) return scheduler.HasPending || manualPending.Count > 0 || clipPending.Count > 0 || cutting.Count > 0; }
        }

        public bool IsEnabledFor(string game, string type) {
            return host.IsRecording && host.Settings.IsEventEnabled(game, type);
        }

        private double R(DateTime time) => (time - host.RecordingStart).TotalSeconds;

        public EventOutcome OnEvent(string game, string type, string eventId, DateTime observedAt) {
            if (!IsEnabledFor(game, type)) return EventOutcome.NotHandled;

            double r = R(observedAt);
            if (!host.ReplayBufferActive) {
                // the session file is the clip: the marker is all there is to write
                bool isNew;
                lock (sync) isNew = scheduler.TryMarkSeen(eventId);
                if (!isNew) return EventOutcome.Duplicate;
                host.AddSessionMarker(new ClipMarker(type, eventId, "auto", r), observedAt);
                return EventOutcome.SessionMarker;
            }

            var settings = host.Settings;
            var gameSettings = settings.GetGame(game);
            var window = ClipPlanner.Resolve(gameSettings.beforeSec, gameSettings.afterSec, settings.safetyMarginSec, host.ReplayBufferDurationSec);
            var ev = new HighlightEvent(game, type, eventId, r);
            OfferResult result;
            lock (sync) {
                // checked together with the offer: the final flush closes the intake in the same lock
                if (closed) return EventOutcome.Closed;
                result = scheduler.Offer(ev, window);
                if (result != OfferResult.Duplicate) {
                    recent.Add(ev);
                    recent.RemoveAll(e => e.R < r - 2 * window.Buffer);
                }
            }
            if (result == OfferResult.Duplicate) return EventOutcome.Duplicate;
            if (window.Reduced && result == OfferResult.OpenedGroup) {
                host.Log($"Highlight window {window.RequestedBefore}s before / {window.RequestedAfter}s after does not fit the {window.Buffer}s replay buffer, using {window.Before}s / {window.After}s");
            }
            return EventOutcome.Scheduled;
        }

        // saves the groups whose deadline has passed. Called by a timer; a call that finds the
        // queue busy returns at once, the next tick picks the groups up
        public async Task ProcessDueAsync() {
            if (!await queue.WaitAsync(0)) return;
            try {
                List<EventGroup> due;
                lock (sync) due = scheduler.TakeDue(R(host.Now)).ToList();
                foreach (var group in due) {
                    // markers of a failed save ride along with the next one
                    foreach (var kept in TakeRecoverableCarry()) group.Add(kept);
                    await SaveAndRetainAsync(group, FlushReason.Deadline, []);
                }
            }
            finally {
                queue.Release();
            }
            await FinishCutsAsync();
        }

        private async Task FinishCutsAsync() {
            Task[] running;
            lock (sync) running = cutting.ToArray();
            await Task.WhenAll(running);
        }

        // saves what is waiting now, together with every hotkey press registered so far.
        // closeIntake is for the end of a recording (the game closed, a restart, a stop): from
        // then on no event and no press is taken until ResetSession, since it could not be saved
        // anymore. Waits for a save that is running. Returns whether a clip was saved
        public async Task<bool> FlushAsync(FlushReason reason, bool closeIntake = false) {
            bool saved = await FlushGroupsAsync(reason, closeIntake);
            // the caller ends the recording after this, and a clip is published with what the recording is
            await FinishCutsAsync();
            return saved;
        }

        private async Task<bool> FlushGroupsAsync(FlushReason reason, bool closeIntake) {
            await queue.WaitAsync();
            try {
                IReadOnlyList<EventGroup> groups;
                List<ManualRequest> requests;
                List<ClipPress> clips;
                lock (sync) {
                    if (closeIntake) closed = true;
                    groups = scheduler.TakeAllGroups();
                    // a press that is registered counts even if its own save has not started
                    requests = manualPending.ToList();
                    manualPending.Clear();
                    clips = clipPending.ToList();
                    clipPending.Clear();
                }
                bool saved = await SaveNowAsync(groups, reason, requests);
                // the clip shortcuts of the same moment are cut from a save of their own
                if (clips.Count > 0) saved |= await SaveClipsAsync(clips);
                return saved;
            }
            finally {
                queue.Release();
            }
        }

        // registers a press of the manual hotkey, at once and without waiting for anything: the
        // time of the press is turned into the recording's time right here, with the start time
        // of the moment, and the request is visible to the final flush from this point on. legacy
        // are the plain bookmarks (type and r) that were waiting for a save. When the recording
        // is already ending the request is refused: its Completion is false
        public ManualRequest RegisterManual(DateTime at, IEnumerable<(string Type, double R)> legacy) {
            var request = new ManualRequest();
            request.Events.Add(new HighlightEvent(host.GameTitle, HighlightEventTypes.Manual, "manual:" + at.Ticks, R(at), "manual"));
            foreach (var (type, r) in legacy ?? []) {
                request.Events.Add(new HighlightEvent(host.GameTitle, type, "legacy:" + at.Ticks + ":" + Interlocked.Increment(ref legacyCounter), r, "legacy"));
            }

            bool refused;
            lock (sync) {
                refused = closed;
                if (!refused) manualPending.Add(request);
            }
            if (refused) {
                host.Log("Manual save refused, the recording is ending");
                host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, T("Bookmark not saved, the recording is ending")));
                request.Done.TrySetResult(false);
            }
            return request;
        }

        // the save of a registered press, in the queue: one clip with the press and whatever
        // auto highlights are waiting. When a final flush already took the press, this waits for
        // that result instead of saving again
        public async Task<bool> RunManualAsync(ManualRequest request) {
            if (request.Done.Task.IsCompleted) return request.Done.Task.Result;
            await queue.WaitAsync();
            try {
                if (request.Done.Task.IsCompleted) return request.Done.Task.Result;
                IReadOnlyList<EventGroup> groups;
                lock (sync) {
                    manualPending.Remove(request);
                    groups = scheduler.TakeAllGroups();
                }
                return await SaveNowAsync(groups, FlushReason.Manual, [request]);
            }
            finally {
                queue.Release();
            }
        }

        public Task<bool> SaveManualAsync(DateTime at, IEnumerable<(string Type, double R)> legacy) {
            return RunManualAsync(RegisterManual(at, legacy));
        }

        // the match phase changed: what is open stops taking events
        public void SealOpenGroup() {
            lock (sync) scheduler.SealOpen();
        }

        // a new session file begins (start or restart): the ids start over and events are taken again
        public void ResetSession() {
            lock (sync) {
                scheduler.ResetDedup();
                recent.Clear();
                carry.Clear();
                clipPending.Clear();
                closed = false;
            }
        }

        // markers kept by a failed save that the buffer still holds; the others are reported
        private List<HighlightEvent> TakeRecoverableCarry() {
            List<HighlightEvent> kept;
            lock (sync) {
                kept = carry.ToList();
                carry.Clear();
            }
            return kept.Where(e => KeepOrReport(e, false)).ToList();
        }

        private bool IsRecoverable(HighlightEvent ev) {
            double nowR = R(host.Now);
            double bufferStart = nowR - ClipPlanner.ExpectedLength(nowR, host.ReplayBufferDurationSec) - ClipPlanner.ToleranceSec;
            return ev.R >= bufferStart;
        }

        // true when the marker can still be in a save made now; otherwise it is reported as lost
        private bool KeepOrReport(HighlightEvent ev, bool recordingEnding) {
            if (!recordingEnding && IsRecoverable(ev)) return true;
            host.Log($"Manual marker {ev.EventId} lost (at {ev.R:0.#}s)");
            string message = recordingEnding
                ? T("A manual bookmark could not be saved, the recording ended before it could be saved")
                : T("A manual bookmark could not be saved, its moment is no longer in the replay buffer");
            host.Notify(new HighlightNotice(HighlightNoticeKind.ClipDiscarded, message));
            return false;
        }

        private async Task<bool> SaveAndRetainAsync(EventGroup group, FlushReason reason, IReadOnlyList<ManualRequest> requests) {
            var outcome = await SaveGroupAsync(group, reason);
            // a press counts as saved only when its own marker is in the published file
            foreach (var request in requests) {
                bool inFile = outcome.Saved && !request.Events.Any(e => outcome.MissingManual.Contains(e));
                request.Done.TrySetResult(inFile);
            }

            // a hotkey marker is the user's own: when it did not make it into a file it is kept for
            // the next save while the buffer still holds its moment, and never lost without saying so
            var notInFile = outcome.Saved
                ? outcome.MissingManual
                : group.Events.Where(e => e.EffectiveSource == "manual").ToList();
            if (notInFile.Count > 0) {
                bool ending;
                lock (sync) ending = closed;
                foreach (var ev in notInFile) {
                    if (!KeepOrReport(ev, ending)) continue;
                    lock (sync) carry.Add(ev);
                }
            }
            return outcome.Saved;
        }
        // one save for everything that is waiting. A buffer holds the last few seconds only, so
        // all the groups still inside it are one clip. A group whose events are all older than the
        // buffer cannot be recovered by a save made now: it is reported, never saved as if it were
        private async Task<bool> SaveNowAsync(IReadOnlyList<EventGroup> groups, FlushReason reason, IReadOnlyList<ManualRequest> requests) {
            double nowR = R(host.Now);
            double bufferStart = nowR - ClipPlanner.ExpectedLength(nowR, host.ReplayBufferDurationSec) - ClipPlanner.ToleranceSec;
            var viable = new List<EventGroup>();
            foreach (var group in groups) {
                if (group.Events.Any(e => e.R >= bufferStart)) {
                    viable.Add(group);
                    continue;
                }
                int count = group.Events.Count;
                host.Log($"Auto clip lost, {count} event(s) at {group.FirstR:0.#}s are older than the replay buffer (now {nowR:0.#}s)");
                host.Notify(new HighlightNotice(HighlightNoticeKind.ClipDiscarded,
                    count == 1
                        ? T("1 auto highlight event could not be saved, it was older than the replay buffer")
                        : T("{0} auto highlight events could not be saved, they were older than the replay buffer", count)));
            }

            // the presses of this save, and the markers an earlier failed save kept
            var extras = requests.SelectMany(r => r.Events).Concat(TakeRecoverableCarry()).ToList();
            if (viable.Count == 0 && extras.Count == 0) {
                foreach (var request in requests) request.Done.TrySetResult(false);
                return false;
            }

            EventGroup merged;
            if (viable.Count > 0) {
                merged = EventGroup.Combine(viable);
            }
            else {
                merged = new EventGroup(extras[0], ClipPlanner.Resolve(0, 0, 0, host.ReplayBufferDurationSec));
                extras = extras.Skip(1).ToList();
            }
            foreach (var extra in extras) merged.Add(extra);
            return await SaveAndRetainAsync(merged, reason, requests);
        }

        private async Task<SaveOutcome> SaveGroupAsync(EventGroup group, FlushReason reason) {
            try {
                return await SaveGroupCoreAsync(group, reason);
            }
            catch (Exception e) {
                host.Log("Auto clip failed: " + e);
                host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, T("Auto clip failed, details were written to the logs")));
                return SaveOutcome.Failed;
            }
        }

        private async Task<SaveOutcome> SaveGroupCoreAsync(EventGroup group, FlushReason reason) {
            var settings = host.Settings;
            // a save only for the hotkey has no window to honour: it behaves like it always did
            bool manualOnly = !group.Events.Any(e => e.IsAuto);

            double expected = ClipPlanner.ExpectedLength(R(host.Now), host.ReplayBufferDurationSec);
            if (!manualOnly && expected < settings.minClipSec) {
                host.Log($"Auto clip skipped, the buffer holds about {expected:0.#}s");
                host.Notify(new HighlightNotice(HighlightNoticeKind.ClipDiscarded, T("Auto clip skipped, not enough recorded yet")));
                return SaveOutcome.Failed;
            }

            long? free = host.GetFreeBytes();
            if (free != null && !ClipPlanner.HasRoom(free.Value, host.ReplayBufferSizeMb)) {
                host.Log($"Clip skipped, {free.Value / 1024 / 1024} MB free");
                host.Notify(new HighlightNotice(HighlightNoticeKind.NoSpace, T("Clip not saved, there is not enough free disk space")));
                return SaveOutcome.Failed;
            }

            var save = await host.SaveReplayBufferAsync();
            if (!save.Success) {
                host.Log("Clip not saved: " + save.Message);
                host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, T("Clip not saved: {0}", T(save.Message))));
                return SaveOutcome.Failed;
            }

            var file = await host.InspectClipAsync(save.Path);
            if (!file.Exists) {
                // nothing to delete: the path was reported but no file ever showed up
                host.Log($"Clip file never appeared: {save.Path}");
                host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, T("Clip not saved, the file never appeared")));
                return SaveOutcome.Failed;
            }
            if (!file.Settled) {
                // a writer may still be active: the file is left alone
                host.Log($"Clip file is still being written, left in place: {save.Path}");
                host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, T("Clip not verified, the file was still being written and was left in place")));
                return SaveOutcome.Failed;
            }
            if (file.SizeBytes <= 0 || file.DurationSec <= 0) {
                host.Log($"Clip file is not usable: {save.Path}");
                host.DeleteClipFile(save.Path);
                host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, T("Clip not saved, the file could not be verified")));
                return SaveOutcome.Failed;
            }

            List<HighlightEvent> others;
            lock (sync) others = recent.ToList();
            var plan = ClipPlanner.Plan(group.Events, R(save.RequestedAt), file.DurationSec, group.Window, settings.minClipSec, reason, others);

            // a file without the moment the user marked is not what was asked for
            var missingManual = plan.Dropped.Where(e => e.EffectiveSource == "manual").ToList();
            bool manualMissing = missingManual.Count > 0;
            if (manualOnly && manualMissing) {
                host.Log("Manual clip discarded, its marker is outside the saved file");
                host.DeleteClipFile(save.Path);
                host.Notify(new HighlightNotice(HighlightNoticeKind.ClipDiscarded, T("Bookmark clip discarded, its moment is not in the saved replay")));
                return SaveOutcome.Failed;
            }
            if (!plan.Valid && !manualOnly) {
                host.Log($"Auto clip discarded: {plan.InvalidReason}");
                host.DeleteClipFile(save.Path);
                host.Notify(new HighlightNotice(HighlightNoticeKind.ClipDiscarded, T("Auto clip discarded: {0}", T(plan.InvalidReason))));
                return SaveOutcome.Failed;
            }

            if (plan.Dropped.Count > 0) {
                host.Log("Events not inside the saved clip: " + string.Join(", ", plan.Dropped.Select(e => e.EventId)));
            }

            var cut = ClipPlanner.Cut(plan, group.Events, group.Window, settings.minClipSec);
            if (cut == null) {
                Publish(save.Path, plan, group, manualOnly);
            }
            else {
                var task = CutAndPublishAsync(save.Path, plan, cut, group);
                lock (sync) cutting.Add(task);
                _ = task.ContinueWith(t => { lock (sync) cutting.Remove(t); }, TaskContinuationOptions.ExecuteSynchronously);
            }
            return new SaveOutcome(true, missingManual);
        }

        // never throws: a clip that cannot be cut is published as it was saved, longer than asked for but not lost
        private async Task CutAndPublishAsync(string path, ClipPlan plan, TrimPlan cut, EventGroup group) {
            try {
                double? length = null;
                try {
                    length = await host.TrimClipAsync(path, cut);
                }
                catch (Exception e) {
                    host.Log("Auto clip could not be cut: " + e);
                }
                if (length == null) host.Log($"Auto clip kept with all of its {plan.Length:0.#}s, it could not be cut to {cut.Length:0.#}s");
                Publish(path, length == null ? plan : ClipPlanner.AfterCut(plan, cut, length.Value), group, false);
            }
            catch (Exception e) {
                host.Log("Auto clip failed: " + e);
                host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, T("Auto clip failed, details were written to the logs")));
            }
        }

        private void Publish(string path, ClipPlan plan, EventGroup group, bool manualOnly) {
            int droppedAuto = plan.Dropped.Count(e => e.IsAuto);
            AutoClipInfo info = null;
            if (!manualOnly) {
                info = new AutoClipInfo {
                    requestedBefore = group.Window.RequestedBefore,
                    requestedAfter = group.Window.RequestedAfter,
                    actualLength = plan.Length,
                    shortened = plan.Shortened,
                    reason = plan.ShortenedReason,
                    droppedEvents = droppedAuto > 0 ? droppedAuto : null,
                };
            }
            host.PublishClip(path, plan.Markers, info);

            if (manualOnly) return;

            int autoMarkers = plan.Markers.Count(m => m.Source == "auto");
            string saved = autoMarkers == 1 ? T("Auto clip saved with 1 event") : T("Auto clip saved with {0} events", autoMarkers);
            string missing = droppedAuto > 0 ? T(", {0} more could not be included", droppedAuto) : "";
            if (plan.Shortened || droppedAuto > 0) {
                string why = plan.Shortened ? T(", shorter than requested ({0})", ShortenedReason(plan.ShortenedReason)) : "";
                host.Notify(new HighlightNotice(HighlightNoticeKind.ClipShortened, saved + why + missing));
            }
            else {
                host.Notify(new HighlightNotice(HighlightNoticeKind.ClipSaved, saved));
            }
        }
    }

    // MissingManual: hotkey markers of the group that are not in the file that was published
    internal sealed record SaveOutcome(bool Saved, IReadOnlyList<HighlightEvent> MissingManual) {
        public static readonly SaveOutcome Failed = new(false, []);
    }
}
