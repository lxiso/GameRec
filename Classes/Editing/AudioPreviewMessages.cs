using RePlays.Library;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Editing {
    public sealed class AudioPreviewPrepareMessage {
        public string requestId { get; set; }
        public string mediaId { get; set; }
        // among the audio streams of the media (MediaStreams lists them). Absent is not a track
        public int? trackIndex { get; set; }
        // seconds from the start of the media; absent is 0. The preview is a short window from here
        public double? startSec { get; set; }
    }

    public sealed class AudioPreviewCancelMessage {
        public string requestId { get; set; }
    }

    // The messages of the previews, between the interface and the service, without the switch of the host or its socket:
    //
    //   interface -> host   AudioPreviewPrepare {requestId, mediaId, trackIndex, startSec?}
    //                         -> AudioPreview {requestId, correlationId, mediaId, trackIndex, ok, code?, previewId?, url?, startSec?,
    //                            durationSec?, reused?}, when the file is ready or it failed (never before)
    //                       AudioPreviewCancel {requestId}  -> AudioPreviewCancelAck {requestId, ok}; the preview then ends
    //                         with code "cancelled"
    //
    // The request id is required (it is how a request is cancelled) and one id is active once. Nothing the interface sends names a
    // file, a folder, a format or a length; nothing the host sends has the text of a tool or of an exception. The url is the
    // base of the media of the host (it holds the token of the server) and the name of the preview in the cache, nothing else.
    // Preparing does not block the socket: the answer comes later, from the background, and a cancel can arrive meanwhile
    public sealed class AudioPreviewMessages {
        public const int MaxDataLength = 4 * 1024;
        public const int MaxActive = 16;
        public static readonly IReadOnlyList<string> Names = ["AudioPreviewPrepare", "AudioPreviewCancel"];

        static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

        readonly AudioPreviewService service;
        readonly Action<string, string> send;
        readonly Func<string> baseUrl;
        readonly Action<string> log;
        readonly object gate = new();
        readonly Dictionary<string, (CancellationTokenSource Cts, Task Task)> active = [];

        // baseUrl: where the media of the host is served from (the token included), without a trailing slash
        public AudioPreviewMessages(AudioPreviewService service, Action<string, string> send, Func<string> baseUrl, Action<string> log = null) {
            this.service = service ?? throw new ArgumentNullException(nameof(service));
            this.send = send ?? throw new ArgumentNullException(nameof(send));
            this.baseUrl = baseUrl ?? throw new ArgumentNullException(nameof(baseUrl));
            this.log = log ?? (_ => { });
        }

        public static bool Handles(string message) => Names.Contains(message);

        public void Handle(string message, string data) {
            try {
                switch (message) {
                    case "AudioPreviewPrepare":
                        Prepare(data);
                        break;
                    case "AudioPreviewCancel": {
                            var m = Parse<AudioPreviewCancelMessage>(data);
                            string id = ValidRequestId(m?.requestId) ? m.requestId : null;
                            bool ok = id != null && CancelRequest(id);
                            Send("AudioPreviewCancelAck", new { requestId = id, ok });
                        }
                        break;
                }
            }
            catch (Exception e) {
                log($"{message}: {e.GetType().Name}: {e.Message}");
            }
        }

        static bool ValidRequestId(string id) => !string.IsNullOrEmpty(id) && VideoList.IsValidRequestId(id);

        static string NewCorrelation() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

        void Prepare(string data) {
            var m = Parse<AudioPreviewPrepareMessage>(data);
            string correlation = NewCorrelation();
            string requestId = m != null && ValidRequestId(m.requestId) ? m.requestId : null;
            string mediaId = Clip(m?.mediaId);
            if (requestId == null || m.trackIndex == null || string.IsNullOrEmpty(m.mediaId)) {
                log($"AudioPreview [{correlation}]: message turned down");
                Reply(requestId, correlation, mediaId, m?.trackIndex, new AudioPreviewOutcome(false, AudioPreviewCodes.InvalidRequest));
                return;
            }
            var request = new AudioPreviewRequest(m.mediaId, m.trackIndex.Value, m.startSec ?? 0);

            var cts = new CancellationTokenSource();
            var started = new TaskCompletionSource();
            Task task;
            lock (gate) {
                if (active.ContainsKey(requestId)) {
                    cts.Dispose();
                    Reply(requestId, correlation, mediaId, request.TrackIndex, new AudioPreviewOutcome(false, AudioPreviewCodes.DuplicateRequest));
                    return;
                }
                if (active.Count >= MaxActive) {
                    cts.Dispose();
                    Reply(requestId, correlation, mediaId, request.TrackIndex, new AudioPreviewOutcome(false, AudioPreviewCodes.TooManyPreviews));
                    return;
                }
                task = Task.Run(async () => {
                    await started.Task.ConfigureAwait(false);
                    AudioPreviewOutcome outcome;
                    try {
                        outcome = await service.PrepareAsync(request, correlation, cts.Token).ConfigureAwait(false);
                    }
                    catch (Exception e) {
                        log($"AudioPreview [{correlation}]: {e.GetType().Name}: {e.Message}");
                        outcome = new AudioPreviewOutcome(false, AudioPreviewCodes.Unexpected);
                    }
                    lock (gate) {
                        active.Remove(requestId);
                    }
                    cts.Dispose();
                    Reply(requestId, correlation, mediaId, request.TrackIndex, outcome);
                });
                active[requestId] = (cts, task);
            }
            started.SetResult();
        }

        bool CancelRequest(string requestId) {
            CancellationTokenSource cts;
            lock (gate) {
                if (!active.TryGetValue(requestId, out var entry)) return false;
                cts = entry.Cts;
            }
            // outside the lock: the continuations of the token run inline
            try {
                cts.Cancel();
            }
            catch (ObjectDisposedException) {
                return false;
            }
            return true;
        }

        // the application is closing: every request in hand is cancelled
        public void CancelAll() {
            List<string> ids;
            lock (gate) ids = active.Keys.ToList();
            foreach (string id in ids) CancelRequest(id);
        }

        public async Task<bool> WhenIdleAsync(TimeSpan limit) {
            List<Task> running;
            lock (gate) running = active.Values.Select(v => v.Task).ToList();
            try {
                await Task.WhenAll(running).WaitAsync(limit).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException) {
                return false;
            }
        }

        void Reply(string requestId, string correlation, string mediaId, int? trackIndex, AudioPreviewOutcome outcome) {
            string url = null;
            if (outcome.Ok && AudioPreviewNames.IsId(outcome.PreviewId)) {
                try {
                    url = baseUrl().TrimEnd('/') + "/" + AudioPreviewNames.Prefix + "/" + outcome.PreviewId + AudioPreviewNames.Extension;
                }
                catch (Exception e) {
                    log($"AudioPreview [{correlation}]: no address: {e.GetType().Name}");
                }
            }
            bool ok = outcome.Ok && url != null;
            Send("AudioPreview", new {
                requestId,
                correlationId = correlation,
                mediaId,
                trackIndex,
                ok,
                code = ok ? null : outcome.Ok ? AudioPreviewCodes.Unexpected : outcome.Code,
                previewId = ok ? outcome.PreviewId : null,
                url,
                startSec = ok ? outcome.StartSec : (double?)null,
                durationSec = ok ? outcome.DurationSec : (double?)null,
                reused = ok ? outcome.Reused : (bool?)null,
            });
        }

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

        static T Parse<T>(string data) where T : class {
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
