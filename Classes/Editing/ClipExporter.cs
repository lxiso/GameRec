using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RePlays.Library;

namespace RePlays.Editing {
    // one segment of the old CreateClips message: start and duration in seconds, as floats (the client sends them so)
    public sealed record ClipCut(float Start, float Duration);

    // the clip settings (reEncode, renderCodec, renderHardware, renderQuality, renderCustomFps) as the host reads them
    public sealed record ClipEncoderPreference(bool ReEncode, string Codec, string Hardware, uint Quality, uint? Fps);

    public sealed record ClipExportOutcome(bool Ok, string FinalPath, string Code, string Detail);

    // What the CreateClips message of the interface becomes: the segments (float start and duration, in seconds) and the
    // clip settings turn into an ExportRequest, and the job publishes the clip in the managed "library" destination
    // (Exports), never beside the source and never in a temporary of the source's folder. Nothing in the request comes from
    // the interface but the segments: the source is the file the host resolved, the destination is the library, the encoder
    // is the user's own setting.
    //
    // Differences from the CreateClip it replaces, all on purpose and all in docs/etapa-4-e42-implementacao.md: the
    // plan is normalized (segments in time order, overlapping ones fused, ones past the file clamped), the output is
    // measured before it is published, nothing is ever overwritten, every audio track is kept.
    public sealed class ClipExporter {
        // the end of the name that makes the library list a file as a clip (MediaKinds.IsListed)
        public const string ClipSuffix = "-clp";
        public const string SourceKind = "edit";

        readonly Func<ExportJobServices> services;
        readonly Func<ClipEncoderPreference> settings;
        readonly Action<string, string> annotate;
        readonly Func<DateTime> now;
        readonly Action<string> log;

        // services: asked for at every export (the library folder and the settings can change while the application runs).
        // annotate(finalPath, sourcePath): writes the metadata of the published clip (parentFile, source "edit", game)
        public ClipExporter(Func<ExportJobServices> services, Func<ClipEncoderPreference> settings, Action<string, string> annotate, Func<DateTime> now = null, Action<string> log = null) {
            this.services = services ?? throw new ArgumentNullException(nameof(services));
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            this.annotate = annotate;
            this.now = now ?? (() => DateTime.Now);
            this.log = log ?? (_ => { });
        }

        // the request of the old message. Null segments or an empty list are a plan with nothing in it (the planner says so)
        public static ExportRequest BuildRequest(IEnumerable<ClipCut> segments, ClipEncoderPreference clip, string name) {
            var cuts = new List<EditSegment>();
            foreach (var s in segments ?? []) {
                // a null entry is not a cut: NaN is refused by the planner with the index of the segment
                cuts.Add(s == null ? new EditSegment(double.NaN, double.NaN) : EditSegment.FromFloats(s.Start, s.Duration));
            }
            clip ??= new ClipEncoderPreference(false, "libx264", "CPU", 23, null);
            // what the settings said: no re-encode is a stream copy (never "auto": the user's choice is not second-guessed),
            // re-encode is the codec, quality and frame rate of the settings
            var mode = clip.ReEncode ? VideoMode.Reencode : VideoMode.Copy;
            EncoderSettings encoder = clip.ReEncode
                ? new EncoderSettings(clip.Codec, clip.Hardware, (int)Math.Min(clip.Quality, int.MaxValue), clip.Fps.HasValue ? (int)Math.Min(clip.Fps.Value, int.MaxValue) : null)
                : null;
            return new ExportRequest(ExportKind.Video, new EditPlan(null, cuts), mode, null, "mp4", name, encoder);
        }

        // yyyy_MM_dd_HH_mm_ss-clp, and _2-clp, _3-clp... when that name is taken in the destination. A collision during
        // publish also keeps -clp at the end, so the library lists the result.
        public static string ClipName(DateTime at, Func<string, bool> taken) {
            string stamp = at.ToString("yyyy_MM_dd_HH_mm_ss");
            string name = stamp + ClipSuffix;
            for (int n = 2; taken(name) && n < 1000; n++) name = $"{stamp}_{n}{ClipSuffix}";
            return name;
        }

        public async Task<ClipExportOutcome> ExportAsync(string sourcePath, IEnumerable<ClipCut> segments, Action<ExportJobProgress> progress = null, CancellationToken cancel = default) {
            ExportJobResult result;
            try {
                var jobServices = services();
                string name = ClipName(now(), candidate => ExistsInDestination(jobServices, sourcePath, candidate));
                var request = BuildRequest(segments, settings(), name);
                var job = new ExportJob(new ExportJobInput(sourcePath, request, ExportDestinations.LibraryId), jobServices, progress);
                result = await job.RunAsync(cancel).ConfigureAwait(false);
            }
            catch (Exception e) {
                log($"CreateClips: the export threw {e.GetType().Name}: {e.Message}");
                return new ClipExportOutcome(false, null, "unexpected", e.Message);
            }
            if (!result.Ok) {
                log($"CreateClips: {result.State} {result.Code} {result.Detail}");
                return new ClipExportOutcome(false, null, result.State == ExportState.Cancelled ? "cancelled" : result.Code, result.Detail);
            }
            try {
                annotate?.Invoke(result.FinalPath, sourcePath);
            }
            catch (Exception e) {
                log($"Could not note the session of the clip: {e.Message}");
            }
            log($"Created new clip: {result.FinalPath}");
            return new ClipExportOutcome(true, result.FinalPath, null, null);
        }

        // the destination as the job will see it (it is only looked at, the folder is not created for this)
        static bool ExistsInDestination(ExportJobServices s, string sourcePath, string name) =>
            NameTaken(s, ExportDestinations.LibraryId, sourcePath, name, ExportRequestValidator.DefaultVideoFormat);

        // the same look for any destination and format (ExportCoordinator names its files the way CreateClips does)
        public static bool NameTaken(ExportJobServices s, string destinationId, string sourcePath, string name, string format) {
            var resolution = s.Destinations.Resolve(destinationId, sourcePath, createLibraryFolder: false);
            if (!resolution.Ok) return false;
            try {
                string path = Path.Combine(resolution.Destination.Path, name + "." + format);
                return File.Exists(path) || Directory.Exists(path);
            }
            catch (Exception) {
                return false;
            }
        }
    }
}
