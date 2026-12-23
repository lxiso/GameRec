using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace RePlays.Capture {
    public sealed record EncoderDescriptor(string Label, string LibObsId, string Vendor, string Codec, string Platform, IReadOnlyList<string> RateControls, bool RateControlsVerified);

    // one table in place of the parallel dictionaries and switches of the recorder. The label is
    // what userSettings.json stores in captureSettings.encoder, so it is never renamed
    public static class EncoderCatalog {
        private static readonly string[] H264Cpu = ["VBR", "CBR", "CRF"];
        private static readonly string[] Nvenc = ["VBR", "CBR", "CQP", "Lossless"];
        private static readonly string[] Amf = ["VBR", "VBR_LAT", "QVBR", "HQVBR", "HQCBR", "CBR", "CQP"];

        public static readonly IReadOnlyList<EncoderDescriptor> All = [
            new("Software (x264)", "obs_x264", "cpu", "h264", "any", H264Cpu, true),
            new("Hardware (NVENC AV1)", "jim_av1_nvenc", "nvidia", "av1", "windows", Nvenc.Where(r => r != "Lossless").ToArray(), false),
            new("Hardware (NVENC HEVC)", "jim_hevc_nvenc", "nvidia", "hevc", "windows", Nvenc, false),
            new("Hardware (NVENC)", "jim_nvenc", "nvidia", "h264", "windows", Nvenc, true),
            new("Hardware (QSV)", "obs_qsv11", "intel", "h264", "windows", ["VBR", "CBR"], true),
            new("Hardware (AMF)", "amd_amf_h264", "amd", "h264", "windows", ["VBR", "CBR", "ABR", "CRF"], true),
            new("Hardware (AMD AVC)", "h264_texture_amf", "amd", "h264", "windows", Amf, true),
            new("Hardware (AMD HEVC)", "h265_texture_amf", "amd", "hevc", "windows", Amf, true),
            new("Hardware (AMD AV1)", "av1_texture_amf", "amd", "av1", "windows", Amf, true),
            new("Hardware (FFMPEG VAAPI H.264)", "ffmpeg_vaapi", "vaapi", "h264", "linux", ["VBR", "CBR", "CQP"], false),
            new("Hardware (GSTREAMER VAAPI H.264)", "obs-va-vah264enc", "vaapi", "h264", "linux", ["VBR", "CBR", "CQP"], false),
            new("Hardware (FFMPEG VAAPI HEVC)", "hevc_ffmpeg_vaapi", "vaapi", "hevc", "linux", ["VBR", "CBR", "CQP"], false),
        ];

        public static EncoderDescriptor ByLabel(string label) => All.FirstOrDefault(e => e.Label == label);
        public static EncoderDescriptor ByLibObsId(string id) => All.FirstOrDefault(e => e.LibObsId == id);

        // rate controls with an encoder's own list; the NVENC HEVC/AV1 entries the recorder lacked are
        // here, and the ones not confirmed against the plugin are flagged
        public static IReadOnlyList<string> RateControlsFor(string label) => ByLabel(label)?.RateControls ?? [];

        public static string CodecOf(string label) => ByLabel(label)?.Codec ?? "h264";

        private static readonly string[] CodecOrder = ["av1", "hevc", "h264"];

        public static int CodecRank(string codec) => Array.IndexOf(CodecOrder, codec) is var i && i >= 0 ? i : CodecOrder.Length;
    }

    public enum CapabilityStatus { Unknown, Verified, Failed, Unsupported }

    public sealed class CapabilityEvidence {
        public DateTime At { get; set; }
        public double Seconds { get; set; }
        public double AchievedFps { get; set; }
        public double DroppedRatio { get; set; }
        public string Error { get; set; }
    }

    public sealed class CapabilityEntry {
        public string Encoder { get; set; }
        // replay_buffer or session_file: the two outputs are different code paths and are probed apart
        public string Path { get; set; }
        // synthetic, monitor or game
        public string SourceKind { get; set; }
        public int Resolution { get; set; }
        public int Fps { get; set; }
        public int BitDepth { get; set; } = 8;
        public bool Hdr { get; set; }
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public CapabilityStatus Status { get; set; }
        public CapabilityEvidence Evidence { get; set; }
    }

    public sealed class CapabilityReport {
        // a text that changes when the hardware, the driver, libobs or the app change; when it does
        // the report no longer applies
        public string Fingerprint { get; set; } = "";
        public List<CapabilityEntry> Entries { get; set; } = [];

        public static CapabilityReport Empty(string fingerprint) => new() { Fingerprint = fingerprint };

        // entries from a different machine state are dropped, everything goes back to unknown
        public CapabilityReport ForFingerprint(string current) =>
            string.Equals(Fingerprint, current, StringComparison.Ordinal) ? this : Empty(current);

        public CapabilityEntry Find(string encoder, string path, int resolution, int fps, bool hdr) =>
            Entries.FirstOrDefault(e => e.Encoder == encoder && e.Path == path && e.Resolution == resolution && e.Fps == fps && e.Hdr == hdr);

        public void Record(CapabilityEntry entry) {
            Entries.RemoveAll(e => e.Encoder == entry.Encoder && e.Path == entry.Path && e.Resolution == entry.Resolution && e.Fps == entry.Fps && e.Hdr == entry.Hdr && e.BitDepth == entry.BitDepth && e.SourceKind == entry.SourceKind);
            Entries.Add(entry);
        }
    }

    public enum ExposureState {
        // an entry proves it for this hardware and path
        Verified,
        // the tier the app always offered (1080p up to 60 fps, no HDR): selectable and labelled as not verified
        Unverified,
        // above that tier with no evidence: disabled, with a way to test it
        NeedsProbe,
        Blocked,
    }

    public sealed record Exposure(ExposureState State, string Reason) {
        public bool Selectable => State is ExposureState.Verified or ExposureState.Unverified;
    }

    public static class CapabilityGate {
        // what the settings page has always offered: up to 60 fps, and every resolution up to 1440p that the
        // monitor has. Above it (120 and 144 fps, 4K) needs evidence
        public const int BaselineResolution = 1440;
        public const int BaselineFps = 60;
        // the capture is NV12 / 8 bit in the recorder today: there is no P010 or HDR colorspace
        // path, so no entry can make HDR selectable until that exists
        public const bool HdrPipelineImplemented = false;

        // unlockTiers: the user chose to be offered the tiers that are not verified (experimental "unlockTiers")
        public static Exposure Evaluate(CapabilityReport report, string encoder, string path, int resolution, int fps, bool hdr, int maxScreenResolution, bool unlockTiers = false) {
            if (hdr && !HdrPipelineImplemented) return new Exposure(ExposureState.Blocked, "hdr_pipeline_missing");
            if (resolution > maxScreenResolution && maxScreenResolution > 0) return new Exposure(ExposureState.Blocked, "above_monitor");

            var entry = report?.Find(encoder, path, resolution, fps, hdr);
            if (entry != null) {
                return entry.Status switch {
                    CapabilityStatus.Verified => new Exposure(ExposureState.Verified, null),
                    CapabilityStatus.Failed => new Exposure(ExposureState.Blocked, "probe_failed"),
                    CapabilityStatus.Unsupported => new Exposure(ExposureState.Blocked, "unsupported"),
                    _ => Untested(resolution, fps, hdr, unlockTiers),
                };
            }
            return Untested(resolution, fps, hdr, unlockTiers);
        }

        private static Exposure Untested(int resolution, int fps, bool hdr, bool unlockTiers) {
            bool baseline = resolution <= BaselineResolution && fps <= BaselineFps && !hdr;
            if (baseline || unlockTiers) return new Exposure(ExposureState.Unverified, "not_verified");
            return new Exposure(ExposureState.NeedsProbe, "needs_probe");
        }
    }

    public sealed record FallbackStep(string Encoder, int Resolution, int Fps, string Reason);

    // the ladder for a capture that failed (or is known to fail): the same encoder one tier down,
    // then the same vendor on an older codec, then software at a tier that is verified or the one
    // the app always offered. Each step is only suggested when the gate does not block it
    public static class FallbackPlanner {
        private static readonly int[] FpsTiers = [144, 120, 60, 30, 15];
        private static readonly int[] ResolutionTiers = [2160, 1440, 1080, 720, 480];

        public static IReadOnlyList<FallbackStep> Plan(CapabilityReport report, string path, string encoder, int resolution, int fps, IReadOnlyCollection<string> availableEncoders, int maxScreenResolution) {
            var steps = new List<FallbackStep>();
            var seen = new HashSet<(string, int, int)> { (encoder, resolution, fps) };

            void Add(string enc, int res, int f, string reason) {
                if (!availableEncoders.Contains(enc) && enc != "Software (x264)") return;
                if (!seen.Add((enc, res, f))) return;
                if (!CapabilityGate.Evaluate(report, enc, path, res, f, false, maxScreenResolution).Selectable) return;
                steps.Add(new FallbackStep(enc, res, f, reason));
            }

            // 1. the same encoder, a lower fps first and then a lower resolution
            foreach (int f in FpsTiers.Where(x => x < fps)) Add(encoder, resolution, f, "lower_fps");
            foreach (int r in ResolutionTiers.Where(x => x < resolution)) Add(encoder, r, Math.Min(fps, CapabilityGate.BaselineFps), "lower_resolution");

            // 2. the same vendor on an older codec, at the original tier and then below it
            var current = EncoderCatalog.ByLabel(encoder);
            if (current != null) {
                var older = EncoderCatalog.All
                    .Where(e => e.Vendor == current.Vendor && e.Platform == current.Platform && e.Label != encoder && EncoderCatalog.CodecRank(e.Codec) > EncoderCatalog.CodecRank(current.Codec))
                    .OrderBy(e => EncoderCatalog.CodecRank(e.Codec));
                // the original tier on every older codec first (keeping the frame rate matters more than
                // keeping the newer codec), and only then a lower fps on them
                var olderList = older.ToList();
                foreach (var e in olderList) Add(e.Label, resolution, fps, "older_codec");
                foreach (var e in olderList) {
                    foreach (int f in FpsTiers.Where(x => x < fps)) Add(e.Label, resolution, f, "older_codec_lower_fps");
                }
            }

            // 3. software
            Add("Software (x264)", resolution, fps, "software");
            Add("Software (x264)", 1080, 30, "software_baseline");
            return steps;
        }
    }

    public sealed record CapturePreset(string Id, int Resolution, int Fps, int BitRateMbps);

    public static class Presets {
        // the four the settings page always had, then the ones above them. Whether one is offered is
        // decided by the gate, so none of them promises more than the hardware has shown
        public static readonly IReadOnlyList<CapturePreset> All = [
            new("low", 480, 15, 5),
            new("medium", 720, 30, 25),
            new("high", 1080, 60, 35),
            new("ultra", 1080, 60, 50),
            new("1440p60", 1440, 60, 60),
            new("2160p60", 2160, 60, 80),
            new("1080p120", 1080, 120, 60),
            new("1080p144", 1080, 144, 60),
        ];

        public static IReadOnlyList<(CapturePreset Preset, Exposure Exposure)> Visible(CapabilityReport report, string encoder, string path, int maxScreenResolution, bool unlockTiers = false) {
            var list = new List<(CapturePreset, Exposure)>();
            foreach (var p in All) {
                // "ultra" has always meant the monitor's 1440p when there is one
                var preset = p.Id == "ultra" && maxScreenResolution >= 1440 ? p with { Resolution = 1440 } : p;
                var exposure = CapabilityGate.Evaluate(report, encoder, path, preset.Resolution, preset.Fps, false, maxScreenResolution, unlockTiers);
                if (exposure.State != ExposureState.Blocked) list.Add((preset, exposure));
            }
            return list;
        }

        public static string Infer(int resolution, int fps, int bitRate, int maxScreenResolution) {
            foreach (var p in All) {
                var preset = p.Id == "ultra" && maxScreenResolution >= 1440 ? p with { Resolution = 1440 } : p;
                if (preset.Resolution == resolution && preset.Fps == fps && preset.BitRateMbps == bitRate) return p.Id;
            }
            return "custom";
        }
    }

    // what a probe has to show before an entry says Verified (§8.3). Pure, so the thresholds are
    // tested; the probe that fills it in is the part that needs the hardware
    public static class ProbeCriteria {
        public const double MinFpsFraction = 0.95;
        public const double MaxDroppedRatio = 0.01;

        public static CapabilityStatus Evaluate(int targetFps, double achievedFps, double droppedRatio, bool decodable, bool propertiesMatch) {
            if (!decodable || !propertiesMatch) return CapabilityStatus.Failed;
            if (achievedFps < targetFps * MinFpsFraction) return CapabilityStatus.Failed;
            if (droppedRatio > MaxDroppedRatio) return CapabilityStatus.Failed;
            return CapabilityStatus.Verified;
        }
    }
}