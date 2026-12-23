using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Editing {
    // what the interface asked for, already read from the message: every field is a value, none is a path. The media is an id
    // the host resolves, the destination is an id the host knows (null is the library)
    public sealed record ExportStartRequest(
        string MediaId,
        string DestinationId,
        ExportKind Kind,
        IReadOnlyList<EditSegment> Segments,
        VideoMode Mode = VideoMode.Auto,
        IReadOnlyList<int> AudioTracks = null,
        string Format = null,
        string Name = null);

    // the answer to a start. Code is stable (ExportStartCodes or an ExportFailureCodes name), JobId is set when Ok
    // Missing: the media of a montage whose file is not there (missing_media only)
    public sealed record ExportStartOutcome(bool Ok, string JobId, string Code, IReadOnlyList<string> Missing = null);

    // what the interface is told while a job runs: codes and numbers, never the text a tool printed
    public sealed record ExportProgressEvent(string JobId, string MediaId, string State, string Stage, double Fraction);

    // the end of a job. Code is null on success; Reason is one of the stable words of the validators (invalid_request only);
    // Path is only what the user may be shown (the name of the published file), and never comes back as an input
    public sealed record ExportResultEvent(string JobId, string MediaId, bool Ok, string State, string Code, string Reason, string Path, string DestinationId, ExportKind Kind);

    // what a late listener can ask for: the last progress and, once it ended, the result
    public sealed record ExportSnapshot(string JobId, bool Finished, ExportProgressEvent Progress, ExportResultEvent Result);

    public sealed record StreamInfoDto(int Index, string Codec, int Channels, string Title, double? DurationSec, string Kind = null, string Label = null);

    public sealed record MediaStreamsResult(bool Ok, string Code, string MediaId, double DurationSec, bool HasVideo, IReadOnlyList<StreamInfoDto> Streams);

    public static class ExportStartCodes {
        public const string InvalidRequest = "invalid_request";
        public const string UnknownMedia = "unknown_media";
        public const string MissingMedia = "missing_media";
        // the file of the music of a montage is not where it was
        public const string MissingMusic = "missing_music";
        public const string UnknownDestination = "unknown_destination";
        public const string UnknownJob = "unknown_job";
        public const string NotRunning = "not_running";
        public const string TooManyExports = "too_many_exports";
        public const string ShuttingDown = "shutting_down";
        public const string Cancelled = "cancelled";
        public const string Unexpected = "unexpected";
        public const string UnreadableSource = "unreadable_source";
    }

    // Runs the exports of the interface in the background and keeps the ones that are active. It is the one place that
    // knows how a message becomes a job: the media is found from its id, the destination is one the host lists, the name and
    // the encoder are the host's, and nothing that is a path comes from outside. The job itself (ExportJob) is the same one
    // CreateClips uses. Everything the interface sees goes through codes (ExportFailureCodes), the text of a tool and of an
    // exception stays in the log.
    //
    //  - progress events are thinned (a change of state or stage, or a step of at least ProgressStep in the fraction) and
    //    none comes after the result of its job;
    //  - a cancel is a token the job obeys at every step; one that comes before the job started cancels it at its first look;
    //  - at most MaxActive jobs are queued or running; a re-encode among them waits its turn at the gate of the services.
    public sealed class ExportCoordinator {
        public const int MaxActive = 4;
        public const int MaxKept = 64;
        public const double ProgressStep = 0.01;
        public const int MaxSegments = 200;
        public const int MaxTracks = 64;
        public const int MaxProbes = 2;
        static readonly Regex Word = new("^[a-z0-9_]{1,48}$", RegexOptions.CultureInvariant);

        readonly IExportMediaResolver media;
        readonly Func<ExportJobServices> services;
        readonly Func<ClipEncoderPreference> settings;
        readonly Action<string, ExportMedia> annotate;
        readonly Action<ExportProgressEvent> onProgress;
        readonly Action<ExportResultEvent> onResult;
        readonly Func<DateTime> now;
        readonly Action<string> log;
        readonly SemaphoreSlim probes = new(MaxProbes, MaxProbes);

        readonly object gate = new();
        readonly Dictionary<string, Entry> jobs = [];
        readonly List<string> order = [];
        bool closed;

        sealed class Entry {
            public string JobId;
            public ExportMedia Media;
            public ExportKind Kind;
            public string DestinationId;
            public CancellationTokenSource Cts = new();
            public Task Run = Task.CompletedTask;
            public readonly object Gate = new();
            public bool CancelRequested;
            public bool Finished;
            public ExportProgressEvent Last;
            public ExportResultEvent Result;
            public Action<ExportResultEvent> AfterSuccess;
        }

        // trackMap: what the recorder wrote of the audio tracks of a media (null when it wrote nothing)
        readonly Func<ExportMedia, IReadOnlyList<AudioTrackInfo>> trackMap;

        // media: id -> file. services: asked for at every start (the library folder and the tools can change while the
        // application runs). settings: the clip settings, the encoder of a re-encode. annotate(finalPath, media): the
        // metadata of a published video (parentFile, source "edit", game); never called for audio
        public ExportCoordinator(IExportMediaResolver media, Func<ExportJobServices> services, Func<ClipEncoderPreference> settings,
            Action<string, ExportMedia> annotate = null, Action<ExportProgressEvent> onProgress = null, Action<ExportResultEvent> onResult = null,
            Func<DateTime> now = null, Action<string> log = null, Func<ExportMedia, IReadOnlyList<AudioTrackInfo>> trackMap = null) {
            this.trackMap = trackMap;
            this.media = media ?? throw new ArgumentNullException(nameof(media));
            this.services = services ?? throw new ArgumentNullException(nameof(services));
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            this.annotate = annotate;
            this.onProgress = onProgress;
            this.onResult = onResult;
            this.now = now ?? (() => DateTime.Now);
            this.log = log ?? (_ => { });
        }

        public int Active {
            get {
                lock (gate) return jobs.Values.Count(e => !e.Finished);
            }
        }

        // the destinations the interface can pick from now (the library at least)
        public IReadOnlyList<DestinationInfo> Destinations() {
            try {
                return services().Destinations.Describe();
            }
            catch (Exception e) {
                log($"Export: could not list the destinations: {e.GetType().Name}: {e.Message}");
                return [new DestinationInfo(ExportDestinations.LibraryId, ExportDestinations.LibraryId, true, false)];
            }
        }

        // Validates, answers (reply runs once, before the job can report anything: the interface learns the job id before its
        // first progress) and starts the job in the background. afterSuccess runs after the metadata of a published file is
        // written and its result was told (the library refresh). Returns the same outcome the reply got
        public ExportStartOutcome Start(ExportStartRequest request, Action<ExportStartOutcome> reply = null, Action<ExportResultEvent> afterSuccess = null) {
            ExportStartOutcome Refuse(string code) {
                var refused = new ExportStartOutcome(false, null, code);
                Notify(reply, refused);
                return refused;
            }

            if (request == null) return Refuse(ExportStartCodes.InvalidRequest);
            var exportRequest = BuildRequest(request, out string invalid);
            if (exportRequest == null) {
                log($"Export: request turned down ({invalid})");
                return Refuse(ExportStartCodes.InvalidRequest);
            }

            // the media by its id: what is not one of the library, or is not a readable file of it, is one answer
            ExportMedia source;
            try {
                source = media.Resolve(request.MediaId);
            }
            catch (Exception e) {
                log($"Export: the media could not be resolved: {e.GetType().Name}: {e.Message}");
                return Refuse(ExportStartCodes.UnknownMedia);
            }
            if (source == null) {
                log("Export: no such media, or its file is not there");
                return Refuse(ExportStartCodes.UnknownMedia);
            }

            ExportJobServices jobServices;
            string destinationId;
            string name;
            try {
                jobServices = services();
                // an id the host lists, or the library: a path (or anything else) is not a destination
                destinationId = string.IsNullOrEmpty(request.DestinationId) ? ExportDestinations.LibraryId : request.DestinationId;
                if (!jobServices.Destinations.Describe().Any(d => string.Equals(d.Id, destinationId, StringComparison.Ordinal))) {
                    log("Export: unknown destination");
                    return Refuse(ExportStartCodes.UnknownDestination);
                }
                name = NameOf(request, jobServices, destinationId, source, exportRequest.Format);
                exportRequest = exportRequest with { DesiredName = name };
            }
            catch (Exception e) {
                log($"Export: could not prepare the job: {e.GetType().Name}: {e.Message}");
                return Refuse(ExportStartCodes.Unexpected);
            }

            return Launch(source, new ExportJobInput(source.Path, exportRequest, destinationId), jobServices, reply, afterSuccess);
        }

        // A project of the editor as one video of the library. The excerpts come from the project the host keeps, and every media
        // must be there: a montage with a hole is not made, the answer says which ones are missing. The events of the job carry
        // the id of the project where those of a cut carry the id of the media
        // musicPath: where the music of the project is, null when it is not known. title: the picture of its title, a PNG of the size
        // of the video; a project with a title is not exported without it
        public ExportStartOutcome StartMontage(MontageProject project, Action<ExportStartOutcome> reply = null, Action<ExportResultEvent> afterSuccess = null, string musicPath = null, byte[] title = null) {
            ExportStartOutcome Refuse(string code, IReadOnlyList<string> missing = null) {
                var refused = new ExportStartOutcome(false, null, code, missing);
                Notify(reply, refused);
                return refused;
            }

            if (project == null || project.Clips.Count is 0 or > MaxSegments) return Refuse(ExportStartCodes.InvalidRequest);
            var look = new MontageLook(project.Height, project.Vertical);
            if (project.Title != null && !IsPng(title, look.FrameWidth, look.FrameHeight)) return Refuse(ExportStartCodes.InvalidRequest);
            var found = new Dictionary<string, ExportMedia>(StringComparer.Ordinal);
            var missing = new List<string>();
            foreach (string id in project.Clips.Select(c => c.MediaId).Distinct(StringComparer.Ordinal)) {
                ExportMedia one = null;
                try {
                    one = media.Resolve(id);
                }
                catch (Exception e) {
                    log($"Export: a media of the montage could not be resolved: {e.GetType().Name}: {e.Message}");
                }
                if (one == null) missing.Add(id);
                else found[id] = one;
            }
            if (missing.Count > 0) return Refuse(ExportStartCodes.MissingMedia, missing);
            bool withMusic = project.Music is { Volume: > 0 };
            if (withMusic && !File.Exists(musicPath)) return Refuse(ExportStartCodes.MissingMusic);

            try {
                var jobServices = services();
                string name = ClipExporter.ClipName(now(), candidate => ClipExporter.NameTaken(jobServices, ExportDestinations.LibraryId, null, candidate, ExportRequestValidator.DefaultVideoFormat));
                var request = new ExportRequest(ExportKind.Video, null, VideoMode.Reencode, DesiredName: name, Encoder: UserEncoder());
                var clips = project.Clips.Select(c => new MontageSource(found[c.MediaId].Path, c.Start, c.End, c.Tracks?.Select(t => new MontageVolume(t.Index, t.Volume)).ToList(), c.Fade, c.Crop)).ToList();
                // the video belongs to a game when all of it is of that game
                var games = found.Values.Select(m => m.Game).Distinct(StringComparer.Ordinal).ToList();
                var origin = new ExportMedia(project.Id, null, null, games.Count == 1 ? games[0] : null, false, project.Name);
                return Launch(origin, new ExportJobInput(null, request, ExportDestinations.LibraryId, Montage: new MontageInput(clips, project.Height, withMusic ? musicPath : null, project.Music?.Volume ?? 1, project.Vertical, project.Title == null ? null : title, project.Title?.Seconds ?? 0)), jobServices, reply, afterSuccess);
            }
            catch (Exception e) {
                log($"Export: could not prepare the montage: {e.GetType().Name}: {e.Message}");
                return Refuse(ExportStartCodes.Unexpected);
            }
        }

        // by its first bytes: the signature, and the header with the size
        static bool IsPng(byte[] data, int width, int height) =>
            data is { Length: > 33 } && data.AsSpan(0, 8).SequenceEqual<byte>([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) && data.AsSpan(12, 4).SequenceEqual("IHDR"u8)
            && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)) == width && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)) == height;

        ExportStartOutcome Launch(ExportMedia source, ExportJobInput input, ExportJobServices jobServices, Action<ExportStartOutcome> reply, Action<ExportResultEvent> afterSuccess) {
            ExportStartOutcome answer;
            lock (gate) {
                string refused = closed ? ExportStartCodes.ShuttingDown : jobs.Values.Count(e => !e.Finished) >= MaxActive ? ExportStartCodes.TooManyExports : null;
                string id = refused == null ? RandomIdSource.Instance.Next() : null;
                answer = new ExportStartOutcome(refused == null, id, refused);
                Entry entry = null;
                if (refused == null) {
                    entry = new Entry { JobId = id, Media = source, Kind = input.Request.Kind, DestinationId = input.DestinationId, AfterSuccess = afterSuccess };
                    jobs[id] = entry;
                    order.Add(id);
                }
                // told before the job exists as a task: nothing can report ahead of the answer
                Notify(reply, answer);
                if (entry != null) entry.Run = Task.Run(() => RunAsync(entry, source, input with { JobId = id }, jobServices));
            }
            return answer;
        }

        // the encoder is the user's own setting, never a field of the message; one the validator would turn down is dropped (the
        // export uses the defaults of the codec of the source) rather than failing a copy
        EncoderSettings UserEncoder() {
            try {
                var clip = settings();
                var candidate = clip == null ? null : new EncoderSettings(clip.Codec, clip.Hardware, (int)Math.Min(clip.Quality, int.MaxValue), clip.Fps.HasValue ? (int)Math.Min(clip.Fps.Value, int.MaxValue) : null);
                return ExportRequestValidator.EncoderValid(candidate) ? candidate : null;
            }
            catch (Exception e) {
                log($"Export: the clip settings could not be read: {e.Message}");
                return null;
            }
        }

        // 1 -> the interface's words for the plan; null (and a reason for the log) when it is not one the host will look at
        ExportRequest BuildRequest(ExportStartRequest request, out string invalid) {
            invalid = null;
            if (!Enum.IsDefined(request.Kind)) invalid = "kind";
            else if (!Enum.IsDefined(request.Mode)) invalid = "mode";
            else if (request.Segments == null || request.Segments.Count == 0) invalid = EditReasons.NoSegments;
            else if (request.Segments.Count > MaxSegments) invalid = EditReasons.TooManySegments;
            else if (request.Segments.Any(s => s == null)) invalid = EditReasons.NotFinite;
            else if (request.AudioTracks != null && request.AudioTracks.Count > MaxTracks) invalid = "too_many_tracks";
            else if (request.Format != null && request.Format.Length > 8) invalid = "format";
            if (invalid != null) return null;

            var encoder = request.Kind == ExportKind.Video ? UserEncoder() : null;
            return new ExportRequest(request.Kind, new EditPlan(null, request.Segments.ToList()), request.Mode,
                request.AudioTracks?.ToList(), request.Format, null, encoder);
        }

        // a video is named the way CreateClips names it (the "-clp" at the end is what makes the library list it), an audio file
        // by the name asked for (one component, sanitized by the validator) or by the time
        string NameOf(ExportStartRequest request, ExportJobServices jobServices, string destinationId, ExportMedia source, string format) {
            string extension = (format ?? (request.Kind == ExportKind.Video ? ExportRequestValidator.DefaultVideoFormat : ExportRequestValidator.DefaultAudioFormat)).Trim().ToLowerInvariant();
            if (request.Kind == ExportKind.Video)
                return ClipExporter.ClipName(now(), candidate => ClipExporter.NameTaken(jobServices, destinationId, source.Path, candidate, extension));
            string stem = string.IsNullOrWhiteSpace(request.Name) ? now().ToString("yyyy_MM_dd_HH_mm_ss") + "-audio" : ExportNames.Sanitize(request.Name);
            return stem;
        }

        async Task RunAsync(Entry entry, ExportMedia source, ExportJobInput input, ExportJobServices jobServices) {
            var request = input.Request;
            string destinationId = input.DestinationId;
            ExportJobResult result = null;
            try {
                var job = new ExportJob(input, jobServices, p => Progress(entry, p));
                result = await job.RunAsync(entry.Cts.Token).ConfigureAwait(false);
            }
            catch (Exception e) {
                log($"Export {entry.JobId}: the job threw {e.GetType().Name}: {e.Message}");
            }

            ExportResultEvent ended;
            if (result == null) {
                ended = new ExportResultEvent(entry.JobId, source.Id, false, "failed", ExportFailureCodes.Of(ExportFailure.Unexpected), null, null, destinationId, entry.Kind);
            }
            else {
                if (!result.Ok) log($"Export {entry.JobId}: {result.State} {result.Code} {result.Detail}");
                if (result.WorkspaceLeftover) log($"Export {entry.JobId}: working folder left behind: {string.Join("; ", result.CleanupErrors ?? [])}");
                if (result.Ok && request.Kind == ExportKind.Video) {
                    try {
                        annotate?.Invoke(result.FinalPath, source);
                    }
                    catch (Exception e) {
                        log($"Export {entry.JobId}: could not note the origin of the clip: {e.Message}");
                    }
                }
                bool cancelled = result.State == ExportState.Cancelled;
                string reason = result.Failure == ExportFailure.InvalidRequest && result.Detail != null && Word.IsMatch(result.Detail) ? result.Detail : null;
                ended = new ExportResultEvent(entry.JobId, source.Id, result.Ok, result.State.ToString().ToLowerInvariant(),
                    result.Ok ? null : cancelled ? ExportStartCodes.Cancelled : result.Code, reason,
                    result.Ok ? System.IO.Path.GetFileName(result.FinalPath) : null, destinationId, entry.Kind);
            }

            Action<ExportResultEvent> after;
            lock (entry.Gate) {
                entry.Result = ended;
                after = entry.AfterSuccess;
                // the token has no more users: the cancel that arrives from here on finds a finished job
                entry.Cts.Dispose();
                Safe(() => onResult?.Invoke(ended), "result listener");
                // from here on the job is over for everyone who asks (Cancel, Progress, Snapshot): the result was told first
                entry.Finished = true;
            }
            Trim();
            if (ended.Ok) Safe(() => after?.Invoke(ended), "after the export");
        }

        void Progress(Entry entry, ExportJobProgress p) {
            // the end of the job is the result's to tell
            if (p.State is ExportState.Done or ExportState.Failed or ExportState.Cancelled) return;
            lock (entry.Gate) {
                if (entry.Finished) return;
                string stage = entry.CancelRequested ? "cancelling" : Word.IsMatch(p.Stage ?? "") ? p.Stage : p.State.ToString().ToLowerInvariant();
                var last = entry.Last;
                string state = p.State.ToString().ToLowerInvariant();
                double fraction = Math.Max(last?.Fraction ?? 0, Math.Min(0.999, Math.Max(0, p.Fraction)));
                bool changed = last == null || last.State != state || last.Stage != stage;
                if (!changed && fraction - last.Fraction < ProgressStep) return;
                entry.Last = new ExportProgressEvent(entry.JobId, entry.Media.Id, state, stage, fraction);
                Safe(() => onProgress?.Invoke(entry.Last), "progress listener");
            }
        }

        // The cancel of a job. Ok: the job was told (it ends as cancelled unless it was already past the point where the file is
        // published). Unknown id and a job that ended are told apart; nothing else of the job is learned from the answer
        public ExportStartOutcome Cancel(string jobId) {
            Entry entry;
            lock (gate) {
                if (!ValidJobId(jobId) || !jobs.TryGetValue(jobId, out entry)) return new ExportStartOutcome(false, null, ExportStartCodes.UnknownJob);
            }
            CancellationTokenSource toCancel = null;
            lock (entry.Gate) {
                if (entry.Finished) return new ExportStartOutcome(false, jobId, ExportStartCodes.NotRunning);
                if (!entry.CancelRequested) {
                    entry.CancelRequested = true;
                    toCancel = entry.Cts;
                    var last = entry.Last;
                    entry.Last = new ExportProgressEvent(jobId, entry.Media.Id, last?.State ?? "queued", "cancelling", last?.Fraction ?? 0);
                    Safe(() => onProgress?.Invoke(entry.Last), "progress listener");
                }
            }
            // outside the lock: the job continues inline from Cancel (the lock is reentrant), and its result would be told
            // before the "cancelling" it answers. The token may be disposed by a job that ended in between: nothing to cancel then
            try {
                toCancel?.Cancel();
            }
            catch (ObjectDisposedException) {
                // the job ended first
            }
            catch (Exception e) {
                log($"Export {jobId}: cancel: {e.Message}");
            }
            return new ExportStartOutcome(true, jobId, null);
        }

        public ExportSnapshot Snapshot(string jobId) {
            Entry entry;
            lock (gate) {
                if (!ValidJobId(jobId) || !jobs.TryGetValue(jobId, out entry)) return null;
            }
            lock (entry.Gate) return new ExportSnapshot(entry.JobId, entry.Finished, entry.Last, entry.Result);
        }

        // the audio streams of a media, for the choice of tracks: by id, probed by the host (ffprobe, bounded and cancellable),
        // at most MaxProbes at a time. What a stream's title says is the file's own text: it is cut and cleaned of control
        // characters, nothing else of the probe is passed on
        public async Task<MediaStreamsResult> StreamsAsync(string mediaId, CancellationToken cancel = default) {
            ExportMedia source;
            try {
                source = media.Resolve(mediaId);
            }
            catch (Exception e) {
                log($"MediaStreams: the media could not be resolved: {e.Message}");
                source = null;
            }
            if (source == null) return new MediaStreamsResult(false, ExportStartCodes.UnknownMedia, null, 0, false, []);

            await probes.WaitAsync(cancel).ConfigureAwait(false);
            try {
                // only the list of the streams: measuring the picture reads the whole recording, and the page does not wait that long
                var with = services();
                var probe = await (with.SourceProbe ?? with.Probe).ProbeAsync(source.Path, cancel).ConfigureAwait(false);
                if (probe == null || !probe.Ok) {
                    log($"MediaStreams: unreadable: {probe?.Error}");
                    return new MediaStreamsResult(false, ExportStartCodes.UnreadableSource, source.Id, 0, false, []);
                }
                var found = probe.AudioStreams ?? [];
                var map = AudioTrackPlanner.MatchMap(ReadTrackMap(source), found.Count);
                var streams = found.Select(a => {
                    var track = map != null && a.Index >= 0 && a.Index < map.Count ? map[a.Index] : null;
                    return new StreamInfoDto(a.Index, Word.IsMatch(a.Codec ?? "") ? a.Codec : null, a.Channels, CleanTitle(a.Title), a.DurationSec, track?.kind, CleanTitle(track?.label));
                }).ToList();
                return new MediaStreamsResult(true, null, source.Id, probe.FormatDuration, probe.HasVideo, streams);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
                return new MediaStreamsResult(false, ExportStartCodes.Cancelled, source.Id, 0, false, []);
            }
            catch (Exception e) {
                log($"MediaStreams: {e.GetType().Name}: {e.Message}");
                return new MediaStreamsResult(false, ExportStartCodes.Unexpected, source.Id, 0, false, []);
            }
            finally {
                probes.Release();
            }
        }

        // the names are a help: a metadata that cannot be read leaves the tracks without them, never without the list
        IReadOnlyList<AudioTrackInfo> ReadTrackMap(ExportMedia source) {
            try {
                return trackMap?.Invoke(source);
            }
            catch (Exception e) {
                log($"MediaStreams: the names of the tracks could not be read: {e.GetType().Name}: {e.Message}");
                return null;
            }
        }

        public const int MaxTitleLength = 120;

        static string CleanTitle(string title) {
            if (string.IsNullOrWhiteSpace(title)) return null;
            var sb = new StringBuilder();
            foreach (char c in title) {
                if (sb.Length >= MaxTitleLength) break;
                sb.Append(char.IsControl(c) ? ' ' : c);
            }
            string clean = sb.ToString().Trim();
            return clean.Length == 0 ? null : clean;
        }

        // the application is closing (or a test is done): nothing new starts, every active job is told to cancel
        public void CancelAll() {
            List<Entry> active;
            lock (gate) {
                closed = true;
                active = jobs.Values.ToList();
            }
            foreach (var entry in active) Cancel(entry.JobId);
        }

        // waits for the jobs that are active, up to the limit; true when none is left
        public async Task<bool> WhenIdleAsync(TimeSpan limit) {
            List<Task> running;
            lock (gate) running = jobs.Values.Where(e => !e.Run.IsCompleted).Select(e => e.Run).ToList();
            try {
                await Task.WhenAll(running).WaitAsync(limit).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException) {
                return false;
            }
        }

        // the finished jobs are kept for a late question, up to MaxKept; the active ones are never dropped
        void Trim() {
            lock (gate) {
                while (order.Count > MaxKept) {
                    string oldest = order.FirstOrDefault(id => jobs.TryGetValue(id, out var e) && e.Finished);
                    if (oldest == null) break;
                    order.Remove(oldest);
                    jobs.Remove(oldest);
                }
            }
        }

        static bool ValidJobId(string id) => !string.IsNullOrEmpty(id) && id.Length <= 64 && id.All(c => char.IsAsciiHexDigit(c));

        static void Notify(Action<ExportStartOutcome> reply, ExportStartOutcome outcome) {
            try {
                reply?.Invoke(outcome);
            }
            catch (Exception) {
                // a listener that throws does not stop an export
            }
        }

        void Safe(Action action, string what) {
            try {
                action();
            }
            catch (Exception e) {
                log($"Export: the {what} threw {e.GetType().Name}: {e.Message}");
            }
        }
    }
}
