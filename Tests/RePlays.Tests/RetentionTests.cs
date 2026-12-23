using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class RetentionPlannerTests {
        const long Gb = 1024L * 1024 * 1024;
        static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        static readonly LibraryRoot Main = new() { Id = "main", Kind = RootKind.Library, State = RootState.Online };
        static readonly LibraryRoot Ext = new() { Id = "ext", Kind = RootKind.External, State = RootState.Online, Path = "/ext" };

        static MediaRecord Session(string id, int daysOld, long size = 1000, Action<MediaRecord> change = null) {
            var r = new MediaRecord {
                Id = id, RootId = "main", Rel = "G/" + id + "-ses.mp4", Kind = MediaKind.Session, SizeBytes = size,
                CapturedAtUtc = Now.AddDays(-daysOld), MtimeUtc = Now.AddDays(-daysOld), DurationSec = 600, Fps = 60, Probe = ProbeState.Done,
            };
            change?.Invoke(r);
            return r;
        }

        static RetentionPlan Plan(List<MediaRecord> items, RetentionPolicy policy = null, VolumeInfo volume = null, long? libraryBytes = null, List<TrashEntry> trash = null,
            ProtectionContext protect = null, IEnumerable<LibraryRoot> roots = null) =>
            RetentionPlanner.Plan(items, (roots ?? [Main, Ext]).ToList(), trash ?? new List<TrashEntry>(), policy ?? new RetentionPolicy(), volume ?? VolumeInfo.Unknown,
                libraryBytes ?? items.Sum(i => i.SizeBytes), Now, protect ?? new ProtectionContext());

        static RetentionPolicy Policy(int days = -1, int gb = -1) => new() { ManageTimeLimitDays = days, ManageSpaceLimitGb = gb };

        // ---- who can be a candidate

        [Fact]
        public void With_the_default_settings_nothing_is_planned_as_it_has_always_been() {
            var plan = Plan([Session("a", 400), Session("b", 1)]);
            Assert.Empty(plan.Items);
            Assert.Empty(plan.TrashPurges);
            Assert.Equal(0, plan.BytesFreedNow);
        }

        [Theory]
        [InlineData("favorite", SkipReason.Favorite)]
        [InlineData("external", SkipReason.External)]
        [InlineData("unknownRoot", SkipReason.External)]
        [InlineData("imported", SkipReason.ProtectedImported)]
        [InlineData("clip", SkipReason.NotCandidateKind)]
        [InlineData("replay", SkipReason.NotCandidateKind)]
        [InlineData("screenshot", SkipReason.NotCandidateKind)]
        [InlineData("importKind", SkipReason.NotCandidateKind)]
        [InlineData("autoClip", SkipReason.NotCandidateKind)]
        [InlineData("noDuration", SkipReason.Unreadable)]
        [InlineData("zeroDuration", SkipReason.Unreadable)]
        [InlineData("missing", SkipReason.Unreadable)]
        [InlineData("recent", SkipReason.RecentlyWritten)]
        public void What_is_protected_is_never_planned_and_says_why(string what, SkipReason expected) {
            var item = Session("x", 100, 1000, r => {
                switch (what) {
                    case "favorite": r.Favorite = true; break;
                    case "external": r.RootId = "ext"; break;
                    case "unknownRoot": r.RootId = "nowhere"; break;
                    case "imported": r.Origin = MediaOrigin.Imported; break;
                    case "clip": r.Kind = MediaKind.Clip; break;
                    case "replay": r.Kind = MediaKind.Replay; break;
                    case "screenshot": r.Kind = MediaKind.Screenshot; break;
                    case "importKind": r.Kind = MediaKind.Import; break;
                    case "autoClip": r.Kind = MediaKind.AutoClip; break;
                    case "noDuration": r.DurationSec = null; break;
                    case "zeroDuration": r.DurationSec = 0; break;
                    case "missing": r.State = ItemState.Missing; break;
                    case "recent": r.MtimeUtc = Now.AddMinutes(-1); break;
                }
            });
            var plan = Plan([item], Policy(days: 1));
            Assert.Empty(plan.Items);
            Assert.Equal((item.Id, expected), Assert.Single(plan.Skipped));
        }

        [Fact]
        public void A_media_the_user_reclassified_as_a_session_inside_an_external_root_is_still_not_a_candidate() {
            var item = Session("x", 100, 1000, r => {
                r.RootId = "ext";
                r.Kind = MediaKind.Import;
                r.KindOverride = MediaKind.Session;
            });
            var plan = Plan([item], Policy(days: 1));
            Assert.Empty(plan.Items);
            Assert.Equal(SkipReason.External, plan.Skipped.Single().Reason);
        }

        [Fact]
        public void A_clip_reclassified_as_a_session_in_the_library_is_one_and_a_session_reclassified_as_a_clip_is_not() {
            var asSession = Session("a", 100, 1000, r => { r.Kind = MediaKind.Clip; r.KindOverride = MediaKind.Session; });
            var asClip = Session("b", 100, 1000, r => r.KindOverride = MediaKind.Clip);
            var plan = Plan([asSession, asClip], Policy(days: 1));
            Assert.Equal(["a"], plan.Items.Select(i => i.Item.Id).ToArray());
        }

        [Fact]
        public void Auto_clips_are_candidates_only_when_asked_and_after_the_sessions() {
            var auto = Session("auto", 500, 100, r => r.Kind = MediaKind.AutoClip);
            var session = Session("ses", 100, 100);
            Assert.Equal(["ses"], Plan([auto, session], Policy(days: 1)).Items.Select(i => i.Item.Id).ToArray());
            var withAuto = Policy(days: 1);
            withAuto.IncludeAutoClips = true;
            Assert.Equal(["ses", "auto"], Plan([auto, session], withAuto).Items.Select(i => i.Item.Id).ToArray());
        }

        [Fact]
        public void The_recording_in_progress_and_what_is_in_an_album_when_albums_protect() {
            var a = Session("rec", 100);
            var b = Session("album", 100);
            var protect = new ProtectionContext { IsInProgress = r => r.Id == "rec", InAlbums = new HashSet<string> { "album" } };
            var policy = Policy(days: 1);
            var plan = Plan([a, b], policy, protect: protect);
            Assert.Equal(["album"], plan.Items.Select(i => i.Item.Id).ToArray());
            Assert.Contains(("rec", SkipReason.InProgress), plan.Skipped);
            policy.ProtectAlbumItems = true;
            plan = Plan([a, b], policy, protect: protect);
            Assert.Empty(plan.Items);
            Assert.Contains(("album", SkipReason.InAlbum), plan.Skipped);
        }

        sealed class Referenced : IMediaReferenceProvider {
            public HashSet<string> Ids = new();
            public bool Throws;
            public bool IsReferenced(string mediaId) => Throws ? throw new InvalidOperationException("project store unavailable") : Ids.Contains(mediaId);
        }

        [Fact]
        public void What_a_project_holds_is_not_removed_and_when_the_provider_cannot_answer_everything_is_held() {
            var provider = new Referenced { Ids = { "held" } };
            var protect = new ProtectionContext { References = provider };
            var plan = Plan([Session("held", 100), Session("free", 100)], Policy(days: 1), protect: protect);
            Assert.Equal(["free"], plan.Items.Select(i => i.Item.Id).ToArray());
            Assert.Contains(("held", SkipReason.ReferencedByProject), plan.Skipped);

            provider.Throws = true;
            plan = Plan([Session("held", 100), Session("free", 100)], Policy(days: 1), protect: protect);
            Assert.Empty(plan.Items);
            Assert.All(plan.Skipped, s => Assert.Equal(SkipReason.ReferencedByProject, s.Reason));
        }

        [Fact]
        public void Items_of_an_offline_root_are_never_candidates() {
            var offline = new LibraryRoot { Id = "main", Kind = RootKind.Library, State = RootState.Offline };
            var plan = Plan([Session("a", 100)], Policy(days: 1), roots: [offline]);
            Assert.Empty(plan.Items);
            Assert.Equal(SkipReason.Offline, plan.Skipped.Single().Reason);
        }

        // ---- what makes it plan

        [Fact]
        public void By_age_every_old_one_is_taken_not_only_a_run_of_the_oldest() {
            // the old code stopped at the first one that was not old: here a protected one in between does not stop it
            var items = new List<MediaRecord> { Session("old1", 90), Session("fav", 80, 1000, r => r.Favorite = true), Session("old2", 70), Session("new", 5) };
            var plan = Plan(items, Policy(days: 30));
            Assert.Equal(["old1", "old2"], plan.Items.Select(i => i.Item.Id).ToArray());
            Assert.All(plan.Items, i => Assert.Equal("age", i.Reason));
            Assert.Contains(("fav", SkipReason.Favorite), plan.Skipped);
        }

        [Fact]
        public void By_space_the_oldest_go_until_the_recordings_fit() {
            var items = new List<MediaRecord> { Session("a", 40, 3 * Gb), Session("b", 30, 3 * Gb), Session("c", 20, 3 * Gb), Session("d", 10, 3 * Gb) };
            var plan = Plan(items, Policy(gb: 7)); // 12 GB, wants 7
            Assert.Equal(["a", "b"], plan.Items.Select(i => i.Item.Id).ToArray());
            Assert.All(plan.Items, i => Assert.Equal("space", i.Reason));
        }

        [Fact]
        public void The_space_of_what_the_age_already_took_counts_toward_the_limit() {
            var items = new List<MediaRecord> { Session("a", 100, 5 * Gb), Session("b", 20, 5 * Gb), Session("c", 10, 5 * Gb) };
            var policy = Policy(days: 50, gb: 11);
            var plan = Plan(items, policy);
            Assert.Equal(["a"], plan.Items.Select(i => i.Item.Id).ToArray()); // 15 - 5 = 10 <= 11
        }

        [Fact]
        public void The_trash_does_not_free_anything_when_it_is_where_the_sessions_go_and_deleting_does() {
            var items = new List<MediaRecord> { Session("a", 100, 4000) };
            var normal = Plan(items, Policy(days: 1));
            Assert.Equal(4000, normal.BytesToMove);
            Assert.Equal(0, normal.BytesFreedNow);
            Assert.Equal(PlannedAction.Trash, normal.Items.Single().Action);

            var noTrash = Policy(days: 1);
            noTrash.TrashEnabled = false;
            var permanent = Plan(items, noTrash);
            Assert.Equal(0, permanent.BytesToMove);
            Assert.Equal(4000, permanent.BytesFreedNow);
            Assert.Equal(PlannedAction.DeletePermanently, permanent.Items.Single().Action);
        }

        static TrashEntry InTrash(string id, int daysAgo, long size) => new() { TrashId = id, MediaId = "m" + id, State = TrashState.InTrash, TrashedUtc = Now.AddDays(-daysAgo), SizeBytes = size };

        [Fact]
        public void What_is_past_its_days_in_the_trash_is_purged_and_what_is_not_stays() {
            var trash = new List<TrashEntry> { InTrash("t_old", 20, 500), InTrash("t_new", 2, 700) };
            var plan = Plan([], new RetentionPolicy { TrashRetentionDays = 14 }, trash: trash);
            Assert.Equal(["t_old"], plan.TrashPurges);
            Assert.Equal(500, plan.BytesFreedNow);
        }

        [Fact]
        public void A_trash_over_its_size_loses_the_oldest_first() {
            var trash = new List<TrashEntry> { InTrash("t1", 5, 2 * Gb), InTrash("t2", 4, 2 * Gb), InTrash("t3", 3, 2 * Gb) };
            var plan = Plan([], new RetentionPolicy { TrashRetentionDays = 100, TrashMaxSizeGb = 3 }, trash: trash);
            Assert.Equal(["t1", "t2"], plan.TrashPurges);
        }

        // ---- the disk nearly full

        static VolumeInfo Volume(double usedPercent, long total = 100 * Gb) => new() { Known = true, TotalBytes = total, FreeBytes = (long)(total * (100 - usedPercent) / 100) };

        [Fact]
        public void Under_pressure_the_trash_goes_first_oldest_first_then_the_sessions_for_good() {
            var items = new List<MediaRecord> { Session("s1", 300, 4 * Gb), Session("s2", 200, 4 * Gb), Session("s3", 100, 4 * Gb) };
            var trash = new List<TrashEntry> { InTrash("t1", 3, 2 * Gb), InTrash("t2", 2, 2 * Gb) };
            // 95% used of 100 GB: 5 GB over the 90%
            var plan = Plan(items, new RetentionPolicy { TrashRetentionDays = 100 }, Volume(95), trash: trash);
            Assert.True(plan.Pressure);
            Assert.Equal(["t1", "t2"], plan.TrashPurges); // 4 GB freed
            var perm = plan.Items.Single(); // 1 GB more is needed: the oldest session, for good
            Assert.Equal("s1", perm.Item.Id);
            Assert.Equal(PlannedAction.DeletePermanently, perm.Action);
            Assert.Equal("pressure", perm.Reason);
            Assert.Equal(0, plan.ShortfallBytes);
        }

        [Fact]
        public void Under_pressure_the_trash_is_enough_when_it_is_enough() {
            var items = new List<MediaRecord> { Session("s1", 300, 4 * Gb) };
            var trash = new List<TrashEntry> { InTrash("t1", 3, 6 * Gb) };
            var plan = Plan(items, new RetentionPolicy { TrashRetentionDays = 100 }, Volume(95), trash: trash);
            Assert.Equal(["t1"], plan.TrashPurges);
            Assert.Empty(plan.Items);
        }

        [Fact]
        public void When_only_favorites_are_left_the_shortfall_is_told_and_nothing_else_is_touched() {
            var items = new List<MediaRecord> { Session("fav", 300, 20 * Gb, r => r.Favorite = true), Session("clip", 200, 5 * Gb, r => r.Kind = MediaKind.Clip) };
            var plan = Plan(items, new RetentionPolicy(), Volume(95));
            Assert.Empty(plan.Items);
            Assert.Empty(plan.TrashPurges);
            Assert.Equal(5 * Gb, plan.ShortfallBytes);
            Assert.Contains(("fav", SkipReason.Favorite), plan.Skipped);
        }

        [Fact]
        public void Pressure_does_nothing_when_auto_manage_is_off_or_the_disk_is_not_known_or_not_full() {
            var items = new List<MediaRecord> { Session("a", 300, 4 * Gb) };
            Assert.Empty(Plan(items, new RetentionPolicy { AutoManageSpace = false }, Volume(99)).Items);
            Assert.Empty(Plan(items, new RetentionPolicy(), VolumeInfo.Unknown).Items);
            Assert.Empty(Plan(items, new RetentionPolicy(), Volume(89)).Items);
            Assert.False(Plan(items, new RetentionPolicy(), Volume(90)).Pressure); // exactly at the line is not over it
        }

        [Fact]
        public void The_need_is_in_bytes_and_a_big_disk_does_not_overflow_an_int() {
            long total = 8L * 1024 * Gb; // 8 TB
            var items = new List<MediaRecord> { Session("a", 300, 1 * Gb) };
            var plan = Plan(items, new RetentionPolicy(), Volume(90.5, total));
            Assert.True(plan.Pressure);
            Assert.Equal("a", plan.Items.Single().Item.Id);
            // 0.5% of 8 TB is about 41 GB: a number that does not fit in an int, less the 1 GB that the session frees
            Assert.True(plan.ShortfallBytes > int.MaxValue && plan.ShortfallBytes < total);
        }

        [Fact]
        public void The_plan_is_the_same_every_time_whatever_the_order_the_records_come_in() {
            var items = Enumerable.Range(0, 20).Select(i => Session("s" + i.ToString("D2"), 50 + i % 3, 100)).ToList();
            var first = Plan(items, Policy(days: 10)).Items.Select(i => i.Item.Id).ToList();
            items.Reverse();
            Assert.Equal(first, Plan(items, Policy(days: 10)).Items.Select(i => i.Item.Id).ToList());
        }
    }

    public class RetentionExecutionTests {
        sealed class Env : IDisposable {
            public ListingHarness H = new();
            public LibraryService Service;
            public SpyFs Spy = new();
            public DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            public RetentionPolicy Policy = new() { ManageTimeLimitDays = 30 };
            public Env() {
                H.Populate();
                H.Indexed("All Games", "Latest");
                // the disk of the machine that runs the tests is not what is being tested
                Service = new LibraryService(H.Facade, H.Services, () => Now, Spy) { PolicyProvider = () => Policy, Volumes = new FixedVolume(VolumeInfo.Unknown) };
            }
            public JsonJournalStore Store => H.Facade.Store;
            public string Full(string rel) => Path.Combine(H.Root, rel.Replace('/', Path.DirectorySeparatorChar));
            public void Dispose() => H.Dispose();
        }

        [Fact]
        public void The_preview_is_the_plan_and_the_run_does_exactly_that() {
            using var e = new Env();
            var preview = e.Service.PreviewRetention();
            Assert.NotEmpty(preview.Items);
            Assert.All(preview.Items, i => Assert.Equal("Trash", i.Action));
            var expected = preview.Items.Select(i => i.Id).ToList();

            var result = e.Service.RunRetention();
            Assert.Equal(expected.Count, result.Trashed);
            Assert.Equal(expected.OrderBy(x => x), e.Store.Trash.Where(t => t.State == TrashState.InTrash).Select(t => t.MediaId).OrderBy(x => x));
            Assert.Equal(preview.BytesToMove, result.BytesMoved);
            // and nothing outside the plan was touched: clips, screenshots, the one that is being kept
            Assert.All(e.Store.Items.Where(i => i.Kind != MediaKind.Session), i => Assert.True(File.Exists(e.Full(i.Rel))));
        }

        [Fact]
        public void Running_it_again_finds_nothing_more_to_do() {
            using var e = new Env();
            e.Service.RunRetention();
            var again = e.Service.PreviewRetention();
            Assert.Empty(again.Items);
            Assert.Equal(0, again.BytesToMove);
        }

        [Fact]
        public void A_favorite_is_never_removed_and_is_counted_among_the_protected() {
            using var e = new Env();
            var item = e.Store.Items.First(i => i.Kind == MediaKind.Session && i.DurationSec > 0);
            e.Service.Mutate(new MutateRequest { Op = "favorite", Target = new MutateTarget { Ids = [item.Id] } });
            var preview = e.Service.PreviewRetention();
            Assert.DoesNotContain(preview.Items, i => i.Id == item.Id);
            Assert.True(preview.Protected["Favorite"] >= 1);
            e.Service.RunRetention();
            Assert.True(File.Exists(e.Full(item.Rel)));
            Assert.NotNull(e.Store.Find(item.Id));
        }

        [Fact]
        public void The_executor_looks_again_and_a_favorite_made_after_the_plan_is_left_alone() {
            using var e = new Env();
            var preview = e.Service.PreviewRetention();
            var item = e.Store.Find(preview.Items.First().Id);
            // the plan is made, then the user favorites it, then the plan is carried out
            var plan = RetentionPlanner.Plan(e.Store.Items, e.Store.Roots, e.Store.Trash, e.Policy, VolumeInfo.Unknown, 0, e.Now, new ProtectionContext());
            var favorite = item.Clone();
            favorite.Favorite = true;
            e.Store.Apply(JournalOp.Upsert(favorite));
            var trash = new TrashService(e.Store, new LibraryFileOps(DiskFileOps.Instance, () => e.Store.Roots), () => e.Now);
            var run = RetentionExecutor.Execute(plan, e.Store, trash, DiskFileOps.Instance, e.H.Root, e.Policy, new ProtectionContext(), e.Now, _ => { });
            Assert.True(File.Exists(e.Full(item.Rel)));
            Assert.NotNull(e.Store.Find(item.Id));
            Assert.Contains(run.Skipped, s => s.StartsWith(item.Id));
            Assert.Equal(plan.Items.Count - 1, run.Trashed);
        }


        [Fact]
        public void The_executor_looks_again_at_every_protection_after_the_plan_was_made() {
            using var e = new Env();
            var sessions = e.Store.Items.Where(i => i.Kind == MediaKind.Session && i.DurationSec > 0).OrderBy(i => i.CapturedAtUtc).Take(4).ToList();
            var policy = new RetentionPolicy { ManageTimeLimitDays = 1, WriteGuardMinutes = 0, ProtectAlbumItems = true };
            var plan = RetentionPlanner.Plan(e.Store.Items, e.Store.Roots, e.Store.Trash, policy, VolumeInfo.Unknown, 0, e.Now, new ProtectionContext());
            Assert.True(plan.Items.Count >= 4);
            var recording = sessions[0];
            var referenced = sessions[1];
            var inAlbum = sessions[2];
            var imported = e.Store.Find(sessions[3].Id).Clone();
            imported.Origin = MediaOrigin.Imported;
            e.Store.Apply(JournalOp.Upsert(imported));
            // after the plan: one starts to be recorded, one is used by a project, one goes into an album
            var protect = new ProtectionContext {
                IsInProgress = r => r.Id == recording.Id,
                References = new ReferencedIds(referenced.Id),
                InAlbums = new HashSet<string> { inAlbum.Id },
            };
            var trash = new TrashService(e.Store, new LibraryFileOps(DiskFileOps.Instance, () => e.Store.Roots), () => e.Now);
            var run = RetentionExecutor.Execute(plan, e.Store, trash, DiskFileOps.Instance, e.H.Root, policy, protect, e.Now, _ => { });
            foreach (var kept in new[] { recording, referenced, inAlbum, imported }) {
                Assert.True(File.Exists(e.Full(kept.Rel)), kept.Rel);
                Assert.NotNull(e.Store.Find(kept.Id));
                Assert.Contains(run.Skipped, s => s.StartsWith(kept.Id));
            }
            Assert.Equal(plan.Items.Count - 4, run.Trashed);
            // what went to the trash went from the recordings folder only
            Assert.All(e.Store.Trash, t => Assert.Equal("main", t.RootId));
        }

        sealed class ReferencedIds : IMediaReferenceProvider {
            readonly string id;
            public ReferencedIds(string id) {
                this.id = id;
            }
            public bool IsReferenced(string mediaId) => mediaId == id;
        }
        [Fact]
        public void The_executor_will_not_act_on_an_item_that_is_in_an_external_root_even_if_a_plan_says_so() {
            using var e = new Env();
            string external = Path.Combine(e.H.Base, "External");
            Directory.CreateDirectory(external);
            string file = Path.Combine(external, "outside-ses.mp4");
            File.WriteAllText(file, "outside");
            LibraryIndexer.Reconcile(e.Store, "ext", RootKind.External, external, e.Now, TimeZoneInfo.Local);
            var outside = e.Store.Items.Single(i => i.RootId == "ext").Clone();
            // a plan that was made by hand (or by a bug) naming it, as a session, with every protection off
            outside.Kind = MediaKind.Session;
            outside.Origin = MediaOrigin.Recorded;
            outside.DurationSec = 100;
            outside.MtimeUtc = e.Now.AddYears(-1);
            e.Store.Apply(JournalOp.Upsert(outside));
            var handMade = new RetentionPlan { Items = [new PlannedItem { Item = outside, Action = PlannedAction.DeletePermanently, Reason = "pressure" }] };
            e.Spy.Changes.Clear();

            var run = RetentionExecutor.Execute(handMade, e.Store, new TrashService(e.Store, new LibraryFileOps(e.Spy, () => e.Store.Roots), () => e.Now), new LibraryFileOps(e.Spy, () => e.Store.Roots),
                e.H.Root, new RetentionPolicy { WriteGuardMinutes = 0 }, new ProtectionContext(), e.Now, _ => { });
            Assert.Equal(0, run.Deleted + run.Trashed);
            Assert.Equal("outside", File.ReadAllText(file));
            Assert.Empty(e.Spy.Changes);
        }

        [Fact]
        public void Even_asked_directly_to_delete_a_file_of_an_external_root_the_file_layer_refuses() {
            using var e = new Env();
            string external = Path.Combine(e.H.Base, "External");
            Directory.CreateDirectory(external);
            string file = Path.Combine(external, "outside-ses.mp4");
            File.WriteAllText(file, "outside");
            LibraryIndexer.Reconcile(e.Store, "ext", RootKind.External, external, e.Now, TimeZoneInfo.Local);
            var ops = new LibraryFileOps(DiskFileOps.Instance, () => e.Store.Roots);
            Assert.Throws<ExternalRootReadOnlyException>(() => ops.Delete(file));
            Assert.Throws<ExternalRootReadOnlyException>(() => ops.Move(file, file + ".x", false));
            Assert.Throws<ExternalRootReadOnlyException>(() => ops.Move(Path.Combine(e.H.Root, "root-ses.mp4"), Path.Combine(external, "in.mp4"), false));
            Assert.Throws<ExternalRootReadOnlyException>(() => ops.WriteAllText(Path.Combine(external, "x.txt"), "x"));
            Assert.Throws<ExternalRootReadOnlyException>(() => ops.Copy(Path.Combine(e.H.Root, "root-ses.mp4"), Path.Combine(external, "c.mp4"), true));
            Assert.Throws<ExternalRootReadOnlyException>(() => ops.Replace(Path.Combine(e.H.Root, "root-ses.mp4"), file));
            Assert.Throws<ExternalRootReadOnlyException>(() => ops.Delete(Path.Combine(external, "sub", "..", "outside-ses.mp4")));
            Assert.Equal("outside", File.ReadAllText(file));
            // reading is allowed, and so is everything inside the library
            Assert.True(ops.Exists(file));
            Assert.Equal("outside", ops.ReadAllText(file));
            ops.WriteAllText(Path.Combine(e.H.Root, "fine.txt"), "x");
        }

        [Fact]
        public void An_external_root_with_a_name_that_starts_like_the_library_is_not_confused_with_it() {
            using var e = new Env();
            string sibling = e.H.Root + "-copy";
            Directory.CreateDirectory(sibling);
            LibraryIndexer.Reconcile(e.Store, "sib", RootKind.External, sibling, e.Now, TimeZoneInfo.Local);
            var ops = new LibraryFileOps(DiskFileOps.Instance, () => e.Store.Roots);
            ops.WriteAllText(Path.Combine(e.H.Root, "ok.txt"), "x"); // the library is not the sibling
            Assert.Throws<ExternalRootReadOnlyException>(() => ops.WriteAllText(Path.Combine(sibling, "no.txt"), "x"));
        }

        [Fact]
        public void With_externals_around_nothing_is_changed_under_them_by_the_cleanup_the_trash_or_the_mutations() {
            using var e = new Env();
            string external = Path.Combine(e.H.Base, "External");
            Directory.CreateDirectory(Path.Combine(external, "G"));
            File.WriteAllText(Path.Combine(external, "G", "2020_01_01_10_00_00-ses.mp4"), "outside 1");
            File.WriteAllText(Path.Combine(external, "G", "2020_01_02_10_00_00-ses.mp4"), "outside 2");
            LibraryIndexer.Reconcile(e.Store, "ext", RootKind.External, external, e.Now, TimeZoneInfo.Local);
            var outsideIds = e.Store.Items.Where(i => i.RootId == "ext").Select(i => i.Id).ToList();
            var before = Directory.GetFileSystemEntries(external, "*", SearchOption.AllDirectories).Select(f => f + File.GetLastWriteTimeUtc(f).Ticks).OrderBy(x => x).ToList();
            e.Spy.Changes.Clear();

            e.Service.RunRetention();
            e.Service.Mutate(new MutateRequest { Op = "trash", Target = new MutateTarget { Ids = outsideIds } });
            e.Service.Mutate(new MutateRequest { Op = "setGame", Target = new MutateTarget { Ids = outsideIds }, Args = new MutateArgs { Game = "Moved" } });
            e.Service.Mutate(new MutateRequest { Op = "favorite", Target = new MutateTarget { Ids = outsideIds } });
            e.Service.Mutate(new MutateRequest { Op = "setTitle", Target = new MutateTarget { Ids = outsideIds }, Args = new MutateArgs { Title = "t" } });
            e.Service.Mutate(new MutateRequest { Op = "emptyTrash" });

            var after = Directory.GetFileSystemEntries(external, "*", SearchOption.AllDirectories).Select(f => f + File.GetLastWriteTimeUtc(f).Ticks).OrderBy(x => x).ToList();
            Assert.Equal(before, after);
            string externalFull = Path.GetFullPath(external);
            Assert.DoesNotContain(e.Spy.Changes, c => c.Contains(externalFull, StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Under_pressure_the_run_deletes_for_good_and_the_albums_forget_what_was_deleted() {
            using var e = new Env();
            var victim = e.Store.Items.Where(i => i.Kind == MediaKind.Session && i.DurationSec > 0).OrderBy(i => i.CapturedAtUtc).First();
            string album = e.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = "A" }, Target = new MutateTarget { Ids = [victim.Id] } }).AlbumId;
            // a volume that is full by exactly the size of the oldest session
            e.Service.Volumes = new FixedVolume(new VolumeInfo { Known = true, TotalBytes = 1000, FreeBytes = 100 - victim.SizeBytes / 10 + 1 });
            e.Policy = new RetentionPolicy { WriteGuardMinutes = 0 };
            e.Service.PolicyProvider = () => e.Policy;

            var preview = e.Service.PreviewRetention();
            Assert.True(preview.Pressure);
            var run = e.Service.RunRetention();
            Assert.True(run.Deleted >= 1);
            Assert.False(File.Exists(e.Full(victim.Rel)));
            Assert.Null(e.Store.Find(victim.Id));
            Assert.Empty(e.Store.Trash); // for good: nothing in the trash
            Assert.DoesNotContain(victim.Id, e.Store.Albums.Single(a => a.Id == album).MediaIds);
        }

    }

    sealed class FixedVolume : IVolumeProbe {
        readonly VolumeInfo info;
        public FixedVolume(VolumeInfo info) {
            this.info = info;
        }
        public VolumeInfo Of(string path) => info;
    }

    public class StorageOverviewTests {
        sealed class Volumes : IVolumeProbe {
            public Dictionary<string, VolumeInfo> ByPath = new();
            public VolumeInfo Of(string path) => ByPath.TryGetValue(path, out var v) ? v : VolumeInfo.Unknown;
        }

        const long Gb = 1024L * 1024 * 1024;

        static MediaRecord Item(string id, string root, long size, MediaKind kind = MediaKind.Session, bool fav = false, ItemState state = ItemState.Ok) =>
            new() { Id = id, RootId = root, Rel = "G/" + id + "-ses.mp4", Kind = kind, SizeBytes = size, Favorite = fav, State = state };

        [Fact]
        public void The_trash_the_protected_the_offline_and_the_missing_are_counted_apart_from_the_roots() {
            var roots = new List<LibraryRoot> {
                new() { Id = "main", Kind = RootKind.Library, Path = "/main" },
                new() { Id = "ext", Kind = RootKind.External, Path = "/ext", State = RootState.Offline },
            };
            var items = new List<MediaRecord> {
                Item("a", "main", 100), Item("b", "main", 200, fav: true), Item("c", "main", 50, MediaKind.Clip), Item("gone", "main", 999, state: ItemState.Missing),
                Item("x", "ext", 400), Item("y", "ext", 600),
            };
            var trash = new List<TrashEntry> { new() { TrashId = "t1", State = TrashState.InTrash, SizeBytes = 70 }, new() { TrashId = "t2", State = TrashState.Purged, SizeBytes = 5000 } };
            var overview = StorageOverview.Build(items, roots, trash, new Volumes(), "/main");

            var main = overview.Roots.Single(r => r.Id == "main");
            Assert.Equal(3, main.Items);
            Assert.Equal(350, main.Bytes); // the trash and the missing are not in it
            Assert.Equal(300, main.BytesByKind["Session"]);
            Assert.Equal(50, main.BytesByKind["Clip"]);
            Assert.Equal((1, 70L), (overview.Trash.Items, overview.Trash.Bytes));
            Assert.Equal((1, 200L), (overview.Protected.Items, overview.Protected.Bytes));
            Assert.Equal((2, 1000L), (overview.Offline.Items, overview.Offline.Bytes));
            Assert.Equal((1, 999L), (overview.Missing.Items, overview.Missing.Bytes));
        }

        [Fact]
        public void An_item_marked_missing_under_an_offline_root_is_offline_and_counted_once() {
            var roots = new List<LibraryRoot> {
                new() { Id = "main", Kind = RootKind.Library, Path = "/main" },
                new() { Id = "ext", Kind = RootKind.External, Path = "/ext", State = RootState.Offline },
                new() { Id = "ref", Kind = RootKind.External, Path = "/ref" },
            };
            var items = new List<MediaRecord> {
                Item("a", "main", 100), Item("gone", "main", 10, state: ItemState.Missing),
                Item("x", "ext", 400), Item("xm", "ext", 30, state: ItemState.Missing), Item("xf", "ext", 5, fav: true),
                Item("r", "ref", 7), Item("rm", "ref", 3, state: ItemState.Missing), Item("rb", "ref", 2, state: ItemState.Unreadable),
                Item("lost", "nowhere", 9),
            };
            var overview = StorageOverview.Build(items, roots, [], new Volumes(), "/main");

            var ext = overview.Roots.Single(r => r.Id == "ext");
            Assert.Equal((0, 0L), (ext.Items, ext.Bytes)); // nothing of an offline root is local space
            Assert.Empty(ext.BytesByKind);
            Assert.Equal((3, 435L), (ext.Offline.Items, ext.Offline.Bytes));
            Assert.Equal((0, 0L), (ext.Missing.Items, ext.Missing.Bytes)); // not told twice
            Assert.Equal("Offline", ext.State);

            var refRoot = overview.Roots.Single(r => r.Id == "ref");
            Assert.Equal((2, 9L), (refRoot.Items, refRoot.Bytes)); // the unreadable one is on the disk
            Assert.Equal((0, 0L), (refRoot.Offline.Items, refRoot.Offline.Bytes));
            Assert.Equal((1, 3L), (refRoot.Missing.Items, refRoot.Missing.Bytes));

            var main = overview.Roots.Single(r => r.Id == "main");
            Assert.Equal((1, 100L), (main.Items, main.Bytes));
            Assert.Equal((1, 10L), (main.Missing.Items, main.Missing.Bytes));

            // the totals are the same items seen the same way: the offline root's items and the one with no root are offline
            Assert.Equal((4, 444L), (overview.Offline.Items, overview.Offline.Bytes));
            Assert.Equal((2, 13L), (overview.Missing.Items, overview.Missing.Bytes));
            Assert.Equal(overview.Roots.Sum(r => r.Offline.Items) + 1, overview.Offline.Items); // +1: the item of a root that is not known
            Assert.Equal(overview.Roots.Sum(r => r.Missing.Items), overview.Missing.Items);
            // a favorite that cannot be reached is not local space
            Assert.Equal((0, 0L), (overview.Protected.Items, overview.Protected.Bytes));
        }

        [Fact]
        public void The_totals_and_the_rows_agree_for_every_state_and_the_effective_state_is_not_searched_per_root() {
            var roots = new List<LibraryRoot> {
                new() { Id = "main", Kind = RootKind.Library, Path = "/main" },
                new() { Id = "ext", Kind = RootKind.External, Path = "/ext", State = RootState.Offline },
            };
            for (int r = 0; r < 200; r++) roots.Add(new LibraryRoot { Id = "r" + r, Kind = RootKind.External, Path = "/r" + r });
            var items = new List<MediaRecord> {
                Item("a", "main", 1), Item("fav", "main", 2, fav: true), Item("inc", "main", 4, state: ItemState.Incoming), Item("unr", "main", 8, state: ItemState.Unreadable, fav: true),
                Item("mis", "main", 16, state: ItemState.Missing, fav: true),
                Item("off", "ext", 32, fav: true), Item("offm", "ext", 64, state: ItemState.Missing),
                Item("orphan", null, 128), Item("ghost", "nowhere", 256, fav: true),
                Item("k", "r7", 512, MediaKind.Clip),
            };
            items[^1].KindOverride = MediaKind.Session;
            var overview = StorageOverview.Build(items, roots, [], new Volumes(), "/main");

            var main = overview.Roots.Single(r => r.Id == "main");
            Assert.Equal((4, 15L), (main.Items, main.Bytes)); // ok, favorite, incoming and unreadable are on the disk
            Assert.Equal((1, 16L), (main.Missing.Items, main.Missing.Bytes));
            Assert.Equal(15, main.BytesByKind["Session"]);
            Assert.Equal((1, 512L), (overview.Roots.Single(r => r.Id == "r7").Items, overview.Roots.Single(r => r.Id == "r7").Bytes));
            Assert.Equal(512, overview.Roots.Single(r => r.Id == "r7").BytesByKind["Session"]); // the kind the user chose
            // no root, or an unknown one: offline, in no row; the favorites that cannot be reached are not protected space
            Assert.Equal((4, 32L + 64 + 128 + 256), (overview.Offline.Items, overview.Offline.Bytes));
            Assert.Equal((1, 16L), (overview.Missing.Items, overview.Missing.Bytes));
            Assert.Equal((2, 2L + 8), (overview.Protected.Items, overview.Protected.Bytes));
            // every item is in one place: a row's local space, a row's offline or missing, or an offline total with no row
            Assert.Equal(items.Count, overview.Roots.Sum(r => r.Items + r.Offline.Items + r.Missing.Items) + 2);
            Assert.Equal(202, overview.Roots.Count);
        }

        [Fact]
        public void A_root_that_comes_back_online_counts_its_items_as_local_again() {
            var root = new LibraryRoot { Id = "ext", Kind = RootKind.External, Path = "/ext", State = RootState.Offline };
            var items = new List<MediaRecord> { Item("x", "ext", 400), Item("xm", "ext", 30, state: ItemState.Missing) };
            var before = StorageOverview.Build(items, [root], [], new Volumes(), null);
            Assert.Equal((2, 430L), (before.Offline.Items, before.Offline.Bytes));
            Assert.Equal(0, before.Missing.Items);
            root.State = RootState.Online;
            var after = StorageOverview.Build(items, [root], [], new Volumes(), null);
            Assert.Equal((1, 400L), (after.Roots[0].Items, after.Roots[0].Bytes));
            Assert.Equal(0, after.Offline.Items);
            Assert.Equal((1, 30L), (after.Missing.Items, after.Missing.Bytes));
        }

        [Theory]
        [InlineData(4 * Gb, 100 * Gb, true)] // less than 5 GB
        [InlineData(6 * Gb, 100 * Gb, false)]
        [InlineData(6 * Gb, 1000 * Gb, true)] // less than 5% of a big volume (50 GB)
        [InlineData(60 * Gb, 1000 * Gb, false)]
        public void A_disk_is_low_under_the_larger_of_5_gb_and_5_percent(long free, long total, bool low) {
            Assert.Equal(low, StorageOverview.IsLow(new VolumeInfo { Known = true, FreeBytes = free, TotalBytes = total }));
        }

        [Fact]
        public void A_volume_that_cannot_be_read_is_not_low_and_is_not_an_error() {
            Assert.False(StorageOverview.IsLow(VolumeInfo.Unknown));
            var overview = StorageOverview.Build([], [new LibraryRoot { Id = "main", Path = "//server/share" }], [], new Volumes(), "//server/share");
            Assert.False(overview.LowDisk);
            Assert.False(overview.Roots.Single().Known);
            Assert.Equal(0, overview.FreeAfterEmptyingTrash);
        }

        [Fact]
        public void The_free_space_is_told_with_what_emptying_the_trash_would_add() {
            var volumes = new Volumes();
            volumes.ByPath["/main"] = new VolumeInfo { Known = true, TotalBytes = 100 * Gb, FreeBytes = 10 * Gb };
            var overview = StorageOverview.Build([], [new LibraryRoot { Id = "main", Kind = RootKind.Library, Path = "/main" }],
                [new TrashEntry { TrashId = "t", State = TrashState.InTrash, SizeBytes = 3 * Gb }], volumes, "/main");
            Assert.Equal(13 * Gb, overview.FreeAfterEmptyingTrash);
        }

        [Fact]
        public void The_real_probe_answers_for_a_folder_and_says_unknown_for_nonsense() {
            var real = new DiskVolumeProbe();
            var here = real.Of(Path.GetTempPath());
            Assert.True(here.Known);
            Assert.True(here.TotalBytes > 0);
            Assert.False(real.Of("\0not a path").Known);
        }
    }
}
