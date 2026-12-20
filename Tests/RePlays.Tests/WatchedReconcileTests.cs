using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class ExternalReconcileTests {
        // a watched folder with these files in it, all imported
        static WatchEnv Imported(params string[] rels) {
            var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            for (int i = 0; i < rels.Length; i++) w.Put(rels[i], 3000 + i, i + 1);
            w.Cycle();
            Assert.Equal(rels.Length, w.Env.Store.Items.Count);
            return w;
        }

        [Fact]
        public void A_root_that_is_not_there_is_offline_and_nothing_in_it_is_missing() {
            using var w = Imported("a.mp4", "Jogo/b.mp4");
            var ids = w.Env.Store.Items.Select(i => i.Id).OrderBy(i => i).ToList();
            w.Probe.Down.Add(w.Obs);

            var result = w.Scan();

            Assert.True(result.RootOffline);
            Assert.Equal(RootState.Offline, w.Env.Store.FindRoot(w.RootId).State);
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Ok, i.State));
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Offline, Availability.Effective(i, w.Env.Store.Roots)));
            Assert.Equal(0, result.MarkedMissing);
            Assert.Empty(result.New);
            Assert.Equal(ids, w.Env.Store.Items.Select(i => i.Id).OrderBy(i => i).ToList());
        }

        [Fact]
        public void A_root_that_is_really_gone_from_the_disk_is_offline_too() {
            using var w = Imported("a.mp4", "b.mp4");
            string moved = w.Obs + "-desligado";
            Directory.Move(w.Obs, moved);

            var result = w.Scan();

            Assert.True(result.RootOffline);
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Ok, i.State));
            Assert.Equal(RootState.Offline, w.Env.Store.FindRoot(w.RootId).State);
            Directory.Move(moved, w.Obs);
        }

        [Fact]
        public void A_root_that_comes_back_is_online_with_the_same_items_and_imports_nothing_again() {
            using var w = Imported("a.mp4", "Jogo/b.mp4");
            var before = w.Env.Store.Items.ToDictionary(i => i.Id, i => i.Clone());
            int probes = w.Env.Probe.Calls.Count;
            w.Probe.Down.Add(w.Obs);
            Assert.True(w.Scan().RootOffline);
            w.Probe.Down.Clear();

            var back = w.Scan();

            Assert.True(back.Reconnected);
            Assert.False(back.RootOffline);
            Assert.Equal(RootState.Online, w.Env.Store.FindRoot(w.RootId).State);
            Assert.Empty(back.New);
            Assert.Empty(back.Changed);
            Assert.Equal(2, back.Unchanged);
            Assert.Equal(0, back.MarkedMissing);
            Assert.Equal(before.Keys.OrderBy(k => k), w.Env.Store.Items.Select(i => i.Id).OrderBy(k => k));
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Ok, Availability.Effective(i, w.Env.Store.Roots)));
            // and nothing was read: the scan lists names, sizes and dates
            Assert.Equal(probes, w.Env.Probe.Calls.Count);
            Assert.Equal(0, w.Importer.Waiting);
        }

        [Fact]
        public void A_file_gone_from_a_root_that_is_there_is_missing_and_comes_back_as_the_same_item() {
            using var w = Imported("a.mp4", "b.mp4");
            string id = w.ItemAt("a.mp4").Id;
            string path = Path.Combine(w.Obs, "a.mp4");
            byte[] bytes = File.ReadAllBytes(path);
            DateTime mtime = File.GetLastWriteTimeUtc(path);
            File.Delete(path);

            var gone = w.Scan();

            Assert.Equal(1, gone.MarkedMissing);
            Assert.Equal(ItemState.Missing, w.Env.Store.Find(id).State);
            Assert.Equal(ItemState.Ok, w.ItemAt("b.mp4").State);
            // it is kept: not removed from the index, not dropped from the ledger
            Assert.NotNull(w.Env.Store.FindLedger(ImportPaths.Key(path)));

            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, mtime);
            var back = w.Scan();

            Assert.Equal(1, back.Restored);
            Assert.Empty(back.New);
            Assert.Equal(ItemState.Ok, w.Env.Store.Find(id).State);
            Assert.Equal(2, w.Env.Store.Items.Count);
        }

        [Fact]
        public void A_scan_that_could_not_read_a_folder_marks_nothing_under_it_and_does_not_say_it_is_complete() {
            using var w = Imported("top.mp4", "Bom/a.mp4", "Ruim/b.mp4");
            DateTime lastScan = w.Env.Store.FindRoot(w.RootId).LastScanUtc.Value;
            w.Advance(3600);
            File.Delete(Path.Combine(w.Obs, "Ruim", "b.mp4"));
            File.Delete(Path.Combine(w.Obs, "Bom", "a.mp4"));
            w.Seams.Enumerate = d => d.Name == "Ruim" ? throw new IOException("the drive went away") : d.EnumerateFileSystemInfos();

            var result = w.Scan();

            Assert.True(result.ScanIncomplete);
            // what was seen to be gone is gone, what was not seen is not
            Assert.Equal(1, result.MarkedMissing);
            Assert.Equal(1, result.Uncertain);
            Assert.Equal(ItemState.Missing, w.Env.Store.Items.Single(i => i.Rel == "Bom/a.mp4").State);
            Assert.Equal(ItemState.Ok, w.Env.Store.Items.Single(i => i.Rel == "Ruim/b.mp4").State);
            Assert.Equal(lastScan, w.Env.Store.FindRoot(w.RootId).LastScanUtc.Value);

            // the next complete scan settles it
            w.Seams.Enumerate = d => d.EnumerateFileSystemInfos();
            var again = w.Scan();
            Assert.False(again.ScanIncomplete);
            Assert.Equal(1, again.MarkedMissing);
            Assert.Equal(ItemState.Missing, w.Env.Store.Items.Single(i => i.Rel == "Ruim/b.mp4").State);
        }

        [Fact]
        public void A_folder_that_listed_half_way_is_incomplete_too() {
            using var w = Imported("a.mp4", "b.mp4");
            File.Delete(Path.Combine(w.Obs, "b.mp4"));
            w.Seams.Enumerate = d => Broken(d);

            var result = w.Scan();

            Assert.True(result.ScanIncomplete);
            Assert.Equal(0, result.MarkedMissing);
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Ok, i.State));
        }

        static IEnumerable<FileSystemInfo> Broken(DirectoryInfo d) {
            foreach (var entry in d.EnumerateFileSystemInfos()) {
                yield return entry;
                throw new IOException("the listing broke");
            }
        }

        [Fact]
        public void Every_file_deleted_from_a_watched_folder_that_is_there_is_missing() {
            using var w = Imported("a.mp4", "b.mp4", "Jogo/c.mp4");
            foreach (string f in Directory.GetFiles(w.Obs, "*", SearchOption.AllDirectories)) File.Delete(f);
            string before = ImportEnv.Snapshot(w.Obs);

            var result = w.Scan();

            Assert.False(result.RootOffline);
            Assert.Equal(3, result.MarkedMissing);
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Missing, i.State));
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Missing, Availability.Effective(i, w.Env.Store.Roots)));
            Assert.Equal(RootState.Online, w.Env.Store.FindRoot(w.RootId).State);
            Assert.NotNull(w.Env.Store.FindRoot(w.RootId).LastScanUtc);
            Assert.Equal(before, ImportEnv.Snapshot(w.Obs));
            Assert.Empty(w.Env.Spy.Changes);
        }

        [Fact]
        public void Every_file_deleted_from_a_folder_that_is_not_watched_and_is_there_is_missing() {
            using var w = new WatchEnv();
            string folder = Path.Combine(w.Env.Base, "Solto");
            string a = w.Env.Put(folder, "a.mp4", 3000, 1);
            string b = w.Env.Put(folder, "b.mp4", 3000, 2);
            string c = w.Env.Put(folder, "c.mp4", 3000, 3);
            Assert.Equal(3, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, a, b, c)).Imported);
            string rootId = w.Env.Store.Items.First().RootId;
            Assert.False(w.Env.Store.FindRoot(rootId).Watch);
            File.Delete(a);
            File.Delete(b);
            File.Delete(c);
            w.Env.Spy.Changes.Clear();

            var result = w.Reconciler.Reconcile(rootId);

            Assert.False(result.RootOffline);
            Assert.Equal(3, result.MarkedMissing);
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Missing, i.State));
            Assert.True(Directory.Exists(folder));
            Assert.Empty(w.Env.Spy.Changes);
        }

        [Fact]
        public void One_file_deleted_from_a_folder_is_deleted() {
            using var w = Imported("a.mp4");
            File.Delete(Path.Combine(w.Obs, "a.mp4"));
            Assert.Equal(1, w.Scan().MarkedMissing);
        }

        [Fact]
        public void A_root_that_goes_away_during_the_scan_changes_nothing_but_its_own_state() {
            using var w = Imported("a.mp4", "b.mp4");
            File.Delete(Path.Combine(w.Obs, "a.mp4"));
            long revision = w.Env.Store.Revision;
            // there when it was asked, gone when it was asked again
            w.Probe.Script.Enqueue(true);
            w.Probe.Script.Enqueue(false);

            var result = w.Scan();

            Assert.True(result.RootOffline);
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Ok, i.State));
            Assert.Equal(RootState.Offline, w.Env.Store.FindRoot(w.RootId).State);
            Assert.Empty(result.New);
            Assert.True(w.Env.Store.Revision > revision);
        }

        [Fact]
        public void The_scan_writes_nothing_to_the_folder() {
            using var w = Imported("a.mp4", "Jogo/b.mp4");
            w.Put("novo.mp4", 3000, 9);
            File.Delete(Path.Combine(w.Obs, "a.mp4"));
            string before = ImportEnv.Snapshot(w.Obs);
            w.Env.Spy.Changes.Clear();

            w.Cycle();
            w.Cycle();
            w.Registry.Unwatch(w.RootId);
            w.Scan();

            Assert.Equal(before, ImportEnv.Snapshot(w.Obs));
            Assert.Empty(w.Env.Spy.Changes);
            Assert.False(Directory.Exists(Path.Combine(w.Obs, ".thumbs")));
        }

        [Fact]
        public void What_is_in_the_ledger_with_the_same_size_and_date_is_not_a_candidate_whatever_its_state() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string imported = w.Put("importado.mp4", 3000, 1);
            string ignored = w.Put("ignorado.mp4", 3000, 2);
            string fresh = w.Put("novo.mp4", 3000, 3);
            foreach (var (path, state) in new[] { (imported, LedgerState.Imported), (ignored, LedgerState.Ignored) }) {
                var info = new FileInfo(path);
                w.Env.Store.Apply(JournalOp.ForLedger(new LedgerEntry { PathKey = ImportPaths.Key(path), Size = info.Length, MtimeUtc = info.LastWriteTimeUtc, State = state, MediaId = "gone" }));
            }

            var result = w.Scan();

            Assert.Equal(["novo.mp4"], result.New.Select(c => c.Rel));
            Assert.Equal(2, result.Known);
            Assert.Empty(result.Changed);
            // the ledger path is the full path, not the name: the same name in another place is another file
            w.Put("Outro/importado.mp4", 3000, 1);
            Assert.Equal(["Outro/importado.mp4"], w.Scan().New.Select(c => c.Rel).Where(r => r.StartsWith("Outro")));
        }

        [Fact]
        public void A_known_item_with_another_size_or_date_is_a_change_and_nothing_is_decided_by_the_scan() {
            using var w = Imported("a.mp4");
            var item = w.ItemAt("a.mp4");
            string path = Path.Combine(w.Obs, "a.mp4");
            File.AppendAllText(path, "more");

            var result = w.Scan();

            var changed = Assert.Single(result.Changed);
            Assert.Equal(item.Id, changed.ChangedItemId);
            Assert.Empty(result.New);
            Assert.Equal(item.SizeBytes, w.Env.Store.Find(item.Id).SizeBytes);
            Assert.Equal(ItemState.Ok, w.Env.Store.Find(item.Id).State);
        }

        [Fact]
        public void A_folder_that_is_not_watched_is_checked_item_by_item_and_never_walked() {
            using var w = new WatchEnv();
            string folder = Path.Combine(w.Env.Base, "Solto");
            string a = w.Env.Put(folder, "a.mp4", 3000, 1);
            string b = w.Env.Put(folder, "b.mp4", 3000, 2);
            w.Env.Put(folder, "other-video-not-imported.mp4", 3000, 3);
            Assert.Equal(2, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, a, b)).Imported);
            string rootId = w.Env.Store.Items.First().RootId;
            Assert.False(w.Env.Store.FindRoot(rootId).Watch);

            var same = w.Reconciler.Reconcile(rootId);
            Assert.Equal(2, same.Unchanged);
            Assert.Empty(same.New);

            File.Delete(a);
            var gone = w.Reconciler.Reconcile(rootId);
            Assert.Equal(1, gone.MarkedMissing);
            Assert.Equal(ItemState.Missing, w.Env.Store.Items.Single(i => i.Rel == "a.mp4").State);
            Assert.Equal(ItemState.Ok, w.Env.Store.Items.Single(i => i.Rel == "b.mp4").State);
            // the other video of the folder is not an item: a root that is not watched finds nothing new
            Assert.Equal(2, w.Env.Store.Items.Count);

            w.Probe.Down.Add(folder);
            Assert.True(w.Reconciler.Reconcile(rootId).RootOffline);
            Assert.Equal(ItemState.Ok, w.Env.Store.Items.Single(i => i.Rel == "b.mp4").State);
            w.Probe.Down.Clear();
            w.Env.Put(folder, "a.mp4", 3000, 1);
            var back = w.Reconciler.Reconcile(rootId);
            Assert.True(back.Reconnected);
            Assert.Equal(ItemState.Ok, w.Env.Store.Items.Single(i => i.Rel == "a.mp4").State);
        }

        [Fact]
        public void A_folder_that_is_not_watched_does_not_say_gone_to_what_it_cannot_look_at() {
            using var w = new WatchEnv();
            string folder = Path.Combine(w.Env.Base, "Solto");
            string a = w.Env.Put(folder, "a.mp4", 3000, 1);
            string b = w.Env.Put(folder, "b.mp4", 3000, 2);
            Assert.Equal(2, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, a, b)).Imported);
            string rootId = w.Env.Store.Items.First().RootId;
            // a link in the place of the file, a folder in the place of the file: not "gone"
            w.Env.Files.Links.Add(a);
            File.Delete(b);
            Directory.CreateDirectory(b);

            var result = w.Reconciler.Reconcile(rootId);

            Assert.Equal(2, result.Uncertain);
            Assert.Equal(0, result.MarkedMissing);
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Ok, i.State));
        }

        [Fact]
        public void A_disabled_watch_still_says_what_is_missing_and_finds_nothing_new() {
            using var w = Imported("a.mp4", "b.mp4");
            Assert.True(w.Watch(null, s => { s.enabled = false; s.id = w.RootId; }).Ok);
            w.Put("novo.mp4", 3000, 9);
            File.Delete(Path.Combine(w.Obs, "a.mp4"));

            var result = w.Scan();

            Assert.Empty(result.New);
            Assert.Equal(1, result.MarkedMissing);
        }
    }

    public class WatchedImportTests {
        [Fact]
        public void A_new_video_is_brought_in_by_reference_after_it_is_stable_with_the_game_of_its_folder() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string path = w.Put("Valorant/Replay 12.20.2026 - 10.00.mp4", 6000);
            string before = ImportEnv.Snapshot(w.Obs);

            var results = w.Cycle();

            var imported = Assert.Single(results.Where(r => r.Outcome == WatchOutcome.Imported));
            var item = w.Env.Store.Find(imported.MediaId);
            Assert.Equal(w.RootId, item.RootId);
            Assert.Equal("Valorant/Replay 12.20.2026 - 10.00.mp4", item.Rel);
            Assert.Equal("Valorant", item.Game);
            Assert.Equal(MediaKind.Import, item.Kind);
            Assert.Equal(MediaOrigin.Imported, item.Origin);
            Assert.Equal("reference", item.ImportMode);
            Assert.NotNull(item.Fp);
            Assert.Equal(LedgerState.Imported, w.Env.Store.FindLedger(ImportPaths.Key(path)).State);
            Assert.Equal(before, ImportEnv.Snapshot(w.Obs));
            Assert.Empty(w.Env.Spy.Changes);

            // and the next scan sees it as what it is: nothing new
            var again = w.Scan();
            Assert.Empty(again.New);
            Assert.Equal(1, again.Unchanged);
        }

        [Fact]
        public void The_game_comes_from_the_setting_of_the_folder() {
            using var w = new WatchEnv();
            Assert.True(w.Watch(null, s => { s.gameFrom = "unassigned"; }).Ok);
            w.Put("Valorant/a.mp4");
            w.Cycle();
            Assert.Equal(ImportService.NoGame, w.ItemAt("Valorant/a.mp4").Game);

            Assert.True(w.Watch(null, s => { s.id = w.RootId; s.gameFrom = "fixed"; s.fixedGame = "Minecraft"; }).Ok);
            w.Put("Valorant/b.mp4", 3100, 2);
            w.Cycle();
            Assert.Equal("Minecraft", w.ItemAt("Valorant/b.mp4").Game);

            Assert.True(w.Watch(null, s => { s.id = w.RootId; s.gameFrom = "parentFolder"; }).Ok);
            w.Put("Apex/c.mp4", 3200, 3);
            w.Put("solto.mp4", 3300, 4);
            w.Put("Apex/Sub/d.mp4", 3400, 5);
            w.Cycle();
            Assert.Equal("Apex", w.ItemAt("Apex/c.mp4").Game);
            Assert.Equal(ImportService.NoGame, w.ItemAt("solto.mp4").Game);
            // the folder straight under the root, not the one the file is in
            Assert.Equal("Apex", w.ItemAt("Apex/Sub/d.mp4").Game);
        }

        [Fact]
        public void Names_of_every_kind_are_brought_in() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string[] names = ["Replay 2026-12-20 10-00-00.mp4", "gameplay.MKV", "2026-12-20 10-00-00.mov", "vídeo ção #1 [x].flv", "x-ses.mp4"];
            for (int i = 0; i < names.Length; i++) w.Put(names[i], 3000 + i, i + 1);

            w.Cycle();

            Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal), w.Env.Store.Items.Select(i => i.Rel).OrderBy(n => n, StringComparer.Ordinal));
            Assert.All(w.Env.Store.Items, i => Assert.Equal(MediaKind.Import, i.Kind));
        }

        [Fact]
        public void Nothing_is_read_while_the_file_may_be_being_written() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string path = w.Put("a.mp4", 3000);
            w.Scan();
            var statsOfPath = 0;
            w.Env.Files.OnStat = p => { if (p == path) statsOfPath++; };

            // while it is young: no look at the file, no probe
            w.Advance(4);
            Assert.Empty(w.Importer.Poll());
            Assert.Equal(WatchOutcome.Idle, w.Importer.Step().Outcome);
            Assert.Equal(0, statsOfPath);
            Assert.Empty(w.Env.Probe.Calls);

            // it grows in the meantime: still not probed, and the wait starts again
            File.AppendAllText(path, "more");
            w.Advance(2);
            Assert.Empty(w.Importer.Poll());
            Assert.Equal(0, w.Importer.Ready);
            Assert.Empty(w.Env.Probe.Calls);
            Assert.Equal(1, w.Importer.Waiting);

            // the scan sees the new size and starts the count from there
            w.Scan();
            w.Advance(4);
            Assert.Empty(w.Importer.Poll());
            Assert.Empty(w.Env.Probe.Calls);
            w.Advance(1);
            Assert.Empty(w.Importer.Poll());
            Assert.Equal(1, w.Importer.Ready);
            Assert.Empty(w.Env.Probe.Calls);
            Assert.Equal(WatchOutcome.Imported, w.Importer.Step().Outcome);
            Assert.Single(w.Env.Probe.Calls);
        }

        [Fact]
        public void The_stable_time_is_the_one_of_the_folder() {
            using var w = new WatchEnv();
            Assert.True(w.Watch(null, s => s.stableSeconds = 60).Ok);
            w.Put("a.mp4");
            w.Scan();
            w.Advance(59);
            Assert.Empty(w.Importer.Poll());
            Assert.Equal(0, w.Importer.Ready);
            w.Advance(1);
            w.Importer.Poll();
            Assert.Equal(1, w.Importer.Ready);
        }

        [Fact]
        public void While_recording_nothing_is_probed_and_the_file_waits_its_turn() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            w.Put("a.mp4");
            w.Put("b.mp4", 3100, 2);
            w.Scan();
            w.Advance(6);
            w.Importer.Poll();
            Assert.Equal(2, w.Importer.Ready);

            w.Env.Recording = true;
            int stats = 0;
            w.Env.Files.OnStat = _ => stats++;
            for (int i = 0; i < 3; i++) Assert.Equal(WatchOutcome.Paused, w.Importer.Step().Outcome);
            Assert.Empty(w.Env.Probe.Calls);
            Assert.Equal(0, stats);
            Assert.Empty(w.Env.Store.Items);

            w.Env.Recording = false;
            Assert.Equal(WatchOutcome.Imported, w.Importer.Step().Outcome);
            Assert.Equal(WatchOutcome.Imported, w.Importer.Step().Outcome);
            Assert.Equal(WatchOutcome.Idle, w.Importer.Step().Outcome);
            // one at a time, in the order they became stable
            Assert.Equal(2, w.Env.Probe.Calls.Count);
        }

        [Fact]
        public void The_pause_follows_the_setting() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            w.Env.Settings.pauseWhileRecording = false;
            w.Put("a.mp4");
            w.Scan();
            w.Advance(6);
            w.Importer.Poll();
            w.Env.Recording = true;
            Assert.Equal(WatchOutcome.Imported, w.Importer.Step().Outcome);
        }

        [Fact]
        public void A_file_is_probed_once_and_one_at_a_time() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            for (int i = 0; i < 4; i++) w.Put($"v{i}.mp4", 3000 + i, i + 1);
            int running = 0, most = 0;
            w.Env.Probe.OnProbe = _ => { running++; most = Math.Max(most, running); running--; };

            w.Cycle();
            w.Cycle();

            Assert.Equal(4, w.Env.Probe.Calls.Count);
            Assert.Equal(1, most);
            Assert.Equal(4, w.Env.Store.Items.Count);
        }

        [Fact]
        public void The_recording_in_progress_is_not_taken() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string path = w.Put("agora.mp4");
            w.Env.Recorded = path;

            var results = w.Cycle(10);

            Assert.Empty(results);
            Assert.Empty(w.Env.Store.Items);
            Assert.Empty(w.Env.Probe.Calls);
            w.Env.Recorded = null;
            Assert.Single(w.Cycle(10).Where(r => r.Outcome == WatchOutcome.Imported));
        }

        [Fact]
        public void What_was_taken_out_of_the_library_is_not_brought_back_even_if_touched() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string path = w.Put("a.mp4");
            w.Cycle();
            string id = w.ItemAt("a.mp4").Id;
            Assert.Null(w.Env.Import.ForgetReference(id));
            Assert.Empty(w.Env.Store.Items);
            w.Env.Probe.Calls.Clear();

            // the same file: not offered
            var scan = w.Scan();
            Assert.Empty(scan.New);
            Assert.Equal(1, scan.Known);

            // touched (another date, the same content): the file is looked at, found to be the same, and left out
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
            var results = w.Cycle();
            Assert.Single(results, r => r.Outcome == WatchOutcome.Touched);
            Assert.Empty(w.Env.Store.Items);
            Assert.Empty(w.Env.Probe.Calls);
            Assert.Equal(LedgerState.Ignored, w.Env.Store.FindLedger(ImportPaths.Key(path)).State);
            // and it is quiet from then on
            Assert.Empty(w.Scan().New);
            Assert.Equal(1, w.Scan().Known);
        }

        [Fact]
        public void A_new_version_of_a_path_that_was_taken_out_is_a_new_candidate() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string path = w.Put("a.mp4", 3000, 1);
            w.Cycle();
            Assert.Null(w.Env.Import.ForgetReference(w.ItemAt("a.mp4").Id));

            w.Put("a.mp4", 5000, 7);
            var results = w.Cycle();

            var imported = Assert.Single(results, r => r.Outcome == WatchOutcome.Imported);
            Assert.Equal(5000, w.Env.Store.Find(imported.MediaId).SizeBytes);
            Assert.Equal(LedgerState.Imported, w.Env.Store.FindLedger(ImportPaths.Key(path)).State);
        }

        [Fact]
        public void A_touched_file_with_the_same_content_is_the_same_item() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string path = w.Put("a.mp4");
            w.Cycle();
            var item = w.ItemAt("a.mp4");
            w.Env.Store.Update(item.Id, r => { r.Favorite = true; r.Tags = ["boa"]; return true; });
            w.Env.Probe.Calls.Clear();
            var newDate = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(path, newDate);

            var results = w.Cycle();

            Assert.Single(results, r => r.Outcome == WatchOutcome.Touched);
            var after = w.Env.Store.Find(item.Id);
            Assert.Equal(newDate, after.MtimeUtc);
            Assert.True(after.Favorite);
            Assert.Equal(["boa"], after.Tags);
            Assert.Single(w.Env.Store.Items);
            Assert.Empty(w.Env.Probe.Calls);
            Assert.Equal(newDate, w.Env.Store.FindLedger(ImportPaths.Key(path)).MtimeUtc);
            Assert.Empty(w.Scan().Changed);
        }

        [Fact]
        public void A_file_written_over_with_other_content_is_a_new_item_and_the_old_one_is_missing() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string path = w.Put("a.mp4", 3000, 1);
            w.Cycle();
            var old = w.ItemAt("a.mp4");

            w.Put("a.mp4", 6000, 9);
            var results = w.Cycle();

            var imported = Assert.Single(results, r => r.Outcome == WatchOutcome.Imported);
            Assert.NotEqual(old.Id, imported.MediaId);
            Assert.Equal(ItemState.Missing, w.Env.Store.Find(old.Id).State);
            Assert.Equal(ItemState.Ok, w.Env.Store.Find(imported.MediaId).State);
            Assert.Equal(6000, w.Env.Store.Find(imported.MediaId).SizeBytes);
            Assert.Equal(imported.MediaId, w.Env.Store.FindLedger(ImportPaths.Key(path)).MediaId);
            // two records with one path do not confuse the next scan
            var scan = w.Scan();
            Assert.Empty(scan.New);
            Assert.Empty(scan.Changed);
            Assert.Equal(1, scan.Unchanged);
            Assert.Equal(0, scan.MarkedMissing);
        }

        [Fact]
        public void A_moved_file_is_the_same_item_with_what_the_user_said_about_it() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string from = w.Put("Jogo/a.mp4", 4000, 1);
            w.Cycle();
            var item = w.ItemAt("Jogo/a.mp4");
            w.Env.Store.Update(item.Id, r => { r.Favorite = true; r.Tags = ["clutch"]; r.Title = "Melhor jogada"; return true; });
            w.Env.Store.Apply(JournalOp.ForAlbum(new LibraryAlbum { Id = "alb1", Name = "Melhores", MediaIds = [item.Id] }));
            w.Env.Probe.Calls.Clear();

            string to = Path.Combine(w.Obs, "Arquivo", "renomeado.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            File.Move(from, to);
            var results = w.Cycle();

            var relinked = Assert.Single(results, r => r.Outcome == WatchOutcome.Relinked);
            Assert.Equal(item.Id, relinked.MediaId);
            var after = w.Env.Store.Find(item.Id);
            Assert.Equal("Arquivo/renomeado.mp4", after.Rel);
            Assert.Equal(w.RootId, after.RootId);
            Assert.Equal(ItemState.Ok, after.State);
            Assert.True(after.Favorite);
            Assert.Equal(["clutch"], after.Tags);
            Assert.Equal("Melhor jogada", after.Title);
            Assert.Equal(item.Fp, after.Fp);
            Assert.Equal(item.DurationSec, after.DurationSec);
            Assert.Single(w.Env.Store.Items);
            Assert.Contains(item.Id, w.Env.Store.Albums.Single(a => a.Id == "alb1").MediaIds);
            // not probed again, and the new path is in the ledger as the item's
            Assert.Empty(w.Env.Probe.Calls);
            Assert.Equal(item.Id, w.Env.Store.FindLedger(ImportPaths.Key(to)).MediaId);
            Assert.Empty(w.Scan().New);
        }

        [Fact]
        public void A_file_moved_between_two_watched_folders_is_followed() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string other = Path.Combine(w.Env.Base, "Outro gravador");
            Directory.CreateDirectory(other);
            var second = w.Watch(other);
            Assert.True(second.Ok);
            string from = w.Put("a.mp4");
            w.Cycle();
            string id = w.ItemAt("a.mp4").Id;

            string to = Path.Combine(other, "a.mp4");
            File.Move(from, to);
            w.Scan();
            w.Scan(second.RootId);
            w.Advance(6);
            w.Importer.Poll();
            Assert.Equal(WatchOutcome.Relinked, w.Importer.Step().Outcome);

            Assert.Equal(second.RootId, w.Env.Store.Find(id).RootId);
            Assert.Equal(ItemState.Ok, w.Env.Store.Find(id).State);
        }

        [Fact]
        public void A_copy_that_comes_before_the_old_one_is_removed_is_a_duplicate_and_after_it_is_a_move() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string from = w.Put("a.mp4");
            w.Cycle();
            string id = w.ItemAt("a.mp4").Id;

            // a copy next to the original, which is still there
            File.Copy(from, Path.Combine(w.Obs, "copia.mp4"));
            var results = w.Cycle();
            Assert.Single(results, r => r.Outcome == WatchOutcome.Duplicate);
            Assert.Single(w.Env.Store.Items);
            Assert.Equal(LedgerState.Ignored, w.Env.Store.FindLedger(ImportPaths.Key(Path.Combine(w.Obs, "copia.mp4"))).State);

            // a move seen before the scan marked the original: the file of the item is not there, that is what counts
            File.Move(from, Path.Combine(w.Obs, "movido.mp4"));
            w.Scan();
            w.Advance(6);
            w.Importer.Poll();
            Assert.Equal(WatchOutcome.Relinked, w.Importer.Step().Outcome);
            Assert.Equal("movido.mp4", w.Env.Store.Find(id).Rel);
        }

        [Fact]
        public void When_two_items_could_be_the_moved_file_each_new_file_takes_one_and_nothing_is_lost() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string a = w.Put("a.mp4", 3000, 1);
            // the same content twice, brought in on purpose
            string b = w.Put("b.mp4", 3000, 1);
            Assert.Equal(1, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, a)).Imported);
            var second = w.Env.Import.Commit(new ImportCommitRequest { Mode = ImportMode.Reference, Rows = [new ImportCommitRow { Path = b, ImportAnyway = true }] });
            Assert.Equal(1, second.Imported);
            var ids = w.Env.Store.Items.Select(i => i.Id).OrderBy(i => i).ToList();
            File.Delete(a);
            File.Delete(b);
            w.Put("c.mp4", 3000, 1);
            w.Put("d.mp4", 3000, 1);
            w.Put("keep.mp4", 3000, 5);
            w.Env.Probe.Calls.Clear();

            var results = w.Cycle();

            // the two new files are the two old items (whichever way round), and the unrelated one is new
            Assert.Equal(2, results.Count(r => r.Outcome == WatchOutcome.Relinked));
            Assert.Equal(1, results.Count(r => r.Outcome == WatchOutcome.Imported));
            Assert.Single(w.Env.Probe.Calls);
            Assert.Equal(ids.Concat([w.ItemAt("keep.mp4").Id]).OrderBy(i => i), w.Env.Store.Items.Select(i => i.Id).OrderBy(i => i));
            Assert.All(w.Env.Store.Items, i => Assert.Equal(ItemState.Ok, i.State));
        }

        [Fact]
        public void With_two_candidates_the_one_with_the_same_name_is_chosen() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string a = w.Put("Jogo/x.mp4", 3000, 1);
            string b = w.Put("Outro/y.mp4", 3000, 1);
            Assert.Equal(1, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, a)).Imported);
            Assert.Equal(1, w.Env.Import.Commit(new ImportCommitRequest { Mode = ImportMode.Reference, Rows = [new ImportCommitRow { Path = b, ImportAnyway = true }] }).Imported);
            string idY = w.ItemAt("Outro/y.mp4").Id;
            File.Delete(a);
            File.Delete(b);
            w.Put("Arquivo/y.mp4", 3000, 1);
            w.Put("keep.mp4", 3000, 5);

            w.Cycle();

            Assert.Equal("Arquivo/y.mp4", w.Env.Store.Find(idY).Rel);
            Assert.Equal(ItemState.Ok, w.Env.Store.Find(idY).State);
        }

        [Fact]
        public void A_file_that_is_the_same_as_something_in_the_library_is_left_out_and_not_offered_again() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string outside = w.Env.Put(w.Env.Src, "mine.mp4", 3000, 1);
            Assert.Equal(1, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, outside)).Imported);
            string watched = w.Put("same.mp4", 3000, 1);
            w.Env.Probe.Calls.Clear();

            var results = w.Cycle();

            var duplicate = Assert.Single(results, r => r.Outcome == WatchOutcome.Duplicate);
            Assert.Equal(nameof(DuplicateKind.ExactContent), duplicate.Code);
            Assert.Single(w.Env.Store.Items);
            Assert.Empty(w.Env.Probe.Calls);
            Assert.Equal(LedgerState.Ignored, w.Env.Store.FindLedger(ImportPaths.Key(watched)).State);
            Assert.Empty(w.Scan().New);
            Assert.Equal(1, w.Scan().Known);
        }

        [Fact]
        public void A_file_that_cannot_be_played_is_tried_again_after_1_5_and_15_minutes_and_then_given_up() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string path = w.Put("quebrado.mp4");
            w.Env.Probe.Answer = _ => new ImportProbeResult { Outcome = ProbeOutcome.NotMedia, Message = "no video stream" };
            w.Scan();
            w.Advance(6);
            w.Importer.Poll();

            var first = w.Importer.Step();
            Assert.Equal(WatchOutcome.Deferred, first.Outcome);
            Assert.Equal(nameof(ImportFailure.NotPlayable), first.Code);
            // not before its time
            w.Advance(59);
            Assert.Equal(WatchOutcome.Deferred, w.Importer.Step().Outcome);
            Assert.Single(w.Env.Probe.Calls);
            foreach (double minutes in new[] { 1, 5, 15 }) {
                w.Advance(minutes * 60 - (minutes == 1 ? 59 : 0));
                var step = w.Importer.Step();
                if (minutes < 15) Assert.Equal(WatchOutcome.Deferred, step.Outcome);
                else Assert.Equal(WatchOutcome.GaveUp, step.Outcome);
            }
            Assert.Equal(4, w.Env.Probe.Calls.Count);
            Assert.Empty(w.Env.Store.Items);
            Assert.Equal(WatchOutcome.Idle, w.Importer.Step().Outcome);

            // given up: the scan does not offer it again while it is the same file
            Assert.Equal(0, w.Importer.Offer(w.Reconciler.Reconcile(w.RootId)));
            Assert.Equal(0, w.Importer.Waiting);
            // and when the file changes, it is tried afresh
            w.Env.Probe.Answer = _ => new ImportProbeResult { Outcome = ProbeOutcome.Ok, DurationSec = 30, Fps = 60, HasVideo = true };
            File.AppendAllText(path, "fixed");
            Assert.Equal(1, w.Importer.Offer(w.Reconciler.Reconcile(w.RootId)));
            w.Advance(6);
            w.Importer.Poll();
            Assert.Equal(WatchOutcome.Imported, w.Importer.Step().Outcome);
        }

        [Fact]
        public void A_missing_probe_program_is_not_the_files_fault_and_never_gives_it_up() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            w.Put("a.mp4");
            w.Env.Probe.Answer = _ => new ImportProbeResult { Outcome = ProbeOutcome.ToolMissing, Message = "no ffprobe" };
            w.Scan();
            w.Advance(6);
            w.Importer.Poll();

            for (int i = 0; i < 6; i++) {
                var step = w.Importer.Step();
                Assert.Equal(WatchOutcome.Deferred, step.Outcome);
                w.Advance(16 * 60);
            }
            w.Env.Probe.Answer = _ => new ImportProbeResult { Outcome = ProbeOutcome.Ok, DurationSec = 30, Fps = 60, HasVideo = true };
            Assert.Equal(WatchOutcome.Imported, w.Importer.Step().Outcome);
        }

        [Fact]
        public void A_file_that_is_one_of_the_user_imports_waits_for_it_to_finish() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            w.Put("a.mp4", 3000, 1);
            w.Put("b.mp4", 3100, 2);
            w.Scan();
            w.Advance(6);
            w.Importer.Poll();
            WatchStepResult nested = null;
            // while the first is probed, the second is asked for: the import takes one commit at a time
            w.Env.Probe.OnProbe = _ => {
                w.Env.Probe.OnProbe = null;
                nested = w.Importer.Step();
            };

            var first = w.Importer.Step();

            Assert.Equal(WatchOutcome.Imported, first.Outcome);
            Assert.Equal(WatchOutcome.Deferred, nested.Outcome);
            Assert.Equal(ImportFailure.Busy, nested.Code);
            Assert.Equal(WatchOutcome.Deferred, w.Importer.Step().Outcome);
            w.Advance(31);
            Assert.Equal(WatchOutcome.Imported, w.Importer.Step().Outcome);
            Assert.Equal(2, w.Env.Store.Items.Count);
        }

        [Fact]
        public void A_root_that_went_offline_or_was_turned_off_while_the_file_waited_imports_nothing() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            w.Put("a.mp4");
            w.Put("b.mp4", 3100, 2);
            w.Scan();
            w.Advance(6);
            w.Importer.Poll();
            w.Probe.Down.Add(w.Obs);
            w.Reconciler.Reconcile(w.RootId);

            Assert.Equal(WatchOutcome.Gone, w.Importer.Step().Outcome);
            Assert.Empty(w.Env.Probe.Calls);
            Assert.Empty(w.Env.Store.Items);

            w.Probe.Down.Clear();
            w.Registry.Unwatch(w.RootId);
            Assert.Equal(WatchOutcome.Gone, w.Importer.Step().Outcome);
            Assert.Empty(w.Env.Store.Items);
        }

        [Fact]
        public void A_file_that_disappears_before_it_is_stable_leaves_no_trace() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            string path = w.Put("a.mp4");
            w.Scan();
            File.Delete(path);
            w.Advance(6);
            var results = w.Importer.Poll();
            Assert.Equal(WatchOutcome.Gone, Assert.Single(results).Outcome);
            Assert.Empty(w.Env.Store.Items);
            Assert.Empty(w.Env.Store.Ledger);
            Assert.Empty(w.Env.Probe.Calls);
        }

        [Fact]
        public void The_same_file_seen_by_many_scans_waits_once() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            w.Put("a.mp4");
            for (int i = 0; i < 5; i++) {
                w.Scan();
                w.Advance(1);
            }
            Assert.Equal(1, w.Importer.Waiting);
            w.Advance(6);
            w.Importer.Poll();
            Assert.Equal(1, w.Importer.Ready);
            // and a scan while it is in line does not queue it twice
            w.Scan();
            Assert.Equal(0, w.Importer.Waiting);
            Assert.Equal(1, w.Importer.Ready);
            Assert.Equal(WatchOutcome.Imported, w.Importer.Step().Outcome);
            Assert.Equal(WatchOutcome.Idle, w.Importer.Step().Outcome);
        }

        [Fact]
        public void A_journal_that_fails_leaves_the_file_to_be_tried_again_and_the_source_alone() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            w.Put("a.mp4");
            string before = ImportEnv.Snapshot(w.Obs);
            w.Scan();
            w.Advance(6);
            w.Importer.Poll();
            w.Env.BreakJournal();

            var step = w.Importer.Step();

            Assert.Equal(WatchOutcome.Deferred, step.Outcome);
            Assert.Equal(before, ImportEnv.Snapshot(w.Obs));
            Assert.Empty(w.Env.Spy.Changes);
        }

        [Fact]
        public void Cancelling_puts_the_file_back_in_line() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            w.Put("a.mp4");
            w.Scan();
            w.Advance(6);
            w.Importer.Poll();
            using var cancel = new System.Threading.CancellationTokenSource();
            cancel.Cancel();

            Assert.ThrowsAny<OperationCanceledException>(() => w.Importer.Step(cancel.Token));

            Assert.Equal(1, w.Importer.Ready);
            Assert.Equal(WatchOutcome.Imported, w.Importer.Step().Outcome);
        }
    }
}
