using RePlays.Library;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Editing {
    // What the interface sends for an export. Times are seconds; the media and the destination are ids. There is no field for
    // a path: whatever else the message carries is not read (a test sends paths in every field a client could invent)
    public sealed class ExportSegmentMessage {
        public double start { get; set; }
        public double end { get; set; }
    }

    public sealed class ExportRequestMessage {
        // "video" | "audio"
        public string kind { get; set; }
        public List<ExportSegmentMessage> segments { get; set; }
        // "auto" (default) | "copy" | "reencode". Only for a video
        public string mode { get; set; }
        // the audio streams to keep, by index among the audio streams. Video: absent keeps all; audio: exactly one
        public List<int> audioTracks { get; set; }
        // "mp4" | "mkv" for a video, "m4a" | "flac" | "wav" for audio
        public string format { get; set; }
        // audio only: a video is named by the host
        public string name { get; set; }
    }

    public sealed class ExportStartMessage {
        public string requestId { get; set; }
        public string mediaId { get; set; }
        // an id of ExportDestinations; absent is the library
        public string destinationId { get; set; }
        public ExportRequestMessage request { get; set; }
    }

    public sealed class ExportJobMessage {
        public string jobId { get; set; }
    }

    public sealed class MediaStreamsMessage {
        public string requestId { get; set; }
        public string mediaId { get; set; }
    }

    // The messages of the exports, between the interface and the coordinator, without the switch of the host or its socket:
    // send(name, json) is whatever delivers a message to the interface. The host's Messages.cs only hands over the name and
    // the data.
    //
    //   interface -> host   ExportDestinations {}                         -> ExportDestinations {destinations}
    //                       ExportStart {requestId?, mediaId, destinationId?, request}  -> ExportStarted {requestId?, ok, jobId?, code?}
    //                       ExportCancel {jobId}                         -> ExportCancelAck {jobId, ok, code?}
    //                       ExportProgress {jobId} | ExportResult {jobId} -> the last ExportProgress, or the ExportResult
    //                       MediaStreams {requestId?, mediaId}            -> MediaStreams {requestId?, mediaId, ok, code?, durationSec, hasVideo, streams, mediaBase?}
    //   host -> interface   ExportProgress {jobId, mediaId, state, stage, fraction}
    //                       ExportResult {jobId, mediaId, ok, state, code?, reason?, path?, destinationId, kind}
    //
    // Nothing the interface sends names a file; nothing the host sends has the text of a tool or of an exception.
    public sealed class ExportMessages {
        public const int MaxDataLength = 64 * 1024;
        public static readonly IReadOnlyList<string> Names = ["ExportDestinations", "ExportStart", "ExportCancel", "ExportProgress", "ExportResult", "MediaStreams"];

        static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

        readonly ExportCoordinator coordinator;
        readonly Action<string, string> send;
        readonly Action<string> log;
        readonly Func<string> mediaBase;

        // mediaBase: where the media of the host is served from (the token included). The page needs it to accept the address of an
        // audio preview: a video it opened as a file has no such address of its own
        public ExportMessages(ExportCoordinator coordinator, Action<string, string> send, Action<string> log = null, Func<string> mediaBase = null) {
            this.coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            this.send = send ?? throw new ArgumentNullException(nameof(send));
            this.log = log ?? (_ => { });
            this.mediaBase = mediaBase ?? (() => null);
        }

        public static bool Handles(string message) => Names.Contains(message);

        public async Task HandleAsync(string message, string data, Action<ExportResultEvent> afterSuccess = null, CancellationToken cancel = default) {
            try {
                switch (message) {
                    case "ExportDestinations":
                        Send("ExportDestinations", new { destinations = coordinator.Destinations().Select(d => new { destinationId = d.Id, label = d.Label, isDefault = d.IsDefault, writable = d.Writable }) });
                        break;
                    case "ExportStart":
                        Start(data, afterSuccess);
                        break;
                    case "ExportCancel": {
                            var m = Parse<ExportJobMessage>(data);
                            var outcome = coordinator.Cancel(m?.jobId);
                            Send("ExportCancelAck", new { jobId = Clip(m?.jobId), ok = outcome.Ok, code = outcome.Code });
                        }
                        break;
                    case "ExportProgress":
                    case "ExportResult":
                        Resync(Parse<ExportJobMessage>(data)?.jobId);
                        break;
                    case "MediaStreams":
                        await StreamsAsync(data, cancel).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException) {
                // the host is closing
            }
            catch (Exception e) {
                log($"{message}: {e.GetType().Name}: {e.Message}");
            }
        }

        void Start(string data, Action<ExportResultEvent> afterSuccess) {
            var m = Parse<ExportStartMessage>(data);
            string requestId = m != null && VideoList.IsValidRequestId(m.requestId) ? m.requestId : null;
            if (m?.request == null || !TryConvert(m, out var request)) {
                Send("ExportStarted", new { requestId, ok = false, code = ExportStartCodes.InvalidRequest });
                return;
            }
            coordinator.Start(request, outcome => Send("ExportStarted", new { requestId, ok = outcome.Ok, jobId = outcome.JobId, code = outcome.Code }), afterSuccess);
        }

        // the message as the values the coordinator takes. False: the message is not one (an unknown kind or mode)
        static bool TryConvert(ExportStartMessage m, out ExportStartRequest request) {
            request = null;
            var r = m.request;
            ExportKind kind;
            switch (r.kind?.ToLowerInvariant()) {
                case "video": kind = ExportKind.Video; break;
                case "audio": kind = ExportKind.AudioTracks; break;
                default: return false;
            }
            VideoMode mode;
            switch (r.mode?.ToLowerInvariant()) {
                case null:
                case "auto": mode = VideoMode.Auto; break;
                case "copy": mode = VideoMode.Copy; break;
                case "reencode": mode = VideoMode.Reencode; break;
                default: return false;
            }
            // more than the coordinator takes is refused before it is copied
            if (r.segments == null || r.segments.Count > ExportCoordinator.MaxSegments || r.audioTracks?.Count > ExportCoordinator.MaxTracks) return false;
            var segments = r.segments.Select(s => s == null ? null : new EditSegment(s.start, s.end)).ToList();
            request = new ExportStartRequest(m.mediaId, m.destinationId, kind, segments, mode, r.audioTracks, r.format, r.name);
            return true;
        }

        // the state of a job, for an interface that missed the events (it reconnected, or opened late)
        void Resync(string jobId) {
            var snapshot = coordinator.Snapshot(jobId);
            if (snapshot == null) {
                SendResult(new ExportResultEvent(Clip(jobId), null, false, "unknown", ExportStartCodes.UnknownJob, null, null, null, ExportKind.Video));
            }
            else if (snapshot.Finished && snapshot.Result != null) SendResult(snapshot.Result);
            else SendProgress(snapshot.Progress ?? new ExportProgressEvent(snapshot.JobId, null, "queued", "queued", 0));
        }

        async Task StreamsAsync(string data, CancellationToken cancel) {
            var m = Parse<MediaStreamsMessage>(data);
            string requestId = m != null && VideoList.IsValidRequestId(m.requestId) ? m.requestId : null;
            var result = await coordinator.StreamsAsync(m?.mediaId, cancel).ConfigureAwait(false);
            var streams = result.Streams.Select(s => new { index = s.Index, codec = s.Codec, channels = s.Channels, title = s.Title, durationSec = s.DurationSec, kind = s.Kind, label = s.Label });
            Send("MediaStreams", new { requestId, mediaId = result.MediaId ?? Clip(m?.mediaId), ok = result.Ok, code = result.Code, durationSec = result.DurationSec, hasVideo = result.HasVideo, streams, mediaBase = result.Ok ? mediaBase() : null });
        }

        public void SendProgress(ExportProgressEvent e) =>
            Send("ExportProgress", new { jobId = e.JobId, mediaId = e.MediaId, state = e.State, stage = e.Stage, fraction = e.Fraction });

        public void SendResult(ExportResultEvent e) =>
            Send("ExportResult", new { jobId = e.JobId, mediaId = e.MediaId, ok = e.Ok, state = e.State, code = e.Code, reason = e.Reason, path = e.Path, destinationId = e.DestinationId, kind = e.Kind == ExportKind.Video ? "video" : "audio" });

        void Send(string name, object payload) {
            try {
                send(name, JsonSerializer.Serialize(payload, LibraryJson.Options));
            }
            catch (Exception e) {
                log($"{name}: could not be sent: {e.GetType().Name}: {e.Message}");
            }
        }

        // what an answer repeats of the interface's own text is bounded
        static string Clip(string text) => text == null ? null : text.Length <= 64 ? text : text[..64];

        T Parse<T>(string data) where T : class {
            if (string.IsNullOrWhiteSpace(data) || data.Length > MaxDataLength) return null;
            try {
                return JsonSerializer.Deserialize<T>(data, Read);
            }
            catch (JsonException) {
                return null;
            }
        }
    }
}
