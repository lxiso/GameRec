using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    // the retries of the watched folders kept between runs (E3.6b2b2d): what failed, how many times and until when
    public class WatchRetryPersistenceTests {
        static readonly ImportProbeResult Broken = new() { Outcome = ProbeOutcome.NotMedia, Message = "no video stream" };
        static readonly ImportProbeResult Good = new() { Outcome = ProbeOutcome.Ok, DurationSec = 30, Fps = 60, HasVideo = true };

        sealed class Rig : IDisposable {
            public WatchEnv W { get; }
            public WatchRetryStore Retries { get; }
            public WatchedServices Services;
            public WatchedImporter Importer;
            public List<string> Log => W.Env.Log;
            public string RetryFile => Retries.FilePath;

            public Rig(Func<IFileOps> fs = null) {
                string folder = null;
                WatchedServices captured = null;
                // the store is built over the same folder as the library's, with the same clock as everything else
                W = new WatchEnv(s => {
                    folder = Path.Combine(Path.GetTempPath(), "replays-retries-" + Guid.NewGuid().ToString("N"));
                    captured = s;
                });
                Retries = new WatchRetryStore(folder, fs?.Invoke(), () => W.Env.Now, line => W.Env.Log.Add(line));
                Services = captured;
                Services.Retries = Retries;
                Importer = new WatchedImporter(W.Env.Store, W.Env.Import, Services);
                folderToClean = folder;
            }

            readonly string folderToClean;

            // the application is closed and opened again: another importer over the same retries file
            public void Restart() {
                Services.Retries = new WatchRetryStore(Retries.FilePath == null ? null : Path.GetDirectoryName(Retries.FilePath), null, () => W.Env.Now, line => W.Env.Log.Add(line));
                Importer = new WatchedImporter(W.Env.Store, W.Env.Import, Services);
            }

            public int Offer() => Importer.Offer(W.Reconciler.Reconcile(W.RootId));

            // the file is seen, stable, and tried once
            public WatchStepResult Try() {
                Offer();
                W.Advance(6);
                Importer.Poll();
                return Importer.Step();
            }

            public List<RetryRecord> OnDisk() => new WatchRetryStore(Path.GetDirectoryName(RetryFile), null, () => W.Env.Now).Load();

            public void Dispose() {
                W.Dispose();
                try {
                    if (Directory.Exists(folderToClean)) Directory.Delete(folderToClean, true);
                }
                catch (IOException) {
                }
            }
        }

        [Fact]
        public void A_retry_waiting_for_its_time_goes_on_where_it_was_after_a_restart() {
            using var r = new Rig();
            Assert.True(r.W.Watch().Ok);
            string path = r.W.Put("a.mp4");
            r.W.Env.Probe.Answer = _ => Broken;
            Assert.Equal(WatchOutcome.Deferred, r.Try().Outcome);
            Assert.Single(r.W.Env.Probe.Calls);
            var saved = Assert.Single(r.OnDisk());
            Assert.Equal(RetryStates.Retrying, saved.State);
            Assert.Equal(1, saved.Attempts);
            Assert.Equal(nameof(ImportFailure.NotPlayable), saved.Code);

            r.W.Advance(20);
            r.Restart();
            Assert.Equal(1, r.Importer.Retrying);
            // the next scan offers the file; it is not tried before the minute is over
            Assert.Equal(1, r.Offer());
            r.W.Advance(6);
            r.Importer.Poll();
            Assert.Equal(WatchOutcome.Deferred, r.Importer.Step().Outcome);
            Assert.Single(r.W.Env.Probe.Calls);

            // and at its time, it is the second attempt (5 minutes follow), not a new first one
            r.W.Advance(40);
            var again = r.Importer.Step();
            Assert.Equal(WatchOutcome.Deferred, again.Outcome);
            Assert.Equal(2, r.W.Env.Probe.Calls.Count);
            Assert.Equal(2, Assert.Single(r.OnDisk()).Attempts);
            Assert.Equal(r.W.Env.Now.AddMinutes(5), Assert.Single(r.OnDisk()).NotBeforeUtc);
            Assert.True(File.Exists(path));
        }

        [Fact]
        public void A_file_given_up_is_not_started_again_by_a_restart_and_a_changed_one_is()  {
            using var r = new Rig();
            Assert.True(r.W.Watch().Ok);
            string path = r.W.Put("a.mp4");
            r.W.Env.Probe.Answer = _ => Broken;
            r.Try();
            foreach (double minutes in new[] { 1, 5, 15 }) {
                r.W.Advance(minutes * 60);
                r.Importer.Step();
            }
            Assert.Equal(1, r.Importer.GivenUp);
            Assert.Equal(4, r.W.Env.Probe.Calls.Count);

            r.Restart();
            Assert.Equal(1, r.Importer.GivenUp);
            Assert.True(r.Importer.RetryOf(ImportPaths.Key(path)).GaveUp);
            Assert.Equal(0, r.Offer());
            Assert.Equal(0, r.Importer.Waiting);
            r.W.Advance(3600);
            Assert.Equal(WatchOutcome.Idle, r.Importer.Step().Outcome);
            Assert.Equal(4, r.W.Env.Probe.Calls.Count);

            // the same size with another date is another file
            File.AppendAllText(path, "fixed");
            r.W.Env.Probe.Answer = _ => Good;
            Assert.Equal(1, r.Offer());
            Assert.Null(r.Importer.RetryOf(ImportPaths.Key(path)));
            r.W.Advance(6);
            r.Importer.Poll();
            Assert.Equal(WatchOutcome.Imported, r.Importer.Step().Outcome);
            Assert.Empty(r.OnDisk());
        }

        [Fact]
        public void A_file_that_is_brought_in_or_gone_leaves_nothing_behind() {
            using var r = new Rig();
            Assert.True(r.W.Watch().Ok);
            string a = r.W.Put("a.mp4", seed: 1);
            string b = r.W.Put("b.mp4", seed: 2);
            r.W.Env.Probe.Answer = _ => Broken;
            r.Offer();
            r.W.Advance(6);
            r.Importer.Poll();
            Assert.Equal(2, r.Importer.Ready);
            r.Importer.Step();
            r.Importer.Step();
            Assert.Equal(2, r.OnDisk().Count);

            File.Delete(a);
            r.W.Env.Probe.Answer = _ => Good;
            r.W.Advance(60);
            var steps = new List<WatchStepResult> { r.Importer.Step(), r.Importer.Step() };
            Assert.Contains(steps, s => s.Outcome == WatchOutcome.Gone);
            Assert.Contains(steps, s => s.Outcome == WatchOutcome.Imported);
            Assert.Empty(r.OnDisk());
            Assert.True(File.Exists(b));
        }

        [Fact]
        public void A_folder_that_is_not_watched_any_more_keeps_nothing_and_one_that_is_offline_waits() {
            using var r = new Rig();
            Assert.True(r.W.Watch().Ok);
            r.W.Put("a.mp4");
            r.W.Env.Probe.Answer = _ => Broken;
            r.Try();
            Assert.Single(r.OnDisk());

            // offline: nobody reads it, and what it owes is kept for when it is back
            r.Importer.Forget(r.W.RootId);
            Assert.Equal(0, r.Importer.PruneRetries());
            Assert.Single(r.OnDisk());

            // watching turned off: a retry that is not going to happen is not kept (and a restart does not bring it back)
            r.W.Registry.Unwatch(r.W.RootId);
            Assert.Equal(1, r.Importer.PruneRetries());
            Assert.Empty(r.OnDisk());
            r.Restart();
            Assert.Equal(0, r.Importer.Retrying);
            r.W.Advance(3600);
            Assert.Equal(WatchOutcome.Idle, r.Importer.Step().Outcome);
        }

        [Fact]
        public void A_record_of_a_folder_that_is_gone_from_the_library_is_not_kept() {
            using var r = new Rig();
            Assert.True(r.W.Watch().Ok);
            r.W.Put("a.mp4");
            r.W.Env.Probe.Answer = _ => Broken;
            r.Try();
            r.W.Registry.Unwatch(r.W.RootId);
            var report = r.Importer.ForgetItems(r.W.RootId);
            Assert.NotNull(report);
            Assert.Empty(r.OnDisk());
            Assert.Equal(0, r.Importer.Retrying + r.Importer.GivenUp);
        }

        [Fact]
        public void A_file_that_cannot_be_read_or_has_the_wrong_version_is_kept_aside_and_the_retries_start_over() {
            using var r = new Rig();
            Assert.True(r.W.Watch().Ok);
            r.W.Put("a.mp4");
            r.W.Env.Probe.Answer = _ => Broken;
            r.Try();
            string file = r.RetryFile;

            foreach (string content in new[] { "{ not json", "[1,2]", "{\"schemaVersion\":99,\"entries\":[]}", "{\"schemaVersion\":1}", "" }) {
                File.WriteAllText(file, content);
                r.Restart();
                Assert.Equal(0, r.Importer.Retrying + r.Importer.GivenUp);
                Assert.Contains(r.Log, l => l.Contains("could not be read"));
                Assert.Contains(Directory.GetFiles(Path.GetDirectoryName(file)), f => f != file);
                // the library is untouched, and the file is tried as new
                Assert.Empty(r.W.Env.Store.Items);
                r.Log.Clear();
            }
            Assert.Equal(1, r.Offer());
        }

        [Fact]
        public void A_damaged_record_is_left_out_and_the_others_are_kept() {
            using var r = new Rig();
            Assert.True(r.W.Watch().Ok);
            string a = r.W.Put("a.mp4", seed: 1);
            string b = r.W.Put("b.mp4", seed: 2);
            r.W.Env.Probe.Answer = _ => Broken;
            r.Offer();
            r.W.Advance(6);
            r.Importer.Poll();
            r.Importer.Step();
            r.Importer.Step();
            var saved = r.OnDisk();
            Assert.Equal(2, saved.Count);

            string json = File.ReadAllText(r.RetryFile);
            int at = json.IndexOf("\"retrying\"", StringComparison.Ordinal);
            Assert.True(at > 0, json);
            File.WriteAllText(r.RetryFile, json.Remove(at, "\"retrying\"".Length).Insert(at, "\"bogus\""));
            r.Restart();
            Assert.Equal(1, r.Importer.Retrying);
            Assert.Contains(r.Log, l => l.Contains("1 retry record(s)"));
            Assert.Single(r.OnDisk());
            _ = a;
            _ = b;
        }

        [Fact]
        public void What_is_out_of_bounds_is_brought_in_when_loaded() {
            using var r = new Rig();
            Assert.True(r.W.Watch().Ok);
            string path = r.W.Put("a.mp4");
            var info = new FileInfo(path);
            string key = ImportPaths.Key(path);
            var now = r.W.Env.Now;
            var hostile = new List<RetryRecord> {
                new() { PathKey = key, RootId = r.W.RootId, Size = info.Length, MtimeUtc = info.LastWriteTimeUtc, Code = "NotPlayable", Attempts = 500, NotBeforeUtc = now.AddYears(70), State = RetryStates.Retrying, SinceUtc = now },
            };
            Assert.True(r.Retries.Save(hostile));
            r.Restart();
            var record = r.Importer.RetryOf(path);
            Assert.NotNull(record);
            Assert.Equal(r.Services.RetryDelays.Length, record.Attempts);
            Assert.True(record.NotBeforeUtc <= now + TimeSpan.FromMinutes(15));

            // too old: not trusted
            r.W.Advance(60 * 60 * 24 * 40);
            r.Restart();
            Assert.Equal(0, r.Importer.Retrying);
        }

        [Fact]
        public void The_file_has_a_limit_in_count_and_what_cannot_be_read_back_is_not_written() {
            using var r = new Rig();
            var now = r.W.Env.Now;
            string baseDir = Path.GetTempPath();
            var many = Enumerable.Range(0, WatchRetryStore.MaxEntries + 50).Select(i => new RetryRecord {
                PathKey = ImportPaths.Key(Path.Combine(baseDir, "r" + i + ".mp4")),
                RootId = "x",
                Code = "NotPlayable",
                State = RetryStates.GaveUp,
                MtimeUtc = now,
                SinceUtc = now,
            }).ToList();
            many.Add(new RetryRecord { PathKey = "relative.mp4", RootId = "x", Code = "NotPlayable", State = RetryStates.GaveUp });
            many.Add(new RetryRecord { PathKey = ImportPaths.Key(Path.Combine(baseDir, "free text.mp4")), RootId = "x", Code = "a free text with spaces and a path C:\\x", State = RetryStates.GaveUp });
            Assert.True(r.Retries.Save(many));
            Assert.Equal(WatchRetryStore.MaxEntries, r.OnDisk().Count);
            Assert.DoesNotContain("relative.mp4", File.ReadAllText(r.RetryFile));
            Assert.DoesNotContain("free text", File.ReadAllText(r.RetryFile));
        }

        sealed class FailingFs : IFileOps {
            readonly DiskFileOps disk = DiskFileOps.Instance;
            public bool Fail;
            public bool Exists(string path) => disk.Exists(path);
            public string ReadAllText(string path) => disk.ReadAllText(path);
            public void WriteAllText(string path, string content) {
                if (Fail) throw new IOException("disk full");
                disk.WriteAllText(path, content);
            }
            public void Move(string source, string destination, bool overwrite) {
                if (Fail) throw new IOException("disk full");
                disk.Move(source, destination, overwrite);
            }
            public void Replace(string source, string destination) {
                if (Fail) throw new IOException("disk full");
                disk.Replace(source, destination);
            }
            public void Copy(string source, string destination, bool overwrite) => disk.Copy(source, destination, overwrite);
            public void Delete(string path) => disk.Delete(path);
        }

        // fails to keep a file aside (Move and Copy), and still writes
        sealed class NoAsideFs : IFileOps {
            readonly DiskFileOps disk = DiskFileOps.Instance;
            public bool FailAside = true;
            public bool Exists(string path) => disk.Exists(path);
            public string ReadAllText(string path) => disk.ReadAllText(path);
            public void WriteAllText(string path, string content) => disk.WriteAllText(path, content);
            public void Move(string source, string destination, bool overwrite) {
                // the temporary file of a write is moved too: only what goes to a "corrupt" name is refused
                if (FailAside && destination.Contains(".corrupt-")) throw new IOException("denied");
                disk.Move(source, destination, overwrite);
            }
            public void Replace(string source, string destination) => disk.Replace(source, destination);
            public void Copy(string source, string destination, bool overwrite) {
                if (FailAside) throw new IOException("denied");
                disk.Copy(source, destination, overwrite);
            }
            public void Delete(string path) => disk.Delete(path);
        }

        static string NewFolder() => Path.Combine(Path.GetTempPath(), "replays-retries-" + Guid.NewGuid().ToString("N"));

        [Fact]
        public void An_unreadable_file_that_cannot_be_kept_aside_is_not_written_over_until_it_can_be() {
            string folder = NewFolder();
            Directory.CreateDirectory(folder);
            try {
                var fs = new NoAsideFs();
                var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var log = new List<string>();
                var store = new WatchRetryStore(folder, fs, () => now, log.Add);
                const string original = "{ not json, but the only copy";
                File.WriteAllText(store.FilePath, original);

                Assert.Empty(store.Load());
                Assert.Null(store.Report.CorruptKeptAs);
                Assert.True(store.WriteProtected);

                var record = new RetryRecord {
                    PathKey = ImportPaths.Key(Path.Combine(Path.GetTempPath(), "a.mp4")), RootId = "x", Code = "NotPlayable",
                    State = RetryStates.GaveUp, MtimeUtc = now, SinceUtc = now,
                };
                Assert.False(store.Save(new[] { record }));
                Assert.False(store.Save(new[] { record }));
                Assert.Equal(original, File.ReadAllText(store.FilePath));
                Assert.Single(Directory.GetFiles(folder));

                // it can be kept now: kept first, and then the new list is written
                fs.FailAside = false;
                now = now.AddSeconds(5);
                Assert.True(store.Save(new[] { record }));
                Assert.False(store.WriteProtected);
                var aside = Assert.Single(Directory.GetFiles(folder), f => f != store.FilePath);
                Assert.Equal(original, File.ReadAllText(aside));
                Assert.Single(new WatchRetryStore(folder, null, () => now).Load());
            }
            finally {
                Directory.Delete(folder, true);
            }
        }

        [Fact]
        public void A_file_bigger_than_the_limit_is_cut_by_priority_and_what_is_written_is_read_back() {
            string folder = NewFolder();
            try {
                var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var store = new WatchRetryStore(folder, null, () => now);
                // about 900 characters of path, all of them escaped in the JSON (6 bytes each)
                string dir = Path.Combine(Path.GetTempPath(), "u", new string('漢', 210), new string('漢', 210), new string('漢', 210), new string('漢', 210));
                var records = Enumerable.Range(0, WatchRetryStore.MaxEntries).Select(i => new RetryRecord {
                    PathKey = ImportPaths.Key(Path.Combine(dir, new string('漢', 20) + i.ToString("D4") + ".mp4")),
                    RootId = "x", Code = "NotPlayable", MtimeUtc = now,
                    // 300 given up, the rest retrying, the older ones first
                    State = i < 300 ? RetryStates.GaveUp : RetryStates.Retrying,
                    SinceUtc = now.AddMinutes(-i),
                }).ToList();
                Assert.All(records, r => Assert.True(WatchRetryStore.IsPersistable(r), r.PathKey.Length.ToString()));
                Assert.True(records[0].PathKey.Length > 800);

                Assert.True(store.Save(records));
                Assert.True(new FileInfo(store.FilePath).Length <= WatchRetryStore.MaxFileBytes);

                var loaded = new WatchRetryStore(folder, null, () => now).Load();
                Assert.Empty(Directory.GetFiles(folder).Where(f => f.Contains(".corrupt-")));
                Assert.True(loaded.Count < records.Count);
                Assert.Equal(300, loaded.Count(r => r.GaveUp));
                // of the retries, the most recent are the ones kept
                var retrying = loaded.Where(r => !r.GaveUp).ToList();
                Assert.NotEmpty(retrying);
                var oldestKept = retrying.Min(r => r.SinceUtc);
                Assert.All(records.Where(r => !r.GaveUp && r.SinceUtc > oldestKept), r => Assert.Contains(loaded, l => l.PathKey == r.PathKey));
            }
            finally {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        [Fact]
        public void A_retry_file_that_cannot_be_written_does_not_stop_the_import_and_is_written_when_it_can() {
            var fs = new FailingFs { Fail = true };
            using var r = new Rig(fs: () => fs);
            Assert.True(r.W.Watch().Ok);
            r.W.Put("a.mp4");
            r.W.Env.Probe.Answer = _ => Broken;
            // the failure is the file's, and it is remembered in memory
            Assert.Equal(WatchOutcome.Deferred, r.Try().Outcome);
            Assert.Equal(1, r.Importer.Retrying);
            Assert.False(File.Exists(r.RetryFile));
            Assert.Single(r.Log, l => l.Contains("cannot be kept on disk"));

            // still failing: the same line is not said again; the library is not touched
            r.W.Advance(61);
            Assert.Equal(WatchOutcome.Deferred, r.Importer.Step().Outcome);
            Assert.Single(r.Log, l => l.Contains("cannot be kept on disk"));

            fs.Fail = false;
            r.W.Advance(301);
            r.Importer.Step();
            Assert.Equal(3, Assert.Single(r.OnDisk()).Attempts);
            Assert.Contains(r.Log, l => l.Contains("are being kept again"));
        }

        [Fact]
        public void Without_a_store_nothing_is_written_and_the_retries_work_as_before() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            w.Put("a.mp4");
            w.Env.Probe.Answer = _ => Broken;
            w.Scan();
            w.Advance(6);
            w.Importer.Poll();
            Assert.Equal(WatchOutcome.Deferred, w.Importer.Step().Outcome);
            Assert.Equal(1, w.Importer.Retrying);
            Assert.Equal(WatchOutcome.Deferred, w.Importer.Step().Outcome);
        }

        [Fact]
        public void The_scheduler_prunes_the_records_of_a_folder_that_is_set_not_to_be_watched() {
            using var r = new Rig();
            Assert.True(r.W.Watch().Ok);
            string path = r.W.Put("a.mp4");
            r.W.Env.Probe.Answer = _ => Broken;
            r.Try();
            Assert.Single(r.OnDisk());

            // what ApplyRoots does when the folder is set to watch=false: registered again, not watched, then pruned
            var setting = new LibraryRootSetting { id = r.W.RootId, path = r.W.Obs, watch = false };
            Assert.True(r.W.Registry.Register(setting, keepKnownOffline: true).Ok);
            Assert.Equal(1, r.Importer.PruneRetries());
            Assert.Empty(r.OnDisk());
            Assert.True(File.Exists(path));
        }
    }

    public class WatchRetrySchedulerTests {
        static List<RetryRecord> OnDisk(HostEnv h) => new WatchRetryStore(h.Env.Store.FolderPath).Load();

        [Fact]
        public void A_failure_found_by_the_scheduler_is_kept_next_to_the_library_and_goes_when_the_folder_is_not_watched_any_more() {
            using var h = new HostEnv();
            h.Env.Probe.Answer = _ => new ImportProbeResult { Outcome = ProbeOutcome.NotMedia, Message = "no video stream" };
            var setting = h.AddRoot();
            h.Put("a.mp4");
            h.Scheduler.Tick();
            h.Pass(10);
            h.Pass(30);
            var record = Assert.Single(OnDisk(h));
            Assert.Equal(RetryStates.Retrying, record.State);
            Assert.Equal(1, h.Service.Importer.Retrying);

            // watch=false: the folder is kept and only checked, never imported from, and nothing of it is retried
            lock (h.Settings) setting.watch = false;
            h.Service.Reconfigure();
            h.Drive();
            Assert.Empty(OnDisk(h));
            Assert.Equal(0, h.Service.Importer.Retrying + h.Service.Importer.GivenUp);
            int calls = h.Env.Probe.Calls.Count;
            h.Pass(3600);
            Assert.Equal(calls, h.Env.Probe.Calls.Count);
        }

        [Fact]
        public void A_folder_removed_from_the_settings_keeps_no_retry() {
            using var h = new HostEnv();
            h.Env.Probe.Answer = _ => new ImportProbeResult { Outcome = ProbeOutcome.NotMedia, Message = "no video stream" };
            var setting = h.AddRoot();
            h.Put("a.mp4");
            h.Scheduler.Tick();
            h.Pass(10);
            h.Pass(30);
            Assert.Single(OnDisk(h));

            lock (h.Settings) h.Settings.roots.Remove(setting);
            h.Service.Reconfigure();
            h.Drive();
            Assert.Empty(OnDisk(h));
        }
    }
}
