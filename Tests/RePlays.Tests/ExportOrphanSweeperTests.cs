using RePlays.Editing;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace RePlays.Tests {
    // real folders, real markers, real handles. "Now" for the sweeper is far in the future wherever the test needs an old
    // folder, so no test depends on the clock or on touching file times
    public class ExportOrphanSweeperTests {
        static readonly DateTime Real = DateTime.UtcNow;
        static DateTime Later => DateTime.UtcNow.AddDays(30);

        static ExportOrphanSweeper Sweeper(ExportEnv env, Func<DateTime> now = null, Action<string> before = null, Func<bool> locking = null, IPathInspector inspector = null) =>
            new(env.Policy(), new ExportSweepOptions {
                UtcNow = now ?? (() => Later), BeforeCandidate = before, LockingEnforced = locking ?? (() => true),
                Inspector = inspector ?? DiskPathInspector.Instance,
            });

        // an orphan the way a crashed job leaves it: folder, valid marker, a temporary and a nested folder with a file
        static string MakeOrphan(string folder, string id, int version = 1, string jsonJobId = null, DateTime? created = null) {
            string dir = Path.Combine(folder, ExportWorkspace.FolderPrefix + id);
            Directory.CreateDirectory(dir);
            var marker = new { version, jobId = jsonJobId ?? id, pid = 1234, createdUtc = (created ?? Real).ToString("O") };
            File.WriteAllText(Path.Combine(dir, ExportWorkspace.MarkerName), JsonSerializer.Serialize(marker));
            File.WriteAllText(Path.Combine(dir, "seg000.mp4"), "partial " + id);
            Directory.CreateDirectory(Path.Combine(dir, "nested", "deeper"));
            File.WriteAllText(Path.Combine(dir, "nested", "deeper", "x.bin"), "x");
            return dir;
        }

        static SweepEntry Only(DestinationSweep sweep) {
            Assert.True(sweep.Scanned, sweep.Destination + " " + sweep.Blocked);
            return Assert.Single(sweep.Entries);
        }

        // a managed folder with a bystander file and folder that must come out of every scenario as they went in
        static string ManagedFolder(ExportEnv env, out List<string> bystanders) {
            string folder = env.Dest().Path;
            File.WriteAllText(Path.Combine(folder, "keep.mp4"), "published");
            Directory.CreateDirectory(Path.Combine(folder, "my folder"));
            File.WriteAllText(Path.Combine(folder, "my folder", "a.txt"), "a");
            Directory.CreateDirectory(Path.Combine(folder, ExportWorkspace.FolderPrefix.TrimEnd('-'))); // prefix without the dash: not ours
            bystanders = [folder];
            return folder;
        }

        // like ExportEnv.Snapshot, but a file that a live job holds exclusively cannot be hashed: it is listed by size and time
        static List<string> Snap(string folder) {
            var lines = new List<string>();
            foreach (string path in Directory.EnumerateFileSystemEntries(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).OrderBy(p => p, StringComparer.Ordinal)) {
                string rel = Path.GetRelativePath(folder, path);
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != 0) {
                    lines.Add($"D {rel} {attributes}");
                    continue;
                }
                var info = new FileInfo(path);
                string hash;
                try {
                    hash = ExportEnv.Sha(path);
                }
                catch (IOException) {
                    hash = "locked";
                }
                lines.Add($"F {rel} {info.Length} {info.LastWriteTimeUtc.Ticks} {attributes} {hash}");
            }
            return lines;
        }

        // ---------------------------------------------------------------------------------------------- the happy path

        [Fact]
        public void An_old_orphan_with_a_valid_marker_is_removed_with_everything_in_it_and_nothing_else() {
            using var env = new ExportEnv();
            string folder = ManagedFolder(env, out _);
            string dir = MakeOrphan(folder, "aaaa1111");
            var before = Snap(folder).Where(l => !l.Contains(ExportWorkspace.FolderPrefix + "aaaa1111")).ToList();

            var entry = Only(Sweeper(env).Sweep("library"));

            Assert.Equal(SweepOutcome.Removed, entry.Outcome);
            Assert.False(Directory.Exists(dir));
            Assert.Equal(before, Snap(folder));
            Assert.True(Directory.Exists(folder));
        }

        [Fact]
        public void A_read_only_file_inside_an_orphan_does_not_stop_the_removal() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            string dir = MakeOrphan(folder, "ro");
            File.SetAttributes(Path.Combine(dir, "seg000.mp4"), FileAttributes.ReadOnly);

            Assert.Equal(SweepOutcome.Removed, Only(Sweeper(env).Sweep("library")).Outcome);
            Assert.False(Directory.Exists(dir));
        }

        [Fact]
        public void The_orphan_a_cleanup_with_a_stranger_file_leaves_behind_is_removed_once_it_is_old() {
            using var env = new ExportEnv();
            var acquired = ExportWorkspace.Acquire(env.Dest());
            Assert.True(acquired.Ok);
            var ws = acquired.Workspace;
            File.WriteAllText(Path.Combine(ws.Directory, "stranger.txt"), "x");
            Assert.True(ws.Cleanup().Leftover);
            Assert.True(Directory.Exists(ws.Directory));

            // young: kept; old: gone
            Assert.Equal(SweepOutcome.TooRecent, Only(Sweeper(env, () => DateTime.UtcNow).Sweep("library")).Outcome);
            Assert.True(Directory.Exists(ws.Directory));
            Assert.Equal(SweepOutcome.Removed, Only(Sweeper(env).Sweep("library")).Outcome);
            Assert.False(Directory.Exists(ws.Directory));
        }

        // ------------------------------------------------------------------------------------------------------ alive

        [Fact]
        public void A_workspace_of_a_live_job_is_ignored_however_old_the_clock_says_it_is() {
            using var env = new ExportEnv();
            var acquired = ExportWorkspace.Acquire(env.Dest());
            Assert.True(acquired.Ok);
            using var ws = acquired.Workspace;
            string temp = env.Temp(ws, "seg000.mp4", "being written");
            var before = Snap(env.Dest().Path);

            var entry = Only(Sweeper(env).Sweep("library"));

            Assert.Equal(SweepOutcome.Alive, entry.Outcome);
            Assert.Equal(before, Snap(env.Dest().Path));
            Assert.Equal("being written", File.ReadAllText(temp));
            // the job still owns its marker and can finish normally
            Assert.True(ws.Cleanup().Clean);
            Assert.False(Directory.Exists(ws.Directory));
        }

        [Fact]
        public void A_marker_held_open_exclusively_by_anyone_means_alive_and_it_goes_when_it_is_released() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            string dir = MakeOrphan(folder, "held");
            using (var holder = new FileStream(Path.Combine(dir, ExportWorkspace.MarkerName), FileMode.Open, FileAccess.Read, FileShare.None)) {
                var before = Snap(folder);
                Assert.Equal(SweepOutcome.Alive, Only(Sweeper(env).Sweep("library")).Outcome);
                Assert.Equal(before, Snap(folder));
            }
            Assert.Equal(SweepOutcome.Removed, Only(Sweeper(env).Sweep("library")).Outcome);
        }

        [Fact]
        public void Where_locking_is_not_enforced_nothing_is_deleted_and_the_reason_is_reported() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            MakeOrphan(folder, "nolock");
            var before = Snap(folder);

            var sweep = Sweeper(env, locking: () => false).Sweep("library");

            Assert.False(sweep.Scanned);
            Assert.NotNull(sweep.Blocked);
            Assert.Empty(sweep.Entries);
            Assert.Equal(before, Snap(folder));
        }

        // ------------------------------------------------------------------------------------------------------- age

        [Fact]
        public void A_recent_orphan_is_ignored() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            MakeOrphan(folder, "fresh");
            var before = Snap(folder);

            Assert.Equal(SweepOutcome.TooRecent, Only(Sweeper(env, () => DateTime.UtcNow.AddMinutes(5)).Sweep("library")).Outcome);
            Assert.Equal(before, Snap(folder));
        }

        [Fact]
        public void The_age_counts_the_markers_date_and_its_file_time_and_a_future_date_is_not_old() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            // old date inside, fresh file: young
            MakeOrphan(folder, "dated", created: DateTime.UtcNow.AddDays(-30));
            // old file, date in the future: young
            string future = MakeOrphan(folder, "future", created: DateTime.UtcNow.AddDays(60));
            File.SetLastWriteTimeUtc(Path.Combine(future, ExportWorkspace.MarkerName), DateTime.UtcNow.AddDays(-30));
            var before = Snap(folder);

            var sweep = Sweeper(env, () => DateTime.UtcNow).Sweep("library");

            Assert.All(sweep.Entries, e => Assert.Equal(SweepOutcome.TooRecent, e.Outcome));
            Assert.Equal(2, sweep.Entries.Count);
            Assert.Equal(before, Snap(folder));
        }

        // ------------------------------------------------------------------------------------------------------ marker

        [Fact]
        public void A_prefixed_folder_without_a_marker_is_left_intact() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            string dir = Path.Combine(folder, ExportWorkspace.FolderPrefix + "nomarker");
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            File.WriteAllText(Path.Combine(dir, "mine.mp4"), "someone's file");
            File.WriteAllText(Path.Combine(dir, "sub", "n.txt"), "n");
            string empty = Path.Combine(folder, ExportWorkspace.FolderPrefix + "empty");
            Directory.CreateDirectory(empty);
            var before = Snap(folder);

            var sweep = Sweeper(env).Sweep("library");

            Assert.All(sweep.Entries, e => Assert.Equal(SweepOutcome.NoMarker, e.Outcome));
            Assert.Equal(2, sweep.Entries.Count);
            Assert.Equal(before, Snap(folder));
        }

        public static IEnumerable<object[]> InvalidMarkers() {
            yield return new object[] { "empty", "" };
            yield return new object[] { "garbage", "this is not json" };
            yield return new object[] { "array", "[1,2,3]" };
            yield return new object[] { "noversion", "{\"jobId\":\"@\",\"createdUtc\":\"2020-01-01T00:00:00.0000000Z\"}" };
            yield return new object[] { "version2", "{\"version\":2,\"jobId\":\"@\",\"createdUtc\":\"2020-01-01T00:00:00.0000000Z\"}" };
            yield return new object[] { "versionstr", "{\"version\":\"1\",\"jobId\":\"@\",\"createdUtc\":\"2020-01-01T00:00:00.0000000Z\"}" };
            yield return new object[] { "nojobid", "{\"version\":1,\"createdUtc\":\"2020-01-01T00:00:00.0000000Z\"}" };
            yield return new object[] { "jobidnumber", "{\"version\":1,\"jobId\":7,\"createdUtc\":\"2020-01-01T00:00:00.0000000Z\"}" };
            yield return new object[] { "nodate", "{\"version\":1,\"jobId\":\"@\"}" };
            yield return new object[] { "baddate", "{\"version\":1,\"jobId\":\"@\",\"createdUtc\":\"yesterday\"}" };
            yield return new object[] { "localdate", "{\"version\":1,\"jobId\":\"@\",\"createdUtc\":\"2020-01-01T00:00:00\"}" };
        }

        [Theory]
        [MemberData(nameof(InvalidMarkers))]
        public void An_invalid_marker_leaves_the_folder_intact(string id, string json) {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            string dir = MakeOrphan(folder, id);
            File.WriteAllText(Path.Combine(dir, ExportWorkspace.MarkerName), json.Replace("@", id));
            var before = Snap(folder);

            var entry = Only(Sweeper(env).Sweep("library"));

            Assert.Equal(SweepOutcome.InvalidMarker, entry.Outcome);
            Assert.Equal(before, Snap(folder));
        }

        [Fact]
        public void A_marker_that_is_too_big_a_folder_or_a_link_is_invalid_and_nothing_is_touched() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;

            string big = MakeOrphan(folder, "big");
            File.WriteAllText(Path.Combine(big, ExportWorkspace.MarkerName), "{\"version\":1,\"jobId\":\"big\",\"createdUtc\":\"2020-01-01T00:00:00.0000000Z\",\"pad\":\"" + new string('x', 10_000) + "\"}");

            string asDir = Path.Combine(folder, ExportWorkspace.FolderPrefix + "asdir");
            Directory.CreateDirectory(Path.Combine(asDir, ExportWorkspace.MarkerName));
            File.WriteAllText(Path.Combine(asDir, "mine.txt"), "mine");

            var before = Snap(folder);
            var sweep = Sweeper(env).Sweep("library");

            Assert.Equal(2, sweep.Entries.Count);
            Assert.All(sweep.Entries, e => Assert.Equal(SweepOutcome.InvalidMarker, e.Outcome));
            Assert.Equal(before, Snap(folder));
        }

        [Fact]
        public void A_marker_that_is_a_link_to_a_valid_one_elsewhere_is_not_followed() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            string elsewhere = MakeOrphan(env.Other, "linked");
            string dir = Path.Combine(folder, ExportWorkspace.FolderPrefix + "linked");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "mine.txt"), "mine");
            try {
                File.CreateSymbolicLink(Path.Combine(dir, ExportWorkspace.MarkerName), Path.Combine(elsewhere, ExportWorkspace.MarkerName));
            }
            catch (Exception) {
                return; // the platform would not make a file link: nothing to test
            }
            var otherBefore = Snap(env.Other);
            var before = Snap(folder);

            Assert.Equal(SweepOutcome.InvalidMarker, Only(Sweeper(env).Sweep("library")).Outcome);
            Assert.Equal(before, Snap(folder));
            Assert.Equal(otherBefore, Snap(env.Other));
        }

        [Fact]
        public void A_marker_of_another_job_id_leaves_the_folder_intact() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            MakeOrphan(folder, "namea", jsonJobId: "nameb");
            // the same id in another case is not the same id
            MakeOrphan(folder, "CaseX", jsonJobId: "casex");
            var before = Snap(folder);

            var sweep = Sweeper(env).Sweep("library");

            Assert.Equal(2, sweep.Entries.Count);
            Assert.All(sweep.Entries, e => Assert.Equal(SweepOutcome.IdMismatch, e.Outcome));
            Assert.Equal(before, Snap(folder));
        }

        // ------------------------------------------------------------------------------------------------------ links

        [Fact]
        public void A_prefixed_link_or_junction_is_not_entered_and_its_target_is_untouched() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            // the target looks like a perfect old orphan, with the right id in the name of the link
            string target = MakeOrphan(env.Other, "real");
            File.WriteAllText(Path.Combine(env.Other, "sentinel.txt"), "keep");
            string link = Path.Combine(folder, ExportWorkspace.FolderPrefix + "real");
            if (!ExportEnv.TryLink(link, target)) return;
            var targetBefore = Snap(env.Other);

            try {
                var entry = Only(Sweeper(env).Sweep("library"));

                Assert.Equal(SweepOutcome.Link, entry.Outcome);
                Assert.Equal(targetBefore, Snap(env.Other));
                Assert.True(Directory.Exists(target));
                Assert.NotNull(new DirectoryInfo(link).LinkTarget ?? (Directory.Exists(link) ? "junction" : null));
            }
            finally {
                ExportEnv.RemoveLink(link);
            }
        }

        [Fact]
        public void A_link_inside_an_orphan_is_removed_as_a_link_and_what_it_points_to_survives() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            string dir = MakeOrphan(folder, "haslink");
            string outside = Path.Combine(env.Other, "outside");
            Directory.CreateDirectory(Path.Combine(outside, "inner"));
            File.WriteAllText(Path.Combine(outside, "sentinel.txt"), "keep");
            File.WriteAllText(Path.Combine(outside, "inner", "deep.txt"), "keep too");
            // one link at the top of the orphan and one nested
            if (!ExportEnv.TryLink(Path.Combine(dir, "top-link"), outside)) return;
            Assert.True(ExportEnv.TryLink(Path.Combine(dir, "nested", "deeper", "nested-link"), outside));
            var outsideBefore = Snap(outside);

            var entry = Only(Sweeper(env).Sweep("library"));

            Assert.Equal(SweepOutcome.Removed, entry.Outcome);
            Assert.False(Directory.Exists(dir));
            Assert.Equal(outsideBefore, Snap(outside));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "sentinel.txt")));
        }

        [Fact]
        public void A_dangling_file_link_inside_an_orphan_is_removed_and_the_orphan_with_it() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            string dir = MakeOrphan(folder, "dangling");
            try {
                File.CreateSymbolicLink(Path.Combine(dir, "gone.mp4"), Path.Combine(env.Other, "does-not-exist.mp4"));
            }
            catch (Exception) {
                return;
            }
            Assert.Equal(SweepOutcome.Removed, Only(Sweeper(env).Sweep("library")).Outcome);
            Assert.False(Directory.Exists(dir));
        }

        // -------------------------------------------------------------------------------------- where it may look

        [Fact]
        public void Only_the_first_level_of_a_managed_folder_is_looked_at() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            string deep = Path.Combine(folder, "a folder", "deeper");
            Directory.CreateDirectory(deep);
            MakeOrphan(Path.Combine(folder, "a folder"), "level2");
            MakeOrphan(deep, "level3");
            // and one that is an orphan inside an orphan
            string outer = MakeOrphan(folder, "outer");
            string inner = MakeOrphan(outer, "inner");
            var before = Snap(Path.Combine(folder, "a folder"));

            var sweep = Sweeper(env).Sweep("library");

            Assert.Equal("outer", Assert.Single(sweep.Entries).Name.Substring(ExportWorkspace.FolderPrefix.Length));
            Assert.False(Directory.Exists(outer)); // gone with its content, as a whole
            Assert.False(Directory.Exists(inner));
            Assert.Equal(before, Snap(Path.Combine(folder, "a folder")));
        }

        [Fact]
        public void The_external_root_is_never_touched_even_with_a_perfect_orphan_in_it_and_even_when_registered() {
            using var env = new ExportEnv();
            string ext = env.External;
            string inExternal = MakeOrphan(ext, "ext1");
            string inExternalSub = Path.Combine(ext, "sub");
            Directory.CreateDirectory(inExternalSub);
            MakeOrphan(inExternalSub, "ext2");
            // registered by mistake or by an attacker: the destination policy refuses it, so it is not even listed
            env.Registered.Add(new RegisteredDestination("sneaky", "sneaky", ext));
            env.Registered.Add(new RegisteredDestination("sneaky2", "sneaky2", inExternalSub));
            string library = env.Dest().Path;
            string own = MakeOrphan(library, "own1");
            var extBefore = Snap(ext);

            var all = Sweeper(env).SweepAll();

            Assert.Equal(extBefore, Snap(ext));
            Assert.True(Directory.Exists(inExternal));
            Assert.False(Directory.Exists(own));
            Assert.Equal(1, all.Removed);
            var sneaky = Assert.Single(all.Destinations, d => d.DestinationId == "sneaky");
            Assert.Equal(DestinationFailure.DestinationInsideExternalRoot, sneaky.Destination);
            Assert.Empty(sneaky.Entries);
            Assert.Equal(DestinationFailure.DestinationInsideExternalRoot, Assert.Single(all.Destinations, d => d.DestinationId == "sneaky2").Destination);
        }

        [Fact]
        public void A_name_lookalike_in_a_folder_that_is_not_managed_is_not_looked_at() {
            using var env = new ExportEnv();
            string unmanaged = Path.Combine(env.Other, "unmanaged");
            Directory.CreateDirectory(unmanaged);
            MakeOrphan(unmanaged, "x1");
            var before = Snap(unmanaged);

            var sweeper = Sweeper(env);
            Assert.Equal(DestinationFailure.UnknownDestination, sweeper.Sweep("unmanaged").Destination);
            // a path in place of an id is only an unknown id
            Assert.Equal(DestinationFailure.UnknownDestination, sweeper.Sweep(unmanaged).Destination);
            sweeper.SweepAll();
            Assert.Equal(before, Snap(unmanaged));
        }

        [Fact]
        public void Every_managed_folder_is_swept_once_and_the_ones_the_host_registered_are_included() {
            using var env = new ExportEnv();
            env.Register("extra", Path.Combine(env.Other, "extra"));
            // a second id for the same folder is the same folder
            env.Registered.Add(new RegisteredDestination("extra-again", "again", Path.Combine(env.Other, "extra")));
            string a = MakeOrphan(env.Dest().Path, "libold");
            string b = MakeOrphan(Path.Combine(env.Other, "extra"), "extraold");

            var all = Sweeper(env).SweepAll();

            Assert.False(Directory.Exists(a));
            Assert.False(Directory.Exists(b));
            Assert.Equal(2, all.Removed);
            Assert.Equal(2, all.Destinations.Count);
        }

        [Fact]
        public void A_library_without_an_exports_folder_is_not_created_by_the_sweep() {
            using var env = new ExportEnv();
            string exports = Path.Combine(env.Library, ExportDestinations.LibraryFolderName);
            Assert.False(Directory.Exists(exports));

            var sweep = Sweeper(env).Sweep("library");

            Assert.Equal(DestinationFailure.NotFound, sweep.Destination);
            Assert.False(Directory.Exists(exports));
        }

        // -------------------------------------------------------------------------------------------- revalidation

        [Fact]
        public void A_destination_that_is_a_link_when_the_sweep_starts_is_refused_and_its_target_untouched() {
            using var env = new ExportEnv();
            string real = Path.Combine(env.Other, "real-out");
            Directory.CreateDirectory(real);
            MakeOrphan(real, "behind");
            string link = Path.Combine(env.Other, "linked-out");
            if (!ExportEnv.TryLink(link, real)) return;
            try {
                env.Registered.Add(new RegisteredDestination("l", "l", link));
                var before = Snap(real);

                var sweep = Sweeper(env).Sweep("l");

                Assert.Equal(DestinationFailure.Link, sweep.Destination);
                Assert.Equal(before, Snap(real));
            }
            finally {
                ExportEnv.RemoveLink(link);
            }
        }

        [Fact]
        public void A_destination_swapped_for_a_link_during_the_sweep_stops_it_before_anything_is_deleted() {
            using var env = new ExportEnv();
            string folder = Path.Combine(env.Other, "out");
            env.Register("d", folder);
            MakeOrphan(folder, "first");
            MakeOrphan(folder, "second");
            string moved = Path.Combine(env.Other, "moved-out");
            string probe = Path.Combine(env.Other, "probe-link");
            if (!ExportEnv.TryLink(probe, env.Other)) return;
            ExportEnv.RemoveLink(probe);

            bool swapped = false;
            void Swap(string name) {
                if (swapped) return;
                swapped = true;
                Directory.Move(folder, moved);
                Assert.True(ExportEnv.TryLink(folder, moved));
            }
            try {
                var sweep = Sweeper(env, before: Swap).Sweep("d");

                Assert.True(swapped);
                var entry = Assert.Single(sweep.Entries);
                Assert.Equal(SweepOutcome.DestinationChanged, entry.Outcome);
                Assert.Equal(2, Directory.GetDirectories(moved).Length);
                Assert.True(File.Exists(Path.Combine(moved, ExportWorkspace.FolderPrefix + "first", "seg000.mp4")));
                Assert.True(File.Exists(Path.Combine(moved, ExportWorkspace.FolderPrefix + "second", "seg000.mp4")));
            }
            finally {
                ExportEnv.RemoveLink(folder);
            }
        }

        [Fact]
        public void A_destination_removed_during_the_sweep_is_reported_as_changed_not_recreated() {
            using var env = new ExportEnv();
            string folder = Path.Combine(env.Other, "gone-out");
            env.Register("d", folder);
            MakeOrphan(folder, "one");
            void Remove(string name) => Directory.Move(folder, folder + "-away");

            var sweep = Sweeper(env, before: Remove).Sweep("d");

            Assert.Equal(SweepOutcome.DestinationChanged, Assert.Single(sweep.Entries).Outcome);
            Assert.False(Directory.Exists(folder));
            Assert.True(Directory.Exists(Path.Combine(folder + "-away", ExportWorkspace.FolderPrefix + "one")));
        }

        // ----------------------------------------------------------------------------------------- partial removal

        [Fact]
        public void When_something_cannot_be_removed_the_marker_stays_so_that_the_next_sweep_tries_again() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            string dir = MakeOrphan(folder, "stuck");
            // an open handle with no delete sharing: on Windows the file cannot go. On Unix a file can always be unlinked, so
            // the scenario does not exist there and the test ends
            if (!OperatingSystem.IsWindows()) return;
            using var hold = new FileStream(Path.Combine(dir, "seg000.mp4"), FileMode.Open, FileAccess.Read, FileShare.None);

            var entry = Only(Sweeper(env).Sweep("library"));

            Assert.Equal(SweepOutcome.Partial, entry.Outcome);
            Assert.True(File.Exists(Path.Combine(dir, ExportWorkspace.MarkerName)));
            hold.Dispose();
            Assert.Equal(SweepOutcome.Removed, Only(Sweeper(env).Sweep("library")).Outcome);
            Assert.False(Directory.Exists(dir));
        }

        [Fact]
        public void A_folder_nested_deeper_than_the_limit_is_left_with_its_marker() {
            using var env = new ExportEnv();
            string folder = env.Dest().Path;
            string dir = MakeOrphan(folder, "deep");
            string path = dir;
            for (int i = 0; i < 6; i++) path = Path.Combine(path, "d" + i);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "f.txt"), "f");
            var sweeper = new ExportOrphanSweeper(env.Policy(), new ExportSweepOptions { UtcNow = () => Later, MaxDepth = 3 });

            var entry = Only(sweeper.Sweep("library"));

            Assert.Equal(SweepOutcome.Partial, entry.Outcome);
            Assert.True(File.Exists(Path.Combine(dir, ExportWorkspace.MarkerName)));
            Assert.True(File.Exists(Path.Combine(path, "f.txt")));
        }

        // --------------------------------------------------------------------------------------------- the source

        [Fact]
        public void The_sweeper_source_has_no_recursive_delete_and_never_starts_a_process() {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "Classes", "Editing"))) dir = Path.GetDirectoryName(dir);
            Assert.NotNull(dir);
            string source = File.ReadAllText(Path.Combine(dir, "Classes", "Editing", "ExportOrphanSweeper.cs"), Encoding.UTF8);
            Assert.DoesNotContain("recursive: true", source);
            Assert.DoesNotContain("SearchOption.AllDirectories", source);
            Assert.DoesNotContain("RecurseSubdirectories", source);
            Assert.DoesNotContain("Process.", source);
        }
    }
}
