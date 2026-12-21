using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using RePlays.Capture;

namespace RePlays.Editing {
    // what the output of an export must be, from the plan and not from the output
    public sealed record ExportExpectation(
        ExportKind Kind,
        double ExpectedSec,
        int SegmentCount,
        // the audio streams the output must have, and their channel counts in order (null: the channels are not checked)
        int ExpectedAudioStreams,
        IReadOnlyList<int> ExpectedChannels) {
        public static ExportExpectation From(ExportPlan plan) {
            var tracks = plan.AudioTracks ?? [];
            var channels = plan.Source?.AudioStreams == null
                ? null
                : tracks.Select(t => plan.Source.AudioStreams.FirstOrDefault(a => a.Index == t)?.Channels ?? 0).ToList();
            return new ExportExpectation(plan.Kind, plan.Plan.TotalSec, plan.Plan.Segments.Count, tracks.Count, channels);
        }
    }

    public sealed record ExportVerdict(bool Accepted, string Reason, double ActualSec, double ErrorSec);

    // Accepts the output of an export only when what ffprobe measures is what the plan promised. It builds on
    // ClipTrimVerifier (the duration by the container and by the video packets, the start at zero) and adds what several
    // cuts and several audio streams need: a tolerance that grows with the number of joins, the number of audio streams,
    // their channels, and the audio-only outputs
    public static class ExportVerifier {
        // each join of two cuts can add a little of the keyframe a copy began on: provisional, open decision 3 of the design
        public const double PerJoinSec = 0.25;
        public const double MaxToleranceSec = 5;

        public static double Tolerance(int segmentCount) {
            int joins = Math.Max(0, segmentCount - 1);
            return Math.Min(MaxToleranceSec, ClipTrimPlanner.AcceptanceSec + PerJoinSec * joins);
        }

        public static ExportVerdict Verify(ExportExpectation expected, MediaProbe probe) {
            if (probe == null || !probe.Ok) return Reject("unreadable: " + probe?.Error);
            if (expected == null || !(expected.ExpectedSec > 0) || double.IsInfinity(expected.ExpectedSec) || expected.SegmentCount < 1 || expected.ExpectedAudioStreams < 0) {
                return Reject("bad_expectation");
            }
            double tolerance = Tolerance(expected.SegmentCount);
            return expected.Kind == ExportKind.Video ? VerifyVideo(expected, probe, tolerance) : VerifyAudio(expected, probe, tolerance);
        }

        private static ExportVerdict VerifyVideo(ExportExpectation expected, MediaProbe probe, double tolerance) {
            if (!probe.HasVideo) return Reject("no_video");
            var audioFault = CheckAudioStreams(expected, probe);
            if (audioFault != null) return Reject(audioFault, probe.FormatDuration);
            var verdict = ClipTrimVerifier.Verify(expected.ExpectedSec, probe, expected.ExpectedAudioStreams > 0, tolerance);
            return new ExportVerdict(verdict.Accepted, verdict.Reason, verdict.ActualSeconds, verdict.ErrorSeconds);
        }

        private static ExportVerdict VerifyAudio(ExportExpectation expected, MediaProbe probe, double tolerance) {
            if (expected.ExpectedAudioStreams != 1) return Reject("bad_expectation");
            if (probe.HasVideo) return Reject("unexpected_video", probe.FormatDuration);
            var audioFault = CheckAudioStreams(expected, probe);
            if (audioFault != null) return Reject(audioFault, probe.FormatDuration);

            var stream = probe.AudioStreams[0];
            // a stream with no duration of its own (wav, raw) is as long as its container
            double actual = stream.DurationSec ?? probe.FormatDuration;
            double error = Math.Abs(actual - expected.ExpectedSec);
            if (!(error <= tolerance)) return Reject($"duration_off_by_{error.ToString("0.00", CultureInfo.InvariantCulture)}s", actual, error);
            double start = stream.StartSec ?? probe.AudioStart ?? 0;
            if (Math.Abs(start) > tolerance) return Reject("start_not_zero", actual, Math.Abs(start));
            return new ExportVerdict(true, null, actual, error);
        }

        // the output has the audio streams that were asked for: how many, and how many channels each
        private static string CheckAudioStreams(ExportExpectation expected, MediaProbe probe) {
            if (probe.AudioStreams == null) {
                // the probe did not list the streams: a count cannot be confirmed, so only "none" is
                if (expected.ExpectedAudioStreams == 0 && !probe.HasAudio) return null;
                return expected.ExpectedAudioStreams > 0 && !probe.HasAudio ? "audio_lost" : "audio_tracks_unknown";
            }
            int actual = probe.AudioStreams.Count;
            if (actual < expected.ExpectedAudioStreams) return actual == 0 ? "audio_lost" : $"audio_tracks_lost_{actual}_of_{expected.ExpectedAudioStreams}";
            if (actual > expected.ExpectedAudioStreams) return $"audio_tracks_extra_{actual}_of_{expected.ExpectedAudioStreams}";
            if (expected.ExpectedChannels != null) {
                for (int i = 0; i < actual && i < expected.ExpectedChannels.Count; i++) {
                    if (expected.ExpectedChannels[i] > 0 && probe.AudioStreams[i].Channels != expected.ExpectedChannels[i]) return $"channels_mismatch_track_{i}";
                }
            }
            return null;
        }

        private static ExportVerdict Reject(string reason, double actual = 0, double error = double.NaN) => new(false, reason, actual, error);
    }
}
