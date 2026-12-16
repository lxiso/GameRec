using System;

namespace RePlays.Capture {
    // what one run of a capability probe measured. Where the numbers come from (the counters of the output,
    // ffprobe on the file it wrote) is the job of the executor, which has to run against libobs on the
    // hardware being probed; this only turns them into the entry of the report
    public sealed record ProbeMeasurement(
        string Encoder,
        string Path,
        string SourceKind,
        int Resolution,
        int Fps,
        bool Hdr,
        // false when the probe could not run at all (libobs did not start, no encoder, no source): that says
        // nothing about the capability, so no entry is made and it stays unknown
        bool Ran,
        double Seconds,
        long FramesDelivered,
        long FramesDropped,
        bool Decodable,
        bool PropertiesMatch,
        string Error = null);

    public static class ProbeResult {
        // the entry the measurement proves, or null when there is nothing to record
        public static CapabilityEntry ToEntry(ProbeMeasurement m, DateTime now) {
            if (m == null || !m.Ran || m.Seconds <= 0) return null;

            long total = m.FramesDelivered + m.FramesDropped;
            double achieved = m.FramesDelivered / m.Seconds;
            double dropped = total > 0 ? (double)m.FramesDropped / total : 1;
            var status = m.Error != null || m.FramesDelivered <= 0
                ? CapabilityStatus.Failed
                : ProbeCriteria.Evaluate(m.Fps, achieved, dropped, m.Decodable, m.PropertiesMatch);
            string error = m.Error ?? (m.FramesDelivered <= 0 ? "no frames were delivered" : null);
            if (error == null && status == CapabilityStatus.Failed) {
                error = !m.Decodable ? "the file could not be decoded"
                    : !m.PropertiesMatch ? "the file does not have the requested resolution or frame rate"
                    : achieved < m.Fps * ProbeCriteria.MinFpsFraction ? $"{achieved:0.#} fps of {m.Fps}"
                    : $"{dropped:P1} of the frames were dropped";
            }

            return new CapabilityEntry {
                Encoder = m.Encoder,
                Path = m.Path,
                SourceKind = m.SourceKind,
                Resolution = m.Resolution,
                Fps = m.Fps,
                Hdr = m.Hdr,
                Status = status,
                Evidence = new CapabilityEvidence { At = now, Seconds = m.Seconds, AchievedFps = achieved, DroppedRatio = dropped, Error = error },
            };
        }
    }
}