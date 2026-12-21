using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Library {
    // what the interface is told this machine can do about importing. Dragging files in is not a promise made here: the
    // browser does not hand a path over, and whether the webview does (S4) has not been verified on a real runtime, so it
    // is off. It is turned on only by a build that has a verified way to receive the paths (see DragPathsVerified)
    public static class ImportCapabilities {
        // spike S4 (WebView2 AdditionalObjects / WebKitGTK text/uri-list): not verified, and nothing in the host receives a drop
        public const bool DragPathsVerified = false;

        // watcher: the monitoring of folders is running (a scheduler that started and has not failed), see WatchService.IsFunctional
        public static object Describe(bool picker, bool watcher = false, bool folderPicker = false) => new {
            picker,
            // "Locate..." for a missing video: the host answers LibraryRelink and LibraryRelinkPick
            relink = true,
            // a missing video can be offered the file that looks like its remux, which the user confirms (or not)
            remux = true,
            // a dialog that chooses a folder to watch (Windows); elsewhere the folder is typed
            folderPicker,
            // a typed path or folder works wherever the host runs: it is the way in where there is no dialog
            pathField = true,
            dragPaths = DragPathsVerified,
            // said by the host only when the scheduler of the watched folders is running
            watcher,
        };
    }

    // what the interface asks for and what the host answers, for the import: it holds the plan of the preview, lets one job
    // run at a time (a preview or a commit), turns progress into a message at a pace the interface can follow, and never
    // throws at the caller. The interface is not trusted: every path is checked again by ImportService
    public sealed class ImportCoordinator {
        public const int MaxPathLength = 32767;
        public const string CommitScope = "commit";
        public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(200);

        readonly ImportService service;
        readonly object gate = new();
        // null where there is no dialog (Linux, until spike S5 says otherwise)
        readonly Func<List<string>> pickFiles;
        readonly Action<string, string> send;
        readonly Func<string> defaultMode;
        readonly Func<DateTime> clock;
        readonly Action<string> log;
        readonly Func<Action, Task> run;

        bool busy;
        CancellationTokenSource current;
        string planId;
        bool hasPlan;
        HashSet<string> planPaths = new(StringComparer.Ordinal);

        public ImportCoordinator(ImportService service, Action<string, string> send, Func<List<string>> pickFiles = null, Func<string> defaultMode = null,
            Func<DateTime> clock = null, Action<string> log = null, Func<Action, Task> run = null) {
            this.service = service ?? throw new ArgumentNullException(nameof(service));
            this.send = send ?? throw new ArgumentNullException(nameof(send));
            this.pickFiles = pickFiles;
            this.defaultMode = defaultMode ?? (() => "reference");
            this.clock = clock ?? (() => DateTime.UtcNow);
            this.log = log ?? (_ => { });
            this.run = run ?? (work => Task.Run(work));
        }

        public bool PickerAvailable => pickFiles != null;
        public bool IsBusy { get { lock (gate) return busy; } }
        public string CurrentPlanId { get { lock (gate) return planId; } }

        // ---------------------------------------------------------------- messages from the interface

        // the dialog is shown on the thread of the caller (a dialog needs the interface thread); the preview is not
        public Task Pick() {
            if (pickFiles == null) {
                Notice("PickerUnavailable");
                return Task.CompletedTask;
            }
            if (IsBusy) {
                Notice("Busy");
                return Task.CompletedTask;
            }
            List<string> chosen;
            try {
                chosen = pickFiles();
            }
            catch (Exception e) {
                log($"ImportPick: the dialog failed: {e.Message}");
                Notice("PickFailed");
                return Task.CompletedTask;
            }
            if (chosen == null || chosen.Count == 0) {
                Notice("PickCancelled");
                return Task.CompletedTask;
            }
            return StartPreview(chosen, false, "parentFolder", null);
        }

        public Task Preview(string json) {
            PreviewMessage message;
            try {
                message = JsonSerializer.Deserialize<PreviewMessage>(json ?? "", LibraryJson.Options);
            }
            catch (Exception e) when (e is JsonException || e is NotSupportedException) {
                return Bad("ImportPreview", e);
            }
            if (message?.Paths == null) return Bad("ImportPreview", null);
            var paths = new List<string>();
            foreach (var raw in message.Paths) {
                string path = CleanTyped(raw);
                if (path == null) continue;
                if (path.Length > MaxPathLength) return Bad("ImportPreview", null, "PathTooLong");
                paths.Add(path);
            }
            if (paths.Count == 0) {
                Notice("NoPaths");
                return Task.CompletedTask;
            }
            if (paths.Count > ImportService.MaxRows) {
                Notice("TooManyPaths");
                return Task.CompletedTask;
            }
            string from = message.GameFrom ?? "parentFolder";
            if (from != "parentFolder" && from != "fixed" && from != "unassigned") return Bad("ImportPreview", null, "BadGameFrom");
            return StartPreview(paths, message.IncludeSubfolders, from, message.FixedGame);
        }

        // what comes from a field the user typed in or pasted: the quotes Explorer puts around "Copy as path" go, and a
        // blank line is nothing. Nothing else is changed: the host checks the path
        public static string CleanTyped(string raw) {
            if (raw == null) return null;
            string path = raw.Trim();
            if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path.Substring(1, path.Length - 2).Trim();
            return path.Length == 0 ? null : path;
        }

        public Task Commit(string json, Action<ImportReport> after = null) {
            CommitMessage message;
            try {
                message = JsonSerializer.Deserialize<CommitMessage>(json ?? "", LibraryJson.Options);
            }
            catch (Exception e) when (e is JsonException || e is NotSupportedException) {
                return Bad("ImportCommit", e);
            }
            if (message?.Rows == null || message.PlanId == null) return Bad("ImportCommit", null);
            ImportMode mode;
            switch (message.Mode) {
                case "reference": mode = ImportMode.Reference; break;
                case "copy": mode = ImportMode.Copy; break;
                default: return Bad("ImportCommit", null, "BadMode");
            }
            var request = new ImportCommitRequest { Mode = mode };
            CancellationTokenSource cts;
            lock (gate) {
                if (busy) {
                    Notice("Busy", CommitScope);
                    return Task.CompletedTask;
                }
                if (!hasPlan || message.PlanId != planId) {
                    Notice("UnknownPlan", CommitScope);
                    return Task.CompletedTask;
                }
                if (message.Rows.Count == 0) {
                    Notice("NoRows", CommitScope);
                    return Task.CompletedTask;
                }
                foreach (var row in message.Rows) {
                    // only what the preview showed can be imported: the interface does not get to name another file
                    if (row?.Path == null || !planPaths.Contains(row.Path)) {
                        Notice("PathNotInPlan", CommitScope);
                        return Task.CompletedTask;
                    }
                    request.Rows.Add(new ImportCommitRow { Path = row.Path, Game = row.Game, Title = row.Title, CapturedAtUtc = row.CapturedAtUtc, ImportAnyway = row.ImportAnyway });
                }
                busy = true;
                current = cts = new CancellationTokenSource();
            }

            var pace = new Pace(clock);
            return Start(() => {
                ImportReport report;
                try {
                    report = service.Commit(request, progress => {
                        if (pace.Allow(progress)) Send("ImportProgress", progress);
                    }, cts.Token);
                }
                catch (Exception e) {
                    log($"ImportCommit: {e}");
                    report = new ImportReport { Refused = "Unexpected" };
                }
                // said by the report, not by the token: a cancel that came after the last row changed nothing
                bool cancelled = report.Cancelled > 0;
                // free before the interface hears of the end: what it asks next is not turned down as busy
                Finish(cts);
                Send("ImportDone", new { mode = message.Mode, cancelled, report });
                try {
                    after?.Invoke(report);
                }
                catch (Exception e) {
                    log($"ImportCommit: the refresh failed: {e.Message}");
                }
            }, cts);
        }

        // the job in hand is told to stop and says so in its report; with none, the plan is dropped (the dialog was closed)
        public void Cancel() {
            lock (gate) {
                if (busy) {
                    try { current?.Cancel(); } catch (ObjectDisposedException) { }
                    return;
                }
                hasPlan = false;
                planId = null;
                planPaths = new(StringComparer.Ordinal);
            }
        }

        // ---------------------------------------------------------------- internals

        Task StartPreview(List<string> paths, bool subfolders, string gameFrom, string fixedGame) {
            CancellationTokenSource cts;
            lock (gate) {
                if (busy) {
                    Notice("Busy");
                    return Task.CompletedTask;
                }
                busy = true;
                current = cts = new CancellationTokenSource();
            }
            return Start(() => {
                ImportPlan made = null;
                try {
                    made = service.Preview(new ImportPreviewRequest { Paths = paths, IncludeSubfolders = subfolders, GameFrom = gameFrom, FixedGame = fixedGame }, cts.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception e) {
                    log($"ImportPreview: {e}");
                    Finish(cts);
                    Notice("PreviewFailed");
                    return;
                }
                if (made == null || cts.IsCancellationRequested) {
                    Finish(cts);
                    Notice("PreviewCancelled");
                    return;
                }
                string id = "p_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                lock (gate) {
                    hasPlan = true;
                    planId = id;
                    planPaths = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var row in made.Rows) if (row.Path != null) planPaths.Add(row.Path);
                }
                Finish(cts);
                Send("ImportPlan", new {
                    planId = id,
                    defaultMode = defaultMode() == "copy" ? "copy" : "reference",
                    rows = made.Rows,
                    truncated = made.Truncated,
                    unreadFolders = made.UnreadFolders,
                    ready = made.Ready,
                    duplicates = made.Duplicates,
                    rejected = made.Rejected,
                });
            }, cts);
        }

        Task Start(Action work, CancellationTokenSource cts) {
            try {
                return run(() => {
                    try { work(); }
                    catch (Exception e) {
                        log($"Import job: {e}");
                        Finish(cts);
                    }
                });
            }
            catch (Exception e) {
                log($"Import job could not start: {e.Message}");
                Finish(cts);
                return Task.CompletedTask;
            }
        }

        void Finish(CancellationTokenSource cts) {
            lock (gate) {
                if (current == cts) {
                    busy = false;
                    current = null;
                }
            }
        }

        Task Bad(string message, Exception e, string code = "BadRequest") {
            log($"{message}: refused a malformed message ({code}){(e == null ? "" : ": " + e.Message)}");
            Notice(code, message == "ImportCommit" ? CommitScope : null);
            return Task.CompletedTask;
        }

        // scope "commit" says that this is the answer to an ImportCommit that was turned down: no job started and no ImportDone
        // will come, so the interface leaves the running state. Any other notice says nothing about a job in hand
        void Notice(string code, string scope = null) => Send("ImportNotice", new { code, scope });

        void Send(string message, object data) {
            try {
                send(message, LibraryService.Serialize(data));
            }
            catch (Exception e) {
                log($"{message}: could not be sent: {e.Message}");
            }
        }

        // the progress the interface can follow: a change of file or phase is always said, the bytes of a file being
        // copied at most every ProgressInterval
        sealed class Pace {
            readonly Func<DateTime> clock;
            (int, ImportPhase, bool, string) last;
            DateTime at;
            bool any;
            public Pace(Func<DateTime> clock) { this.clock = clock; }
            public bool Allow(ImportProgress p) {
                var key = (p.Done, p.Phase, p.Paused, p.Current);
                var now = clock();
                if (!any || !key.Equals(last) || now - at >= ProgressInterval) {
                    any = true;
                    last = key;
                    at = now;
                    return true;
                }
                return false;
            }
        }

        sealed class PreviewMessage {
            public List<string> Paths { get; set; }
            public bool IncludeSubfolders { get; set; }
            public string GameFrom { get; set; }
            public string FixedGame { get; set; }
        }

        sealed class CommitMessage {
            public string PlanId { get; set; }
            public string Mode { get; set; }
            public List<CommitRowMessage> Rows { get; set; }
        }

        sealed class CommitRowMessage {
            public string Path { get; set; }
            public string Game { get; set; }
            public string Title { get; set; }
            public DateTime? CapturedAtUtc { get; set; }
            public bool ImportAnyway { get; set; }
        }
    }
}
