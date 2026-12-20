using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RePlays.Library {
    // what the interface asks about the watched folders (RootsList, RootsUpsert, RootsRemove, RootsRescan) and what the host
    // answers (RootsState, and RootsNotice for a message that is turned down). The interface is not trusted: a message is
    // bounded and checked field by field, a folder is checked again by the RootRegistry, and the only thing that is written
    // is the settings (never a folder of the user's). It never throws at the caller
    public sealed class WatchCoordinator {
        public const int MaxMessageChars = 16 * 1024;
        // a folder is typed or picked: nothing near the limit of the file system is a folder anyone watches
        public const int MaxPathChars = 4096;
        static readonly Regex IdPattern = new("\\A[A-Za-z0-9_-]{1,64}\\z", RegexOptions.CultureInvariant);

        readonly WatchScheduler scheduler;
        readonly RootRegistry registry;
        readonly Func<LibrarySettings> read;
        // changes the settings of the library and keeps them (true: it was done)
        readonly Func<Action<LibrarySettings>, bool> update;
        readonly Action<string, string> send;
        readonly Action<string> log;
        // the dialog that chooses a folder, null where there is none (Linux, until spike S5)
        readonly Func<string> pickFolder;

        public WatchCoordinator(WatchScheduler scheduler, RootRegistry registry, Func<LibrarySettings> read, Func<Action<LibrarySettings>, bool> update, Action<string, string> send, Action<string> log = null, Func<string> pickFolder = null) {
            this.scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
            this.registry = registry ?? throw new ArgumentNullException(nameof(registry));
            this.read = read ?? throw new ArgumentNullException(nameof(read));
            this.update = update ?? throw new ArgumentNullException(nameof(update));
            this.send = send ?? throw new ArgumentNullException(nameof(send));
            this.log = log ?? (_ => { });
            this.pickFolder = pickFolder;
        }

        public bool FolderPickerAvailable => pickFolder != null;

        // told which items went out of the library when a folder was stopped with its items (the host removes the pictures it made)
        public Action<IReadOnlyList<string>> ItemsForgotten { get; set; }

        // ---------------------------------------------------------------- messages from the interface

        public void List() => Guard("RootsList", () => SendState(null));

        // the dialog is shown on the thread of the caller (a dialog needs the interface thread). The answer is only a path for the
        // interface to put in its field: nothing is registered or written here, RootsUpsert checks the folder like any other
        public void PickFolder() => Guard("RootsPick", () => {
            if (pickFolder == null) {
                Notice("PickerUnavailable");
                return;
            }
            string chosen;
            try {
                chosen = pickFolder();
            }
            catch (Exception e) {
                log($"RootsPick: the dialog failed: {e.Message}");
                Notice("PickFailed");
                return;
            }
            if (string.IsNullOrWhiteSpace(chosen)) {
                Notice("PickCancelled");
                return;
            }
            if (chosen.Length > MaxPathChars) {
                Notice("PathTooLong");
                return;
            }
            Send("RootsPicked", new { path = chosen });
        });

        public void Upsert(string json) {
            string requestId = null;
            Guard("RootsUpsert", () => {
                if (!Parse<UpsertMessage>(json, "RootsUpsert", out var message)) return;
                if (!TakeRequestId(message?.RequestId, out requestId)) return;
                var root = message?.Root;
                if (root == null || root.Path == null) {
                    Notice("BadRequest", requestId);
                    return;
                }
                if (root.Path.Length > MaxPathChars) {
                    Notice("PathTooLong", requestId);
                    return;
                }
                if (root.Id != null && !IdPattern.IsMatch(root.Id)) {
                    Notice("BadRequest", requestId);
                    return;
                }
                if ((root.FixedGame?.Length ?? 0) > 200 || (root.Label?.Length ?? 0) > RootRegistry.MaxLabelLength * 4) {
                    Notice("BadRequest", requestId);
                    return;
                }
                var setting = new LibraryRootSetting {
                    id = string.IsNullOrEmpty(root.Id) ? null : root.Id,
                    path = root.Path,
                    label = root.Label,
                    enabled = root.Enabled ?? true,
                    // absent is watched (a folder added in the interface is). False keeps the folder in the list and only says whether
                    // what it holds is there: nothing is brought in
                    watch = root.Watch ?? true,
                    recursive = root.Recursive ?? true,
                    gameFrom = root.GameFrom ?? "parentFolder",
                    fixedGame = root.FixedGame,
                    stableSeconds = root.StableSeconds ?? 5,
                };
                // the id is kept in the settings, so that the folder is the same one whatever else changes
                setting.id = registry.IdFor(setting);
                var result = new WatchRequestResult { Op = "upsert", Id = setting.id, RequestId = requestId };
                var checkedRoot = registry.Validate(setting, keepKnownOffline: true);
                if (!checkedRoot.Ok) {
                    result.Code = checkedRoot.Rejection.ToString();
                    result.Detail = WatchScheduler.Bound(checkedRoot.Detail);
                    result.ConflictRootId = checkedRoot.ConflictRootId;
                    SendState(result);
                    return;
                }
                setting.id = checkedRoot.RootId;
                result.Id = checkedRoot.RootId;
                result.Promoted = checkedRoot.Promoted;
                result.Offline = checkedRoot.Offline;
                // the folder is kept as the registry sees it, so that the setting and the store say the same thing
                setting.path = checkedRoot.CanonicalPath;
                bool tooMany = false;
                bool done = update(library => {
                    library.roots ??= new List<LibraryRootSetting>();
                    int at = library.roots.FindIndex(r => registry.IdFor(r) == setting.id);
                    if (at < 0 && library.roots.Count >= WatchTimings.MaxRoots) {
                        tooMany = true;
                        return;
                    }
                    if (at >= 0) library.roots[at] = setting;
                    else library.roots.Add(setting);
                });
                if (tooMany) {
                    result.Code = "TooManyRoots";
                    SendState(result);
                    return;
                }
                if (!done) {
                    result.Code = "SettingsFailed";
                    SendState(result);
                    return;
                }
                result.Ok = true;
                scheduler.Reconfigure();
                SendState(result);
            }, () => requestId);
        }

        public void Remove(string json) {
            string requestId = null;
            Guard("RootsRemove", () => {
                if (!Parse<IdMessage>(json, "RootsRemove", out var message)) return;
                if (!TakeRequestId(message?.RequestId, out requestId)) return;
                if (message?.Id == null || !IdPattern.IsMatch(message.Id)) {
                    Notice("BadRequest", requestId);
                    return;
                }
                var result = new WatchRequestResult { Op = "remove", Id = message.Id, RequestId = requestId };
                bool found = false;
                bool done = update(library => {
                    found = (library.roots?.RemoveAll(r => registry.IdFor(r) == message.Id) ?? 0) > 0;
                });
                // the settings were not written at all: whether the folder was there is not known
                if (!done) {
                    result.Code = "SettingsFailed";
                    SendState(result);
                    return;
                }
                if (!found) {
                    result.Code = "UnknownRoot";
                    SendState(result);
                    return;
                }
                result.Ok = true;
                // what it holds stays in the library, and no file is touched: the folder stops being watched at the next turn
                scheduler.Reconfigure();
                // unless the user also asked for the items to go: only the index changes, and never a file of the folder
                if (message.ForgetItems == true) {
                    var report = scheduler.StopAndForget(message.Id, ItemsForgotten);
                    result.ForgetCode = report == null ? "NotReady" : report.Code;
                    if (report != null) {
                        result.Forgotten = report.Forgotten;
                        result.ForgetKept = report.Kept;
                        result.ForgetFailed = report.Failed;
                    }
                }
                SendState(result);
            }, () => requestId);
        }

        public void Rescan(string json) {
            string requestId = null;
            Guard("RootsRescan", () => {
                if (!Parse<IdMessage>(json, "RootsRescan", out var message)) return;
                if (!TakeRequestId(message?.RequestId, out requestId)) return;
                string id = message?.Id;
                if (id != null && !IdPattern.IsMatch(id)) {
                    Notice("BadRequest", requestId);
                    return;
                }
                var outcome = scheduler.RequestScan(id);
                var result = new WatchRequestResult { Op = "rescan", Id = id, RequestId = requestId, Ok = outcome == ScanRequestOutcome.Queued };
                if (!result.Ok) result.Code = outcome.ToString();
                SendState(result);
            }, () => requestId);
        }

        // ---------------------------------------------------------------- what is sent

        public void SendState(WatchRequestResult result) {
            var status = scheduler.Status();
            status.Request = result;
            Send("RootsState", status);
        }

        // the notice carries the id of the request it turns down when that could be read, so that the interface can tell which one
        void Notice(string code, string requestId = null) => Send("RootsNotice", new { code, requestId });

        // the id is optional (an older page has none) but never unbounded: one that does not fit is turned down, with no echo
        bool TakeRequestId(string given, out string requestId) {
            requestId = null;
            if (given == null) return true;
            if (!IdPattern.IsMatch(given)) {
                Notice("BadRequest");
                return false;
            }
            requestId = given;
            return true;
        }

        void Send(string message, object data) {
            try {
                send(message, LibraryService.Serialize(data));
            }
            catch (Exception e) {
                log($"{message}: could not be sent: {e.Message}");
            }
        }

        // a message that cannot be read is turned down with a notice, and says nothing of what was in it
        bool Parse<T>(string json, string name, out T message) where T : class {
            message = null;
            if (json == null || json.Length > MaxMessageChars) {
                log($"{name}: refused a message of {(json?.Length ?? 0)} characters");
                Notice(json == null ? "BadRequest" : "TooLarge");
                return false;
            }
            try {
                message = JsonSerializer.Deserialize<T>(json, LibraryJson.Options);
                return true;
            }
            catch (Exception e) when (e is JsonException or NotSupportedException) {
                log($"{name}: refused a malformed message: {e.GetType().Name}");
                Notice("BadRequest");
                return false;
            }
        }

        void Guard(string name, Action work, Func<string> requestId = null) {
            try {
                work();
            }
            catch (Exception e) {
                log($"{name}: {e}");
                Notice("Unexpected", requestId?.Invoke());
            }
        }

        sealed class UpsertMessage {
            public string RequestId { get; set; }
            public RootMessage Root { get; set; }
        }

        sealed class IdMessage {
            public string RequestId { get; set; }
            public string Id { get; set; }
            // RootsRemove: take the items of the folder out of the library as well (false or absent: they stay)
            public bool? ForgetItems { get; set; }
        }

        sealed class RootMessage {
            public string Id { get; set; }
            public string Path { get; set; }
            public string Label { get; set; }
            public bool? Enabled { get; set; }
            // false: kept in the list and only looked at (see LibraryRootSetting.watch). Absent: true
            public bool? Watch { get; set; }
            public bool? Recursive { get; set; }
            public string GameFrom { get; set; }
            public string FixedGame { get; set; }
            public int? StableSeconds { get; set; }
        }
    }
}