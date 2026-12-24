using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace RePlays.Library {
    // what the settings say about the watched folders
    public sealed class WatchConfig {
        public List<LibraryRootSetting> Roots { get; set; } = new();
        public int IntervalMinutes { get; set; } = 5;
        // while a recording goes on nothing is scanned and nothing is imported (the same setting as the import's)
        public bool PauseWhileRecording { get; set; } = true;
    }

    // every wait of the scheduler, in one place so that the tests can set them
    public sealed class WatchTimings {
        public const int MaxRoots = 32;
        public const int MinIntervalMinutes = 1;
        public const int MaxIntervalMinutes = 1440;
        // events of a folder that come close together are one: the scan is made when they stop for this long...
        public TimeSpan Debounce { get; set; } = TimeSpan.FromSeconds(1);
        // ...but not later than this after the first (a file being written raises events all the time)
        public TimeSpan MaxHintWait { get; set; } = TimeSpan.FromSeconds(10);
        // a scan that an event asked for does not start sooner than this after the last scan of the folder ended
        public TimeSpan MinHintGap { get; set; } = TimeSpan.FromSeconds(5);
        // the same for "scan now" (a button that is pressed again and again)
        public TimeSpan ManualMinGap { get; set; } = TimeSpan.FromSeconds(2);
        // how often a paused scheduler looks at whether the recording ended
        public TimeSpan PausedPoll { get; set; } = TimeSpan.FromSeconds(5);
        // how often the settings are read again (a settings file read from disk by someone else raises no event)
        public TimeSpan ConfigPoll { get; set; } = TimeSpan.FromSeconds(30);
        // how often files that are waiting to be stable, or for a retry, are looked at
        public TimeSpan WorkPoll { get; set; } = TimeSpan.FromSeconds(1);
        // a folder that is not there is looked at again after these, then at the interval (each look at a share that hangs costs a wait)
        public TimeSpan[] OfflineBackoff { get; set; } = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];
        // a scan that failed with an error, and a folder that was turned down because it was not there
        public TimeSpan FailureRetry { get; set; } = TimeSpan.FromMinutes(1);
        // the interface is told of what changed at most this often
        public TimeSpan NotifyGap { get; set; } = TimeSpan.FromSeconds(1);
        public TimeSpan PrepareRetry { get; set; } = TimeSpan.FromSeconds(30);
        public int MaxReferenceRootsInStatus { get; set; } = 100;
    }

    public sealed class WatchSchedulerServices {
        public JsonJournalStore Store { get; set; }
        public RootRegistry Registry { get; set; }
        public ExternalReconciler Reconciler { get; set; }
        public WatchedImporter Importer { get; set; }
        public IFolderWatcherFactory Watchers { get; set; } = FileSystemFolderWatcherFactory.Instance;
        public Func<WatchConfig> Config { get; set; } = () => new WatchConfig();
        public Func<bool> IsRecording { get; set; } = () => false;
        public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
        // what has to be done once before anything is scanned (the store is loaded): runs on the thread of the scheduler,
        // and again later when it throws
        public Action Prepare { get; set; }
        public Action<string> Log { get; set; } = _ => { };
        // something the interface should hear of (true: the items of the library changed). At most once every NotifyGap
        public Action<bool> OnChanged { get; set; }
        // a file that was dealt with by itself
        public Action<WatchStepResult> OnResult { get; set; }
        public WatchTimings Timings { get; set; } = new();
        public bool ReconcileReferenceRoots { get; set; } = true;
    }

    public sealed class WatchRootStatus {
        public string Id { get; set; }
        // watched | unwatched (in the settings with watch off: kept in the list, only looked at to say whether its items are there) |
        // reference (a folder that only reads: where a file imported by reference is, the old recordings folder)
        public string Kind { get; set; }
        public string Label { get; set; }
        // only of the folders the user chose, as the user typed them
        public string Path { get; set; }
        // online | offline | disabled | scanning | rejected | unwatched
        public string State { get; set; }
        public bool Enabled { get; set; }
        public bool Recursive { get; set; }
        public string GameFrom { get; set; }
        public string FixedGame { get; set; }
        public int StableSeconds { get; set; }
        // active: events make a scan come sooner. unavailable: it could not be made (the periodic scan is all there is). off
        public string Watcher { get; set; }
        public string WatcherNote { get; set; }
        // why a folder of the settings is not watched (RootRejection), and what it says
        public string Rejection { get; set; }
        public string Detail { get; set; }
        public DateTime? LastScanUtc { get; set; }
        public DateTime? NextScanUtc { get; set; }
        public bool LastScanComplete { get; set; }
        public bool ScanQueued { get; set; }
        // scans made since the application started (a scan that failed or found the folder offline counts)
        public int Scans { get; set; }
        public string LastError { get; set; }
        public int Items { get; set; }
        public int Missing { get; set; }
        // the items of Items that are imported by reference: the only ones that "stop and forget" takes out of the library (the others stay)
        public int References { get; set; }
        // what the last scan found: counts only
        public WatchScanCounts Scan { get; set; }
    }

    public sealed class WatchScanCounts {
        public int Unchanged { get; set; }
        public int New { get; set; }
        public int Changed { get; set; }
        public int Restored { get; set; }
        public int MarkedMissing { get; set; }
        public int Uncertain { get; set; }
        public int Known { get; set; }
        public bool Incomplete { get; set; }
    }

    public sealed class WatchStatus {
        public bool Running { get; set; }
        public bool Functional { get; set; }
        // a recording is going on and the work waits
        public bool Paused { get; set; }
        public int IntervalMinutes { get; set; }
        // files seen that are waiting to be stable, and files that are stable and wait their turn
        public int Waiting { get; set; }
        public int Ready { get; set; }
        public int Imported { get; set; }
        public int Relinked { get; set; }
        public int Touched { get; set; }
        public int Duplicates { get; set; }
        public int GaveUp { get; set; }
        public int ReferenceRootsTotal { get; set; }
        public List<WatchRootStatus> Roots { get; set; } = new();
        // the answer to the request this state is the reply to (null for a state that is pushed)
        public WatchRequestResult Request { get; set; }
    }

    // what became of a request of the interface about the folders
    public sealed class WatchRequestResult {
        // upsert | remove | rescan
        public string Op { get; set; }
        // what the interface sent with the request (bounded, see WatchCoordinator), so that it settles only its own answer
        public string RequestId { get; set; }
        public bool Ok { get; set; }
        public string Id { get; set; }
        // when it was not Ok: a RootRejection, or UnknownRoot, TooManyRoots, SettingsFailed, NotRunning, NothingToScan
        public string Code { get; set; }
        public string Detail { get; set; }
        public string ConflictRootId { get; set; }
        // the folder was one that only read, and now it is watched
        public bool Promoted { get; set; }
        // it is not there now, but it is kept
        public bool Offline { get; set; }
        // a remove that also asked for the items of the folder to go out of the library: how many went, how many were not references
        // (they stay) and how many could not be taken out; ForgetCode says why nothing was done, when that is so
        public int? Forgotten { get; set; }
        public int? ForgetKept { get; set; }
        public int? ForgetFailed { get; set; }
        public string ForgetCode { get; set; }
    }

    public enum ScanRequestOutcome { Queued, UnknownRoot, NothingToScan, NotRunning }

    public sealed class WatchTickResult {
        public bool Worked { get; set; }
        public TimeSpan Wait { get; set; }
    }

    // looks at the folders outside the library, one thing at a time, on one thread of low priority: it scans each folder
    // (the periodic scan is the source of truth; the events of a FileSystemWatcher only make it come sooner), hands what is
    // new to the WatchedImporter, and lets the importer bring in one file at a time. It does nothing while a recording goes on.
    // All the work is Tick; the thread only calls it and waits, so that the tests drive it with a clock and without a thread
    public sealed class WatchScheduler : IDisposable {
        sealed class Run {
            public string Id;
            public string Path;
            public bool Watched, Enabled, Recursive;
            public DateTime NextScanUtc;
            // a scan that was asked for (at the start, on demand, after an error of the watcher): not before this
            public DateTime? RequestDueUtc;
            public DateTime? HintFirstUtc, HintLastUtc;
            public DateTime LastScanEndUtc = DateTime.MinValue;
            public int OfflineStreak;
            public bool Scanning;
            public IFolderWatcher Watcher;
            public int WatcherGeneration;
            public string WatcherState = "off";
            public string WatcherNote;
            // the watcher said it failed: it is made again after the next scan
            public bool WatcherDead;
            public WatchScanCounts Last;
            public string LastError;
            public int Scans;
        }

        sealed class Rejected {
            public LibraryRootSetting Setting;
            public string Id;
            public RootValidation Validation;
        }

        readonly WatchSchedulerServices s;
        readonly WatchTimings t;
        readonly object gate = new();
        readonly object tickGate = new();
        readonly Dictionary<string, Run> runs = new(StringComparer.Ordinal);
        readonly ManualResetEventSlim wake = new(false);
        readonly CancellationTokenSource stop = new();
        List<Rejected> rejected = new();
        // folders of the settings that are kept but not watched (watch is off): they are shown, and only looked at to say whether
        // what they hold is there
        HashSet<string> unwatchedKept = new(StringComparer.Ordinal);
        Thread thread;
        bool started, disposed, prepared;
        DateTime prepareRetryUtc = DateTime.MinValue;
        string lastSignature;
        bool configDirty = true;
        DateTime lastConfigUtc = DateTime.MinValue;
        DateTime lastRegisterUtc = DateTime.MinValue;
        int intervalMinutes = 5;
        bool pauseWhileRecording = true;
        bool paused;
        int consecutiveFaults;
        int imported, relinked, touched, duplicates, gaveUp;
        bool changedOwed, itemsChangedOwed;
        DateTime lastNotifyUtc = DateTime.MinValue;

        public WatchScheduler(WatchSchedulerServices services) {
            s = services;
            t = services.Timings ?? new WatchTimings();
        }

        // the threads this scheduler ever made: one, however often it was started
        public int ThreadsStarted { get; private set; }

        public bool IsRunning {
            get {
                lock (gate) return started && !disposed;
            }
        }

        // the monitoring is working: the thread runs, the library was opened, and it is not failing over and over
        public bool IsFunctional {
            get {
                lock (gate) return started && !disposed && prepared && consecutiveFaults < 5 && (thread == null || thread.IsAlive);
            }
        }

        // ---------------------------------------------------------------- lifecycle

        // starts the thread (one, for as long as the scheduler lives). Safe to call again
        public void Start() {
            lock (gate) {
                if (disposed || started) return;
                started = true;
                ThreadsStarted++;
                thread = new Thread(Loop) { IsBackground = true, Name = "ReClutch library watch", Priority = ThreadPriority.BelowNormal };
            }
            thread.Start();
        }

        // stops it: the job in hand is told to stop and the thread is given this long to end (it is a background thread, so a
        // call stuck in a share that does not answer does not hold the process). The watchers are closed. True: the thread ended
        public bool Stop(TimeSpan wait) {
            Thread joined;
            List<IFolderWatcher> watchers;
            lock (gate) {
                if (disposed) return true;
                disposed = true;
                joined = thread;
                watchers = new List<IFolderWatcher>();
                foreach (var run in runs.Values) TakeWatcher(run, watchers);
            }
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            wake.Set();
            // outside of the lock: closing a FileSystemWatcher waits for the events in flight, and they take the lock
            foreach (var w in watchers) CloseWatcher(w);
            bool ended = true;
            if (joined != null && joined != Thread.CurrentThread) ended = joined.Join(wait);
            return ended;
        }

        public void Dispose() => Stop(TimeSpan.FromSeconds(3));

        // the settings changed (or may have): they are read again at the next turn
        public void Reconfigure() {
            lock (gate) configDirty = true;
            wake.Set();
        }

        public void Wake() => wake.Set();

        // work that must not run in the middle of a turn: the index is rewritten by someone else (the user's "Locate...") and a scan
        // that read the old state would write it back. It waits for the turn in hand; the thread is not stopped
        public T Exclusive<T>(Func<T> work) {
            lock (tickGate) return work();
        }

        // a folder is no longer in the settings and the user also wants what it brought out of the library. Done in a turn of its own
        // after the settings are applied (so the folder is surely not watched and nothing of it waits), and never while a scan holds
        // the index. Null when the monitoring has not opened the library yet; the code says why nothing was done
        public RootForgetReport StopAndForget(string rootId, Action<IReadOnlyList<string>> forgotten = null) {
            lock (tickGate) {
                var now = s.Clock();
                if (!EnsurePrepared(now)) return null;
                lock (gate) configDirty = true;
                SyncConfig(now);
                var root = s.Store.FindRoot(rootId);
                if (root == null || root.Kind != RootKind.External) return new RootForgetReport { Code = ImportFailure.NotFound };
                // still in the settings and watched (the removal did not take): what a scan brings would come back at once
                if (root.Watch) return new RootForgetReport { Code = "StillWatched" };
                var report = s.Importer.ForgetItems(rootId);
                if (report.Forgotten > 0) {
                    try {
                        forgotten?.Invoke(report.ForgottenIds);
                    }
                    catch (Exception e) when (e is not OperationCanceledException) {
                        s.Log($"Watched folders: the pictures of forgotten items were not removed: {e.Message}");
                    }
                }
                RefreshRuns(now);
                lock (gate) {
                    changedOwed = true;
                    if (report.Forgotten > 0) itemsChangedOwed = true;
                }
                return report;
            }
        }

        // "scan now": one folder, or all of them with null
        public ScanRequestOutcome RequestScan(string rootId) {
            var now = s.Clock();
            lock (gate) {
                // before the thread starts the request waits for it; after Stop there is nobody to do it
                if (disposed) return ScanRequestOutcome.NotRunning;
                if (rootId != null) {
                    if (!runs.TryGetValue(rootId, out var run)) return ScanRequestOutcome.UnknownRoot;
                    AskForScan(run, now, t.ManualMinGap);
                }
                else {
                    var any = false;
                    foreach (var run in runs.Values.Where(r => r.Watched)) {
                        AskForScan(run, now, t.ManualMinGap);
                        any = true;
                    }
                    if (!any) return ScanRequestOutcome.NothingToScan;
                }
            }
            wake.Set();
            return ScanRequestOutcome.Queued;
        }

        static void AskForScan(Run run, DateTime now, TimeSpan gap) {
            var due = now;
            if (run.LastScanEndUtc != DateTime.MinValue && run.LastScanEndUtc + gap > due) due = run.LastScanEndUtc + gap;
            if (run.RequestDueUtc == null || due < run.RequestDueUtc) run.RequestDueUtc = due;
        }

        // ---------------------------------------------------------------- the thread

        void Loop() {
            var token = stop.Token;
            while (!token.IsCancellationRequested) {
                wake.Reset();
                WatchTickResult result;
                try {
                    result = Tick();
                    lock (gate) consecutiveFaults = 0;
                }
                catch (OperationCanceledException) {
                    break;
                }
                catch (Exception e) {
                    // nothing here may end the thread: a failed turn is logged and tried again later
                    int faults;
                    lock (gate) faults = ++consecutiveFaults;
                    s.Log($"Watched folders: a turn failed ({faults}): {e.GetType().Name}: {e.Message}");
                    result = new WatchTickResult { Wait = TimeSpan.FromTicks(Math.Min(t.FailureRetry.Ticks, TimeSpan.FromSeconds(5 * faults).Ticks)) };
                }
                if (result.Worked) continue;
                try {
                    wake.Wait(result.Wait, token);
                }
                catch (OperationCanceledException) {
                    break;
                }
            }
        }

        // ---------------------------------------------------------------- one turn

        // at most one scan, or one poll of the files that wait and one file brought in. Called by the thread; the tests call it
        // with their own clock
        public WatchTickResult Tick() {
            lock (tickGate) {
                var cancel = stop.Token;
                cancel.ThrowIfCancellationRequested();
                var now = s.Clock();
                if (!EnsurePrepared(now)) return Idle(t.PrepareRetry);
                SyncConfig(now);

                if (pauseWhileRecording && s.IsRecording()) {
                    bool changed;
                    lock (gate) {
                        changed = !paused;
                        paused = true;
                        if (changed) changedOwed = true;
                    }
                    Notify(now);
                    return Idle(t.PausedPoll);
                }
                lock (gate) {
                    if (paused) changedOwed = true;
                    paused = false;
                }

                bool worked = ScanOneDue(now, cancel);
                if (!worked) worked = ImportOne(cancel);
                Notify(s.Clock());
                return worked ? new WatchTickResult { Worked = true } : Idle(NextWait(s.Clock()));
            }
        }

        static WatchTickResult Idle(TimeSpan wait) => new() { Worked = false, Wait = wait < TimeSpan.FromMilliseconds(20) ? TimeSpan.FromMilliseconds(20) : wait };

        bool EnsurePrepared(DateTime now) {
            if (prepared) return true;
            if (now < prepareRetryUtc) return false;
            try {
                s.Prepare?.Invoke();
                lock (gate) prepared = true;
                return true;
            }
            catch (OperationCanceledException) {
                throw;
            }
            catch (Exception e) {
                prepareRetryUtc = now + t.PrepareRetry;
                s.Log($"Watched folders: the library could not be opened, trying again later: {e.GetType().Name}: {e.Message}");
                return false;
            }
        }

        // ---------------------------------------------------------------- the settings

        void SyncConfig(DateTime now) {
            bool force;
            lock (gate) {
                force = configDirty;
                if (!force && now - lastConfigUtc < t.ConfigPoll) return;
                configDirty = false;
                lastConfigUtc = now;
            }
            WatchConfig config;
            try {
                config = s.Config() ?? new WatchConfig();
            }
            catch (Exception e) {
                s.Log($"Watched folders: the settings could not be read: {e.Message}");
                return;
            }
            string signature;
            try {
                signature = JsonSerializer.Serialize(config);
            }
            catch (Exception e) when (e is NotSupportedException or JsonException) {
                signature = null;
            }
            int interval = config.IntervalMinutes <= 0 ? 5 : Math.Clamp(config.IntervalMinutes, WatchTimings.MinIntervalMinutes, WatchTimings.MaxIntervalMinutes);
            bool retryRejected;
            lock (gate) retryRejected = rejected.Any(r => IsTransient(r.Validation.Rejection)) && now - lastRegisterUtc >= t.FailureRetry;
            if (signature == null || signature != lastSignature || retryRejected) {
                ApplyRoots(config);
                lastSignature = signature;
                lastRegisterUtc = now;
            }
            lock (gate) {
                intervalMinutes = interval;
                pauseWhileRecording = config.PauseWhileRecording;
            }
            RefreshRuns(now);
        }

        // a folder that is not there now may be there later (a drive that is plugged in): it is asked again
        static bool IsTransient(RootRejection r) => r is RootRejection.NotFound or RootRejection.Unreadable;

        // the folders of the settings are registered (checked, and kept in the library's store); the ones that were
        // watched and are not in the settings any more stop being watched. What they hold stays in the library
        // Order of the settings does not decide anything: the folders asked explicitly to not be watched are registered first, and
        // a watched folder whose scan would reach one of them is the one that gives way (suspended: kept in the list, not scanned,
        // nothing removed, no file touched) and is refused with the reason. It comes back by itself when the conflict is gone
        void ApplyRoots(WatchConfig config) {
            var refused = new List<(int Order, Rejected Item)>();
            var unwatched = new HashSet<string>(StringComparer.Ordinal);
            var keep = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pending = new List<(int Order, LibraryRootSetting Setting, string Id, LibraryRootSetting Effective)>();
            int count = 0;
            foreach (var setting in config.Roots ?? new List<LibraryRootSetting>()) {
                if (setting == null) continue;
                string id = null;
                try {
                    id = s.Registry.IdFor(setting);
                }
                catch (Exception e) when (e is ArgumentException or NotSupportedException) { }
                int order = count;
                if (++count > WatchTimings.MaxRoots) {
                    refused.Add((order, new Rejected { Setting = setting, Id = id, Validation = new RootValidation { Rejection = RootRejection.BadSettings, Detail = $"at most {WatchTimings.MaxRoots} folders are watched" } }));
                    continue;
                }
                if (id != null && !seen.Add(id)) {
                    refused.Add((order, new Rejected { Setting = setting, Id = id, Validation = new RootValidation { Rejection = RootRejection.BadId, Detail = "two folders have the same id" } }));
                    continue;
                }
                // a setting without an id is the one the folder already has
                pending.Add((order, setting, id, id == null || setting.id == id ? setting : Copy(setting, id)));
            }

            void Register((int Order, LibraryRootSetting Setting, string Id, LibraryRootSetting Effective) p) {
                var (order, setting, id, effective) = p;
                RootValidation result;
                bool wasWatched = id != null && s.Store.FindRoot(id) is { Watch: true };
                try {
                    result = s.Registry.Register(effective, keepKnownOffline: true, suspendConflicting: true);
                }
                catch (Exception e) when (e is not OperationCanceledException) {
                    result = new RootValidation { Rejection = RootRejection.Unreadable, Detail = e.Message };
                }
                if (result.Ok) {
                    keep.Add(result.RootId);
                    foreach (string gave in result.Suspended ?? []) {
                        // what waited for the folder that gave way is not brought in
                        s.Importer.Forget(gave);
                        s.Log($"Watched folders: '{gave}' is not watched while a folder inside it is set to not be watched");
                    }
                    if (!effective.watch) {
                        // watching was turned off for a folder that was watched, or it was never on: nothing that waited for it is
                        // brought in, and what it holds stays (the next scans only say whether it is there)
                        unwatched.Add(result.RootId);
                        if (wasWatched) s.Importer.Forget(result.RootId);
                    }
                    return;
                }
                // a folder that was kept and whose setting is wrong is not forgotten: the old settings go on until it is fixed
                // (never as a watched one when it conflicts with a folder kept off: that one was suspended or was never watched)
                if (id != null && s.Store.FindRoot(id) is { Watch: true } or { Configured: true }) keep.Add(id);
                refused.Add((order, new Rejected { Setting = setting, Id = id, Validation = result }));
            }

            foreach (var p in pending.Where(p => !p.Effective.watch)) Register(p);
            // a folder that left the settings is not in the way of one that is watched (it may be the one that was in conflict)
            var wanted = new HashSet<string>(keep, StringComparer.Ordinal);
            foreach (var p in pending) if (p.Id != null) wanted.Add(p.Id);
            StopUnlisted(wanted);
            foreach (var p in pending.Where(p => p.Effective.watch)) Register(p);
            StopUnlisted(keep);
            // whatever failed in a folder that is not watched (any more) is not kept
            s.Importer.PruneRetries();
            lock (gate) {
                rejected = refused.OrderBy(r => r.Order).Select(r => r.Item).ToList();
                unwatchedKept = unwatched;
                changedOwed = true;
            }
        }

        // the folders that were watched or kept and are not in the settings any more stop being watched
        void StopUnlisted(HashSet<string> keep) {
            foreach (var root in s.Store.Roots.ToList()) {
                if (root.Kind != RootKind.External || (!root.Watch && !root.Configured) || keep.Contains(root.Id)) continue;
                try {
                    s.Registry.Unwatch(root.Id);
                }
                catch (Exception e) when (e is System.IO.IOException or UnauthorizedAccessException) {
                    s.Log($"Watched folders: could not stop watching a folder: {e.Message}");
                }
                s.Importer.Forget(root.Id);
            }
        }

        static LibraryRootSetting Copy(LibraryRootSetting o, string id) => new() {
            id = id,
            path = o.path,
            label = o.label,
            enabled = o.enabled,
            watch = o.watch,
            recursive = o.recursive,
            gameFrom = o.gameFrom,
            fixedGame = o.fixedGame,
            stableSeconds = o.stableSeconds,
        };

        // one Run for each external folder of the store that is watched, or that holds items (to say whether they are there)
        void RefreshRuns(DateTime now) {
            var roots = s.Store.Roots.Where(r => r.Kind == RootKind.External && !string.IsNullOrEmpty(r.Path)).ToList();
            var withItems = s.ReconcileReferenceRoots
                ? new HashSet<string>(s.Store.Items.Select(i => i.RootId), StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var closing = new List<IFolderWatcher>();
            var forget = new List<string>();
            lock (gate) {
                var wanted = new HashSet<string>(StringComparer.Ordinal);
                var interval = TimeSpan.FromMinutes(intervalMinutes);
                foreach (var root in roots) {
                    if (!root.Watch && !withItems.Contains(root.Id)) continue;
                    wanted.Add(root.Id);
                    if (!runs.TryGetValue(root.Id, out var run)) {
                        run = new Run { Id = root.Id, NextScanUtc = now, RequestDueUtc = now };
                        runs[root.Id] = run;
                    }
                    bool moved = !string.Equals(run.Path, root.Path, StringComparison.Ordinal) || run.Recursive != root.Recursive || run.Enabled != root.Enabled || run.Watched != root.Watch;
                    run.Path = root.Path;
                    run.Recursive = root.Recursive;
                    run.Enabled = root.Enabled;
                    bool becameWatched = root.Watch && !run.Watched;
                    run.Watched = root.Watch;
                    if (moved) {
                        TakeWatcher(run, closing);
                        run.WatcherState = "off";
                        run.WatcherNote = null;
                        // what changed about a folder (new, resumed, now watched) is looked at soon
                        if (becameWatched || run.Enabled) AskForScan(run, now, TimeSpan.Zero);
                        changedOwed = true;
                    }
                    // a shorter interval does not wait for the old one to run out
                    var latest = (run.LastScanEndUtc == DateTime.MinValue ? now : run.LastScanEndUtc) + interval;
                    if (run.NextScanUtc > latest && run.OfflineStreak == 0) run.NextScanUtc = latest;
                }
                foreach (var gone in runs.Keys.Where(k => !wanted.Contains(k)).ToList()) {
                    TakeWatcher(runs[gone], closing);
                    runs[gone].Watched = false;
                    runs.Remove(gone);
                    forget.Add(gone);
                    changedOwed = true;
                }
            }
            foreach (string id in forget) s.Importer.Forget(id);
            foreach (var w in closing) CloseWatcher(w);
        }

        // ---------------------------------------------------------------- scanning

        DateTime DueAt(Run run) {
            var due = run.NextScanUtc;
            if (run.RequestDueUtc is { } asked && asked < due) due = asked;
            if (run.HintLastUtc is { } last && run.HintFirstUtc is { } first) {
                var hint = last + t.Debounce;
                if (first + t.MaxHintWait < hint) hint = first + t.MaxHintWait;
                if (run.LastScanEndUtc != DateTime.MinValue && run.LastScanEndUtc + t.MinHintGap > hint) hint = run.LastScanEndUtc + t.MinHintGap;
                if (hint < due) due = hint;
            }
            return due;
        }

        bool ScanOneDue(DateTime now, CancellationToken cancel) {
            Run next;
            lock (gate) {
                next = runs.Values.Where(r => DueAt(r) <= now).OrderBy(DueAt).ThenBy(r => r.Id, StringComparer.Ordinal).FirstOrDefault();
                if (next == null) return false;
                next.Scanning = true;
                // what arrives from now on asks for another scan
                next.RequestDueUtc = null;
                next.HintFirstUtc = next.HintLastUtc = null;
            }
            ExternalReconcileResult result = null;
            string error = null;
            try {
                result = s.Reconciler.Reconcile(next.Id, cancel);
            }
            catch (OperationCanceledException) {
                lock (gate) next.Scanning = false;
                throw;
            }
            catch (Exception e) {
                error = Bound(e.GetType().Name + ": " + e.Message);
                s.Log($"Watched folders: the scan failed: {error}");
            }
            var end = s.Clock();
            bool items = false;
            lock (gate) {
                next.Scanning = false;
                next.Scans++;
                next.LastScanEndUtc = end;
                changedOwed = true;
                if (error != null) {
                    next.LastError = error;
                    next.NextScanUtc = end + t.FailureRetry;
                }
                else {
                    next.LastError = null;
                    next.OfflineStreak = result.RootOffline ? next.OfflineStreak + 1 : 0;
                    var interval = TimeSpan.FromMinutes(intervalMinutes);
                    var again = interval;
                    if (result.RootOffline) {
                        var step = t.OfflineBackoff[Math.Min(next.OfflineStreak - 1, t.OfflineBackoff.Length - 1)];
                        again = step < interval ? step : interval;
                    }
                    next.NextScanUtc = end + again;
                    next.Last = new WatchScanCounts {
                        Unchanged = result.Unchanged,
                        New = result.New.Count,
                        Changed = result.Changed.Count,
                        Restored = result.Restored,
                        MarkedMissing = result.MarkedMissing,
                        Uncertain = result.Uncertain,
                        Known = result.Known,
                        Incomplete = result.ScanIncomplete,
                    };
                    items = result.MarkedMissing > 0 || result.Restored > 0 || result.Modified > 0 || result.Reconnected || result.RootOffline;
                }
            }
            if (result != null) {
                if (result.RootOffline) {
                    // nothing of it is read while it is not there
                    s.Importer.Forget(next.Id);
                    DropWatcher(next, "off", null);
                }
                else {
                    if (next.Watched && next.Enabled) s.Importer.Offer(result);
                    EnsureWatcher(next);
                }
                if (result.Reconnected) s.Log("Watched folders: a folder that was not there is back");
            }
            if (items) lock (gate) itemsChangedOwed = true;
            return true;
        }

        // ---------------------------------------------------------------- the watchers

        void EnsureWatcher(Run run) {
            IFolderWatcher old = null;
            string path;
            bool recursive;
            int generation;
            lock (gate) {
                if (disposed || !run.Watched || !run.Enabled) return;
                if (run.Watcher != null && !run.WatcherDead) return;
                old = run.Watcher;
                run.Watcher = null;
                run.WatcherDead = false;
                generation = ++run.WatcherGeneration;
                path = run.Path;
                recursive = run.Recursive;
            }
            if (old != null) CloseWatcher(old);
            IFolderWatcher made = null;
            string note = null;
            try {
                made = s.Watchers.Create(path, recursive, name => Hint(run, generation), why => Failed(run, generation, why));
            }
            catch (Exception e) when (e is not OperationCanceledException) {
                note = Bound(e.GetType().Name);
                s.Log($"Watched folders: no watcher for a folder, the periodic scan is all there is ({note})");
            }
            bool keep;
            lock (gate) {
                keep = made != null && !disposed && run.WatcherGeneration == generation;
                if (keep) {
                    run.Watcher = made;
                    run.WatcherState = "active";
                    run.WatcherNote = null;
                }
                else if (made == null) {
                    run.WatcherState = "unavailable";
                    run.WatcherNote = note;
                }
                changedOwed = true;
            }
            if (!keep && made != null) CloseWatcher(made);
        }

        // the watcher was kept from the run, to be closed outside the lock
        void DropWatcher(Run run, string state, string note) {
            var closing = new List<IFolderWatcher>();
            lock (gate) {
                TakeWatcher(run, closing);
                run.WatcherState = state;
                run.WatcherNote = note;
            }
            foreach (var w in closing) CloseWatcher(w);
        }

        // under the lock: the run lets go of its watcher (the caller closes it once the lock is free)
        static void TakeWatcher(Run run, List<IFolderWatcher> into) {
            run.WatcherGeneration++;
            if (run.Watcher != null) into.Add(run.Watcher);
            run.Watcher = null;
            run.WatcherDead = false;
        }

        void CloseWatcher(IFolderWatcher watcher) {
            try {
                watcher.Dispose();
            }
            catch (Exception e) {
                s.Log($"Watched folders: a watcher did not close cleanly: {e.GetType().Name}");
            }
        }

        // an event: only noted (a time), and the thread is woken. No work here
        void Hint(Run run, int generation) {
            var now = s.Clock();
            lock (gate) {
                if (disposed || run.WatcherGeneration != generation) return;
                run.HintFirstUtc ??= now;
                run.HintLastUtc = now;
            }
            wake.Set();
        }

        // the watcher failed (its buffer overflowed, the folder went away): a complete scan is asked for, and the watcher is made again after it
        void Failed(Run run, int generation, string why) {
            var now = s.Clock();
            lock (gate) {
                if (disposed || run.WatcherGeneration != generation) return;
                run.WatcherDead = true;
                run.WatcherState = "unavailable";
                run.WatcherNote = Bound(why);
                var due = now + t.Debounce;
                if (run.RequestDueUtc == null || due < run.RequestDueUtc) run.RequestDueUtc = due;
                changedOwed = true;
            }
            wake.Set();
        }

        // ---------------------------------------------------------------- bringing files in

        bool ImportOne(CancellationToken cancel) {
            bool worked = false;
            if (s.Importer.Waiting > 0) {
                foreach (var report in s.Importer.Poll()) {
                    Count(report);
                    worked = true;
                }
            }
            var step = s.Importer.Step(cancel);
            switch (step.Outcome) {
                case WatchOutcome.Idle:
                case WatchOutcome.Paused:
                case WatchOutcome.Deferred:
                    return worked;
            }
            Count(step);
            return true;
        }

        void Count(WatchStepResult result) {
            lock (gate) {
                switch (result.Outcome) {
                    case WatchOutcome.Imported: imported++; itemsChangedOwed = true; break;
                    case WatchOutcome.Relinked: relinked++; itemsChangedOwed = true; break;
                    case WatchOutcome.Touched: touched++; itemsChangedOwed = true; break;
                    case WatchOutcome.Duplicate: duplicates++; break;
                    case WatchOutcome.GaveUp: gaveUp++; break;
                }
                changedOwed = true;
            }
            if (result.Outcome is WatchOutcome.Imported or WatchOutcome.Relinked or WatchOutcome.Touched or WatchOutcome.Duplicate or WatchOutcome.GaveUp) {
                try {
                    s.OnResult?.Invoke(result);
                }
                catch (Exception e) when (e is not OperationCanceledException) {
                    s.Log($"Watched folders: the notice of a result failed: {e.Message}");
                }
            }
        }

        // ---------------------------------------------------------------- telling the interface

        void Notify(DateTime now) {
            bool changed, items;
            lock (gate) {
                if (!changedOwed) return;
                if (now - lastNotifyUtc < t.NotifyGap) return;
                changed = changedOwed;
                items = itemsChangedOwed;
                changedOwed = itemsChangedOwed = false;
                lastNotifyUtc = now;
            }
            if (!changed) return;
            try {
                s.OnChanged?.Invoke(items);
            }
            catch (Exception e) when (e is not OperationCanceledException) {
                s.Log($"Watched folders: the notice of a change failed: {e.Message}");
            }
        }

        // how long until something is due
        TimeSpan NextWait(DateTime now) {
            var wait = t.ConfigPoll;
            lock (gate) {
                foreach (var run in runs.Values) {
                    var until = DueAt(run) - now;
                    if (until < wait) wait = until;
                }
                if (changedOwed) {
                    var until = lastNotifyUtc + t.NotifyGap - now;
                    if (until < wait) wait = until;
                }
            }
            if ((s.Importer.Waiting > 0 || s.Importer.Ready > 0) && t.WorkPoll < wait) wait = t.WorkPoll;
            return wait;
        }

        // ---------------------------------------------------------------- what is said about it

        public WatchStatus Status() {
            var roots = s.Store.Roots;
            var items = s.Store.Items;
            var counts = new Dictionary<string, (int All, int Missing, int References)>(StringComparer.Ordinal);
            foreach (var item in items) {
                counts.TryGetValue(item.RootId ?? "", out var c);
                counts[item.RootId ?? ""] = (c.All + 1, c.Missing + (item.State == ItemState.Missing ? 1 : 0), c.References + (item.ImportMode == "reference" ? 1 : 0));
            }
            var status = new WatchStatus { Waiting = s.Importer.Waiting, Ready = s.Importer.Ready };
            int references = 0;
            lock (gate) {
                status.Running = started && !disposed;
                status.Functional = started && !disposed && prepared && consecutiveFaults < 5 && (thread == null || thread.IsAlive);
                status.Paused = paused;
                status.IntervalMinutes = intervalMinutes;
                status.Imported = imported;
                status.Relinked = relinked;
                status.Touched = touched;
                status.Duplicates = duplicates;
                status.GaveUp = gaveUp;
                foreach (var root in roots.Where(r => r.Kind == RootKind.External && !string.IsNullOrEmpty(r.Path)).OrderBy(r => r.Id, StringComparer.Ordinal)) {
                    runs.TryGetValue(root.Id, out var run);
                    counts.TryGetValue(root.Id, out var c);
                    // a folder the user keeps in the list without watching it is shown like one that is watched (it has a name and a
                    // path to give back); one that only holds imported items is only counted
                    bool kept = !root.Watch && unwatchedKept.Contains(root.Id);
                    bool shown = root.Watch || kept;
                    if (!shown) {
                        if (c.All == 0) continue;
                        if (++references > t.MaxReferenceRootsInStatus) continue;
                    }
                    var entry = new WatchRootStatus {
                        Id = root.Id,
                        Kind = root.Watch ? "watched" : kept ? "unwatched" : "reference",
                        Label = shown ? root.Label : null,
                        Path = shown ? root.Path : null,
                        Enabled = root.Enabled,
                        Recursive = root.Recursive,
                        GameFrom = shown ? root.GameFrom : null,
                        FixedGame = shown ? root.FixedGame : null,
                        StableSeconds = root.StableSeconds,
                        LastScanUtc = root.LastScanUtc,
                        Items = c.All,
                        Missing = c.Missing,
                        References = c.References,
                        Watcher = run?.WatcherState ?? "off",
                        WatcherNote = run?.WatcherNote,
                        LastError = run?.LastError,
                        ScanQueued = run?.RequestDueUtc != null,
                        Scans = run?.Scans ?? 0,
                        NextScanUtc = run == null ? null : run.NextScanUtc,
                        Scan = run?.Last,
                        LastScanComplete = run?.Last != null && !run.Last.Incomplete,
                        State = run is { Scanning: true } ? "scanning" : root.State == RootState.Offline ? "offline" : kept ? "unwatched" : root.Watch && !root.Enabled ? "disabled" : "online",
                    };
                    status.Roots.Add(entry);
                }
                status.ReferenceRootsTotal = references;
                // the folders of the settings that are not watched: what is wrong with each
                foreach (var no in rejected) {
                    status.Roots.Add(new WatchRootStatus {
                        Id = no.Id,
                        Kind = no.Setting.watch ? "watched" : "unwatched",
                        Label = BoundText(no.Setting.label, RootRegistry.MaxLabelLength),
                        Path = BoundText(no.Setting.path, 1024),
                        State = "rejected",
                        Enabled = no.Setting.enabled,
                        Recursive = no.Setting.recursive,
                        GameFrom = no.Setting.gameFrom,
                        StableSeconds = no.Setting.stableSeconds,
                        Rejection = no.Validation.Rejection.ToString(),
                        Detail = Bound(no.Validation.Detail),
                        Watcher = "off",
                    });
                }
            }
            return status;
        }

        public bool IsKnown(string rootId) {
            lock (gate) return runs.ContainsKey(rootId);
        }

        // a text that goes to the interface: short, one line, nothing that is not printable
        public static string Bound(string text) => BoundText(text, 200);

        static string BoundText(string text, int max) {
            if (string.IsNullOrEmpty(text)) return null;
            var chars = text.Where(c => !char.IsControl(c)).Take(max).ToArray();
            return new string(chars);
        }
    }
}