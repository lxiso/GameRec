using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    sealed class FakeWatcher : IFolderWatcher {
        public string Path;
        public bool Recursive;
        public Action<string> Changed;
        public Action<string> Failed;
        public volatile bool Disposed;
        public Action OnDispose;

        public void Dispose() {
            OnDispose?.Invoke();
            Disposed = true;
        }
    }

    sealed class FakeWatcherFactory : IFolderWatcherFactory {
        public List<FakeWatcher> Made { get; } = new();
        public bool Fail;
        public Action<FakeWatcher> OnCreate;

        public IFolderWatcher Create(string path, bool recursive, Action<string> changed, Action<string> failed) {
            if (Fail) throw new IOException("no more watches");
            var watcher = new FakeWatcher { Path = path, Recursive = recursive, Changed = changed, Failed = failed };
            OnCreate?.Invoke(watcher);
            lock (Made) Made.Add(watcher);
            return watcher;
        }

        public List<FakeWatcher> Live {
            get {
                lock (Made) return Made.Where(w => !w.Disposed).ToList();
            }
        }
    }

    sealed class ThrowingProbe : IRootProbe {
        public bool Throw = true;
        public bool IsAvailable(string path) => Throw ? throw new InvalidOperationException("the probe broke") : Directory.Exists(path);
    }

    // the whole of E3.6b1 around a folder on the disk: the library of the tests, the settings, the recorder, the interface,
    // and a clock the test moves. The scheduler is driven with Tick (no thread) unless a test starts it
    sealed class HostEnv : IDisposable {
        public ImportEnv Env { get; } = new();
        public string Obs => Path.Combine(Env.Base, "Gravador");
        public string Obs2 => Path.Combine(Env.Base, "Outro");
        public FakeRootProbe Probe { get; } = new();
        public FakeWatcherFactory Watchers { get; } = new();
        public LibrarySettings Settings { get; } = new();
        public List<(string Message, string Data)> Sent { get; } = new();
        public WatchService Service { get; }
        public int Prepared;
        public Exception PrepareFails;
        public Func<LibrarySettings> ReadHook;
        public bool SaveSucceeds = true;
        public int Saves;

        public HostEnv(Action<WatchServiceOptions> tune = null, WatchTimings timings = null, bool realClock = false, IRootProbe probe = null) {
            Directory.CreateDirectory(Obs);
            var options = new WatchServiceOptions {
                Store = Env.Store,
                Import = Env.Import,
                Prepare = () => {
                    Interlocked.Increment(ref Prepared);
                    if (PrepareFails != null) throw PrepareFails;
                },
                ReadSettings = () => ReadHook != null ? ReadHook() : Settings,
                UpdateSettings = change => {
                    if (!SaveSucceeds) return false;
                    lock (Settings) change(Settings);
                    Saves++;
                    return true;
                },
                LibraryFolder = () => Env.Lib,
                ReservedFolders = () => [Path.Combine(Env.Base, "cfg")],
                IsRecording = () => Env.Recording,
                IsBeingRecorded = Env.Services.IsBeingRecorded,
                Send = (message, data) => { lock (Sent) Sent.Add((message, data)); },
                Log = line => { lock (Env.Log) Env.Log.Add(line); },
                Clock = realClock ? () => DateTime.UtcNow : () => Env.Now,
                Probe = probe ?? Probe,
                Files = Env.Files,
                Inspector = Env.Inspector,
                Watchers = Watchers,
                Timings = timings ?? new WatchTimings(),
            };
            tune?.Invoke(options);
            Service = new WatchService(options);
        }

        public WatchScheduler Scheduler => Service.Scheduler;

        public LibraryRootSetting AddRoot(string path = null, Action<LibraryRootSetting> tune = null) {
            var setting = new LibraryRootSetting { path = path ?? Obs, watch = true };
            tune?.Invoke(setting);
            lock (Settings) Settings.roots.Add(setting);
            Service.Reconfigure();
            return setting;
        }

        public string Put(string rel, int size = 4000, int seed = 1, string folder = null) {
            string full = Path.Combine(folder ?? Obs, rel.Replace('/', Path.DirectorySeparatorChar));
            return Env.Put(Path.GetDirectoryName(full), Path.GetFileName(full), size, seed);
        }

        // turns until nothing is left to do now
        public int Drive() {
            for (int n = 0; n < 500; n++) {
                if (!Scheduler.Tick().Worked) return n;
            }
            throw new InvalidOperationException("the scheduler never became idle");
        }

        public int Pass(double seconds) {
            Env.Now = Env.Now.AddSeconds(seconds);
            return Drive();
        }

        public WatchRootStatus Root(string id = null) {
            var status = Scheduler.Status();
            return id == null ? status.Roots.First(r => r.Kind == "watched") : status.Roots.First(r => r.Id == id);
        }

        public int Scans => Scheduler.Status().Roots.Where(r => r.Kind == "watched").Sum(r => r.Scans);

        public FakeWatcher LiveWatcher => Watchers.Live.Single();

        public List<string> Messages(string name) {
            lock (Sent) return Sent.Where(m => m.Message == name).Select(m => m.Data).ToList();
        }

        public static bool Wait(Func<bool> condition, int seconds = 15) {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until) {
                if (condition()) return true;
                Thread.Sleep(20);
            }
            return condition();
        }

        public void Dispose() {
            Service.Dispose();
            Env.Dispose();
        }
    }

    public class WatchLifecycleTests {
        [Fact]
        public void Opening_the_library_registers_the_folder_scans_it_and_brings_in_what_is_stable() {
            using var h = new HostEnv();
            h.Put("Jogo/a.mp4");
            h.AddRoot();

            h.Drive();

            Assert.Equal(1, h.Prepared);
            var root = Assert.Single(h.Env.Store.Roots, r => r.Kind == RootKind.External);
            Assert.True(root.Watch);
            Assert.Equal(1, h.Scans);
            // it was only seen: nothing is read from a file that may still be written
            Assert.Empty(h.Env.Store.Items);
            Assert.Empty(h.Env.Probe.Calls);

            h.Pass(6);

            var item = Assert.Single(h.Env.Store.Items);
            Assert.Equal("Jogo", item.Game);
            Assert.Equal("reference", item.ImportMode);
            var watcher = h.LiveWatcher;
            Assert.True(watcher.Recursive);
            Assert.Equal(h.Obs, watcher.Path);
            Assert.Equal("active", h.Root().Watcher);
            Assert.NotEmpty(h.Messages("RootsState"));
            Assert.NotEmpty(h.Messages("LibraryChanged"));
        }

        [Fact]
        public void The_periodic_scan_is_the_source_of_truth_when_the_watcher_says_nothing() {
            using var h = new HostEnv();
            h.AddRoot();
            h.Drive();
            Assert.Equal(1, h.Scans);

            h.Put("late.mp4");
            h.Pass(299);
            Assert.Equal(1, h.Scans);

            h.Pass(2);
            Assert.Equal(2, h.Scans);
            h.Pass(6);
            Assert.Single(h.Env.Store.Items);
        }

        [Fact]
        public void The_interval_comes_from_the_settings_and_a_shorter_one_does_not_wait_for_the_old_one() {
            using var h = new HostEnv();
            h.Settings.watchIntervalMinutes = 20;
            h.AddRoot();
            h.Drive();
            h.Pass(61);
            Assert.Equal(1, h.Scans);

            h.Settings.watchIntervalMinutes = 1;
            h.Service.Reconfigure();
            h.Drive();
            h.Pass(2);

            Assert.Equal(2, h.Scans);
            Assert.Equal(1, h.Scheduler.Status().IntervalMinutes);
            // a value that is not one is the default, and a huge one is cut
            h.Settings.watchIntervalMinutes = -3;
            h.Service.Reconfigure();
            h.Drive();
            Assert.Equal(5, h.Scheduler.Status().IntervalMinutes);
            h.Settings.watchIntervalMinutes = int.MaxValue;
            h.Service.Reconfigure();
            h.Drive();
            Assert.Equal(WatchTimings.MaxIntervalMinutes, h.Scheduler.Status().IntervalMinutes);
        }

        [Fact]
        public void A_burst_of_events_is_one_scan_after_one_second_without_events() {
            using var h = new HostEnv();
            h.AddRoot();
            h.Put("a.mp4");
            h.Drive();
            h.Pass(6);
            int before = h.Scans;
            var watcher = h.LiveWatcher;

            for (int i = 0; i < 200; i++) watcher.Changed("clip" + i + ".mp4");
            h.Drive();
            Assert.Equal(before, h.Scans);
            h.Pass(0.5);
            Assert.Equal(before, h.Scans);
            h.Pass(0.6);
            Assert.Equal(before + 1, h.Scans);
            // and it is over: no second scan for the same burst
            h.Pass(3);
            Assert.Equal(before + 1, h.Scans);
        }

        [Fact]
        public void Events_that_never_stop_do_not_hold_the_scan_forever_nor_make_one_for_each_event() {
            using var h = new HostEnv();
            h.AddRoot();
            h.Drive();
            h.Pass(6);
            int before = h.Scans;
            var watcher = h.LiveWatcher;

            for (int i = 0; i < 120; i++) {
                watcher.Changed("recording.mp4");
                h.Pass(0.5);
            }

            int scans = h.Scans - before;
            Assert.InRange(scans, 4, 8);
        }

        [Fact]
        public void An_event_about_something_that_is_not_a_video_is_not_a_reason_to_scan() {
            Assert.True(WatchHints.IsRelevant("a.mp4"));
            Assert.True(WatchHints.IsRelevant("sub/B.MKV"));
            Assert.True(WatchHints.IsRelevant("clip.part.mp4"));
            // the file that is written under this name is of no use until it is renamed, and the rename is an event
            Assert.False(WatchHints.IsRelevant("clip.mp4.part"));
            Assert.True(WatchHints.IsRelevant("NewFolder"));
            Assert.True(WatchHints.IsRelevant(null));
            Assert.False(WatchHints.IsRelevant("notes.txt"));
            Assert.False(WatchHints.IsRelevant("sub/thumb.jpg"));
        }

        [Fact]
        public void An_error_of_the_watcher_asks_for_a_full_scan_and_a_new_watcher() {
            using var h = new HostEnv();
            h.AddRoot();
            h.Drive();
            h.Pass(6);
            int before = h.Scans;
            var first = h.LiveWatcher;

            first.Failed("InternalBufferOverflowException");
            Assert.Equal("unavailable", h.Root().Watcher);
            h.Drive();
            Assert.Equal(before, h.Scans);
            h.Pass(1.1);

            Assert.Equal(before + 1, h.Scans);
            Assert.True(first.Disposed);
            Assert.Equal(2, h.Watchers.Made.Count);
            Assert.Equal("active", h.Root().Watcher);
            // what the old one says now is nothing
            first.Changed("x.mp4");
            first.Failed("late");
            h.Pass(10);
            Assert.Equal(before + 1, h.Scans);
        }

        [Fact]
        public void A_watcher_that_cannot_be_made_leaves_the_periodic_scan_and_says_so() {
            using var h = new HostEnv();
            h.Watchers.Fail = true;
            h.Put("a.mp4");
            h.AddRoot();

            h.Drive();
            h.Pass(6);

            Assert.Single(h.Env.Store.Items);
            var root = h.Root();
            Assert.Equal("unavailable", root.Watcher);
            Assert.Equal("IOException", root.WatcherNote);
            Assert.Empty(h.Watchers.Made);

            // when it can be made, the next scan makes it
            h.Watchers.Fail = false;
            h.Pass(301);
            Assert.Equal("active", h.Root().Watcher);
        }

        [Fact]
        public void Nothing_is_scanned_or_imported_while_recording_and_it_goes_on_when_the_recording_ends() {
            using var h = new HostEnv();
            h.Put("a.mp4");
            h.Env.Recording = true;
            h.AddRoot();

            h.Drive();
            h.Pass(400);

            Assert.Equal(0, h.Probe.Calls);
            Assert.Equal(0, h.Scans);
            Assert.True(h.Scheduler.Status().Paused);
            Assert.Equal(new WatchTimings().PausedPoll, h.Scheduler.Tick().Wait);
            Assert.Empty(h.Env.Store.Items);
            // the folder is registered (nothing is read to do it), and an event in the meantime scans nothing
            Assert.Single(h.Env.Store.Roots, r => r.Kind == RootKind.External && r.Watch);

            h.Env.Recording = false;
            h.Drive();
            Assert.False(h.Scheduler.Status().Paused);
            Assert.Equal(1, h.Scans);
            h.Pass(6);
            Assert.Single(h.Env.Store.Items);
        }

        [Fact]
        public void A_recording_that_starts_while_files_wait_stops_the_import_until_it_ends() {
            using var h = new HostEnv();
            h.Put("a.mp4");
            h.AddRoot();
            h.Drive();
            Assert.Equal(1, h.Importer().Waiting);

            h.Env.Recording = true;
            h.Pass(60);
            Assert.Empty(h.Env.Store.Items);
            Assert.Empty(h.Env.Probe.Calls);

            h.Env.Recording = false;
            h.Pass(1);
            Assert.Single(h.Env.Store.Items);
        }

        [Fact]
        public void The_pause_follows_the_setting_of_the_import() {
            using var h = new HostEnv();
            h.Settings.import.pauseWhileRecording = false;
            h.Env.Settings.pauseWhileRecording = false;
            h.Put("a.mp4");
            h.Env.Recording = true;
            h.AddRoot();

            h.Drive();
            h.Pass(6);

            Assert.Equal(1, h.Scans);
            Assert.Single(h.Env.Store.Items);
        }

        [Fact]
        public void A_folder_that_goes_offline_is_looked_at_with_a_backoff_and_comes_back_without_importing_again() {
            using var h = new HostEnv();
            h.Put("a.mp4");
            h.AddRoot();
            h.Drive();
            h.Pass(6);
            var id = Assert.Single(h.Env.Store.Items).Id;
            Assert.Single(h.Watchers.Live);

            h.Probe.Down.Add(h.Obs);
            h.Pass(301);

            var root = h.Root();
            Assert.Equal("offline", root.State);
            Assert.Equal(RootState.Offline, h.Env.Store.FindRoot(root.Id).State);
            Assert.Equal(ItemState.Offline, Availability.Effective(h.Env.Store.Find(id), h.Env.Store.Roots));
            Assert.Empty(h.Watchers.Live);
            int scans = h.Scans;
            // not looked at again at once: 30 seconds, then a minute
            h.Pass(10);
            Assert.Equal(scans, h.Scans);
            h.Pass(21);
            Assert.Equal(scans + 1, h.Scans);
            h.Pass(40);
            Assert.Equal(scans + 1, h.Scans);
            h.Pass(25);
            Assert.Equal(scans + 2, h.Scans);

            h.Probe.Down.Clear();
            h.Pass(121);

            Assert.Equal("online", h.Root().State);
            Assert.Equal(id, Assert.Single(h.Env.Store.Items).Id);
            Assert.Equal(ItemState.Ok, Availability.Effective(h.Env.Store.Find(id), h.Env.Store.Roots));
            Assert.Single(h.Watchers.Live);
            // and the new files are brought in again
            h.Put("b.mp4", 5000, 2);
            h.Scheduler.RequestScan(null);
            h.Pass(6);
            h.Pass(6);
            Assert.Equal(2, h.Env.Store.Items.Count);
        }

        [Fact]
        public void A_scan_that_fails_is_told_and_tried_again_later_and_the_turn_does_not_throw() {
            var probe = new ThrowingProbe();
            using var h = new HostEnv(probe: probe);
            h.AddRoot();

            h.Drive();

            var root = h.Root();
            Assert.Contains("InvalidOperationException", root.LastError);
            Assert.Equal(1, h.Scans);
            h.Pass(30);
            Assert.Equal(1, h.Scans);
            probe.Throw = false;
            h.Pass(31);
            Assert.Equal(2, h.Scans);
            Assert.Null(h.Root().LastError);
        }

        [Fact]
        public void The_main_folder_and_the_references_are_kept_and_the_references_are_checked() {
            using var h = new HostEnv();
            string inLibrary = h.Env.Put(Path.Combine(h.Env.Lib, "Jogo"), "2026-01-01-ses.mp4", 4000, 9);
            LibraryIndexer.Reconcile(h.Env.Store, LibraryIndexer.MainRootId, RootKind.Library, h.Env.Lib, h.Env.Now, TimeZoneInfo.Utc, null, _ => { });
            var mainBefore = h.Env.Store.Items.Single();
            // a file imported by reference from a folder that is not watched
            string referenced = h.Env.Put(h.Env.Src, "ref.mp4", 4000, 3);
            var report = h.Env.Import.Commit(h.Env.Commit(ImportMode.Reference, referenced), null, default);
            Assert.Equal(1, report.Imported);
            h.Probe.Calls = 0;

            h.Drive();
            File.Delete(referenced);
            h.Pass(301);

            var reference = h.Env.Store.Items.Single(i => i.ImportMode == "reference");
            Assert.Equal(ItemState.Missing, reference.State);
            // the recordings folder is not an external root: nothing of it is touched
            Assert.Equal(ItemState.Ok, h.Env.Store.Find(mainBefore.Id).State);
            Assert.Equal(h.Env.Store.Find(mainBefore.Id).MtimeUtc, mainBefore.MtimeUtc);
            var status = h.Scheduler.Status();
            var refRoot = Assert.Single(status.Roots, r => r.Kind == "reference");
            Assert.Equal(1, refRoot.Missing);
            // a folder that only reads is not given as a path to the interface
            Assert.Null(refRoot.Path);
            Assert.True(File.Exists(inLibrary));

            h.Env.Put(h.Env.Src, "ref.mp4", 4000, 3);
            h.Pass(301);
            Assert.Equal(ItemState.Ok, h.Env.Store.Find(reference.Id).State);
        }

        [Fact]
        public void A_library_that_cannot_be_opened_is_tried_again_and_nothing_is_scanned_before() {
            using var h = new HostEnv();
            h.PrepareFails = new IOException("disk");
            h.AddRoot();

            var first = h.Scheduler.Tick();
            Assert.False(first.Worked);
            Assert.Equal(new WatchTimings().PrepareRetry, first.Wait);
            Assert.Equal(0, h.Probe.Calls);
            h.Pass(10);
            Assert.Equal(1, h.Prepared);

            h.PrepareFails = null;
            h.Pass(25);
            Assert.Equal(2, h.Prepared);
            Assert.Equal(1, h.Scans);
        }

        [Fact]
        public void Reconfiguring_registers_and_stops_folders_without_losing_what_they_hold() {
            using var h = new HostEnv();
            Directory.CreateDirectory(h.Obs2);
            h.Put("a.mp4");
            var first = h.AddRoot();
            h.Drive();
            h.Pass(6);
            string firstId = h.Root().Id;
            Assert.Single(h.Env.Store.Items);

            // a second folder
            h.Put("b.mp4", 5000, 2, h.Obs2);
            h.AddRoot(h.Obs2);
            h.Drive();
            h.Pass(6);
            Assert.Equal(2, h.Env.Store.Items.Count);
            Assert.Equal(2, h.Watchers.Live.Count);

            // paused by the user: no watcher, nothing new, still said to be there
            first.enabled = false;
            h.Service.Reconfigure();
            h.Drive();
            h.Put("c.mp4", 6000, 3);
            h.Pass(400);
            Assert.Equal(2, h.Env.Store.Items.Count);
            Assert.Equal("disabled", h.Root(firstId).State);
            Assert.Single(h.Watchers.Live);

            first.enabled = true;
            h.Service.Reconfigure();
            h.Drive();
            h.Pass(6);
            Assert.Equal(3, h.Env.Store.Items.Count);
            Assert.Equal(2, h.Watchers.Live.Count);

            // taken out of the settings: not watched, its watcher closed, its items stay
            lock (h.Settings) h.Settings.roots.Remove(first);
            h.Service.Reconfigure();
            h.Drive();

            Assert.False(h.Env.Store.FindRoot(firstId).Watch);
            Assert.Single(h.Watchers.Live);
            Assert.Equal(3, h.Env.Store.Items.Count);
            Assert.Equal("reference", h.Root(firstId).Kind);
            Assert.Equal(0, h.Importer().Waiting);
            // nothing is deleted from the folder
            Assert.True(File.Exists(Path.Combine(h.Obs, "a.mp4")));
        }

        [Fact]
        public void Settings_that_changed_without_a_message_are_read_again_after_the_poll() {
            using var h = new HostEnv();
            h.Drive();
            lock (h.Settings) h.Settings.roots.Add(new LibraryRootSetting { path = h.Obs, watch = true });
            h.Drive();
            Assert.DoesNotContain(h.Env.Store.Roots, r => r.Watch);

            h.Pass(31);

            Assert.Contains(h.Env.Store.Roots, r => r.Watch);
        }

        [Fact]
        public void A_folder_that_is_wrong_in_the_settings_is_said_to_be_and_does_not_stop_the_others() {
            using var h = new HostEnv();
            Directory.CreateDirectory(h.Obs2);
            h.AddRoot(h.Obs);
            h.AddRoot(Path.Combine(h.Obs, "dentro"), s => Directory.CreateDirectory(s.path));
            h.AddRoot(h.Obs2, s => s.id = "mesmo");
            h.AddRoot(Path.Combine(h.Env.Base, "nao-existe"));
            h.AddRoot(h.Env.Lib);
            h.AddRoot("relativo");
            h.AddRoot(h.Obs, s => s.id = "mesmo");

            h.Drive();

            var roots = h.Scheduler.Status().Roots;
            Assert.Equal(2, roots.Count(r => r.State != "rejected"));
            var rejected = roots.Where(r => r.State == "rejected").ToDictionary(r => r.Path ?? "", r => r.Rejection);
            Assert.Equal(nameof(RootRejection.OverlapsRoot), rejected[Path.Combine(h.Obs, "dentro")]);
            Assert.Equal(nameof(RootRejection.NotFound), rejected[Path.Combine(h.Env.Base, "nao-existe")]);
            Assert.Equal(nameof(RootRejection.OverlapsRecordings), rejected[h.Env.Lib]);
            Assert.Equal(nameof(RootRejection.NotAbsolute), rejected["relativo"]);
        }

        [Fact]
        public void A_folder_that_is_not_there_yet_is_accepted_when_it_appears() {
            using var h = new HostEnv();
            string later = Path.Combine(h.Env.Base, "Depois");
            h.AddRoot(later);
            h.Drive();
            Assert.Equal(nameof(RootRejection.NotFound), h.Root().Rejection);

            Directory.CreateDirectory(later);
            h.Pass(61);
            h.Drive();

            Assert.Equal("online", h.Root().State);
            Assert.Null(h.Root().Rejection);
        }

        [Fact]
        public void A_known_folder_that_is_gone_is_kept_and_its_settings_can_still_change() {
            using var h = new HostEnv();
            var setting = h.AddRoot();
            h.Drive();
            string id = h.Root().Id;
            Directory.Delete(h.Obs);

            setting.stableSeconds = 20;
            h.Service.Reconfigure();
            h.Pass(301);

            Assert.True(h.Env.Store.FindRoot(id).Watch);
            Assert.Equal(20, h.Env.Store.FindRoot(id).StableSeconds);
            Assert.Equal("offline", h.Root(id).State);
        }

        [Fact]
        public void More_folders_than_the_limit_are_not_watched() {
            using var h = new HostEnv();
            for (int i = 0; i < WatchTimings.MaxRoots + 2; i++) {
                string dir = Path.Combine(h.Env.Base, "p" + i);
                Directory.CreateDirectory(dir);
                h.AddRoot(dir);
            }

            h.Drive();

            var roots = h.Scheduler.Status().Roots;
            Assert.Equal(WatchTimings.MaxRoots, roots.Count(r => r.State != "rejected"));
            Assert.Equal(2, roots.Count(r => r.State == "rejected"));
        }

        [Fact]
        public void Changes_are_told_to_the_interface_at_most_once_in_the_gap() {
            using var h = new HostEnv();
            for (int i = 0; i < 4; i++) h.Put("v" + i + ".mp4", 4000 + i, i + 1);
            h.AddRoot();
            h.Drive();
            int states = h.Messages("RootsState").Count;
            h.Pass(6);

            // four imports in the same instant are one notice, and the interface hears of the items once
            Assert.Equal(4, h.Env.Store.Items.Count);
            Assert.Single(h.Messages("LibraryChanged"));
            Assert.True(h.Messages("RootsState").Count - states <= 2);
            // what came after is not lost: it is said when the gap is over
            h.Pass(1.1);
            Assert.Equal(2, h.Messages("LibraryChanged").Count);
            h.Pass(5);
            Assert.Equal(2, h.Messages("LibraryChanged").Count);
        }

        [Fact]
        public void A_sink_that_throws_does_not_break_the_turn() {
            using var h = new HostEnv(o => o.Send = (_, _) => throw new InvalidOperationException("closed"));
            h.Put("a.mp4");
            h.AddRoot();

            h.Drive();
            h.Pass(6);

            Assert.Single(h.Env.Store.Items);
        }

        [Fact]
        public async Task A_watcher_that_waits_for_its_events_when_it_closes_does_not_deadlock_the_scheduler() {
            using var h = new HostEnv();
            var setting = h.AddRoot();
            h.Drive();
            var watcher = h.LiveWatcher;
            // like FileSystemWatcher.Dispose, it waits for the event in flight, and the event wants the lock of the scheduler
            watcher.OnDispose = () => Task.Run(() => watcher.Changed("a.mp4")).Wait(TimeSpan.FromSeconds(10));

            setting.enabled = false;
            h.Service.Reconfigure();
            var turn = Task.Run(() => h.Drive());

            Assert.True(await Task.WhenAny(turn, Task.Delay(TimeSpan.FromSeconds(10))) == turn);
            Assert.True(watcher.Disposed);
        }

        [Fact]
        public void The_importer_forgets_what_waited_for_a_folder_that_is_no_longer_watched() {
            using var h = new HostEnv();
            var setting = h.AddRoot();
            h.Put("a.mp4");
            h.Drive();
            Assert.Equal(1, h.Importer().Waiting);

            lock (h.Settings) h.Settings.roots.Remove(setting);
            h.Service.Reconfigure();
            h.Drive();

            Assert.Equal(0, h.Importer().Waiting);
            h.Pass(10);
            Assert.Empty(h.Env.Store.Items);
        }

        [Fact]
        public void Nothing_is_written_in_the_watched_folder() {
            using var h = new HostEnv();
            h.Put("Jogo/a.mp4");
            h.Put("b.mp4", 5000, 2);
            string before = ImportEnv.Snapshot(h.Obs);
            h.AddRoot();

            h.Drive();
            h.Pass(6);
            h.Pass(301);
            h.Probe.Down.Add(h.Obs);
            h.Pass(301);
            h.Probe.Down.Clear();
            h.Pass(301);

            Assert.Equal(2, h.Env.Store.Items.Count);
            Assert.Equal(before, ImportEnv.Snapshot(h.Obs));
        }
    }

    static class WatchHostExtensions {
        public static WatchedImporter Importer(this HostEnv h) => h.Service.Importer;
    }
}
