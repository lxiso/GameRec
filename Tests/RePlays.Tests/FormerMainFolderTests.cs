using RePlays.Capture;
using RePlays.Library;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    // the recordings folder changes and comes back: a drive that was gone and the default was used meanwhile, or the user
    public sealed class FormerMainFolderTests : IDisposable {
        static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
        readonly string dir = Path.Combine(Path.GetTempPath(), "formermain_" + Guid.NewGuid().ToString("N"));
        readonly JsonJournalStore store;
        readonly string a, b;

        public FormerMainFolderTests() {
            a = Path.Combine(dir, "A");
            b = Path.Combine(dir, "B");
            Put(a, "Game/one-ses.mp4");
            Put(a, "Game/two-ses.mp4");
            Put(a, "Game/three-imp.mp4");
            Put(a, "Game/auto-clp.mp4", """{ "duration": 5, "fps": 60, "autoClip": { "actualLength": 5 } }""");
            Directory.CreateDirectory(b);
            store = new JsonJournalStore(Path.Combine(dir, "index"));
            store.Load();
        }
        public void Dispose() => Directory.Delete(dir, true);

        static void Put(string root, string rel, string sidecar = null) {
            string file = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(file), ".thumbs"));
            File.WriteAllText(file, rel);
            if (sidecar != null) File.WriteAllText(Path.Combine(Path.GetDirectoryName(file), ".thumbs", Path.GetFileNameWithoutExtension(file) + ".metadata"), sidecar);
        }

        // what the facade does each time the library is read
        void Open(string folder) {
            LibraryIndexer.DemoteMainRootIfMoved(store, folder, Now);
            LibraryIndexer.ReclaimFormerMain(store, folder);
            LibraryIndexer.Reconcile(store, LibraryIndexer.MainRootId, RootKind.Library, folder, Now, TimeZoneInfo.Utc);
        }
        MediaRecord Item(string name) => store.Items.Single(i => i.Rel == "Game/" + name);

        [Fact]
        public void The_folder_that_comes_back_can_be_written_again_and_its_items_keep_what_the_user_said() {
            Open(a);
            var one = Item("one-ses.mp4").Clone();
            one.Favorite = true;
            one.Tags.Add("best");
            store.Apply(JournalOp.Upsert(one));
            var kinds = store.Items.ToDictionary(i => i.Rel, i => (i.Id, i.Kind, i.Origin));

            Open(b);
            var files = new LibraryFileOps(DiskFileOps.Instance, () => store.Roots);
            Assert.Throws<ExternalRootReadOnlyException>(() => files.EnsureWritable(Path.Combine(a, "Game", "one-ses.mp4")));

            Open(a);
            files.EnsureWritable(Path.Combine(a, "Game", "one-ses.mp4"));
            // what was in the other one is still only read
            Assert.Throws<ExternalRootReadOnlyException>(() => files.EnsureWritable(Path.Combine(b, "x.mp4")));
            Assert.Equal(4, store.Items.Count);
            Assert.All(store.Items, i => Assert.Equal(LibraryIndexer.MainRootId, i.RootId));
            Assert.All(store.Items, i => Assert.Equal(kinds[i.Rel].Id, i.Id));
            Assert.Equal(MediaKind.Session, Item("two-ses.mp4").Kind);
            Assert.Equal(MediaOrigin.Recorded, Item("two-ses.mp4").Origin);
            Assert.Equal(MediaKind.AutoClip, Item("auto-clp.mp4").Kind);
            Assert.Equal(MediaKind.Import, Item("three-imp.mp4").Kind);
            Assert.Equal(MediaOrigin.Imported, Item("three-imp.mp4").Origin);
            Assert.True(Item("one-ses.mp4").Favorite);
            Assert.Equal(new[] { "best" }, Item("one-ses.mp4").Tags);
        }

        // what an index of the version before has: the folder back in use, with one or more read-only roots over it
        [Fact]
        public void An_index_that_already_has_the_folder_twice_is_mended() {
            Open(a);
            var main = store.Items.ToList();
            foreach (string id in new[] { "old_1", "old_2" }) {
                store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = id, Kind = RootKind.External, State = RootState.Online, Path = a }));
                foreach (var item in main) {
                    var copy = item.Clone();
                    copy.Id = Guid.NewGuid().ToString("N");
                    copy.RootId = id;
                    copy.Kind = MediaKind.Import;
                    copy.Origin = MediaOrigin.Imported;
                    store.Apply(JournalOp.Upsert(copy));
                }
            }
            Open(a);
            Assert.Equal(main.Select(i => i.Id).OrderBy(x => x), store.Items.Select(i => i.Id).OrderBy(x => x));
            new LibraryFileOps(DiskFileOps.Instance, () => store.Roots).EnsureWritable(Path.Combine(a, "Game", "one-ses.mp4"));
            Assert.False(LibraryIndexer.ReclaimFormerMain(store, a));
        }

        [Fact]
        public void A_folder_the_user_added_is_never_taken() {
            Open(b);
            store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "ext_1", Kind = RootKind.External, State = RootState.Online, Path = a }));
            store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "old_1", Kind = RootKind.External, State = RootState.Online, Path = a }));
            Assert.False(LibraryIndexer.ReclaimFormerMain(store, b));
            Assert.Throws<ExternalRootReadOnlyException>(() => new LibraryFileOps(DiskFileOps.Instance, () => store.Roots).EnsureWritable(Path.Combine(a, "x")));
        }

        [Fact]
        public void No_file_is_touched_by_the_change() {
            var before = Directory.GetFiles(a, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (File.ReadAllText(f), File.GetLastWriteTimeUtc(f)));
            Open(a);
            Open(b);
            Open(a);
            Assert.Equal(before, Directory.GetFiles(a, "*", SearchOption.AllDirectories).ToDictionary(f => f, f => (File.ReadAllText(f), File.GetLastWriteTimeUtc(f))));
        }
    }
}
