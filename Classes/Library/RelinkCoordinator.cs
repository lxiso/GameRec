using System;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace RePlays.Library {
    // "Locate..." for an item of the library that is missing: LibraryRelinkPick {requestId, mediaId} (the host opens its dialog)
    // or LibraryRelink {requestId, mediaId, path} (a typed path) are answered with one LibraryRelinkResult {requestId, mediaId,
    // ok, code, message, otherMediaId}. The interface is not trusted: the message is bounded and read field by field, and the
    // path is checked again by ImportService like any path of an import. It never throws at the caller, one at a time
    public sealed class RelinkCoordinator {
        public const int MaxPathChars = ImportCoordinator.MaxPathLength;
        // a path of the longest size, every character escaped, and the rest of the message
        public const int MaxMessageChars = MaxPathChars * 2 + 1024;
        static readonly Regex IdPattern = new("\\A[A-Za-z0-9_-]{1,64}\\z", RegexOptions.CultureInvariant);

        readonly Func<string, string, RelinkResult> relink;
        readonly Action<string, string> send;
        // the dialog that chooses one file, given the folder it starts in (null: there is none, as on Linux until spike S5)
        readonly Func<string, string> pickFile;
        readonly Func<string, string> startFolder;
        // the library changed: the list is read again and the interface is told
        readonly Action changed;
        readonly Action<string> log;
        readonly Func<Action, Task> run;
        // the remux of a missing video: what looks like it (read only), and the user's yes to it
        readonly Func<string, RemuxSuggestion> suggestRemux;
        readonly Func<string, string, string, RemuxResult> acceptRemux;
        // an item went out of the library by a merge: what the host made for it (its picture) goes too
        readonly Action<string> itemRemoved;
        readonly object gate = new();
        bool busy;

        public RelinkCoordinator(Func<string, string, RelinkResult> relink, Action<string, string> send, Func<string, string> pickFile = null,
            Func<string, string> startFolder = null, Action changed = null, Action<string> log = null, Func<Action, Task> run = null,
            Func<string, RemuxSuggestion> suggestRemux = null, Func<string, string, string, RemuxResult> acceptRemux = null, Action<string> itemRemoved = null) {
            this.suggestRemux = suggestRemux;
            this.acceptRemux = acceptRemux;
            this.itemRemoved = itemRemoved ?? (_ => { });
            this.relink = relink ?? throw new ArgumentNullException(nameof(relink));
            this.send = send ?? throw new ArgumentNullException(nameof(send));
            this.pickFile = pickFile;
            this.startFolder = startFolder;
            this.changed = changed ?? (() => { });
            this.log = log ?? (_ => { });
            this.run = run ?? (work => Task.Run(work));
        }

        public bool PickerAvailable => pickFile != null;
        public bool RemuxAvailable => suggestRemux != null && acceptRemux != null;
        public bool IsBusy { get { lock (gate) return busy; } }

        // ---------------------------------------------------------------- messages from the interface

        // the dialog is shown on the thread of the caller (a dialog needs the interface thread); the relink is not
        public Task Pick(string json) {
            if (!Read<PickMessage>(json, out var message, out string requestId)) return Task.CompletedTask;
            if (!Valid(message?.MediaId, requestId)) return Task.CompletedTask;
            if (pickFile == null) {
                Answer(requestId, message.MediaId, "PickerUnavailable");
                return Task.CompletedTask;
            }
            if (!Take()) {
                Answer(requestId, message.MediaId, ImportFailure.Busy);
                return Task.CompletedTask;
            }
            string chosen;
            try {
                string folder = null;
                try { folder = startFolder?.Invoke(message.MediaId); }
                catch (Exception e) { log($"LibraryRelinkPick: no folder to start in: {e.Message}"); }
                chosen = pickFile(folder);
            }
            catch (Exception e) {
                log($"LibraryRelinkPick: the dialog failed: {e.Message}");
                Release();
                Answer(requestId, message.MediaId, "PickFailed");
                return Task.CompletedTask;
            }
            if (string.IsNullOrWhiteSpace(chosen)) {
                Release();
                Answer(requestId, message.MediaId, "PickCancelled");
                return Task.CompletedTask;
            }
            return Start(requestId, message.MediaId, chosen);
        }

        public Task Relink(string json) {
            if (!Read<RelinkMessage>(json, out var message, out string requestId)) return Task.CompletedTask;
            if (!Valid(message?.MediaId, requestId)) return Task.CompletedTask;
            string path = ImportCoordinator.CleanTyped(message.Path);
            if (path == null) {
                Answer(requestId, message.MediaId, "Empty");
                return Task.CompletedTask;
            }
            if (path.Length > MaxPathChars) {
                Answer(requestId, message.MediaId, "PathTooLong");
                return Task.CompletedTask;
            }
            if (!Take()) {
                Answer(requestId, message.MediaId, ImportFailure.Busy);
                return Task.CompletedTask;
            }
            return Start(requestId, message.MediaId, path);
        }

        // LibraryRemuxSuggest {requestId, mediaId}: is there a file that looks like the remux of this missing video? Reads only.
        // Answered with LibraryRemuxSuggestion {requestId, mediaId, ok, code, message, candidate}
        public Task SuggestRemux(string json) {
            if (!Read<RelinkMessage>(json, out var message, out string requestId)) return Task.CompletedTask;
            if (!Valid(message?.MediaId, requestId)) return Task.CompletedTask;
            if (!RemuxAvailable) {
                Send("LibraryRemuxSuggestion", new { requestId, mediaId = message.MediaId, ok = false, code = "RemuxUnavailable" });
                return Task.CompletedTask;
            }
            if (!Take()) {
                Send("LibraryRemuxSuggestion", new { requestId, mediaId = message.MediaId, ok = false, code = ImportFailure.Busy });
                return Task.CompletedTask;
            }
            return Run(() => {
                RemuxSuggestion suggestion;
                try {
                    suggestion = suggestRemux(message.MediaId);
                }
                catch (Exception e) {
                    log($"LibraryRemuxSuggest: {e}");
                    suggestion = new RemuxSuggestion { Code = "Unexpected", MediaId = message.MediaId };
                }
                Release();
                var c = suggestion.Candidate;
                object candidate = c == null ? null : new { path = c.Path, fileName = c.FileName, size = c.SizeBytes, durationSec = c.DurationSec, originalDurationSec = c.OriginalDurationSec, deltaSec = c.DeltaSec, stamp = c.Stamp, newMediaId = c.NewMediaId };
                Send("LibraryRemuxSuggestion", new { requestId, mediaId = message.MediaId, ok = suggestion.Ok, code = suggestion.Code, message = Bound(suggestion.Message), candidate });
            }, requestId, message.MediaId, "LibraryRemuxSuggestion");
        }

        // LibraryRemuxAccept {requestId, mediaId, path, stamp}: the user said yes. Answered with LibraryRemuxResult
        // {requestId, mediaId, ok, code, message, removedMediaId}. The suggestion is only a request here: the host checks it all again
        public Task AcceptRemux(string json) {
            if (!Read<AcceptMessage>(json, out var message, out string requestId)) return Task.CompletedTask;
            if (!Valid(message?.MediaId, requestId)) return Task.CompletedTask;
            string path = ImportCoordinator.CleanTyped(message.Path);
            if (!RemuxAvailable || path == null || path.Length > MaxPathChars || string.IsNullOrEmpty(message.Stamp) || message.Stamp.Length > 64) {
                Send("LibraryRemuxResult", new { requestId, mediaId = message.MediaId, ok = false, code = !RemuxAvailable ? "RemuxUnavailable" : "BadRequest" });
                return Task.CompletedTask;
            }
            if (!Take()) {
                Send("LibraryRemuxResult", new { requestId, mediaId = message.MediaId, ok = false, code = ImportFailure.Busy });
                return Task.CompletedTask;
            }
            return Run(() => {
                RemuxResult result;
                try {
                    result = acceptRemux(message.MediaId, path, message.Stamp);
                }
                catch (Exception e) {
                    log($"LibraryRemuxAccept: {e}");
                    result = new RemuxResult { Code = "Unexpected", MediaId = message.MediaId };
                }
                if (result.Ok) {
                    try {
                        if (result.RemovedMediaId != null) itemRemoved(result.RemovedMediaId);
                    }
                    catch (Exception e) {
                        log($"LibraryRemuxAccept: what was made for the item taken out could not be removed: {e.Message}");
                    }
                    try {
                        changed();
                    }
                    catch (Exception e) {
                        log($"LibraryRemuxAccept: the list could not be refreshed: {e.Message}");
                    }
                }
                else log($"LibraryRemuxAccept: {message.MediaId} was not linked: {result.Code} {result.Message}");
                Release();
                Send("LibraryRemuxResult", new { requestId, mediaId = message.MediaId, ok = result.Ok, code = result.Code, message = Bound(result.Message), removedMediaId = result.RemovedMediaId });
            }, requestId, message.MediaId, "LibraryRemuxResult");
        }

        Task Run(Action work, string requestId, string mediaId, string answer) {
            try {
                return run(work);
            }
            catch (Exception e) {
                log($"{answer}: could not start: {e.Message}");
                Release();
                Send(answer, new { requestId, mediaId, ok = false, code = "Unexpected" });
                return Task.CompletedTask;
            }
        }

        // ---------------------------------------------------------------- internals

        Task Start(string requestId, string mediaId, string path) {
            try {
                return run(() => Work(requestId, mediaId, path));
            }
            catch (Exception e) {
                log($"LibraryRelink: could not start: {e.Message}");
                Release();
                Answer(requestId, mediaId, "Unexpected");
                return Task.CompletedTask;
            }
        }

        void Work(string requestId, string mediaId, string path) {
            RelinkResult result;
            try {
                result = relink(mediaId, path);
            }
            catch (Exception e) {
                log($"LibraryRelink: {e}");
                result = new RelinkResult { Code = "Unexpected", MediaId = mediaId };
            }
            if (result.Ok) {
                try {
                    changed();
                }
                catch (Exception e) {
                    log($"LibraryRelink: the list could not be refreshed: {e.Message}");
                }
            }
            else log($"LibraryRelink: {mediaId} was not linked: {result.Code} {result.Message}");
            // free before the interface hears of the end: what it asks next is not turned down as busy
            Release();
            Send("LibraryRelinkResult", new { requestId, mediaId, ok = result.Ok, code = result.Code, message = Bound(result.Message), otherMediaId = result.OtherMediaId });
        }

        static string Bound(string text) => text == null ? null : text.Length <= 400 ? text : text.Substring(0, 400);

        bool Take() {
            lock (gate) {
                if (busy) return false;
                busy = true;
                return true;
            }
        }

        void Release() {
            lock (gate) busy = false;
        }

        // a message that cannot be read is turned down with a result that says nothing of what was in it. The request id is
        // optional to read but never unbounded: one that does not fit is not echoed
        bool Read<T>(string json, out T message, out string requestId) where T : IdMessage {
            message = null;
            requestId = null;
            if (json == null || json.Length > MaxMessageChars) {
                log($"LibraryRelink: refused a message of {(json?.Length ?? 0)} characters");
                Answer(null, null, json == null ? "BadRequest" : "TooLarge");
                return false;
            }
            try {
                message = JsonSerializer.Deserialize<T>(json, LibraryJson.Options);
            }
            catch (Exception e) when (e is JsonException or NotSupportedException) {
                log($"LibraryRelink: refused a malformed message: {e.GetType().Name}");
                Answer(null, null, "BadRequest");
                return false;
            }
            if (message == null || message.RequestId == null || !IdPattern.IsMatch(message.RequestId)) {
                Answer(null, null, "BadRequest");
                return false;
            }
            requestId = message.RequestId;
            return true;
        }

        bool Valid(string mediaId, string requestId) {
            if (mediaId != null && IdPattern.IsMatch(mediaId)) return true;
            Answer(requestId, null, "BadRequest");
            return false;
        }

        void Answer(string requestId, string mediaId, string code) =>
            Send("LibraryRelinkResult", new { requestId, mediaId, ok = false, code });

        void Send(string message, object data) {
            try {
                send(message, LibraryService.Serialize(data));
            }
            catch (Exception e) {
                log($"{message}: could not be sent: {e.Message}");
            }
        }

        abstract class IdMessage {
            public string RequestId { get; set; }
            public string MediaId { get; set; }
        }

        sealed class PickMessage : IdMessage { }

        sealed class RelinkMessage : IdMessage {
            public string Path { get; set; }
        }

        sealed class AcceptMessage : IdMessage {
            public string Path { get; set; }
            public string Stamp { get; set; }
        }
    }
}
