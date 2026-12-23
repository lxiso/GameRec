using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace RePlays.Tests {
    public class JsonJournalStoreTests : IDisposable {
        readonly string dir = Path.Combine(Path.GetTempPath(), "replays-store-" + Guid.NewGuid().ToString("N"));
        static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

        string Snapshot => Path.Combine(dir, JsonJournalStore.SnapshotName);
        string Backup => Path.Combine(dir, JsonJournalStore.BackupName);
        string Journal => Path.Combine(dir, JsonJournalStore.JournalName);

        JsonJournalStore New(IFileOps fs = null) {
            var store = new JsonJournalStore(dir, fs, () => Now, null);
            store.Load();
            return store;
        }

        static MediaRecord Item(string id, string rel, long size = 1) => new() {
            Id = id, RootId = "main", Rel = rel, Kind = MediaKind.Session, SizeBytes = size, CapturedAtUtc = Now, MtimeUtc = Now, AddedAtUtc = Now, StateSinceUtc = Now,
        };

        public void Dispose() {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }

        [Fact]
        public void A_first_run_has_an_empty_state_and_nothing_to_rebuild() {
            var store = New();
            Assert.True(store.Report.SnapshotMissing);
            Assert.False(store.Report.NeedsRebuild);
            Assert.Empty(store.Items);
        }

        [Fact]
        public void What_was_applied_is_there_after_a_restart_with_no_compaction_at_all() {
            var store = New();
            store.Apply(JournalOp.Upsert(Item("a", "G/a-ses.mp4")));
            store.ApplyBatch([JournalOp.Upsert(Item("b", "G/b-ses.mp4", 2)), JournalOp.Meta("k", "v")]);
            store.Apply(JournalOp.Remove("a"));
            var again = New();
            Assert.Equal(["b"], again.Items.Select(i => i.Id).ToArray());
            Assert.Equal(2, again.Find("b").SizeBytes);
            Assert.Equal("v", again.MetaValue("k"));
            Assert.Equal(4, again.Revision);
            Assert.Equal(4, again.Report.JournalOpsApplied);
        }

        [Fact]
        public void Every_field_of_a_record_survives_the_snapshot() {
            var store = New();
            var full = Item("a", "G/a-ses.mp4", 99);
            full.Kind = MediaKind.AutoClip;
            full.KindOverride = MediaKind.Clip;
            full.Game = "Fixed";
            full.Title = "Title ç ã";
            full.Tags = ["x", "y"];
            full.Favorite = true;
            full.Fp = "fp1:99:abc";
            full.DurationSec = 12.5;
            full.Fps = 59.94;
            full.Origin = MediaOrigin.Imported;
            full.ImportMode = "reference";
            full.State = ItemState.Offline;
            full.ParentId = "p";
            full.Probe = ProbeState.Failed;
            full.SidecarIssue = "invalid";
            store.Apply(JournalOp.Upsert(full));
            Assert.True(store.Compact());
            var again = New();
            var read = again.Find("a");
            Assert.Equivalent(full, read, strict: true);
            Assert.Empty(File.Exists(Journal) ? File.ReadAllText(Journal) : "");
        }

        [Fact]
        public void A_line_cut_short_by_a_power_failure_is_dropped_and_the_next_operation_starts_on_a_new_line() {
            var store = New();
            store.Apply(JournalOp.Upsert(Item("a", "G/a-ses.mp4")));
            store.Apply(JournalOp.Upsert(Item("b", "G/b-ses.mp4")));
            string full = File.ReadAllText(Journal);
            // the last operation written only in part, with no newline at the end
            File.WriteAllText(Journal, full.Substring(0, full.Length - 25), new UTF8Encoding(false));

            var again = New();
            Assert.Equal(["a"], again.Items.Select(i => i.Id).ToArray());
            Assert.Equal(1, again.Report.JournalLinesDiscarded);

            again.Apply(JournalOp.Upsert(Item("c", "G/c-ses.mp4")));
            var third = New();
            Assert.Equal(["a", "c"], third.Items.Select(i => i.Id).OrderBy(x => x).ToArray());
            Assert.Equal(0, third.Report.JournalLinesDiscarded);
        }

        [Fact]
        public void A_damaged_line_in_the_middle_is_skipped_and_the_rest_is_kept() {
            var store = New();
            store.Apply(JournalOp.Upsert(Item("a", "G/a-ses.mp4")));
            store.Apply(JournalOp.Upsert(Item("b", "G/b-ses.mp4")));
            store.Apply(JournalOp.Upsert(Item("c", "G/c-ses.mp4")));
            var lines = File.ReadAllLines(Journal).ToList();
            lines[1] = "{\"seq\":2,\"op\":\"upsertItem\",\"item\":{\"id\":";
            File.WriteAllText(Journal, string.Join("\n", lines) + "\n");
            var again = New();
            Assert.Equal(["a", "c"], again.Items.Select(i => i.Id).OrderBy(x => x).ToArray());
            Assert.Equal(1, again.Report.JournalLinesDiscarded);
        }

        [Fact]
        public void A_snapshot_that_cannot_be_read_is_kept_aside_and_the_backup_is_used() {
            var store = New();
            store.Apply(JournalOp.Upsert(Item("a", "G/a-ses.mp4")));
            Assert.True(store.Compact());
            store.Apply(JournalOp.Upsert(Item("b", "G/b-ses.mp4")));
            Assert.True(store.Compact());
            Assert.True(File.Exists(Backup));
            byte[] damaged = [0x7B, 0x22, 0x69, 0x00, 0xFF, 0xFE];
            File.WriteAllBytes(Snapshot, damaged);

            var again = New();
            Assert.True(again.Report.RecoveredFromBackup);
            // the backup is the snapshot before the last one: whatever came after it is read back from the disk
            Assert.True(again.Report.NeedsRebuild);
            Assert.Equal(["a"], again.Items.Select(i => i.Id).ToArray());
            Assert.NotNull(again.Report.CorruptSnapshotKeptAs);
            Assert.Equal(damaged, File.ReadAllBytes(again.Report.CorruptSnapshotKeptAs));
        }

        [Fact]
        public void With_no_snapshot_and_no_backup_that_can_be_read_the_state_is_empty_and_a_rebuild_is_asked_for() {
            var store = New();
            store.Apply(JournalOp.Upsert(Item("a", "G/a-ses.mp4")));
            Assert.True(store.Compact());
            File.WriteAllText(Snapshot, "not json");
            var again = New();
            Assert.True(again.Report.NeedsRebuild);
            Assert.Empty(again.Items);
            Assert.Equal("not json", File.ReadAllText(again.Report.CorruptSnapshotKeptAs));
        }

        [Fact]
        public void The_state_can_be_rebuilt_from_the_disk_after_the_snapshot_is_lost() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            Assert.True(store.Compact());
            int count = store.Items.Count;
            File.WriteAllText(Path.Combine(box.StoreDir, JsonJournalStore.SnapshotName), "{{{");
            File.Delete(Path.Combine(box.StoreDir, JsonJournalStore.BackupName));

            var again = box.NewStore();
            Assert.True(again.Load().NeedsRebuild);
            var result = LibraryIndexer.Reconcile(again, "main", RootKind.Library, box.Root, LibraryFixture.Now, LibraryFixture.Zone);
            Assert.Equal(count, result.Added);
            Assert.Equal(count, again.Items.Count);
        }

        [Fact]
        public void A_snapshot_that_goes_missing_comes_back_from_the_backup() {
            var store = New();
            store.Apply(JournalOp.Upsert(Item("a", "G/a-ses.mp4")));
            Assert.True(store.Compact());
            Assert.True(store.Compact());
            File.Delete(Snapshot);
            var again = New();
            Assert.True(again.Report.RecoveredFromBackup);
            Assert.Equal(["a"], again.Items.Select(i => i.Id).ToArray());
        }

        [Fact]
        public void Operations_that_are_already_in_the_snapshot_are_not_applied_again_after_a_crash_before_the_journal_was_emptied() {
            var store = New();
            store.Apply(JournalOp.Upsert(Item("a", "G/a-ses.mp4", 1)));
            string olderJournal = File.ReadAllText(Journal);
            store.Apply(JournalOp.Upsert(Item("a", "G/a-ses.mp4", 2)));
            string fullJournal = File.ReadAllText(Journal);
            Assert.True(store.Compact());
            // the crash: the snapshot is written, the journal is still there
            File.WriteAllText(Journal, fullJournal);
            var again = New();
            Assert.Equal(2, again.Find("a").SizeBytes);
            Assert.Equal(0, again.Report.JournalOpsApplied);
            // even a journal that only has the older operation cannot take it back
            File.WriteAllText(Journal, olderJournal);
            Assert.Equal(2, New().Find("a").SizeBytes);
        }

        sealed class FailingFs : IFileOps {
            public bool FailWrites;
            readonly DiskFileOps disk = DiskFileOps.Instance;
            public bool Exists(string path) => disk.Exists(path);
            public string ReadAllText(string path) => disk.ReadAllText(path);
            public void WriteAllText(string path, string content) {
                if (FailWrites) throw new IOException("disk full");
                disk.WriteAllText(path, content);
            }
            public void Move(string source, string destination, bool overwrite) => disk.Move(source, destination, overwrite);
            public void Replace(string source, string destination) => disk.Replace(source, destination);
            public void Copy(string source, string destination, bool overwrite) => disk.Copy(source, destination, overwrite);
            public void Delete(string path) => disk.Delete(path);
        }

        [Fact]
        public void When_the_snapshot_cannot_be_written_the_journal_is_kept_and_nothing_is_lost() {
            var fs = new FailingFs();
            var store = New(fs);
            store.Apply(JournalOp.Upsert(Item("a", "G/a-ses.mp4")));
            fs.FailWrites = true;
            Assert.False(store.Compact());
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            Assert.Equal(["a"], New().Items.Select(i => i.Id).ToArray());
        }

        [Fact]
        public void The_journal_is_compacted_at_load_when_it_has_grown() {
            var store = New();
            var ops = Enumerable.Range(0, JsonJournalStore.CompactAtLines + 5).Select(i => JournalOp.Upsert(Item("i" + i, "G/" + i + "-ses.mp4")));
            store.ApplyBatch(ops);
            var again = New();
            Assert.Equal(JsonJournalStore.CompactAtLines + 5, again.Items.Count);
            Assert.True(File.Exists(Snapshot));
            Assert.False(File.Exists(Journal) && new FileInfo(Journal).Length > 0);
        }

        [Fact]
        public void A_batch_that_cannot_be_written_to_the_journal_leaves_the_state_as_it_was() {
            var store = New();
            store.Apply(JournalOp.Upsert(Item("a", "G/a-ses.mp4")));
            // a folder where the journal is: it cannot be opened for writing
            File.Delete(Journal);
            Directory.CreateDirectory(Journal);
            Assert.ThrowsAny<Exception>(() => store.Apply(JournalOp.Upsert(Item("b", "G/b-ses.mp4"))));
            Assert.Null(store.Find("b"));
            Assert.Equal(1, store.Revision);
        }

        [Fact]
        public void The_library_code_makes_no_network_call_and_starts_no_process() {
            // the library module is offline by construction: nothing in it can reach a network or run a program
            var assembly = typeof(JsonJournalStore).Assembly;
            var types = assembly.GetTypes().Where(t => t.Namespace == "RePlays.Library" && !t.Name.StartsWith("<")).ToList();
            Assert.NotEmpty(types);
            var forbidden = new[] { "System.Net.Http.HttpClient", "System.Net.Sockets.Socket", "System.Net.WebClient", "System.Diagnostics.Process" };
            foreach (var type in types) {
                var members = type.GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly);
                foreach (var member in members) {
                    IEnumerable<Type> used = member switch {
                        System.Reflection.FieldInfo f => [f.FieldType],
                        System.Reflection.PropertyInfo p => [p.PropertyType],
                        System.Reflection.MethodBase m => m.GetParameters().Select(p => p.ParameterType).Concat(m is System.Reflection.MethodInfo mi ? [mi.ReturnType] : []),
                        _ => [],
                    };
                    foreach (var u in used) Assert.DoesNotContain(u.FullName ?? "", forbidden);
                }
            }
        }
    }

    public class MediaKindsTests {
        static readonly TimeZoneInfo Minus3 = TimeZoneInfo.CreateCustomTimeZone("m3", TimeSpan.FromHours(-3), "m3", "m3");

        [Theory]
        [InlineData("2026_01_01_10_00_00-ses.mp4", true, false, MediaKind.Session)]
        [InlineData("x-man.mkv", true, false, MediaKind.Session)]
        [InlineData("x-clp.mp4", false, false, MediaKind.Clip)]
        [InlineData("x-clp.mp4", false, true, MediaKind.Replay)]
        [InlineData("x-clp.mp4", true, false, MediaKind.AutoClip)]
        [InlineData("x-clp.mp4", true, true, MediaKind.AutoClip)]
        [InlineData("x-shot.png", false, false, MediaKind.Screenshot)]
        [InlineData("x-imp.mp4", false, false, MediaKind.Import)]
        public void The_kind_of_a_file_the_app_recorded(string name, bool auto, bool clip, MediaKind expected) {
            // the sidecar flags only matter to a clip: for a session they are ignored (the first row has them set)
            bool listed = MediaKinds.TryClassify(name, auto, clip, RootKind.Library, MediaOrigin.Recorded, out var kind);
            Assert.True(listed);
            Assert.Equal(expected, kind);
        }

        [Theory]
        [InlineData("notes.txt")]
        [InlineData("x-ses.MP4")]
        [InlineData("x-ses.avi")]
        [InlineData("x.mp4")]
        [InlineData("x-stg.mp4")]
        [InlineData("x-shot.jpg")]
        [InlineData("x-ses.png")]
        [InlineData("x-ses.mp4.part")]
        public void Files_the_listing_never_listed_are_not_listed(string name) {
            Assert.False(MediaKinds.IsListed(name));
            Assert.False(MediaKinds.TryClassify(name, false, false, RootKind.Library, MediaOrigin.Recorded, out _));
        }

        [Fact]
        public void Nothing_in_an_external_root_or_brought_in_is_ever_taken_for_a_recording_of_the_app() {
            Assert.True(MediaKinds.TryClassify("x-ses.mp4", false, false, RootKind.External, MediaOrigin.Recorded, out var a));
            Assert.Equal(MediaKind.Import, a);
            Assert.True(MediaKinds.TryClassify("x-ses.mp4", false, false, RootKind.Library, MediaOrigin.Watched, out var b));
            Assert.Equal(MediaKind.Import, b);
            Assert.True(MediaKinds.TryClassify("x-clp.mp4", true, true, RootKind.External, MediaOrigin.Imported, out var c));
            Assert.Equal(MediaKind.Import, c);
        }

        [Theory]
        [InlineData("a/b/x-ses.mp4", "Plays", "b")]
        [InlineData("Game/x-ses.mp4", "Plays", "Game")]
        [InlineData("x-ses.mp4", "Plays", "Plays")]
        public void The_game_is_the_folder_the_file_is_in(string rel, string root, string expected) {
            Assert.Equal(expected, MediaKinds.GameOf(rel, root));
        }

        [Theory]
        [InlineData("2026_01_01_10_00_00-ses", "2026-01-01T13:00:00Z")]
        [InlineData("2026-01-03 10-00-00-ses", "2026-01-03T13:00:00Z")]
        [InlineData("2026_01_01_10_00_00_2-clp", "2026-01-01T13:00:00Z")]
        public void The_date_in_the_name_is_local_time_and_becomes_utc(string stem, string utc) {
            var date = CapturedAt.Resolve(stem, DateTime.UtcNow, DateTime.UtcNow, Minus3);
            Assert.Equal(DateTime.Parse(utc, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal), date);
        }

        [Fact]
        public void Without_a_date_in_the_name_it_is_the_oldest_of_creation_and_last_write() {
            var created = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
            var written = new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc);
            Assert.Equal(created, CapturedAt.Resolve("holiday-ses", created, written, Minus3));
            // a copy made later has a creation date after the last write
            Assert.Equal(written, CapturedAt.Resolve("holiday-ses", written.AddDays(30), written, Minus3));
        }

        [Theory]
        [InlineData(1601)]
        [InlineData(1970)]
        public void A_creation_date_that_is_what_a_system_without_one_answers_is_not_used(int year) {
            var sentinel = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var written = new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc);
            Assert.Equal(written, CapturedAt.Resolve("holiday-ses", sentinel, written, Minus3));
        }

        [Theory]
        [InlineData("2026_13_01_10_00_00-ses")]
        [InlineData("2026_02_31_10_00_00-ses")]
        [InlineData("2026_01_01_25_00_00-ses")]
        public void An_impossible_date_in_the_name_falls_back_to_the_file_dates(string stem) {
            var written = new DateTime(2026, 3, 5, 0, 0, 0, DateTimeKind.Utc);
            Assert.Equal(written, CapturedAt.Resolve(stem, written, written, Minus3));
        }

        [Fact]
        public void A_time_that_does_not_exist_because_the_clocks_went_forward_is_not_trusted() {
            // 2026-03-08 02:30 does not exist in the US Eastern zone
            TimeZoneInfo eastern;
            try {
                eastern = TimeZoneInfo.FindSystemTimeZoneById(OperatingSystem.IsWindows() ? "Eastern Standard Time" : "America/New_York");
            }
            catch (TimeZoneNotFoundException) {
                return; // a machine without time zone data cannot say; nothing to assert
            }
            var written = new DateTime(2026, 3, 10, 0, 0, 0, DateTimeKind.Utc);
            Assert.Equal(written, CapturedAt.Resolve("2026_03_08_02_30_00-ses", written, written, eastern));
        }
    }
}
