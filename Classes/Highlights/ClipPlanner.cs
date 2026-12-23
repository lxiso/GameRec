using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Highlights {
    // why a group was saved when it was. Deadline is the normal case, the others cut the
    // after-event window short
    public enum FlushReason {
        Deadline,
        Manual,
        GameClosed,
        Restart,
        Stopped,
        // the capture switched to another game or source: what is waiting is saved first, and the recording goes on
        SourceSwitch,
    }

    // the window actually used for a group: the requested one reduced until it fits the replay
    // buffer. Times are in seconds
    public readonly record struct ClipWindow(double Before, double After, double Margin, double Buffer, bool Reduced, double RequestedBefore, double RequestedAfter);

    // Source: "auto" (a game event), "manual" (the hotkey) or "legacy" (a plain bookmark that was
    // waiting for the next save). Null means auto, or manual for the Manual type
    public sealed record HighlightEvent(string Game, string Type, string EventId, double R, string Source = null) {
        public string EffectiveSource => Source ?? (Type == HighlightEventTypes.Manual ? "manual" : "auto");
        public bool IsAuto => EffectiveSource == "auto";
    }

    public sealed record ClipMarker(string Type, string EventId, string Source, double Time);

    public sealed class AutoClipInfo {
        public double requestedBefore { get; set; }
        public double requestedAfter { get; set; }
        public double actualLength { get; set; }
        public bool shortened { get; set; }
        public string reason { get; set; }
        // events of the group that were no longer in the buffer when it was saved; absent when none
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public int? droppedEvents { get; set; }
    }

    public sealed record ClipPlan(
        bool Valid,
        string InvalidReason,
        double ClipStart,
        double Length,
        IReadOnlyList<ClipMarker> Markers,
        IReadOnlyList<HighlightEvent> Dropped,
        bool Shortened,
        string ShortenedReason);

    // the pure part of the feature: windows, deadlines and rebasing. It knows nothing about libobs,
    // the clock or the disk, so every rule here is covered by unit tests.
    //
    // all times are "r" values: seconds since the start of the recording session
    public static class ClipPlanner {
        // libobs cuts the buffer on a keyframe and the game state arrives a little late, so a
        // clip that misses its window by less than this is not reported as shortened
        public const double ToleranceSec = 1.0;

        // free space kept on top of the replay buffer size before a save is attempted
        public const long SpaceSlackMb = 100;

        // reduces the requested window until before + after + margin fit the replay buffer. the
        // after-event part is kept first, because it decides when the clip can be saved
        public static ClipWindow Resolve(int beforeSec, int afterSec, int marginSec, int bufferSec) {
            double buffer = Math.Max(0, bufferSec);
            double margin = Math.Clamp(marginSec, 0, buffer);
            double after = Math.Clamp(afterSec, 0, buffer - margin);
            double before = Math.Clamp(beforeSec, 0, buffer - margin - after);
            bool reduced = after != afterSec || before != beforeSec;
            return new ClipWindow(before, after, margin, buffer, reduced, beforeSec, afterSec);
        }

        // the latest instant a group may be saved at and still hold the pre-roll of its first event
        public static double Cap(double firstR, ClipWindow w) {
            return firstR - w.Before + w.Buffer - w.Margin;
        }

        // the last instant at which a new event can still join the group. Two events share a clip
        // when their windows overlap (the gap is at most After + Before) and the union, from the
        // first event's pre-roll to the new event's post-roll, still fits the buffer, which is
        // what Cap - After bounds. Waiting stops there, so the first event never loses its pre-roll
        public static double JoinLimit(double firstR, double lastR, ClipWindow w) {
            return Math.Min(lastR + w.After + w.Before, Cap(firstR, w) - w.After);
        }

        public static bool CanJoin(double firstR, double lastR, double eventR, ClipWindow w) {
            return eventR <= JoinLimit(firstR, lastR, w);
        }

        // when the group is saved: after the last event's post-roll, and not before no further
        // event can join. Never past Cap, since Resolve keeps first + After <= Cap and the join
        // limit is below it. A lone event is therefore saved up to Before seconds later than
        // event + After (less when the buffer is small)
        public static double Deadline(double firstR, double lastR, ClipWindow w) {
            return Math.Max(lastR + w.After, JoinLimit(firstR, lastR, w));
        }

        // what a save made at saveR can hold, before it is known (the buffer keeps the last
        // Buffer seconds, or less when the recording is younger than that)
        public static double ExpectedLength(double saveR, double bufferSec) {
            return Math.Max(0, Math.Min(bufferSec, saveR));
        }

        public static bool HasRoom(long freeBytes, long replayBufferSizeMb) {
            return freeBytes >= (replayBufferSizeMb + SpaceSlackMb) * 1024L * 1024L;
        }

        // maps the events of a group onto the saved file. The file holds [saveR - length, saveR];
        // a marker is the event's distance from the start of the file.
        //
        // others are events of the session that are not part of this group but happen to lie
        // inside the file (an earlier clip's event, within the buffer): they get a marker too, but
        // do not count for whether the clip is valid or shortened
        public static ClipPlan Plan(IEnumerable<HighlightEvent> events, double saveR, double length, ClipWindow w, double minClipSec, FlushReason reason, IEnumerable<HighlightEvent> others = null) {
            double clipStart = saveR - length;
            var own = new List<ClipMarker>();
            var dropped = new List<HighlightEvent>();
            var ownIds = new HashSet<string>();
            foreach (var ev in events.OrderBy(e => e.R)) {
                ownIds.Add(ev.EventId);
                double t = ev.R - clipStart;
                if (t < 0 || t > length) {
                    dropped.Add(ev);
                    continue;
                }
                own.Add(Marker(ev, t));
            }

            var markers = new List<ClipMarker>(own);
            foreach (var ev in (others ?? []).Where(e => !ownIds.Contains(e.EventId))) {
                double t = ev.R - clipStart;
                if (t >= 0 && t <= length) markers.Add(Marker(ev, t));
            }
            markers = markers.OrderBy(m => m.Time).ToList();

            if (length < minClipSec) {
                return new ClipPlan(false, "shorter than the minimum clip length", clipStart, length, markers, dropped, false, null);
            }
            if (own.Count == 0) {
                return new ClipPlan(false, "no event falls inside the saved clip", clipStart, length, markers, dropped, false, null);
            }

            // only the game events have a window to honour; the hotkey and old bookmarks do not
            var auto = own.Where(m => m.Source == "auto").ToList();
            if (auto.Count == 0) {
                return new ClipPlan(true, null, clipStart, length, markers, dropped, false, null);
            }
            bool shortBefore = auto[0].Time < w.Before - ToleranceSec;
            bool shortAfter = length - auto[^1].Time < w.After - ToleranceSec;
            string shortenedReason = shortBefore ? "buffer_short" : shortAfter ? ReasonName(reason) : null;
            return new ClipPlan(true, null, clipStart, length, markers, dropped, shortBefore || shortAfter, shortenedReason);
        }

        // a cut that takes less than this out of the file is not worth making
        public const double MinTrimSec = 0.5;

        // the part of the saved file that was asked for: from Before seconds before the first event to After seconds
        // after the last one. The save holds the whole buffer and is made late on purpose (another event could still
        // have joined), so without this cut a clip has the length of the buffer. null when the file is the clip: it is
        // already that long, or the hotkey is in it, which asks for everything the buffer holds
        public static TrimPlan Cut(ClipPlan plan, IEnumerable<HighlightEvent> events, ClipWindow w, double minClipSec) {
            if (!plan.Valid) return null;
            var inside = events.Except(plan.Dropped).ToList();
            if (inside.Count == 0 || inside.Any(e => !e.IsAuto)) return null;

            double start = Math.Max(0, inside.Min(e => e.R) - plan.ClipStart - w.Before);
            double end = Math.Min(plan.Length, inside.Max(e => e.R) - plan.ClipStart + w.After);
            if (end - start < minClipSec) {
                start = Math.Max(0, end - minClipSec);
                end = Math.Min(plan.Length, start + minClipSec);
            }
            double length = end - start;
            if (plan.Length - length < MinTrimSec) return null;
            return new TrimPlan(true, null, false, start, length, plan.Shortened, plan.ShortenedReason, w.Before + w.After);
        }

        // the plan of the file that is left after the cut, with the markers counted from its new start
        public static ClipPlan AfterCut(ClipPlan plan, TrimPlan cut, double length) {
            const double Rounding = 0.001;
            var markers = plan.Markers
                .Where(m => m.Time >= cut.Start - Rounding && m.Time <= cut.Start + cut.Length + Rounding)
                .Select(m => m with { Time = Math.Clamp(m.Time - cut.Start, 0, length) })
                .ToList();
            return plan with { ClipStart = plan.ClipStart + cut.Start, Length = length, Markers = markers };
        }

        private static ClipMarker Marker(HighlightEvent ev, double time) {
            return new ClipMarker(ev.Type, ev.EventId, ev.EffectiveSource, time);
        }

        private static string ReasonName(FlushReason reason) => reason switch {
            FlushReason.Manual => "manual_flush",
            FlushReason.GameClosed => "game_closed",
            FlushReason.Restart => "restart",
            FlushReason.Stopped => "recording_stopped",
            FlushReason.SourceSwitch => "source_switch",
            _ => "post_roll_cut",
        };
    }
}
