using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    // the points of the review of E3.1
    public class Review31Tests {
        static readonly DateTime Now = LibraryFixture.Now;

        static JsonJournalStore Migrated(LibraryFixture box) {
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            return store;
        }

        // ---- a scan that could not see everything does not say anything is gone

        [Fact]
        public void A_folder_that_cannot_be_read_does_not_make_what_is_in_it_missing() {
            using var box = new LibraryFixture();
            box.Video("Valorant/Season2/a-ses.mp4", 50, LibraryFixture.Meta(1, 30));
            box.Video("Valorant/Season2/Deep/b-ses.mp4", 60, LibraryFixture.Meta(1, 30));
            var store = Migrated(box);
            int total = store.Count;

            // Season2 cannot be listed; a file elsewhere was really deleted
            File.Delete(Path.Combine(box.Root, "CS2", "old-man.mov"));
            var seams = new ScanSeams {
                Enumerate = d => d.Name == "Season2" ? throw new UnauthorizedAccessException("denied") : d.EnumerateFileSystemInfos(),
            };
            var result = LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, Now.AddHours(1), LibraryFixture.Zone, null, null, default, null, seams);

            Assert.Equal(1, result.MarkedMissing);
            Assert.Equal(2, result.Uncertain);
            Assert.Equal(ItemState.Ok, store.Items.Single(i => i.Rel == "Valorant/Season2/a-ses.mp4").State);
            Assert.Equal(ItemState.Ok, store.Items.Single(i => i.Rel == "Valorant/Season2/Deep/b-ses.mp4").State);
            Assert.Equal(ItemState.Missing, store.Items.Single(i => i.Rel == "CS2/old-man.mov").State);
            Assert.Equal(total, store.Count);
        }

        [Fact]
        public void A_root_that_cannot_be_listed_at_all_marks_nothing() {
            using var box = new LibraryFixture();
            var store = Migrated(box);
            var seams = new ScanSeams { Enumerate = d => throw new IOException("the drive went away") };
            var result = LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, Now.AddHours(1), LibraryFixture.Zone, null, null, default, null, seams);
            Assert.Equal(0, result.MarkedMissing);
            Assert.Equal(store.Count, result.Uncertain);
            Assert.All(store.Items, i => Assert.Equal(ItemState.Ok, i.State));
        }

        [Fact]
        public void A_listing_that_breaks_half_way_is_taken_as_incomplete() {
            using var box = new LibraryFixture();
            var store = Migrated(box);
            IEnumerable<FileSystemInfo> Breaking(DirectoryInfo d) {
                foreach (var child in d.EnumerateFileSystemInfos()) {
                    yield return child;
                    if (d.Name == "CS2") throw new IOException("broke in the middle");
                }
            }
            File.Delete(Path.Combine(box.Root, "CS2", "old-man.mov"));
            File.Delete(Path.Combine(box.Root, "CS2", "broken-ses.mp4"));
            var result = LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, Now.AddHours(1), LibraryFixture.Zone, null, null, default, null, new ScanSeams { Enumerate = Breaking });
            // nothing under CS2 can be called gone, whatever the listing happened to reach
            Assert.Equal(0, result.MarkedMissing);
            Assert.All(store.Items.Where(i => i.Rel.StartsWith("CS2/")), i => Assert.Equal(ItemState.Ok, i.State));
        }

        [Fact]
        public void Coverage_is_by_folder_so_a_sibling_with_a_similar_name_is_still_covered() {
            var scan = new ScanResult();
            scan.IncompleteFolders.Add("Game/Sub");
            Assert.False(scan.CoversPath("Game/Sub/x-ses.mp4"));
            Assert.False(scan.CoversPath("Game/Sub/Deeper/x-ses.mp4"));
            Assert.True(scan.CoversPath("Game/Sub2/x-ses.mp4"));
            Assert.True(scan.CoversPath("Game/x-ses.mp4"));
            scan.IncompleteFolders.Add("");
            Assert.False(scan.CoversPath("Anything/x-ses.mp4"));
        }

        // ---- files that are links

        [Fact]
        public void A_file_that_is_a_link_is_not_indexed() {
            using var box = new LibraryFixture();
            box.Video("Valorant/linked-ses.mp4", 77, LibraryFixture.Meta(1, 30));
            var seams = new ScanSeams { IsLink = info => info.Name == "linked-ses.mp4" };
            var store = box.NewStore();
            store.Load();
            LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, Now, LibraryFixture.Zone, null, null, default, null, seams);
            Assert.DoesNotContain(store.Items, i => i.Rel.EndsWith("linked-ses.mp4"));
            Assert.Contains(store.Items, i => i.Rel.EndsWith("2026_01_01_10_00_00-ses.mp4"));
        }

        [RequiresSymlinkFact]
        public void A_real_symbolic_link_to_a_media_outside_the_root_is_not_indexed() {
            using var box = new LibraryFixture();
            string outside = Path.Combine(box.Base, "outside-ses.mp4");
            File.WriteAllText(outside, "outside");
            File.CreateSymbolicLink(Path.Combine(box.Root, "Valorant", "away-ses.mp4"), outside);
            var store = Migrated(box);
            Assert.DoesNotContain(store.Items, i => i.Rel.EndsWith("away-ses.mp4"));
        }

        [Fact]
        public void An_item_that_became_a_link_is_no_longer_trusted() {
            using var box = new LibraryFixture();
            var store = Migrated(box);
            var seams = new ScanSeams { IsLink = info => info.Name == "root-ses.mp4" };
            var result = LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, Now.AddHours(1), LibraryFixture.Zone, null, null, default, null, seams);
            Assert.Equal(ItemState.Missing, store.Items.Single(i => i.Rel == "root-ses.mp4").State);
            Assert.Equal(1, result.MarkedMissing);
        }

        // ---- the journal is kept before anything is dropped from it

        string JournalPath(LibraryFixture box) => Path.Combine(box.StoreDir, JsonJournalStore.JournalName);

        [Fact]
        public void A_damaged_line_in_the_middle_is_kept_in_a_copy_asks_for_a_rebuild_and_the_original_bytes_are_there() {
            using var box = new LibraryFixture(withFiles: false);
            var store = box.NewStore();
            store.Load();
            for (int i = 0; i < 4; i++) store.Apply(JournalOp.Upsert(new MediaRecord { Id = "id" + i, RootId = "main", Rel = "G/" + i + "-ses.mp4" }));
            var lines = File.ReadAllLines(JournalPath(box)).ToList();
            lines[1] = "{\"seq\":2,\"op\":\"upsertItem\",\"item\":{\"id\":";
            string damaged = string.Join("\n", lines) + "\n";
            File.WriteAllText(JournalPath(box), damaged);

            var again = box.NewStore();
            var report = again.Load();
            Assert.True(report.JournalDamaged);
            Assert.True(report.NeedsRebuild);
            Assert.True(report.JournalSequenceGap); // operation 2 is missing between 1 and 3
            Assert.NotNull(report.JournalKeptAs);
            Assert.Equal(damaged, File.ReadAllText(report.JournalKeptAs));
            Assert.Equal(["id0", "id2", "id3"], again.Items.Select(i => i.Id).OrderBy(x => x).ToArray());
            // and the live journal no longer carries the damaged line
            Assert.DoesNotContain("\"id\":\n", File.ReadAllText(JournalPath(box)));
            Assert.Equal(0, box.NewStore().Load().JournalLinesDiscarded);
        }

        [Fact]
        public void A_cut_tail_is_kept_in_a_copy_too_and_does_not_ask_for_a_rebuild() {
            using var box = new LibraryFixture(withFiles: false);
            var store = box.NewStore();
            store.Load();
            for (int i = 0; i < 3; i++) store.Apply(JournalOp.Upsert(new MediaRecord { Id = "id" + i, RootId = "main", Rel = "G/" + i + "-ses.mp4" }));
            string full = File.ReadAllText(JournalPath(box));
            string cut = full.Substring(0, full.Length - 20);
            File.WriteAllText(JournalPath(box), cut);

            var report = box.NewStore().Load();
            Assert.True(report.JournalTailCut);
            Assert.False(report.JournalDamaged);
            Assert.False(report.JournalSequenceGap);
            Assert.False(report.NeedsRebuild);
            Assert.Equal(cut, File.ReadAllText(report.JournalKeptAs));
        }

        [Fact]
        public void Operations_missing_between_two_that_are_there_are_reported_as_a_gap() {
            using var box = new LibraryFixture(withFiles: false);
            var store = box.NewStore();
            store.Load();
            for (int i = 0; i < 4; i++) store.Apply(JournalOp.Upsert(new MediaRecord { Id = "id" + i, RootId = "main", Rel = "G/" + i + "-ses.mp4" }));
            var lines = File.ReadAllLines(JournalPath(box)).ToList();
            lines.RemoveAt(1);
            File.WriteAllText(JournalPath(box), string.Join("\n", lines) + "\n");
            var report = box.NewStore().Load();
            Assert.True(report.JournalSequenceGap);
            Assert.True(report.NeedsRebuild);
            Assert.False(report.JournalDamaged);
        }

        sealed class CopyFailsFs : IFileOps {
            readonly DiskFileOps disk = DiskFileOps.Instance;
            public bool Exists(string path) => disk.Exists(path);
            public string ReadAllText(string path) => disk.ReadAllText(path);
            public void WriteAllText(string path, string content) => disk.WriteAllText(path, content);
            public void Move(string source, string destination, bool overwrite) => disk.Move(source, destination, overwrite);
            public void Replace(string source, string destination) => disk.Replace(source, destination);
            public void Copy(string source, string destination, bool overwrite) {
                if (destination.Contains("corrupt-")) throw new IOException("cannot copy");
                disk.Copy(source, destination, overwrite);
            }
            public void Delete(string path) => disk.Delete(path);
        }

        [Fact]
        public void When_the_journal_cannot_be_kept_the_live_one_is_not_rewritten_and_the_next_write_starts_a_new_line() {
            using var box = new LibraryFixture(withFiles: false);
            var store = box.NewStore();
            store.Load();
            for (int i = 0; i < 3; i++) store.Apply(JournalOp.Upsert(new MediaRecord { Id = "id" + i, RootId = "main", Rel = "G/" + i + "-ses.mp4" }));
            string full = File.ReadAllText(JournalPath(box));
            string cut = full.Substring(0, full.Length - 20);
            File.WriteAllText(JournalPath(box), cut);

            var again = box.NewStore(new CopyFailsFs());
            var report = again.Load();
            Assert.Null(report.JournalKeptAs);
            Assert.Equal(cut, File.ReadAllText(JournalPath(box)));

            again.Apply(JournalOp.Upsert(new MediaRecord { Id = "new", RootId = "main", Rel = "G/new-ses.mp4" }));
            var third = box.NewStore();
            third.Load();
            Assert.NotNull(third.Find("new"));
            Assert.NotNull(third.Find("id0"));
        }

        // ---- what the store holds cannot be changed from outside

        [Fact]
        public void Changing_what_a_read_returns_changes_nothing_in_the_store_or_on_disk() {
            using var box = new LibraryFixture();
            var store = Migrated(box);
            string id = store.Items.First().Id;
            string rel = store.Find(id).Rel;

            var item = store.Find(id);
            item.Favorite = true;
            item.Tags.Add("hacked");
            item.State = ItemState.Missing;
            foreach (var i in store.Items) i.Rel = "changed";
            var root = store.FindRoot("main");
            root.State = RootState.Offline;
            foreach (var r in store.Roots) r.State = RootState.Offline;

            Assert.False(store.Find(id).Favorite);
            Assert.Empty(store.Find(id).Tags);
            Assert.Equal(ItemState.Ok, store.Find(id).State);
            Assert.Equal(rel, store.Find(id).Rel);
            Assert.Equal(RootState.Online, store.FindRoot("main").State);
            var reloaded = box.NewStore();
            reloaded.Load();
            Assert.False(reloaded.Find(id).Favorite);
            Assert.Equal(rel, reloaded.Find(id).Rel);
        }

        [Fact]
        public void Changing_an_object_after_it_was_applied_changes_nothing_in_the_store() {
            using var box = new LibraryFixture(withFiles: false);
            var store = box.NewStore();
            store.Load();
            var item = new MediaRecord { Id = "a", RootId = "main", Rel = "G/a-ses.mp4", Tags = ["one"] };
            store.Apply(JournalOp.Upsert(item));
            item.Favorite = true;
            item.Tags.Add("two");
            Assert.False(store.Find("a").Favorite);
            Assert.Equal(["one"], store.Find("a").Tags);
            var root = new LibraryRoot { Id = "r", Kind = RootKind.External };
            store.Apply(JournalOp.ForRoot(root));
            root.State = RootState.Offline;
            Assert.Equal(RootState.Online, store.FindRoot("r").State);
        }

        // ---- a root that is offline

        [Fact]
        public void Twenty_items_of_an_offline_root_are_offline_for_the_interface_and_come_back_with_the_same_identity() {
            using var box = new LibraryFixture(withFiles: false);
            string external = Path.Combine(box.Base, "External");
            for (int i = 0; i < 20; i++) {
                Directory.CreateDirectory(Path.Combine(external, "G"));
                File.WriteAllText(Path.Combine(external, "G", "2026_03_01_10_00_" + i.ToString("D2") + "-ses.mp4"), new string('x', i + 1));
            }
            var store = box.NewStore();
            store.Load();
            LibraryIndexer.Reconcile(store, "ext", RootKind.External, external, Now, LibraryFixture.Zone);
            var ids = store.Items.ToDictionary(i => i.Rel, i => i.Id);
            Assert.Equal(20, ids.Count);

            string away = external + "-unplugged";
            Directory.Move(external, away);
            var offline = LibraryIndexer.Reconcile(store, "ext", RootKind.External, external, Now.AddHours(1), LibraryFixture.Zone);
            Assert.True(offline.RootOffline);
            var roots = store.Roots;
            Assert.All(store.Items, i => {
                Assert.Equal(ItemState.Ok, i.State); // not rewritten one by one
                Assert.Equal(ItemState.Offline, Availability.Effective(i, roots)); // but not available
            });
            // and it is not a question of being missing
            Assert.DoesNotContain(store.Items, i => i.State == ItemState.Missing);

            Directory.Move(away, external);
            var back = LibraryIndexer.Reconcile(store, "ext", RootKind.External, external, Now.AddHours(2), LibraryFixture.Zone);
            Assert.Equal(0, back.Added + back.MarkedMissing);
            Assert.Equal(20, back.Unchanged);
            Assert.Equal(ids, store.Items.ToDictionary(i => i.Rel, i => i.Id));
            var rootsBack = store.Roots;
            Assert.All(store.Items, i => Assert.Equal(ItemState.Ok, Availability.Effective(i, rootsBack)));
        }

        [Fact]
        public void An_item_missing_stays_missing_and_an_item_of_an_unknown_root_is_not_available() {
            var roots = new[] { new LibraryRoot { Id = "main", State = RootState.Online } };
            Assert.Equal(ItemState.Missing, Availability.Effective(new MediaRecord { RootId = "main", State = ItemState.Missing }, roots));
            Assert.Equal(ItemState.Offline, Availability.Effective(new MediaRecord { RootId = "ghost", State = ItemState.Ok }, roots));
            Assert.Equal(ItemState.Ok, Availability.Effective(new MediaRecord { RootId = "main", State = ItemState.Ok }, roots));
        }

        [Fact]
        public void A_root_that_is_offline_overrides_the_state_of_its_items_and_missing_comes_back_when_it_is_online() {
            var root = new LibraryRoot { Id = "ext", State = RootState.Online };
            var missing = new MediaRecord { RootId = "ext", State = ItemState.Missing };
            Assert.Equal(ItemState.Missing, Availability.Effective(missing, new[] { root }));

            root.State = RootState.Offline;
            Assert.Equal(ItemState.Offline, Availability.Effective(missing, new[] { root }));
            Assert.Equal(ItemState.Offline, Availability.Effective(new MediaRecord { RootId = "ext", State = ItemState.Unreadable }, new[] { root }));
            Assert.Equal(ItemState.Offline, Availability.Effective(new MediaRecord { RootId = "ext", State = ItemState.Ok }, new[] { root }));

            root.State = RootState.Online;
            Assert.Equal(ItemState.Missing, Availability.Effective(missing, new[] { root }));
        }
    }
}
