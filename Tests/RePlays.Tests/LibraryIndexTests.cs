using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Xunit;

namespace RePlays.Tests {
    // a recording folder as the app leaves it, with what the listing has always had to put up with: sidecars old and
    // invalid, files it does not list, folders of the app, and files straight in the root
    public sealed class LibraryFixture : IDisposable {
        public string Base { get; } = Path.Combine(Path.GetTempPath(), "replays-lib-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(Base, "Plays");
        public string StoreDir => Path.Combine(Base, "cfg", "library");
        public static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test-3", TimeSpan.FromHours(-3), "test", "test");
        public static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        public byte[] InvalidSidecarBytes { get; } = [0x7B, 0x22, 0x64, 0x75, 0x72, 0x00, 0xFF];

        public LibraryFixture(bool withFiles = true) {
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(StoreDir);
            if (!withFiles) return;

            Video("Valorant/2026_01_01_10_00_00-ses.mp4", 5000, Meta(duration: 1800, fps: 60));
            Video("Valorant/2026_01_01_11_00_00-clp.mp4", 700, Meta(duration: 30, fps: 60, extra: ",\"clip\":{\"requestedSeconds\":30,\"actualSeconds\":30}"));
            Video("Valorant/2026_01_01_12_00_00_1-clp.mp4", 800, Meta(duration: 20, fps: 60, extra: ",\"autoClip\":{\"kind\":\"kill\"}"));
            Video("Valorant/2026_01_01_12_30_00-clp.mp4", 900, null);
            Video("Valorant/2026_01_02_10_00_00-shot.png", 300, "{\"duration\":0,\"fps\":0,\"screenshot\":{\"game\":\"Valorant\"}}");
            Video("CS2/2026-01-03 10-00-00-ses.mkv", 6000, Meta(duration: 2400, fps: 144));
            Video("CS2/old-man.mov", 400, Meta(duration: 0, fps: 0));
            Video("CS2/broken-ses.mp4", 100, "bytes");
            File.WriteAllBytes(Path.Combine(Root, "CS2", ".thumbs", "broken-ses.metadata"), InvalidSidecarBytes);
            Video("root-ses.mp4", 250, Meta(duration: 60, fps: 30));

            // what the listing does not show
            Put("Valorant/notes.txt", 10);
            Put("Valorant/UPPER-ses.MP4", 11);
            Put("Valorant/other.png", 12);
            Put("Valorant/x-stg.mp4", 13);
            Put("Valorant/.thumbs/2026_01_01_10_00_00-ses.jpg", 14);
            Put(".staging/replay-ses.mp4", 15);
            Put(".trash/t1/old-ses.mp4", 16);
            Put(".trash/t1/.thumbs/old-ses.metadata", 17);
        }

        public static string Meta(double duration, double fps, string extra = "") =>
            "{\"duration\":" + duration.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"fps\":" + fps.ToString(System.Globalization.CultureInfo.InvariantCulture) + extra + "}";

        public void Put(string rel, int size, DateTime? mtime = null) {
            string path = Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var bytes = new byte[size];
            for (int i = 0; i < size; i++) bytes[i] = (byte)(i * 7 + rel.Length);
            File.WriteAllBytes(path, bytes);
            if (mtime != null) File.SetLastWriteTimeUtc(path, mtime.Value);
        }

        public void Video(string rel, int size, string sidecarJson) {
            Put(rel, size);
            string dir = Path.GetDirectoryName(Path.Combine(Root, rel.Replace('/', Path.DirectorySeparatorChar)));
            string stem = Path.GetFileNameWithoutExtension(rel);
            Directory.CreateDirectory(Path.Combine(dir, ".thumbs"));
            File.WriteAllBytes(Path.Combine(dir, ".thumbs", stem + ".jpg"), [1, 2, 3]);
            if (sidecarJson != null) File.WriteAllText(Path.Combine(dir, ".thumbs", stem + ".metadata"), sidecarJson);
        }

        // name, size, last write and hash of every file under the base, so any change at all shows
        public string[] Snapshot() {
            var list = new List<string>();
            foreach (string f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) {
                using var sha = SHA256.Create();
                list.Add(Path.GetRelativePath(Root, f) + "|" + new FileInfo(f).LastWriteTimeUtc.Ticks + "|" + Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(f))));
            }
            foreach (string d in Directory.EnumerateDirectories(Root, "*", SearchOption.AllDirectories)) list.Add("dir:" + Path.GetRelativePath(Root, d));
            list.Sort(StringComparer.Ordinal);
            return list.ToArray();
        }

        public JsonJournalStore NewStore(IFileOps fs = null) => new(StoreDir, fs, () => Now, null);

        public ReconcileResult Migrate(JsonJournalStore store, CancellationToken cancel = default) =>
            LibraryIndexer.V0ToV1(store, Root, Now, Zone, null, null, cancel);

        public void Dispose() {
            try {
                foreach (var dir in Directory.EnumerateDirectories(Base, "*", SearchOption.AllDirectories).ToArray()) {
                    var info = new DirectoryInfo(dir);
                    if (info.Exists && info.LinkTarget != null) info.Delete();
                }
                Directory.Delete(Base, true);
            }
            catch (Exception) {
                // a temporary folder that stays is only clutter
            }
        }
    }

    public class LibraryIndexTests {
        [Fact]
        public void An_export_in_Exports_keeps_its_source_game_when_the_index_is_rebuilt() {
            using var box = new LibraryFixture(withFiles: false);
            const string clip = "Exports/2026_12_21_09_08_07-clp.mp4";
            box.Video(clip, 100, LibraryFixture.Meta(5, 30,
                ",\"game\":\"Valorant\",\"source\":\"edit\",\"parentFile\":\"round-ses.mp4\""));
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);

            var record = Assert.Single(store.Items);
            Assert.Equal("Valorant", record.Game);
            var listing = LibraryListing.Build(store.Items, store.Roots, "Plays", "Valorant", "Latest");
            Assert.Equal(clip, Assert.Single(listing.Clips).Rel);
            Assert.DoesNotContain("Exports", listing.Games);
        }

        // what the listing decides, as it has always decided it (Helpers.GetAllVideos): extension, suffix, the folder the
        // file is in. The folders of the app are left out on purpose (the one deliberate difference)
        static Dictionary<string, (string kind, string game, long size)> Oracle(string root) {
            var result = new Dictionary<string, (string, string, long)>();
            string[] extensions = [".mp4", ".mkv", ".mov", ".flv", ".png"];
            foreach (string path in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)) {
                string rel = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (rel.Split('/').Any(part => part == ".thumbs" || part == ".staging" || part == ".trash")) continue;
                string ext = Path.GetExtension(path);
                if (!extensions.Any(ext.Equals)) continue;
                string stem = Path.GetFileNameWithoutExtension(path);
                string game = Path.GetFileName(Path.GetDirectoryName(path));
                string kind;
                if (ext == ".png") {
                    if (!stem.EndsWith("-shot")) continue;
                    kind = "screenshot";
                }
                else if (stem.EndsWith("-ses") || stem.EndsWith("-man")) kind = "session";
                else if (stem.EndsWith("-clp")) kind = "clip";
                else continue;
                result[rel] = (kind, game, new FileInfo(path).Length);
            }
            return result;
        }

        static string ListKind(MediaKind kind) => kind switch {
            MediaKind.Screenshot => "screenshot",
            MediaKind.Session => "session",
            _ => "clip",
        };

        // ---- the index is the disk, by the rules the listing has always had

        [Fact]
        public void The_index_has_exactly_the_files_the_listing_lists_with_the_same_kind_game_and_size() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);

            var expected = Oracle(box.Root);
            Assert.Equal(expected.Count, store.Items.Count);
            foreach (var item in store.Items) {
                Assert.True(expected.ContainsKey(item.Rel), "not in the oracle: " + item.Rel);
                var (kind, game, size) = expected[item.Rel];
                Assert.Equal(kind, ListKind(item.Kind));
                Assert.Equal(game, MediaKinds.GameOf(item.Rel, "Plays"));
                Assert.Equal(size, item.SizeBytes);
            }
            Assert.Equal(expected.Count, store.Items.Select(i => i.Id).Distinct().Count());
        }

        [Fact]
        public void The_kinds_come_from_the_name_and_the_sidecar() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            MediaKind KindOf(string rel) => store.Items.Single(i => i.Rel == rel).Kind;
            Assert.Equal(MediaKind.Session, KindOf("Valorant/2026_01_01_10_00_00-ses.mp4"));
            Assert.Equal(MediaKind.Replay, KindOf("Valorant/2026_01_01_11_00_00-clp.mp4"));
            Assert.Equal(MediaKind.AutoClip, KindOf("Valorant/2026_01_01_12_00_00_1-clp.mp4"));
            Assert.Equal(MediaKind.Clip, KindOf("Valorant/2026_01_01_12_30_00-clp.mp4"));
            Assert.Equal(MediaKind.Screenshot, KindOf("Valorant/2026_01_02_10_00_00-shot.png"));
            Assert.Equal(MediaKind.Session, KindOf("CS2/old-man.mov"));
        }

        [Fact]
        public void The_folders_of_the_app_and_the_files_that_are_not_listed_stay_out() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            var rels = store.Items.Select(i => i.Rel).ToArray();
            Assert.DoesNotContain(rels, r => r.Contains(".trash") || r.Contains(".staging") || r.Contains(".thumbs"));
            Assert.DoesNotContain("Valorant/notes.txt", rels);
            Assert.DoesNotContain("Valorant/UPPER-ses.MP4", rels); // the extension is compared as it always was
            Assert.DoesNotContain("Valorant/other.png", rels);
            Assert.DoesNotContain("Valorant/x-stg.mp4", rels);
        }

        [Fact]
        public void A_file_straight_in_the_root_is_in_the_game_named_like_the_root() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            var item = store.Items.Single(i => i.Rel == "root-ses.mp4");
            Assert.Equal("Plays", MediaKinds.GameOf(item.Rel, Path.GetFileName(box.Root)));
        }

        // ---- the migration only reads

        [Fact]
        public void The_migration_changes_nothing_in_the_library_not_a_byte_a_date_or_a_name() {
            using var box = new LibraryFixture();
            var before = box.Snapshot();
            var store = box.NewStore();
            store.Load();
            var result = box.Migrate(store);
            Assert.True(result.Added > 0);
            Assert.Equal(before, box.Snapshot());
        }

        [Fact]
        public void An_invalid_sidecar_is_left_with_the_same_bytes_and_said_in_the_index() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            var result = box.Migrate(store);
            string sidecar = Path.Combine(box.Root, "CS2", ".thumbs", "broken-ses.metadata");
            Assert.Equal(box.InvalidSidecarBytes, File.ReadAllBytes(sidecar));
            Assert.Empty(Directory.GetFiles(Path.Combine(box.Root, "CS2", ".thumbs"), "*.corrupt*"));
            var item = store.Items.Single(i => i.Rel == "CS2/broken-ses.mp4");
            Assert.Equal("invalid", item.SidecarIssue);
            Assert.Equal(ProbeState.Pending, item.Probe);
            Assert.Equal(1, result.SidecarIssues);
        }

        [Fact]
        public void Nothing_is_probed_during_the_migration_what_the_sidecar_knows_is_taken_and_the_rest_is_left_pending() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            var withSidecar = store.Items.Single(i => i.Rel == "Valorant/2026_01_01_10_00_00-ses.mp4");
            Assert.Equal(ProbeState.Done, withSidecar.Probe);
            Assert.Equal(1800, withSidecar.DurationSec);
            Assert.Equal(60, withSidecar.Fps);
            Assert.Equal(ProbeState.Pending, store.Items.Single(i => i.Rel == "Valorant/2026_01_01_12_30_00-clp.mp4").Probe);
            // a screenshot has nothing to probe
            Assert.Equal(ProbeState.Done, store.Items.Single(i => i.Rel.EndsWith("-shot.png")).Probe);
            // a zero duration in the sidecar is not a probe result: it is read again
            Assert.Equal(ProbeState.Pending, store.Items.Single(i => i.Rel == "CS2/old-man.mov").Probe);
        }

        [Fact]
        public void Run_again_the_migration_does_nothing() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            string journalBefore = File.ReadAllText(Path.Combine(box.StoreDir, JsonJournalStore.JournalName));
            var ids = store.Items.ToDictionary(i => i.Rel, i => i.Id);
            var again = box.Migrate(store);
            Assert.True(again.AlreadyDone);
            Assert.Equal(journalBefore, File.ReadAllText(Path.Combine(box.StoreDir, JsonJournalStore.JournalName)));
            // and in a new run of the app
            var reloaded = box.NewStore();
            reloaded.Load();
            Assert.True(box.Migrate(reloaded).AlreadyDone);
            Assert.Equal(ids, reloaded.Items.ToDictionary(i => i.Rel, i => i.Id));
        }

        [Fact]
        public void A_second_reconcile_without_changes_finds_nothing_to_do() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            var result = LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, LibraryFixture.Now.AddHours(1), LibraryFixture.Zone);
            Assert.Equal(0, result.Added + result.Updated + result.MarkedMissing + result.Restored);
            Assert.Equal(store.Items.Count, result.Unchanged);
        }

        [Fact]
        public void A_migration_interrupted_between_batches_and_run_again_ends_where_an_uninterrupted_one_does() {
            using var box = new LibraryFixture(withFiles: false);
            for (int i = 0; i < 250; i++) box.Video($"Game/2026_02_01_10_{i / 60:D2}_{i % 60:D2}-ses.mp4", 10 + i, LibraryFixture.Meta(10, 30));

            var store = box.NewStore();
            store.Load();
            using var cts = new CancellationTokenSource();
            // the app is closed right after the first batch is in the journal
            Assert.Throws<OperationCanceledException>(() => LibraryIndexer.V0ToV1(store, box.Root, LibraryFixture.Now, LibraryFixture.Zone, null, null, cts.Token, _ => cts.Cancel()));
            int firstRun = store.Items.Count;
            Assert.InRange(firstRun, 1, 249);
            Assert.Null(store.MetaValue(LibraryIndexer.MigrationKey));
            var idsAfterInterruption = store.Items.ToDictionary(i => i.Rel, i => i.Id);

            // a new run of the app picks up from the journal
            var resumed = box.NewStore();
            resumed.Load();
            Assert.Equal(firstRun, resumed.Items.Count);
            box.Migrate(resumed);
            Assert.Equal(250, resumed.Items.Count);
            Assert.Equal(250, resumed.Items.Select(i => i.Rel).Distinct().Count());
            Assert.Equal(LibraryIndexer.MigrationDone, resumed.MetaValue(LibraryIndexer.MigrationKey));
            // what was in before the interruption kept its identity
            foreach (var pair in idsAfterInterruption) Assert.Equal(pair.Value, resumed.Items.Single(i => i.Rel == pair.Key).Id);

            // and it is the same index an uninterrupted run makes (same files; the ids are new, they are made on the way)
            using var other = new LibraryFixture(withFiles: false);
            for (int i = 0; i < 250; i++) other.Video($"Game/2026_02_01_10_{i / 60:D2}_{i % 60:D2}-ses.mp4", 10 + i, LibraryFixture.Meta(10, 30));
            var straight = other.NewStore();
            straight.Load();
            other.Migrate(straight);
            Assert.Equal(straight.Items.Select(i => (i.Rel, i.Kind, i.SizeBytes, i.Probe)).OrderBy(x => x.Rel), resumed.Items.Select(i => (i.Rel, i.Kind, i.SizeBytes, i.Probe)).OrderBy(x => x.Rel));
        }

        // ---- changes on the disk

        [Fact]
        public void A_file_that_goes_is_marked_missing_and_comes_back_with_the_same_id_when_it_returns() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            string rel = "Valorant/2026_01_01_10_00_00-ses.mp4";
            string path = Path.Combine(box.Root, rel.Replace('/', Path.DirectorySeparatorChar));
            string id = store.Items.Single(i => i.Rel == rel).Id;
            byte[] bytes = File.ReadAllBytes(path);
            var mtime = File.GetLastWriteTimeUtc(path);

            File.Delete(path);
            var gone = LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, LibraryFixture.Now.AddHours(1), LibraryFixture.Zone);
            Assert.Equal(1, gone.MarkedMissing);
            Assert.Equal(ItemState.Missing, store.Find(id).State);

            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, mtime);
            var back = LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, LibraryFixture.Now.AddHours(2), LibraryFixture.Zone);
            Assert.Equal(1, back.Restored);
            Assert.Equal(ItemState.Ok, store.Find(id).State);
            Assert.Equal(1, store.Items.Count(i => i.Rel == rel));
        }

        [Fact]
        public void A_file_that_changes_under_the_same_name_is_read_again_and_keeps_what_the_user_set() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            string rel = "Valorant/2026_01_01_10_00_00-ses.mp4";
            var item = store.Items.Single(i => i.Rel == rel).Clone();
            item.Favorite = true;
            item.Tags = ["clutch"];
            store.Apply(JournalOp.Upsert(item));

            box.Put(rel, 6000);
            var result = LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, LibraryFixture.Now.AddHours(1), LibraryFixture.Zone);
            Assert.Equal(1, result.Updated);
            var updated = store.Find(item.Id);
            Assert.Equal(6000, updated.SizeBytes);
            Assert.Equal(ProbeState.Pending, updated.Probe);
            Assert.True(updated.Favorite);
            Assert.Equal(["clutch"], updated.Tags);
        }

        [Fact]
        public void A_root_that_is_not_there_is_offline_and_nothing_in_it_is_marked_missing() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            string gone = box.Root + "-disconnected";
            Directory.Move(box.Root, gone);
            var result = LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, LibraryFixture.Now.AddHours(1), LibraryFixture.Zone);
            Assert.True(result.RootOffline);
            Assert.All(store.Items, i => Assert.Equal(ItemState.Ok, i.State));
            Assert.Equal(RootState.Offline, store.FindRoot("main").State);
            Directory.Move(gone, box.Root);
            var back = LibraryIndexer.Reconcile(store, "main", RootKind.Library, box.Root, LibraryFixture.Now.AddHours(2), LibraryFixture.Zone);
            Assert.False(back.RootOffline);
            Assert.Equal(0, back.Added + back.MarkedMissing);
            Assert.Equal(RootState.Online, store.FindRoot("main").State);
        }

        [RequiresJunctionFact]
        public void A_junction_to_a_folder_is_not_followed_by_the_scan() {
            using var box = new LibraryFixture();
            string outside = Path.Combine(box.Base, "Elsewhere");
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(outside, "away-ses.mp4"), "outside");
            var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") {
                ArgumentList = { "/c", "mklink", "/J", Path.Combine(box.Root, "Linked"), outside },
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            Assert.DoesNotContain(store.Items, i => i.Rel.StartsWith("Linked/"));
            Assert.True(File.Exists(Path.Combine(outside, "away-ses.mp4")));
        }

        // ---- the listing read from the index

        static ListedLibrary Listing(JsonJournalStore store, string game = "All Games", string sort = "Latest", Func<MediaRecord, bool> recording = null) =>
            LibraryListing.Build(store.Items, store.Roots, "Plays", game, sort, recording);

        [Fact]
        public void The_listing_from_the_index_has_the_lists_games_and_sizes_of_the_legacy_one() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            var expected = Oracle(box.Root);
            var list = Listing(store);

            Assert.Equal(expected.Where(e => e.Value.kind == "session").Select(e => e.Key).OrderBy(x => x), list.Sessions.Select(s => s.Rel).OrderBy(x => x));
            Assert.Equal(expected.Where(e => e.Value.kind == "clip").Select(e => e.Key).OrderBy(x => x), list.Clips.Select(s => s.Rel).OrderBy(x => x));
            Assert.Equal(expected.Where(e => e.Value.kind == "screenshot").Select(e => e.Key).OrderBy(x => x), list.Screenshots.Select(s => s.Rel).OrderBy(x => x));
            Assert.Equal(expected.Where(e => e.Value.kind == "session").Sum(e => e.Value.size), list.SessionsSize);
            Assert.Equal(expected.Where(e => e.Value.kind == "clip").Sum(e => e.Value.size), list.ClipsSize);
            Assert.Equal(expected.Where(e => e.Value.kind == "screenshot").Sum(e => e.Value.size), list.ScreenshotsSize);
            var games = expected.Values.Select(v => v.game).Distinct().ToList();
            games.Sort();
            Assert.Equal(games, list.Games);
        }

        [Fact]
        public void The_listing_filters_by_game_and_still_lists_every_game() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            var list = Listing(store, game: "CS2");
            Assert.All(list.Sessions.Concat(list.Clips).Concat(list.Screenshots), m => Assert.Equal("CS2", m.Game));
            Assert.Contains("Valorant", list.Games);
            Assert.Contains("CS2", list.Games);
        }

        [Fact]
        public void The_sorts_are_the_four_the_listing_knows_and_nothing_else() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            Assert.Null(Listing(store, sort: "Newest"));
            var smallest = Listing(store, sort: "Smallest").Sessions.Select(s => s.Size).ToList();
            Assert.Equal(smallest.OrderBy(x => x), smallest);
            var largest = Listing(store, sort: "Largest").Sessions.Select(s => s.Size).ToList();
            Assert.Equal(largest.OrderByDescending(x => x), largest);
            var latest = Listing(store, sort: "Latest").Sessions.Select(s => s.CapturedAtUtc).ToList();
            Assert.Equal(latest.OrderByDescending(x => x), latest);
            var oldest = Listing(store, sort: "Oldest").Sessions.Select(s => s.CapturedAtUtc).ToList();
            Assert.Equal(oldest.OrderBy(x => x), oldest);
        }

        [Fact]
        public void Two_files_with_the_same_date_come_in_the_same_order_every_time() {
            using var box = new LibraryFixture(withFiles: false);
            // same stamp in the name, in two folders: the date alone cannot tell them apart
            box.Video("A/2026_05_05_10_00_00-ses.mp4", 10, LibraryFixture.Meta(1, 30));
            box.Video("B/2026_05_05_10_00_00-ses.mp4", 20, LibraryFixture.Meta(1, 30));
            box.Video("C/2026_05_05_10_00_00-ses.mp4", 30, LibraryFixture.Meta(1, 30));
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            var first = Listing(store).Sessions.Select(s => s.Id).ToList();
            for (int i = 0; i < 10; i++) Assert.Equal(first, Listing(store).Sessions.Select(s => s.Id).ToList());
            Assert.Equal(first.OrderBy(x => x, StringComparer.Ordinal), first);
        }

        [Fact]
        public void The_recording_in_progress_is_not_listed_and_a_video_not_probed_yet_is_not_called_corrupted() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            var list = Listing(store, recording: r => r.Rel == "Valorant/2026_01_01_10_00_00-ses.mp4");
            Assert.DoesNotContain(list.Sessions, s => s.Rel == "Valorant/2026_01_01_10_00_00-ses.mp4");
            // everything with a pending probe has an unknown duration, and an unknown duration is not a corrupted video
            Assert.DoesNotContain(list.Corrupted, c => store.Items.Single(i => i.Id == c.Id).Probe == ProbeState.Pending);

            // once probed and found to have no duration, it is
            var item = store.Items.Single(i => i.Rel == "CS2/old-man.mov").Clone();
            item.Probe = ProbeState.Done;
            item.DurationSec = 0;
            store.Apply(JournalOp.Upsert(item));
            Assert.Contains(Listing(store).Corrupted, c => c.Rel == "CS2/old-man.mov");
        }

        [Fact]
        public void Items_that_are_missing_or_offline_are_not_listed() {
            using var box = new LibraryFixture();
            var store = box.NewStore();
            store.Load();
            box.Migrate(store);
            var item = store.Items.Single(i => i.Rel == "CS2/old-man.mov").Clone();
            item.State = ItemState.Missing;
            store.Apply(JournalOp.Upsert(item));
            Assert.DoesNotContain(Listing(store).Sessions, s => s.Rel == "CS2/old-man.mov");
        }
    }
}
