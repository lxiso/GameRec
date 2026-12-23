using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace RePlays.Tests {
    // What the measurement with a large library (E3.6b2b2f) changed in how the store reads its files has to read what it always
    // read: whatever the encoding of the snapshot, a damaged one, repeated ids; and a library of the size of the goal comes
    // back whole. No time is asserted here (the numbers are in the benchmark, which is not a test)
    public class LargeLibraryTests : IDisposable {
        readonly string dir = Path.Combine(Path.GetTempPath(), "replays-large-" + Guid.NewGuid().ToString("N"));
        static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        string Snapshot => Path.Combine(dir, JsonJournalStore.SnapshotName);

        public void Dispose() {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }

        static MediaRecord Item(string id, string title = null, long size = 1) => new() {
            Id = id, RootId = "main", Rel = "G/" + id + "-ses.mp4", Kind = MediaKind.Session, SizeBytes = size, Title = title,
            CapturedAtUtc = Now, MtimeUtc = Now, AddedAtUtc = Now, StateSinceUtc = Now,
        };

        JsonJournalStore Loaded(IFileOps fs = null) {
            var store = new JsonJournalStore(dir, fs, () => Now, null);
            store.Load();
            return store;
        }

        // a snapshot with two items, written by the store itself and then rewritten in the encoding asked for
        void WriteSnapshot(Func<string, byte[]> encode, string title = "Ação – final") {
            var store = Loaded();
            store.ApplyBatch([JournalOp.Upsert(Item("a", title, 5)), JournalOp.Upsert(Item("b", null, 6))]);
            Assert.True(store.Compact());
            File.WriteAllBytes(Snapshot, encode(File.ReadAllText(Snapshot)));
        }

        [Fact]
        public void A_snapshot_with_a_utf8_mark_is_read() {
            WriteSnapshot(text => new UTF8Encoding(true).GetPreamble().Concat(new UTF8Encoding(false).GetBytes(text)).ToArray());
            var store = Loaded();
            Assert.False(store.Report.NeedsRebuild);
            Assert.Equal("Ação – final", store.Find("a").Title);
            Assert.Equal(2, store.Count);
        }

        [Fact]
        public void A_snapshot_in_utf16_is_read() {
            WriteSnapshot(text => new UnicodeEncoding(false, true).GetPreamble().Concat(new UnicodeEncoding(false, true).GetBytes(text)).ToArray());
            var store = Loaded();
            Assert.False(store.Report.NeedsRebuild);
            Assert.Equal("Ação – final", store.Find("a").Title);
            Assert.Equal(2, store.Count);
        }

        [Fact]
        public void A_byte_that_is_not_utf8_is_read_as_it_was_by_the_text_reading() {
            // a lone 0xFF in the middle of the title: the text reading makes it the replacement character
            WriteSnapshot(text => {
                byte[] bytes = new UTF8Encoding(false).GetBytes(text.Replace("final", "fi@nal"));
                int at = Array.IndexOf(bytes, (byte)'@');
                bytes[at] = 0xFF;
                return bytes;
            });
            var store = Loaded();
            Assert.False(store.Report.NeedsRebuild);
            Assert.Equal("Ação – fi�nal", store.Find("a").Title);
        }

        [Fact]
        public void A_snapshot_that_is_not_json_is_kept_aside_and_the_state_rebuilt_as_before() {
            WriteSnapshot(_ => [0x7B, 0x22, 0x69]);
            var store = Loaded();
            Assert.True(store.Report.NeedsRebuild);
            Assert.NotNull(store.Report.CorruptSnapshotKeptAs);
            Assert.True(File.Exists(store.Report.CorruptSnapshotKeptAs));
            Assert.Equal(0, store.Count);
        }

        [Fact]
        public void An_empty_snapshot_is_a_snapshot_that_cannot_be_read() {
            WriteSnapshot(_ => []);
            var store = Loaded();
            Assert.True(store.Report.NeedsRebuild);
            Assert.NotNull(store.Report.CorruptSnapshotKeptAs);
        }

        [Fact]
        public void The_last_of_two_records_with_one_id_is_the_one_kept_and_the_order_is_the_order_they_came_in() {
            WriteSnapshot(text => {
                // a, b, then a again with another size: the snapshot of an older version could hold it
                var state = System.Text.Json.JsonSerializer.Deserialize<LibraryState>(text, LibraryJson.Options);
                var again = Item("a", "second", 77);
                state.Items = [state.Items.First(i => i.Id == "a"), state.Items.First(i => i.Id == "b"), again, new MediaRecord { Id = "", Rel = "x" }];
                return new UTF8Encoding(false).GetBytes(System.Text.Json.JsonSerializer.Serialize(state, LibraryJson.Options));
            });
            var store = Loaded();
            Assert.Equal(["a", "b"], store.Items.Select(i => i.Id).ToArray());
            Assert.Equal("second", store.Find("a").Title);
            Assert.Equal(77, store.Find("a").SizeBytes);
        }

        // a file layer that only knows how to read a text, as the ones the tests of the other parts of the library use: the store
        // reaches its snapshot through the default of ReadAllBytes
        sealed class TextOnlyFs : IFileOps {
            readonly DiskFileOps disk = DiskFileOps.Instance;
            public int TextReads;
            public bool Exists(string path) => disk.Exists(path);
            public string ReadAllText(string path) {
                TextReads++;
                return disk.ReadAllText(path);
            }
            public void WriteAllText(string path, string content) => disk.WriteAllText(path, content);
            public void Move(string source, string destination, bool overwrite) => disk.Move(source, destination, overwrite);
            public void Replace(string source, string destination) => disk.Replace(source, destination);
            public void Copy(string source, string destination, bool overwrite) => disk.Copy(source, destination, overwrite);
            public void Delete(string path) => disk.Delete(path);
        }

        [Fact]
        public void A_file_layer_that_only_reads_text_still_loads_the_snapshot() {
            WriteSnapshot(text => new UTF8Encoding(false).GetBytes(text));
            var fs = new TextOnlyFs();
            var store = Loaded(fs);
            Assert.False(store.Report.NeedsRebuild);
            Assert.Equal(2, store.Count);
            Assert.True(fs.TextReads >= 1);
        }

        [Fact]
        public void A_snapshot_that_cannot_be_opened_is_not_called_damaged() {
            WriteSnapshot(text => new UTF8Encoding(false).GetBytes(text));
            using var held = new FileStream(Snapshot, FileMode.Open, FileAccess.Read, FileShare.None);
            var store = Loaded();
            // unreadable (a lock), not invalid: it is not kept aside as a damaged file would be, and no state is invented
            // (where a held file can still be renamed, as on Linux, it goes aside whole: what matters is that it is not lost)
            Assert.True(File.Exists(Snapshot) || (!OperatingSystem.IsWindows() && File.Exists(store.Report.CorruptSnapshotKeptAs)));
            Assert.True(store.Report.NeedsRebuild);
        }

        [Fact]
        public void A_library_of_twenty_thousand_comes_back_whole_from_the_snapshot_and_from_the_journal_after_it() {
            var store = Loaded();
            var items = Enumerable.Range(0, 20000).Select(i => Item("id" + i.ToString("D6"), i % 3 == 0 ? "title " + i : null, i)).ToList();
            for (int i = 0; i < items.Count; i += 1000) store.ApplyBatch(items.Skip(i).Take(1000).Select(JournalOp.Upsert));
            Assert.True(store.Compact());
            for (int i = 0; i < 100; i++) store.Update("id" + (i * 150).ToString("D6"), r => { r.Favorite = true; return true; });
            store.Apply(JournalOp.Remove("id000001"));

            var again = Loaded();
            Assert.Equal(19999, again.Count);
            Assert.Equal(100, again.Report.JournalOpsApplied - 1);
            Assert.Equal(100, again.Items.Count(i => i.Favorite));
            Assert.Null(again.Find("id000001"));
            Assert.Equal("title 3", again.Find("id000003").Title);
            Assert.Equal(19999, again.Find("id019999").SizeBytes);
            // the listing the store gives is the one in order of arrival, copies and not the records themselves
            Assert.Equal("id000000", again.Items[0].Id);
            again.Items[0].Title = "changed outside";
            Assert.NotEqual("changed outside", again.Find("id000000").Title);
        }

        [Fact]
        public void What_the_query_reads_is_not_changed_by_a_change_made_after_it() {
            var store = Loaded();
            store.Apply(JournalOp.Upsert(Item("a", "before")));
            var held = store.ReadOnlyItems();
            store.Update("a", r => { r.Title = "after"; return true; });
            // a change puts a new record in the store: the one that was read is as it was
            Assert.Equal("before", held.Single().Title);
            Assert.Equal("after", store.Find("a").Title);
        }
    }
}
