using RePlays.Capture;
using RePlays.Library;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    sealed class FakeProbe : IMediaProbe {
        public Dictionary<string, (double duration, double fps)> Known { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int DurationCalls;
        public int FpsCalls;
        // the files asked about, in the order they were asked (the queue asks from one thread)
        public List<string> Order { get; } = new();
        // when set, a probe waits here before it answers: a probe that takes as long as a real one
        public System.Threading.ManualResetEventSlim Gate { get; set; }
        public double Duration(string videoPath) {
            DurationCalls++;
            Gate?.Wait(TimeSpan.FromSeconds(20));
            Order.Add(Path.GetFileName(videoPath));
            return Known.TryGetValue(Path.GetFileName(videoPath), out var k) ? k.duration : 0;
        }
        public double Fps(string videoPath) {
            FpsCalls++;
            return Known.TryGetValue(Path.GetFileName(videoPath), out var k) ? k.fps : 0;
        }
    }

    sealed class FakeThumbs : IThumbnailMaker {
        public int Made;
        public string VideoThumbnail(string videoPath, double duration) => Make(videoPath, "video");
        public string ScreenshotThumbnail(string imagePath) => Make(imagePath, "shot");
        string Make(string path, string what) {
            string dir = Path.Combine(Path.GetDirectoryName(path), ".thumbs");
            string thumb = Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + ".jpg");
            if (File.Exists(thumb)) return thumb;
            // a video the tool cannot make a picture of: the path comes back and there is no file
            if (path.Contains("nothumb")) return thumb;
            if (path.Contains("throws")) throw new IOException("the picture tool failed");
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(thumb, [1, 2, 3]);
            Made++;
            return thumb;
        }
    }

    // a recording folder, the services around it made of fakes, and the two ways of listing it
    sealed class ListingHarness : IDisposable {
        public string Base { get; } = Path.Combine(Path.GetTempPath(), "replays-listing-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(Base, "Plays");
        public string StoreDir => Path.Combine(Base, "cfg", "library");
        public FakeProbe Probe { get; } = new();
        public FakeThumbs Thumbs { get; } = new();
        public string Recording;
        // a recording is going somewhere: the background work waits
        public volatile bool AnyRecording;
        public List<string> Log { get; } = new();
        public void AddLog(string line) { lock (Log) Log.Add(line); }
        public ListingServices Services { get; }
        public LibraryFacade Facade { get; }
        string playsFolder;

        public ListingHarness(string suffix = "") {
            playsFolder = Root;
            Directory.CreateDirectory(Root);
            Services = new ListingServices {
                PlaysFolder = () => playsFolder,
                IsBeingRecorded = path => Recording != null && string.Equals(path, Recording, StringComparison.OrdinalIgnoreCase),
                Thumbnails = Thumbs,
                IsRecording = () => AnyRecording,
                FolderUrl = (file, web) => web ? "file://root" : "http://media",
                Log = AddLog,
                Zone = TimeZoneInfo.Local,
            };
            Services.Metadata = new MediaMetadataService(() => playsFolder, Probe, Services.IsBeingRecorded, DiskFileOps.Instance, AddLog);
            Facade = new LibraryFacade(new JsonJournalStore(StoreDir, null, () => DateTime.Now, AddLog), Services, () => new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc), TimeSpan.FromMilliseconds(5), TimeSpan.Zero);
        }

        public void UsePlaysFolder(string path) {
            Directory.CreateDirectory(path);
            playsFolder = path;
        }

        // size, and creation and last write at the time the name says (local time), so that "by creation" and "by name" agree
        public string Add(string rel, int size, DateTime when, string sidecar = null, double? duration = null, double fps = 60) {
            string path = Path.Combine(playsFolder, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var bytes = new byte[size];
            for (int i = 0; i < size; i++) bytes[i] = (byte)(i + rel.Length);
            File.WriteAllBytes(path, bytes);
            File.SetCreationTime(path, when);
            File.SetLastWriteTime(path, when);
            if (duration != null) Probe.Known[Path.GetFileName(path)] = (duration.Value, fps);
            if (sidecar != null) {
                string dir = Path.Combine(Path.GetDirectoryName(path), ".thumbs");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + ".metadata"), sidecar);
            }
            return path;
        }

        public static string Stamp(DateTime d, string suffix) => d.ToString("yyyy_MM_dd_HH_mm_ss") + suffix;

        // the same library in every harness: sessions, the three kinds of clip, screenshots, two games, a file straight in
        // the root, one video that never finished, one the picture cannot be made of, and what is not listed at all
        public void Populate() {
            var t = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Local);
            Add($"Valorant/{Stamp(t, "-ses.mp4")}", 5000, t, duration: 1800);
            Add($"Valorant/{Stamp(t.AddHours(1), "-ses.mp4")}", 3000, t.AddHours(1), duration: 900, fps: 30);
            Add($"Valorant/{Stamp(t.AddHours(2), "-clp.mp4")}", 700, t.AddHours(2), "{\"duration\":30,\"fps\":60,\"clip\":{\"requestedSeconds\":30}}");
            Add($"Valorant/{Stamp(t.AddHours(3), "-clp.mp4")}", 800, t.AddHours(3), "{\"duration\":20,\"fps\":60,\"autoClip\":{\"reason\":\"kill\"},\"kills\":2}");
            Add($"Valorant/{Stamp(t.AddHours(4), "-clp.mp4")}", 900, t.AddHours(4), duration: 15);
            Add($"Valorant/{Stamp(t.AddHours(5), "-shot.png")}", 300, t.AddHours(5));
            Add($"CS2/{Stamp(t.AddDays(1), "-ses.mkv")}", 6000, t.AddDays(1), duration: 2400, fps: 144);
            Add("CS2/old-man.mov", 400, t.AddDays(2), duration: 0);
            Add("CS2/unfinished-ses.mp4", 150, t.AddDays(3));
            Add("CS2/nothumb-ses.mp4", 160, t.AddDays(4), duration: 10);
            Add("root-ses.mp4", 250, t.AddDays(5), duration: 60, fps: 30);
            Add("Valorant/notes.txt", 10, t);
            Add("Valorant/UPPER-ses.MP4", 11, t);
            Add("Valorant/other.png", 12, t);
            Add("Valorant/x-stg.mp4", 13, t);
        }

        public VideoList Legacy(string game, string sortBy, bool web = false) => LegacyListing.Build(Services, game, sortBy, web);
        // the first listing, as the interface gets it: what the queue has not done yet is not in it
        public VideoList IndexedFirst(string game, string sortBy, bool web = false) => Facade.Build(game, sortBy, web);
        // the listing once the background work on what the first one found missing is finished
        public VideoList Indexed(string game, string sortBy, bool web = false) {
            Facade.Build(game, sortBy, web);
            Assert.True(Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)), "the background work did not finish");
            return Facade.Build(game, sortBy, web);
        }

        public void Dispose() {
            Facade.Probes.Dispose();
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

    public class ListingParityTests {
        static string Describe(Video v) =>
            $"{v.game}|{v.fileName}|{v.size}|{v.thumbnail}|{v.folder}|{v.date.Ticks}|d={v.metadata.duration}|f={v.metadata.fps}|k={v.metadata.kills}|auto={v.metadata.autoClip != null}|clip={v.metadata.clip != null}|shot={v.metadata.screenshot != null}";

        // the one intended difference from the disk walk (design 5.1): a video the picture could not be made of is listed, with
        // thumbnailPending, where the walk dropped it. Parity is held on the rest
        static VideoList WithoutThumbless(VideoList list) {
            static List<Video> Keep(List<Video> videos) => videos.Where(v => !v.thumbnailPending).ToList();
            var result = new VideoList {
                game = list.game, games = list.games, sortBy = list.sortBy,
                sessions = Keep(list.sessions), clips = Keep(list.clips), screenshots = Keep(list.screenshots), corrupted = Keep(list.corrupted),
            };
            result.sessionsSize = result.sessions.Sum(v => v.size);
            result.clipsSize = result.clips.Sum(v => v.size);
            result.screenshotsSize = result.screenshots.Sum(v => v.size);
            return result;
        }

        static void AssertSameLists(VideoList expected, VideoList actual, bool sameOrder) {
            actual = WithoutThumbless(actual);
            Assert.Equal(expected.game, actual.game);
            Assert.Equal(expected.sortBy, actual.sortBy);
            Assert.Equal(expected.games, actual.games);
            Assert.Equal(expected.sessionsSize, actual.sessionsSize);
            Assert.Equal(expected.clipsSize, actual.clipsSize);
            Assert.Equal(expected.screenshotsSize, actual.screenshotsSize);
            foreach (var (e, a, name) in new[] { (expected.sessions, actual.sessions, "sessions"), (expected.clips, actual.clips, "clips"), (expected.screenshots, actual.screenshots, "screenshots"), (expected.corrupted, actual.corrupted, "corrupted") }) {
                var left = e.Select(Describe).ToList();
                var right = a.Select(Describe).ToList();
                if (!sameOrder) {
                    left.Sort(StringComparer.Ordinal);
                    right.Sort(StringComparer.Ordinal);
                }
                Assert.True(left.SequenceEqual(right), $"{name} differ:\n  legacy : {string.Join(" ; ", left)}\n  indexed: {string.Join(" ; ", right)}");
            }
        }

        // creation dates can be set on Windows; elsewhere the order by date is the file system's own and is not compared
        static bool CanCompareDateOrder => OperatingSystem.IsWindows();

        [Theory]
        [InlineData("All Games", "Latest")]
        [InlineData("All Games", "Oldest")]
        [InlineData("All Games", "Smallest")]
        [InlineData("All Games", "Largest")]
        [InlineData("Valorant", "Latest")]
        [InlineData("CS2", "Oldest")]
        [InlineData("Plays", "Largest")]
        [InlineData("Nothing", "Latest")]
        public void The_index_gives_the_lists_the_disk_walk_gives_on_the_same_library(string game, string sortBy) {
            using var legacy = new ListingHarness();
            using var indexed = new ListingHarness();
            legacy.Populate();
            indexed.Populate();
            var expected = legacy.Legacy(game, sortBy);
            var actual = indexed.Indexed(game, sortBy);
            bool byDate = sortBy == "Latest" || sortBy == "Oldest";
            AssertSameLists(expected, actual, sameOrder: !byDate || CanCompareDateOrder);
            // the files that go to the interface are the same ones
            Assert.NotEmpty(expected.games);
        }

        [Fact]
        public void The_index_gives_the_same_lists_when_asked_again_and_after_the_sidecars_and_pictures_exist() {
            using var legacy = new ListingHarness();
            using var indexed = new ListingHarness();
            legacy.Populate();
            indexed.Populate();
            legacy.Legacy("All Games", "Latest");
            indexed.Indexed("All Games", "Latest");
            AssertSameLists(legacy.Legacy("All Games", "Latest"), indexed.Indexed("All Games", "Latest"), CanCompareDateOrder);
            AssertSameLists(legacy.Legacy("CS2", "Smallest"), indexed.Indexed("CS2", "Smallest"), true);
        }

        [Fact]
        public void The_sorts_the_listing_does_not_know_give_nothing_in_both() {
            using var h = new ListingHarness();
            h.Populate();
            Assert.Null(h.Legacy("All Games", "Newest"));
            Assert.Null(h.Indexed("All Games", "Newest"));
        }

        [Fact]
        public void The_webview_folder_is_asked_for_in_both() {
            using var legacy = new ListingHarness();
            using var indexed = new ListingHarness();
            legacy.Populate();
            indexed.Populate();
            AssertSameLists(legacy.Legacy("All Games", "Largest", web: true), indexed.Indexed("All Games", "Largest", web: true), true);
            Assert.All(indexed.Indexed("All Games", "Largest", web: true).sessions, v => Assert.Equal("file://root", v.folder));
        }

        [Fact]
        public void A_video_that_never_finished_and_one_with_no_picture_are_treated_as_the_disk_walk_treats_them() {
            using var h = new ListingHarness();
            h.Populate();
            var list = h.Indexed("All Games", "Largest");
            Assert.Contains(list.corrupted, v => v.fileName == "unfinished-ses.mp4");
            Assert.Contains(list.corrupted, v => v.fileName == "old-man.mov");
            // listed, with a placeholder: the disk walk dropped it
            var nothumb = Assert.Single(list.sessions, v => v.fileName == "nothumb-ses.mp4");
            Assert.True(nothumb.thumbnailPending);
            Assert.Equal("", nothumb.thumbnail);
            Assert.Contains("CS2", list.games);
        }

        [Fact]
        public void The_recording_in_progress_is_not_listed_and_does_not_add_its_game() {
            using var legacy = new ListingHarness();
            using var indexed = new ListingHarness();
            foreach (var h in new[] { legacy, indexed }) {
                h.Populate();
                string path = h.Add("Only/2026_02_02_10_00_00-ses.mp4", 99, new DateTime(2026, 2, 2, 10, 0, 0, DateTimeKind.Local));
                h.Recording = path;
            }
            var expected = legacy.Legacy("All Games", "Smallest");
            var actual = indexed.Indexed("All Games", "Smallest");
            AssertSameLists(expected, actual, true);
            Assert.DoesNotContain("Only", actual.games);
        }

        // ---- what the index does better, and what it must not do

        [Fact]
        public void With_a_game_chosen_that_game_is_probed_first_and_the_others_after() {
            using var h = new ListingHarness();
            h.Populate();
            h.IndexedFirst("CS2", "Latest");
            Assert.True(h.Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)));
            // CS2's videos that were not probed come before every video of the other games that was not
            var order = h.Probe.Order;
            var cs2 = Directory.GetFiles(Path.Combine(h.Root, "CS2")).Select(Path.GetFileName).ToHashSet();
            int lastCs2 = order.FindLastIndex(cs2.Contains);
            int firstOther = order.FindIndex(n => !cs2.Contains(n));
            Assert.True(lastCs2 >= 0);
            Assert.True(firstOther < 0 || lastCs2 < firstOther, string.Join(",", order));
        }

        [Fact]
        public void The_second_listing_probes_nothing_that_was_probed() {
            using var h = new ListingHarness();
            h.Populate();
            h.Indexed("All Games", "Latest");
            int before = h.Probe.DurationCalls;
            int made = h.Thumbs.Made;
            h.Indexed("All Games", "Latest");
            // only what has no duration at all is asked again, as it always was
            int unfinished = h.Probe.Known.Count(k => k.Value.duration == 0) + 1; // + the unfinished one that is not in the table
            Assert.True(h.Probe.DurationCalls - before <= unfinished + 1, $"{h.Probe.DurationCalls - before} probes");
            Assert.Equal(made, h.Thumbs.Made);
        }

        [Fact]
        public void The_index_remembers_what_was_probed_and_what_was_not() {
            using var h = new ListingHarness();
            h.Populate();
            h.Indexed("All Games", "Latest");
            var items = h.Facade.Store.Items;
            var probed = items.Single(i => i.Rel.EndsWith("-ses.mkv"));
            Assert.Equal(ProbeState.Done, probed.Probe);
            Assert.Equal(2400, probed.DurationSec);
            Assert.Equal(144, probed.Fps);
            // it was probed and gave nothing: a damaged video (and not one that is still waiting to be probed)
            Assert.Equal(ProbeState.Failed, items.Single(i => i.Rel == "CS2/unfinished-ses.mp4").Probe);
        }

        [Fact]
        public void A_file_that_appears_is_listed_and_one_that_goes_is_not() {
            using var h = new ListingHarness();
            h.Populate();
            var first = h.Indexed("All Games", "Latest");
            h.Add("Valorant/2026_03_03_10_00_00-ses.mp4", 123, new DateTime(2026, 3, 3, 10, 0, 0, DateTimeKind.Local), duration: 5);
            File.Delete(Path.Combine(h.Root, "root-ses.mp4"));
            var second = h.Indexed("All Games", "Latest");
            Assert.Contains(second.sessions, v => v.size == 123);
            Assert.DoesNotContain(second.sessions, v => v.fileName == "root-ses.mp4");
            Assert.Equal(first.sessions.Count, second.sessions.Count);
            Assert.Equal(ItemState.Missing, h.Facade.Store.Items.Single(i => i.Rel == "root-ses.mp4").State);
        }

        [Fact]
        public void An_invalid_sidecar_is_kept_and_replaced_the_same_way_in_both() {
            using var legacy = new ListingHarness();
            using var indexed = new ListingHarness();
            byte[] garbage = [0x7B, 0x00, 0xFF, 0x22];
            foreach (var h in new[] { legacy, indexed }) {
                string path = h.Add("Game/2026_04_04_10_00_00-ses.mp4", 55, new DateTime(2026, 4, 4, 10, 0, 0, DateTimeKind.Local), duration: 7);
                Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path), ".thumbs"));
                File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(path), ".thumbs", "2026_04_04_10_00_00-ses.metadata"), garbage);
            }
            legacy.Legacy("All Games", "Latest");
            indexed.Indexed("All Games", "Latest");
            foreach (var h in new[] { legacy, indexed }) {
                string sidecar = Path.Combine(h.Root, "Game", ".thumbs", "2026_04_04_10_00_00-ses.metadata");
                Assert.Equal(garbage, File.ReadAllBytes(sidecar + ".corrupt"));
                Assert.Equal(7, JsonSerializer.Deserialize<VideoMetadata>(File.ReadAllText(sidecar)).duration);
            }
        }

        [Fact]
        public void Each_listing_of_the_index_is_numbered_later_than_the_one_before() {
            using var indexed = new ListingHarness();
            indexed.Populate();
            var first = indexed.IndexedFirst("All Games", "Latest");
            var second = indexed.IndexedFirst("Valorant", "Oldest");
            Assert.True(first.revision > 0);
            Assert.True(second.revision > first.revision);
        }

        [Fact]
        public void A_lost_index_is_rebuilt_from_the_disk_and_the_lists_are_the_same() {
            using var legacy = new ListingHarness();
            using var indexed = new ListingHarness();
            legacy.Populate();
            indexed.Populate();
            indexed.Indexed("All Games", "Latest");
            Assert.True(indexed.Facade.Store.Compact());

            var again = new LibraryFacade(new JsonJournalStore(indexed.StoreDir, null, () => DateTime.Now, indexed.AddLog), indexed.Services);
            File.WriteAllText(Path.Combine(indexed.StoreDir, JsonJournalStore.SnapshotName), "garbage");
            File.Delete(Path.Combine(indexed.StoreDir, JsonJournalStore.BackupName));
            again.Build("All Games", "Largest", false);
            Assert.True(again.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)));
            var result = again.Build("All Games", "Largest", false);
            again.Probes.Dispose();
            AssertSameLists(legacy.Legacy("All Games", "Largest"), result, true);
            Assert.NotEmpty(Directory.GetFiles(indexed.StoreDir, "library.json.corrupt-*"));
        }

        [Fact]
        public void Changing_the_recordings_folder_keeps_the_old_one_as_a_root_that_is_only_read() {
            using var h = new ListingHarness();
            h.Populate();
            h.Indexed("All Games", "Latest");
            int oldCount = h.Facade.Store.Count;

            string other = Path.Combine(h.Base, "Other");
            h.UsePlaysFolder(other);
            h.Add("NewGame/2026_05_05_10_00_00-ses.mp4", 321, new DateTime(2026, 5, 5, 10, 0, 0, DateTimeKind.Local), duration: 9);
            var list = h.Indexed("All Games", "Latest");

            Assert.Equal(["NewGame"], list.games);
            Assert.Single(list.sessions);
            var roots = h.Facade.Store.Roots;
            var old = roots.Single(r => r.Id.StartsWith("old_"));
            Assert.Equal(RootKind.External, old.Kind);
            var oldItems = h.Facade.Store.Items.Where(i => i.RootId == old.Id).ToList();
            Assert.Equal(oldCount, oldItems.Count);
            Assert.All(oldItems, i => {
                Assert.Equal(MediaKind.Import, i.Kind);
                Assert.Equal(MediaOrigin.Imported, i.Origin);
            });
            // none of it is on the disk of the new folder, and none of it is touched
            Assert.True(File.Exists(Path.Combine(h.Root, "root-ses.mp4")));
        }

        [RequiresJunctionFact]
        public void A_game_folder_that_is_a_junction_is_the_one_known_difference() {
            using var legacy = new ListingHarness();
            using var indexed = new ListingHarness();
            foreach (var h in new[] { legacy, indexed }) {
                string target = Path.Combine(h.Base, "Elsewhere");
                Directory.CreateDirectory(target);
                File.WriteAllBytes(Path.Combine(target, "2026_06_06_10_00_00-ses.mp4"), [1, 2, 3, 4]);
                h.Probe.Known["2026_06_06_10_00_00-ses.mp4"] = (5, 30);
                var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") {
                    ArgumentList = { "/c", "mklink", "/J", Path.Combine(h.Root, "Linked"), target },
                    CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                });
                p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                Assert.Equal(0, p.ExitCode);
            }
            // the disk walk follows the link, the index does not: what is behind it is not part of the recordings
            Assert.Contains(legacy.Legacy("All Games", "Latest").sessions, v => v.game == "Linked");
            Assert.DoesNotContain(indexed.Indexed("All Games", "Latest").sessions, v => v.game == "Linked");
        }

        [Fact]
        public void Listing_from_several_threads_at_once_is_safe_and_gives_one_answer() {
            using var h = new ListingHarness();
            h.Populate();
            var results = new VideoList[16];
            Parallel.For(0, results.Length, i => results[i] = h.Indexed("All Games", i % 2 == 0 ? "Largest" : "Smallest"));
            Assert.All(results.Where((_, i) => i % 2 == 0), r => Assert.Equal(results[0].sessions.Select(Describe), r.sessions.Select(Describe)));
            Assert.All(results.Where((_, i) => i % 2 == 1), r => Assert.Equal(results[1].sessions.Select(Describe), r.sessions.Select(Describe)));
        }
    }
}
