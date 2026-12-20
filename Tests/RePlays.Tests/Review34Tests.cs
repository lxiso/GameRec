using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    // the points of the review of E3.2/E3.3/E3.4 that were confirmed: each of these failed before it was fixed
    public class Review34Tests {
        // the journal cannot be appended to while a folder sits where its file should be
        sealed class BrokenJournal : IDisposable {
            readonly string path;
            readonly string aside;
            public BrokenJournal(string storeDir) {
                Directory.CreateDirectory(storeDir);
                path = Path.Combine(storeDir, JsonJournalStore.JournalName);
                aside = path + ".aside";
                if (File.Exists(path)) File.Move(path, aside);
                Directory.CreateDirectory(path);
            }
            public void Dispose() {
                if (Directory.Exists(path)) Directory.Delete(path);
                if (File.Exists(aside)) File.Move(aside, path);
            }
        }

        // a file layer that can do something at the moment a file is moved to a name
        sealed class HookFs : IFileOps {
            readonly DiskFileOps disk = DiskFileOps.Instance;
            public Action<string> OnMoveTo;
            public bool Exists(string path) => disk.Exists(path);
            public string ReadAllText(string path) => disk.ReadAllText(path);
            public void WriteAllText(string path, string content) => disk.WriteAllText(path, content);
            public void Move(string source, string destination, bool overwrite) {
                OnMoveTo?.Invoke(destination);
                disk.Move(source, destination, overwrite);
            }
            public void Replace(string source, string destination) => disk.Replace(source, destination);
            public void Copy(string source, string destination, bool overwrite) => disk.Copy(source, destination, overwrite);
            public void Delete(string path) => disk.Delete(path);
        }

        sealed class Env : IDisposable {
            public ListingHarness H = new();
            public LibraryService Service;
            public HookFs Fs = new();
            public DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            public Env() {
                H.Populate();
                H.Indexed("All Games", "Latest");
                Service = new LibraryService(H.Facade, H.Services, () => Now, Fs) { Volumes = new FixedVolume(VolumeInfo.Unknown) };
            }
            public JsonJournalStore Store => H.Facade.Store;
            public MediaRecord AnotherSession(MediaRecord not) => Store.Items.First(i => i.Kind == MediaKind.Session && i.Id != not.Id);
            public MediaRecord Session(string game) => Store.Items.First(i => i.Kind == MediaKind.Session && i.Rel.StartsWith(game + "/"));
            public string Full(string rel) => Path.Combine(H.Root, rel.Replace('/', Path.DirectorySeparatorChar));
            public string Thumb(MediaRecord r, string ext = ".jpg") => Path.Combine(Path.GetDirectoryName(Full(r.Rel)), ".thumbs", Path.GetFileNameWithoutExtension(r.Rel) + ext);
            public MutateResult Run(string op, IEnumerable<string> ids, MutateArgs args = null) => Service.Mutate(new MutateRequest { Op = op, Target = new MutateTarget { Ids = ids.ToList() }, Args = args });
            public JsonJournalStore Reload() {
                var store = new JsonJournalStore(H.StoreDir);
                store.Load();
                return store;
            }
            public TrashService TrashOn(JsonJournalStore store) => new(store, new LibraryFileOps(DiskFileOps.Instance, () => store.Roots), () => Now);
            public void Dispose() => H.Dispose();
        }

        // ---- restoring and the journal

        [Fact]
        public void Restoring_when_the_intent_cannot_be_written_moves_nothing() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            string trashId = e.Store.Trash.Single().TrashId;
            MutateResult result;
            using (new BrokenJournal(e.H.StoreDir)) result = e.Run("restore", [trashId]);
            Assert.Equal(0, result.Ok);
            Assert.Single(result.Failed);
            Assert.False(File.Exists(e.Full(item.Rel)));
            Assert.True(File.Exists(Path.Combine(e.H.Root, ".trash", trashId, Path.GetFileName(item.Rel))));
            Assert.Equal(TrashState.InTrash, e.Store.FindTrash(trashId).State);
            // and once the journal works again it can be restored
            Assert.Equal(1, e.Run("restore", [trashId]).Ok);
        }

        [Fact]
        public void Restoring_when_the_final_write_fails_puts_the_files_back_and_the_start_finds_it_in_the_trash_again() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            string trashId = e.Store.Trash.Single().TrashId;
            string original = e.Full(item.Rel);
            BrokenJournal broken = null;
            // the journal breaks at the moment the video is moved: the intent was written, the end cannot be
            e.Fs.OnMoveTo = destination => {
                if (string.Equals(destination, original, StringComparison.OrdinalIgnoreCase)) broken ??= new BrokenJournal(e.H.StoreDir);
            };
            var result = e.Run("restore", [trashId]);
            broken?.Dispose();
            e.Fs.OnMoveTo = null;

            Assert.Equal(0, result.Ok);
            Assert.Single(result.Failed);
            Assert.False(File.Exists(original)); // not left on its own where the index does not know it
            Assert.True(File.Exists(Path.Combine(e.H.Root, ".trash", trashId, Path.GetFileName(item.Rel))));
            Assert.True(File.Exists(e.Thumb(item)) == false);

            // the journal says "restoring" and the video is in the trash: at the start it is in the trash again
            var again = e.Reload();
            Assert.Equal(TrashState.Restoring, again.FindTrash(trashId).State);
            Assert.True(e.TrashOn(again).ReconcilePending(e.H.Root) >= 1);
            Assert.Equal(TrashState.InTrash, again.FindTrash(trashId).State);
            var back = e.TrashOn(again).Restore(trashId, e.H.Root);
            Assert.True(back.Ok);
            Assert.Equal(item.Id, again.Find(item.Id)?.Id);
            Assert.True(File.Exists(original));
            Assert.True(File.Exists(e.Thumb(item)));
        }

        [Fact]
        public void A_restore_that_a_crash_cut_after_the_move_is_finished_at_start_with_the_same_identity() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            var entry = e.Store.Trash.Single();
            // what the crash left: the intent written, the files back, the index not told
            entry.State = TrashState.Restoring;
            entry.RestoreRel = item.Rel;
            e.Store.Apply(JournalOp.ForTrash(entry));
            File.Move(Path.Combine(e.H.Root, ".trash", entry.TrashId, Path.GetFileName(item.Rel)), e.Full(item.Rel));
            foreach (var sidecar in entry.Sidecars) File.Move(Path.Combine(e.H.Root, sidecar.Rel.Replace('/', Path.DirectorySeparatorChar)), Path.Combine(e.H.Root, sidecar.OriginalRel.Replace('/', Path.DirectorySeparatorChar)));

            var store = e.Reload();
            Assert.True(e.TrashOn(store).ReconcilePending(e.H.Root) >= 1);
            Assert.Equal(TrashState.Restored, store.FindTrash(entry.TrashId).State);
            Assert.Equal(item.Rel, store.Find(item.Id).Rel);
        }

        [Fact]
        public void A_purge_whose_write_fails_is_not_taken_for_a_media_in_the_trash_at_the_next_start() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            string trashId = e.Store.Trash.Single().TrashId;
            MutateResult result;
            using (new BrokenJournal(e.H.StoreDir)) result = e.Run("purge", [trashId]);
            Assert.Single(result.Failed);
            Assert.False(File.Exists(Path.Combine(e.H.Root, ".trash", trashId, Path.GetFileName(item.Rel))));

            var store = e.Reload();
            e.TrashOn(store).ReconcilePending(e.H.Root);
            Assert.Equal(TrashState.Lost, store.FindTrash(trashId).State);
        }

        string NewAlbum(Env e, MediaRecord item) =>
            e.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = "A" }, Target = new MutateTarget { Ids = [item.Id] } }).AlbumId;

        [Fact]
        public void A_purge_whose_write_fails_leaves_the_albums_at_the_next_start_and_it_stays_so_after_another() {
            using var e = new Env();
            var item = e.Session("Valorant");
            string albumId = NewAlbum(e, item);
            e.Run("trash", [item.Id]);
            string trashId = e.Store.Trash.Single().TrashId;
            Assert.Contains(item.Id, e.Store.Albums.Single().MediaIds);
            using (new BrokenJournal(e.H.StoreDir)) Assert.Single(e.Run("purge", [trashId]).Failed);

            var store = e.Reload();
            // the album still names it: the purge could not write its end
            Assert.Contains(item.Id, store.Albums.Single(a => a.Id == albumId).MediaIds);
            Assert.True(e.TrashOn(store).ReconcilePending(e.H.Root) >= 1);
            Assert.Equal(TrashState.Lost, store.FindTrash(trashId).State);
            Assert.DoesNotContain(item.Id, store.Albums.Single(a => a.Id == albumId).MediaIds);

            // written, not only held in memory
            var again = e.Reload();
            Assert.Equal(TrashState.Lost, again.FindTrash(trashId).State);
            Assert.DoesNotContain(item.Id, again.Albums.Single(a => a.Id == albumId).MediaIds);
        }

        [Fact]
        public void An_entry_already_lost_with_the_media_still_in_an_album_is_cleaned_at_start_and_only_what_it_names() {
            using var e = new Env();
            var lost = e.Session("Valorant");
            var kept = e.AnotherSession(lost);
            string albumId = NewAlbum(e, lost);
            e.Service.Mutate(new MutateRequest { Op = "albumAdd", Args = new MutateArgs { AlbumId = albumId }, Target = new MutateTarget { Ids = [kept.Id] } });
            e.Run("trash", [lost.Id]);
            string trashId = e.Store.Trash.Single().TrashId;
            using (new BrokenJournal(e.H.StoreDir)) Assert.Single(e.Run("purge", [trashId]).Failed);
            var store = e.Reload();
            // a start of the version that did not know the albums: lost, and still in the album
            var entry = store.FindTrash(trashId);
            entry.State = TrashState.Lost;
            store.Apply(JournalOp.ForTrash(entry));
            Assert.Contains(lost.Id, store.Albums.Single().MediaIds);

            Assert.True(e.TrashOn(store).ReconcilePending(e.H.Root) >= 1);
            var ids = store.Albums.Single().MediaIds;
            Assert.DoesNotContain(lost.Id, ids);
            Assert.Contains(kept.Id, ids);
            Assert.True(File.Exists(e.Full(kept.Rel)));
        }

        [Fact]
        public void The_reconciliation_after_a_failed_purge_touches_nothing_outside_the_root() {
            using var e = new Env();
            var item = e.Session("Valorant");
            string outside = Path.Combine(e.H.Base, "outside.mp4");
            File.WriteAllText(outside, "not yours");
            e.Run("trash", [item.Id]);
            string trashId = e.Store.Trash.Single().TrashId;
            using (new BrokenJournal(e.H.StoreDir)) Assert.Single(e.Run("purge", [trashId]).Failed);
            var store = e.Reload();
            e.TrashOn(store).ReconcilePending(e.H.Root);
            Assert.True(File.Exists(outside));
            Assert.Equal("not yours", File.ReadAllText(outside));
        }

        // ---- the copies of an unreadable metadata

        [Fact]
        public void Deleting_for_good_keeps_the_copies_of_an_unreadable_metadata_as_the_design_says_and_purging_takes_what_went_to_the_trash() {
            using var e = new Env();
            var item = e.Session("Valorant");
            File.WriteAllText(e.Thumb(item, ".metadata.corrupt"), "kept");
            File.WriteAllText(e.Thumb(item, ".metadata.corrupt.1"), "kept");
            var media = MediaPathGuard.ResolveOrThrow(e.H.Root, item.Rel);
            MediaDeleter.Delete(media, DiskFileOps.Instance);
            Assert.False(File.Exists(e.Full(item.Rel)));
            Assert.False(File.Exists(e.Thumb(item)));
            // evidence of a file the user could not read stays (arquitetura, "Desvios do desenho")
            Assert.True(File.Exists(e.Thumb(item, ".metadata.corrupt")));
            Assert.True(File.Exists(e.Thumb(item, ".metadata.corrupt.1")));

            var other = e.AnotherSession(item);
            Directory.CreateDirectory(Path.GetDirectoryName(e.Thumb(other)));
            File.WriteAllText(e.Thumb(other, ".metadata.corrupt.2"), "kept");
            e.Run("trash", [other.Id]);
            string trashId = e.Store.Trash.Single().TrashId;
            Assert.Equal(1, e.Run("purge", [trashId]).Ok);
            Assert.False(File.Exists(e.Thumb(other, ".metadata.corrupt.2")));
            Assert.False(Directory.Exists(Path.Combine(e.H.Root, ".trash", trashId)));
        }

        [Fact]
        public void A_recordings_folder_that_is_not_there_does_not_make_what_is_in_its_trash_lost() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            var store = e.Reload();
            Assert.Equal(0, e.TrashOn(store).ReconcilePending(Path.Combine(e.H.Base, "unplugged")));
            Assert.Equal(TrashState.InTrash, store.Trash.Single().State);
        }

        // ---- setGame and the journal

        [Fact]
        public void Changing_the_game_when_the_journal_cannot_be_written_puts_the_files_back() {
            using var e = new Env();
            var item = e.Session("Valorant");
            File.WriteAllText(e.Thumb(item, ".metadata.corrupt"), "kept");
            MutateResult result;
            using (new BrokenJournal(e.H.StoreDir))
                result = e.Run("setGame", [item.Id], new MutateArgs { Game = "Other" });
            Assert.Equal(0, result.Ok);
            Assert.Equal("JournalFailed", Assert.Single(result.Failed).Code);
            Assert.True(File.Exists(e.Full(item.Rel)));
            Assert.True(File.Exists(e.Thumb(item)));
            Assert.True(File.Exists(e.Thumb(item, ".metadata.corrupt")));
            Assert.False(File.Exists(Path.Combine(e.H.Root, "Other", Path.GetFileName(item.Rel))));
            Assert.Equal(item.Rel, e.Store.Find(item.Id).Rel);
        }

        // ---- permanent deletion and the journal

        [Fact]
        public void Deleting_for_good_when_the_journal_cannot_be_written_deletes_nothing() {
            using var e = new Env();
            var item = e.Session("Valorant");
            string album = e.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = "A" }, Target = new MutateTarget { Ids = [item.Id] } }).AlbumId;
            using (new BrokenJournal(e.H.StoreDir)) {
                Assert.ThrowsAny<Exception>(() => RetentionExecutor.DeleteForGood(item, e.Store, DiskFileOps.Instance, e.H.Root));
            }
            Assert.True(File.Exists(e.Full(item.Rel)));
            Assert.NotNull(e.Store.Find(item.Id));
            Assert.Contains(item.Id, e.Store.Albums.Single(a => a.Id == album).MediaIds);
        }

        [Fact]
        public void Deleting_for_good_when_the_file_cannot_be_deleted_gives_the_index_back_what_it_knew() {
            using var e = new Env();
            var item = e.Session("Valorant");
            string album = e.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = "A" }, Target = new MutateTarget { Ids = [item.Id] } }).AlbumId;
            using var locked = new FileStream(e.Full(item.Rel), FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!OperatingSystem.IsWindows()) return; // a file that is open can be deleted elsewhere
            Assert.ThrowsAny<Exception>(() => RetentionExecutor.DeleteForGood(item, e.Store, DiskFileOps.Instance, e.H.Root));
            Assert.NotNull(e.Store.Find(item.Id));
            Assert.Contains(item.Id, e.Store.Albums.Single(a => a.Id == album).MediaIds);
        }

        // ---- the order of the cleanup under pressure

        [Fact]
        public void Under_pressure_the_trash_is_purged_first_and_the_sessions_are_kept_when_that_was_enough() {
            using var e = new Env();
            var sessions = e.Store.Items.Where(i => i.Kind == MediaKind.Session && i.DurationSec > 0).OrderBy(i => i.CapturedAtUtc).ToList();
            var trashed = sessions[0];
            var victim = sessions[1];
            e.Run("trash", [trashed.Id]);
            var entry = e.Store.Trash.Single();
            var policy = new RetentionPolicy { WriteGuardMinutes = 0 };
            var plan = new RetentionPlan {
                Pressure = true,
                PressureNeedBytes = entry.SizeBytes, // exactly what the trash gives back
                TrashPurges = [entry.TrashId],
                Items = [new PlannedItem { Item = victim, Action = PlannedAction.DeletePermanently, Reason = "pressure" }],
            };
            var log = new List<string>();
            var run = RetentionExecutor.Execute(plan, e.Store, e.TrashOn(e.Store), DiskFileOps.Instance, e.H.Root, policy, new ProtectionContext(), e.Now, log.Add);
            Assert.Equal(1, run.Purged);
            Assert.Equal(0, run.Deleted);
            Assert.True(File.Exists(e.Full(victim.Rel)));
            Assert.NotNull(e.Store.Find(victim.Id));
        }

        [Fact]
        public void Under_pressure_the_sessions_go_when_the_trash_could_not_give_enough_back() {
            using var e = new Env();
            var sessions = e.Store.Items.Where(i => i.Kind == MediaKind.Session && i.DurationSec > 0).OrderBy(i => i.CapturedAtUtc).ToList();
            var victim = sessions[0];
            var plan = new RetentionPlan {
                Pressure = true,
                PressureNeedBytes = 1000,
                TrashPurges = ["t_00000000"], // not in the ledger: nothing is freed
                Items = [new PlannedItem { Item = victim, Action = PlannedAction.DeletePermanently, Reason = "pressure" }],
            };
            var run = RetentionExecutor.Execute(plan, e.Store, e.TrashOn(e.Store), DiskFileOps.Instance, e.H.Root, new RetentionPolicy { WriteGuardMinutes = 0 }, new ProtectionContext(), e.Now, _ => { });
            Assert.Equal(1, run.Deleted);
            Assert.False(File.Exists(e.Full(victim.Rel)));
        }

        [Fact]
        public void The_plan_says_how_much_the_disk_needs_and_does_not_count_twice_what_it_deletes_for_age() {
            var now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            const long gb = 1024L * 1024 * 1024;
            var main = new LibraryRoot { Id = "main", Kind = RootKind.Library, State = RootState.Online };
            MediaRecord S(string id, int days) => new() { Id = id, RootId = "main", Rel = "G/" + id + "-ses.mp4", Kind = MediaKind.Session, SizeBytes = 3 * gb, CapturedAtUtc = now.AddDays(-days), MtimeUtc = now.AddDays(-days), DurationSec = 60, Probe = ProbeState.Done };
            var items = new List<MediaRecord> { S("old", 100), S("mid", 50), S("new", 10) };
            // 95 of 100 GB used: 5 GB over. The old one goes for age (trash disabled: for good, 3 GB), 2 GB are still needed
            var plan = RetentionPlanner.Plan(items, [main], [], new RetentionPolicy { TrashEnabled = false, ManageTimeLimitDays = 60 }, new VolumeInfo { Known = true, TotalBytes = 100 * gb, FreeBytes = 5 * gb }, 9 * gb, now, new ProtectionContext());
            Assert.Equal(5 * gb, plan.PressureNeedBytes);
            Assert.Equal(["old", "mid"], plan.Items.Select(i => i.Item.Id).ToArray());
            Assert.All(plan.Items, i => Assert.Equal(PlannedAction.DeletePermanently, i.Action));
        }

        // ---- the legacy Delete and the other roots

        [Fact]
        public void Delete_by_name_acts_on_the_recordings_folder_and_not_on_an_external_root_with_the_same_path() {
            using var e = new Env();
            var item = e.Session("Valorant");
            string external = Path.Combine(e.H.Base, "External");
            Directory.CreateDirectory(Path.Combine(external, "Valorant"));
            File.WriteAllText(Path.Combine(external, item.Rel.Replace('/', Path.DirectorySeparatorChar)), "outside");
            LibraryIndexer.Reconcile(e.Store, "ext", RootKind.External, external, e.Now, TimeZoneInfo.Local);
            Assert.Equal(2, e.Store.Items.Count(i => i.Rel == item.Rel));

            var result = e.Service.TrashByKeys([item.Rel]);
            Assert.Equal(1, result.Ok);
            Assert.Empty(result.Failed);
            Assert.False(File.Exists(e.Full(item.Rel)));
            Assert.Equal("outside", File.ReadAllText(Path.Combine(external, item.Rel.Replace('/', Path.DirectorySeparatorChar))));
            Assert.Equal(item.Id, e.Store.Trash.Single().MediaId);
        }

        // ---- the case of a folder name in a partial scan

        [Fact]
        public void A_folder_that_could_not_be_read_covers_the_known_names_by_the_rule_of_the_platform() {
            var scan = new ScanResult();
            scan.IncompleteFolders.Add("valorant"); // the folder was renamed in its case only, and cannot be read
            bool covered = scan.CoversPath("Valorant/a-ses.mp4");
            // on Windows it is the same folder: the scan cannot say the file is gone
            Assert.Equal(!OperatingSystem.IsWindows(), covered);
        }

        // ---- the files kept next to a media

        [Fact]
        public void Every_kept_copy_of_a_metadata_file_goes_with_its_media_and_nobody_elses()
        {
            using var e = new Env();
            var item = e.Session("Valorant");
            var neighbour = e.Store.Items.First(i => i.Kind == MediaKind.Session && i.Id != item.Id && i.Rel.StartsWith("Valorant/"));
            foreach (string ext in new[] { ".metadata.corrupt.4", ".metadata.corrupt.40", ".metadata.corrupt.99" }) File.WriteAllText(e.Thumb(item, ext), "mine " + ext);
            File.WriteAllText(e.Thumb(neighbour, ".metadata.corrupt.4"), "theirs");

            var result = e.Run("setGame", [item.Id], new MutateArgs { Game = "Other" });
            Assert.Equal(1, result.Ok);
            string moved = Path.Combine(e.H.Root, "Other", ".thumbs", Path.GetFileNameWithoutExtension(item.Rel));
            foreach (string ext in new[] { ".metadata.corrupt.4", ".metadata.corrupt.40", ".metadata.corrupt.99" }) {
                Assert.Equal("mine " + ext, File.ReadAllText(moved + ext));
                Assert.False(File.Exists(e.Thumb(item, ext)));
            }
            Assert.Equal("theirs", File.ReadAllText(e.Thumb(neighbour, ".metadata.corrupt.4")));
        }

        [Fact]
        public void The_kept_copies_go_to_the_trash_with_the_media_and_come_back()
        {
            using var e = new Env();
            var item = e.Session("Valorant");
            File.WriteAllText(e.Thumb(item, ".metadata.corrupt.7"), "kept");
            e.Run("trash", [item.Id]);
            Assert.False(File.Exists(e.Thumb(item, ".metadata.corrupt.7")));
            string trashId = e.Store.Trash.Single().TrashId;
            Assert.Equal(1, e.Run("restore", [trashId]).Ok);
            Assert.Equal("kept", File.ReadAllText(e.Thumb(item, ".metadata.corrupt.7")));
        }

        // ---- parent sessions and the case of a folder

        [Fact]
        public void Games_that_differ_only_in_case_are_the_same_folder_only_where_the_file_system_says_so() {
            DateTime t = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);
            var session = new MediaRecord { Id = "s", RootId = "main", Rel = "valorant/a-ses.mp4", Kind = MediaKind.Session, State = ItemState.Ok, CapturedAtUtc = t, DurationSec = 600 };
            var clip = new MediaRecord { Id = "c", RootId = "main", Rel = "Valorant/b-clp.mp4", Kind = MediaKind.Clip, State = ItemState.Ok, CapturedAtUtc = t.AddMinutes(1) };
            var changed = ParentLinker.Resolve([session, clip]);
            Assert.Equal(OperatingSystem.IsWindows(), changed.Any(c => c.Id == "c" && c.ParentId == "s"));
        }
    }
}
