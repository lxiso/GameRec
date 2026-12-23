using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RePlays.Editing {
    // a cut of the source, in seconds on the source's clock
    public sealed record EditSegment(double StartSec, double EndSec) {
        public double Length => EndSec - StartSec;

        // the segments of the old CreateClips message come as float (start, duration). A float widened to double
        // carries noise (0.1f is 0.10000000149...), so it goes through its shortest text first
        public static EditSegment FromFloats(float start, float duration) {
            double s = Widen(start), d = Widen(duration);
            return new EditSegment(s, s + d);
        }

        private static double Widen(float v) {
            if (float.IsNaN(v) || float.IsInfinity(v)) return v;
            return double.Parse(v.ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        }
    }

    public sealed record EditMarker(double TimeSec, string Label);

    // what the user asked for, not yet checked: nothing here is trusted
    public sealed record EditPlan(string Source, IReadOnlyList<EditSegment> Segments, IReadOnlyList<EditMarker> Markers = null);

    public sealed record EditLimits(int MaxSegments, double MinSegmentSec, double MaxTotalSec, int MaxMarkers, int MaxLabelLength) {
        public static readonly EditLimits Default = new(50, 0.2, 6 * 3600, 500, 120);
    }

    public sealed record NormalizedEditPlan(
        bool Valid,
        string Reason,
        // the index (in the order received) of the segment or marker the reason is about, -1 when it is about the plan
        int BadIndex,
        string Source,
        double DurationSec,
        IReadOnlyList<EditSegment> Segments,
        IReadOnlyList<EditMarker> Markers,
        double TotalSec,
        // how many segments were folded into another
        int Merged) {
        public static NormalizedEditPlan Invalid(string reason, int index = -1) => new(false, reason, index, null, 0, [], [], 0, 0);
    }

    public static class EditReasons {
        public const string InvalidDuration = "invalid_duration";
        public const string NoSegments = "no_segments";
        public const string TooManySegments = "too_many_segments";
        public const string NotFinite = "segment_not_finite";
        public const string NotIncreasing = "segment_not_increasing";
        public const string OutOfRange = "segment_out_of_range";
        public const string TooShort = "segment_too_short";
        public const string TooLong = "total_too_long";
        public const string TooManyMarkers = "too_many_markers";
        public const string MarkerNotFinite = "marker_not_finite";
    }

    // The rules for the cuts of a source whose duration was measured. Policies, each fixed by a test:
    //  - an end that is not past the start, or a time that is NaN or infinite, rejects the whole plan: nothing is
    //    guessed about what the user meant
    //  - a segment that sticks out of the file (before 0, past the duration) is clamped to it; one left with less than
    //    the minimum, or with nothing inside the file, rejects the plan
    //  - segments that overlap or touch are merged into one (the "fuse" policy of open decision 1 of the design), so
    //    the exported media never repeats a moment; the result is in time order
    //  - the limit on segments counts what was received, so the work done here is bounded by it
    //  - times are rounded to the microsecond, which is finer than any frame and keeps float noise out of the arguments
    public static class EditPlanner {
        // two segments closer than this are one
        public const double JoinEpsilon = 1e-6;

        public static NormalizedEditPlan Normalize(EditPlan plan, double durationSec, EditLimits limits = null) {
            limits ??= EditLimits.Default;
            if (plan == null) return NormalizedEditPlan.Invalid(EditReasons.NoSegments);
            if (!IsFinite(durationSec) || durationSec <= 0) return NormalizedEditPlan.Invalid(EditReasons.InvalidDuration);
            if (plan.Segments == null || plan.Segments.Count == 0) return NormalizedEditPlan.Invalid(EditReasons.NoSegments);
            if (plan.Segments.Count > limits.MaxSegments) return NormalizedEditPlan.Invalid(EditReasons.TooManySegments);

            var clamped = new List<EditSegment>(plan.Segments.Count);
            for (int i = 0; i < plan.Segments.Count; i++) {
                var s = plan.Segments[i];
                if (s == null || !IsFinite(s.StartSec) || !IsFinite(s.EndSec)) return NormalizedEditPlan.Invalid(EditReasons.NotFinite, i);
                if (s.EndSec <= s.StartSec) return NormalizedEditPlan.Invalid(EditReasons.NotIncreasing, i);
                double start = Round(Math.Max(0, s.StartSec));
                double end = Round(Math.Min(durationSec, s.EndSec));
                if (end <= start) return NormalizedEditPlan.Invalid(EditReasons.OutOfRange, i);
                if (Round(end - start) < limits.MinSegmentSec) return NormalizedEditPlan.Invalid(EditReasons.TooShort, i);
                clamped.Add(new EditSegment(start, end));
            }

            var merged = new List<EditSegment>(clamped.Count);
            foreach (var s in clamped.OrderBy(x => x.StartSec).ThenBy(x => x.EndSec)) {
                if (merged.Count > 0 && s.StartSec <= merged[^1].EndSec + JoinEpsilon) {
                    if (s.EndSec > merged[^1].EndSec) merged[^1] = merged[^1] with { EndSec = s.EndSec };
                }
                else merged.Add(s);
            }

            double total = Round(merged.Sum(x => x.Length));
            if (total > limits.MaxTotalSec) return NormalizedEditPlan.Invalid(EditReasons.TooLong);

            var markers = new List<EditMarker>();
            if (plan.Markers != null) {
                if (plan.Markers.Count > limits.MaxMarkers) return NormalizedEditPlan.Invalid(EditReasons.TooManyMarkers);
                for (int i = 0; i < plan.Markers.Count; i++) {
                    var m = plan.Markers[i];
                    if (m == null || !IsFinite(m.TimeSec)) return NormalizedEditPlan.Invalid(EditReasons.MarkerNotFinite, i);
                    markers.Add(new EditMarker(Round(Math.Clamp(m.TimeSec, 0, durationSec)), CleanLabel(m.Label, limits.MaxLabelLength)));
                }
                markers = markers.OrderBy(x => x.TimeSec).ToList();
            }

            return new NormalizedEditPlan(true, null, -1, plan.Source, durationSec, merged, markers, total, clamped.Count - merged.Count);
        }

        public static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        public static double Round(double v) => Math.Round(v, 6, MidpointRounding.AwayFromZero);

        // a label is shown and stored: no control characters (a line break would split a line of a file), trimmed, bounded
        private static string CleanLabel(string label, int max) {
            if (string.IsNullOrWhiteSpace(label)) return null;
            var chars = label.Where(c => !char.IsControl(c)).ToArray();
            string clean = new string(chars).Trim();
            if (clean.Length == 0) return null;
            if (clean.Length <= max) return clean;
            // do not leave half of a surrogate pair at the cut
            int cut = char.IsHighSurrogate(clean[max - 1]) ? max - 1 : max;
            return clean[..cut];
        }
    }
}
