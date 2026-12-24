using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static RePlays.Identity.Texts;

namespace RePlays.Highlights {
    // what became of one press of a clip shortcut
    public sealed record ClipOutcome(bool Published, string Path, double ActualSec, bool Shortened, bool TrimFailed, string Method, string Reason);

    // what the coordinator needs of the app for the clip shortcuts, on top of IHighlightHost. A host
    // that does not implement it simply has no clip shortcuts (the stage 1 behaviour)
    public interface ICaptureClipHost {
        // how many seconds the replay buffer can really hold (duration and size together)
        double ReplayBufferCapacitySec { get; }

        // cuts the request out of the saved replay into the library and publishes it: the file, its
        // metadata, the library refresh. markerTime is the press inside the clip. lastOfSave says no
        // other cut needs the saved file after this one, so it may be moved instead of copied
        Task<ClipOutcome> CutAndPublishAsync(string savedPath, double fileLength, ClipRequest request, TrimPlan plan, double markerTime, bool lastOfSave);

        // the cuts failed: the whole replay is kept as a full replay, marked as a failed cut, and is
        // never presented as a clip of the right length
        void KeepFullReplay(string savedPath, IReadOnlyList<ClipRequest> failed, string reason);
    }

    public sealed class ClipPress {
        public ClipPress(ClipRequest request) {
            Request = request;
        }

        public ClipRequest Request { get; }
        internal TaskCompletionSource<ClipOutcome> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ClipOutcome> Completion => Done.Task;
    }

    public sealed partial class HighlightCoordinator {
        // presses of clip shortcuts that are registered and whose save has not run yet
        private readonly List<ClipPress> clipPending = new();

        // how long the first press of a moment waits for the others before its save starts
        public int ClipCoalesceMs { get; set; } = 100;
        // the clock of that wait, replaceable so that a test decides when it ends
        internal Func<int, Task> ClipDelay { get; set; } = ms => Task.Delay(ms);

        // a press of a clip shortcut, taken at once and without waiting for anything. When the
        // recording is ending the press is refused (its Completion is a failed outcome)
        public ClipPress RegisterClip(ClipRequest request) {
            var press = new ClipPress(request);
            bool refused;
            lock (sync) {
                refused = closed || host is not ICaptureClipHost;
                if (!refused) clipPending.Add(press);
            }
            if (refused) {
                host.Log("Clip shortcut refused, the recording is ending or clips are not available");
                host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, T("Clip not saved, the recording is ending")));
                press.Done.TrySetResult(new ClipOutcome(false, null, 0, false, false, null, "refused"));
            }
            return press;
        }

        // the save of a registered press, in the queue. Every press registered by now (the shortcuts
        // pressed together) is cut from this one save; a press already taken by an earlier run or a
        // final flush is waited for instead of saving again
        public async Task<ClipOutcome> RunClipAsync(ClipPress press) {
            if (press.Done.Task.IsCompleted) return press.Done.Task.Result;
            // the shortcuts pressed within a few milliseconds of each other share one save: the worker of the
            // first one waits for the others to register before it takes the batch. The window only delays
            // the start of the save, never the instant of a press (that is in the request) and never a flush,
            // which takes the registered presses itself and completes them, ending this wait at once
            if (ClipCoalesceMs > 0) {
                await Task.WhenAny(ClipDelay(ClipCoalesceMs), press.Done.Task);
                if (press.Done.Task.IsCompleted) return press.Done.Task.Result;
            }
            await queue.WaitAsync();
            try {
                if (press.Done.Task.IsCompleted) return press.Done.Task.Result;
                List<ClipPress> batch;
                lock (sync) {
                    batch = clipPending.ToList();
                    clipPending.Clear();
                }
                if (!batch.Contains(press)) batch.Add(press);
                await SaveClipsAsync(batch);
            }
            finally {
                queue.Release();
            }
            return await press.Done.Task;
        }

        // one save, N cuts. The saved replay is the source of every cut and is removed when all of them
        // are done (or kept as a full replay when one failed)
        private async Task<bool> SaveClipsAsync(IReadOnlyList<ClipPress> presses) {
            var clipHost = host as ICaptureClipHost;
            void FailAll(string reason) {
                foreach (var p in presses) p.Done.TrySetResult(new ClipOutcome(false, null, 0, false, false, null, reason));
            }
            try {
                if (clipHost == null) {
                    FailAll("not_supported");
                    return false;
                }

                // room for the replay and for what the cuts will add to it
                double capacity = Math.Max(1, clipHost.ReplayBufferCapacitySec);
                double cutsMb = presses.Sum(p => p.Request.IsFull ? 1.0 : Math.Min(1.0, p.Request.Seconds / capacity)) * host.ReplayBufferSizeMb;
                long? free = host.GetFreeBytes();
                if (free != null && !ClipPlanner.HasRoom(free.Value, (long)Math.Ceiling(host.ReplayBufferSizeMb + cutsMb))) {
                    host.Log($"Clips skipped, {free.Value / 1024 / 1024} MB free");
                    host.Notify(new HighlightNotice(HighlightNoticeKind.NoSpace, T("Clip not saved, there is not enough free disk space")));
                    FailAll("no_space");
                    return false;
                }

                var save = await host.SaveReplayBufferAsync();
                if (!save.Success) {
                    host.Log("Clips not saved: " + save.Message);
                    host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, T("Clip not saved: {0}", T(save.Message))));
                    FailAll("save_failed");
                    return false;
                }

                var file = await host.InspectClipAsync(save.Path);
                if (!file.Exists || !file.Settled || file.SizeBytes <= 0 || file.DurationSec <= 0) {
                    string why = !file.Exists ? "the file never appeared" : !file.Settled ? "the file was still being written" : "the file could not be verified";
                    string message = !file.Exists ? T("Clip not saved, the file never appeared")
                        : !file.Settled ? T("Clip not saved, the file was still being written")
                        : T("Clip not saved, the file could not be verified");
                    host.Log($"Clips not cut, {why}: {save.Path}");
                    // a file that is still being written is left alone; an unusable one is not kept
                    if (file.Exists && file.Settled) host.DeleteClipFile(save.Path);
                    host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, message));
                    FailAll("file_unusable");
                    return false;
                }

                double saveR = R(save.RequestedAt);
                double fileStartR = saveR - file.DurationSec;

                // cuts first, and the ones that take the whole file last, so the source is still there
                var jobs = presses
                    .Select(p => (Press: p, Plan: ClipTrimPlanner.Plan(p.Request.Seconds, R(p.Request.At), saveR, file.DurationSec)))
                    .OrderBy(j => j.Plan.Valid && j.Plan.SkipTrim ? 1 : 0)
                    .ToList();

                var failed = new List<ClipRequest>();
                string failReason = null;
                for (int i = 0; i < jobs.Count; i++) {
                    var (press, plan) = jobs[i];
                    var request = press.Request;
                    if (!plan.Valid) {
                        host.Log($"Clip {request.ShortcutId} not cut: {plan.InvalidReason}");
                        host.Notify(new HighlightNotice(HighlightNoticeKind.ClipDiscarded, T("Clip discarded: {0}, its moment is not in the saved replay", Describe(request))));
                        press.Done.TrySetResult(new ClipOutcome(false, null, 0, false, false, null, plan.InvalidReason));
                        continue;
                    }

                    double marker = Math.Clamp(R(request.At) - (fileStartR + plan.Start), 0, plan.Length);
                    bool last = i == jobs.Count - 1;
                    ClipOutcome outcome;
                    try {
                        outcome = await clipHost.CutAndPublishAsync(save.Path, file.DurationSec, request, plan, marker, last);
                    }
                    catch (Exception e) {
                        host.Log($"Clip {request.ShortcutId} failed: {e}");
                        outcome = new ClipOutcome(false, null, 0, false, true, null, e.Message);
                    }
                    press.Done.TrySetResult(outcome);

                    if (!outcome.Published) {
                        if (outcome.TrimFailed) {
                            failed.Add(request);
                            failReason = outcome.Reason;
                        }
                        host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, outcome.TrimFailed
                            ? T("Clip could not be cut: {0}, the full replay was kept", Describe(request))
                            : T("Clip could not be cut: {0}", Describe(request))));
                    }
                    else if (outcome.Shortened) {
                        host.Notify(new HighlightNotice(HighlightNoticeKind.ClipShortened, T("Clip saved: {0}, cut to {1} s because the buffer held less", Describe(request), outcome.ActualSec.ToString("0"))));
                    }
                    else {
                        host.Notify(new HighlightNotice(HighlightNoticeKind.ClipSaved, T("Clip saved: {0}", Describe(request))));
                    }
                }

                if (failed.Count > 0) clipHost.KeepFullReplay(save.Path, failed, failReason);
                else host.DeleteClipFile(save.Path);
                return jobs.Any(j => j.Press.Done.Task.IsCompleted && j.Press.Done.Task.Result.Published);
            }
            catch (Exception e) {
                host.Log("Clip save failed: " + e);
                host.Notify(new HighlightNotice(HighlightNoticeKind.SaveFailed, T("Clip failed, details were written to the logs")));
                FailAll("exception");
                return false;
            }
        }

        private static string Describe(ClipRequest request) => request.IsFull ? T("the whole buffer") : request.Seconds.ToString("0.#") + " s";
    }
}