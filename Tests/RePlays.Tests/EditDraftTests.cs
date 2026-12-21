using RePlays.Editing;
using RePlays.Library;
using RePlays.Services;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // the draft of the cuts in the .metadata, found by media id: what an old sidecar does, what is kept around the draft, who
    // wins when two write, what a reference to a file elsewhere gets, and what the messages answer
    public class EditDraftTests : IDisposable {
        static readonly DateTime Now = new(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);

        readonly ListingHarness h = new();
        readonly FakeMediaResolver resolver = new();
        readonly EditDraftService service;
        readonly string media;
        readonly string sidecar;

        public EditDraftTests() {
            media = h.Add("Game/a-ses.mp4", 10, new DateTime(2026, 12, 1, 10, 0, 0), duration: 120);
            sidecar = MediaMetadataService.SidecarPath(media);
            resolver.Items["m1"] = new ExportMedia("m1", media, "a-ses.mp4", "Game", false);
            service = new EditDraftService(resolver, h.Services.Metadata, () => Now, h.AddLog);
        }

        public void Dispose() => h.Dispose();

        static List<EditDraftSegment> Segs(params (double s, double e)[] cuts) => cuts.Select(c => new EditDraftSegment { start = c.s, end = c.e }).ToList();

        string Json() => File.ReadAllText(sidecar);

        void WriteSidecar(string text) {
            Directory.CreateDirectory(Path.GetDirectoryName(sidecar));
            File.WriteAllText(sidecar, text);
        }

        // a refused write may still leave the sidecar a video gets on its first read (duration, fps), but never a draft
        bool HasDraft() => File.Exists(sidecar) && h.Services.Metadata.Get(media)?.editDraft != null;

        // ---- bookmarks ----

        [Fact]
        public void A_bookmark_without_a_label_is_written_without_the_field_and_an_old_file_reads_with_none() {
            string text = JsonSerializer.Serialize(new Bookmark { type = Bookmark.BookmarkType.Kill, time = 3 });
            Assert.DoesNotContain("label", text);
            Assert.DoesNotContain("source", text);
            Assert.DoesNotContain("eventId", text);
            var old = JsonSerializer.Deserialize<VideoMetadata>("{\"duration\":10,\"fps\":30,\"bookmarks\":[{\"type\":1,\"time\":2.5,\"source\":\"auto\",\"eventId\":\"e1\"}]}");
            Assert.Null(old.bookmarks[0].label);
            Assert.Equal("auto", old.bookmarks[0].source);
            Assert.Null(old.editDraft);
            Assert.DoesNotContain("editDraft", JsonSerializer.Serialize(old));
            Assert.DoesNotContain("label", JsonSerializer.Serialize(old));
        }

        [Fact]
        public void A_label_null_from_the_interface_is_not_written() {
            var list = JsonSerializer.Deserialize<List<Bookmark>>("[{\"type\":0,\"time\":1,\"label\":null,\"source\":null,\"eventId\":null}]");
            Assert.DoesNotContain("label", JsonSerializer.Serialize(list));
        }

        [Fact]
        public void The_replace_and_the_merge_of_UpdateBookmarks_keep_source_eventId_and_label() {
            // what the host does with an UpdateBookmarks message (Messages.cs): replace, or append when merge is set
            h.Services.Metadata.Update(media, m => m.bookmarks.Add(new Bookmark { type = Bookmark.BookmarkType.Kill, time = 5, source = "auto", eventId = "k1", label = "first blood" }));
            var read = h.Services.Metadata.Get(media);
            Assert.Equal(("auto", "k1", "first blood"), (read.bookmarks[0].source, read.bookmarks[0].eventId, read.bookmarks[0].label));

            var sent = JsonSerializer.Deserialize<List<Bookmark>>("[{\"type\":0,\"time\":9,\"source\":\"manual\",\"label\":\"ace\"},{\"type\":3,\"time\":11,\"eventId\":\"a1\"}]");
            h.Services.Metadata.Update(media, m => m.bookmarks.AddRange(sent));
            read = h.Services.Metadata.Get(media);
            Assert.Equal(["first blood", "ace", null], read.bookmarks.Select(b => b.label).ToArray());
            Assert.Equal(["k1", null, "a1"], read.bookmarks.Select(b => b.eventId).ToArray());

            h.Services.Metadata.Update(media, m => m.bookmarks = sent);
            read = h.Services.Metadata.Get(media);
            Assert.Equal(2, read.bookmarks.Count);
            Assert.Equal("manual", read.bookmarks[0].source);
            Assert.Equal("ace", read.bookmarks[0].label);
        }

        // ---- the draft ----

        [Fact]
        public void An_old_sidecar_opens_with_no_draft_and_reading_does_not_write_it() {
            WriteSidecar("{\"duration\":120,\"fps\":60,\"kills\":2,\"bookmarks\":[{\"type\":1,\"time\":2.5}]}");
            var before = File.ReadAllBytes(sidecar);
            var got = service.Get("m1");
            Assert.True(got.Ok);
            Assert.Null(got.Draft);
            Assert.Equal(before, File.ReadAllBytes(sidecar));
        }

        [Fact]
        public void Reading_a_video_with_no_sidecar_makes_none() {
            Assert.True(service.Get("m1").Ok);
            Assert.False(File.Exists(sidecar));
        }

        [Fact]
        public void A_draft_is_written_read_back_and_replaced_with_a_new_revision() {
            var first = service.Save("m1", Segs((1.5, 10), (20, 30.25)), null);
            Assert.True(first.Ok);
            Assert.True(first.Applied);
            Assert.Equal(1, first.Draft.revision);
            Assert.Equal(Now, first.Draft.updatedAt);

            var got = service.Get("m1");
            Assert.Equal(1, got.Draft.version);
            Assert.Equal([(1.5, 10.0), (20.0, 30.25)], got.Draft.segments.Select(s => (s.start, s.end)).ToArray());
            Assert.Contains("\"editDraft\"", Json());

            var second = service.Save("m1", Segs((5, 6)), 1);
            Assert.True(second.Ok);
            Assert.Equal(2, second.Draft.revision);
            Assert.Single(service.Get("m1").Draft.segments);
        }

        [Fact]
        public void What_leaves_the_service_is_a_copy() {
            service.Save("m1", Segs((1, 2)), null);
            var got = service.Get("m1");
            got.Draft.segments.Clear();
            got.Draft.revision = 99;
            Assert.Single(service.Get("m1").Draft.segments);
            Assert.Equal(1, service.Get("m1").Draft.revision);
        }

        [Fact]
        public void A_saved_draft_keeps_everything_else_of_the_sidecar() {
            h.Services.Metadata.Update(media, m => {
                m.title = "my title";
                m.favorite = true;
                m.tags = ["a", "b"];
                m.mediaId = "m1";
                m.kills = 7;
                m.parentFile = "p.mp4";
                m.bookmarks.Add(new Bookmark { type = Bookmark.BookmarkType.Kill, time = 4, source = "auto", eventId = "e", label = "L" });
            });
            service.Save("m1", Segs((1, 2)), null);
            var read = h.Services.Metadata.Get(media);
            Assert.Equal(("my title", true, 7, "m1", "p.mp4"), (read.title, read.favorite, read.kills, read.mediaId, read.parentFile));
            Assert.Equal(["a", "b"], read.tags);
            Assert.Equal(("auto", "e", "L"), (read.bookmarks[0].source, read.bookmarks[0].eventId, read.bookmarks[0].label));
            Assert.Equal(120, read.duration);
            Assert.NotNull(read.editDraft);
        }

        [Fact]
        public void The_bookmarks_saved_after_a_draft_do_not_take_the_draft_away() {
            service.Save("m1", Segs((1, 2)), null);
            h.Services.Metadata.Update(media, m => m.bookmarks = [new Bookmark { type = Bookmark.BookmarkType.Manual, time = 1, label = "x" }]);
            Assert.Single(service.Get("m1").Draft.segments);
            Assert.Equal("x", h.Services.Metadata.Get(media).bookmarks[0].label);
        }

        [Fact]
        public void An_empty_list_is_a_draft_the_user_cleared_and_it_is_kept_as_one() {
            service.Save("m1", Segs((1, 2)), null);
            var cleared = service.Save("m1", Segs(), 1);
            Assert.True(cleared.Ok);
            Assert.Equal(2, cleared.Draft.revision);
            Assert.Empty(cleared.Draft.segments);
        }

        // ---- who wins ----

        [Fact]
        public void A_writer_that_read_an_older_revision_is_told_and_given_the_current_draft() {
            service.Save("m1", Segs((1, 2)), null);
            service.Save("m1", Segs((3, 4)), 1);
            var stale = service.Save("m1", Segs((9, 10)), 1);
            Assert.False(stale.Ok);
            Assert.Equal(EditDraftCodes.RevisionConflict, stale.Code);
            Assert.Equal(2, stale.Draft.revision);
            Assert.Equal(3, stale.Draft.segments[0].start);
            Assert.Equal(3, service.Get("m1").Draft.segments[0].start);
        }

        [Fact]
        public void A_first_write_that_claims_to_have_read_a_draft_is_a_conflict() {
            var r = service.Save("m1", Segs((1, 2)), 5);
            Assert.Equal(EditDraftCodes.RevisionConflict, r.Code);
            Assert.Null(r.Draft);
            Assert.False(HasDraft());
        }

        [Fact]
        public void A_replace_with_no_revision_over_an_existing_draft_does_not_overwrite_it() {
            service.Save("m1", Segs((1, 2)), null);
            Assert.Equal(EditDraftCodes.RevisionConflict, service.Save("m1", Segs((7, 8)), null).Code);
            Assert.Equal(1, service.Get("m1").Draft.segments[0].start);
        }

        [Fact]
        public void The_migration_is_idempotent_and_never_overwrites_a_newer_host_draft() {
            var migrated = service.Save("m1", Segs((1, 2), (5, 6)), null, ifAbsent: true);
            Assert.True(migrated.Applied);
            Assert.Equal(1, migrated.Draft.revision);

            // sent again (a second window, a reload): nothing changes, not even the revision
            var again = service.Save("m1", Segs((1, 2), (5, 6)), null, ifAbsent: true);
            Assert.True(again.Ok);
            Assert.False(again.Applied);
            Assert.Equal(1, again.Draft.revision);

            // the user edits on the host; the old browser storage is sent once more
            service.Save("m1", Segs((40, 50)), 1);
            var late = service.Save("m1", Segs((1, 2), (5, 6)), null, ifAbsent: true);
            Assert.False(late.Applied);
            Assert.Equal(2, late.Draft.revision);
            Assert.Equal(40, service.Get("m1").Draft.segments[0].start);

            // and a draft the user cleared is still a draft: the old storage does not come back
            service.Save("m1", Segs(), 2);
            Assert.False(service.Save("m1", Segs((1, 2)), null, ifAbsent: true).Applied);
            Assert.Empty(service.Get("m1").Draft.segments);
        }

        [Fact]
        public void Migrating_nothing_writes_nothing() {
            var r = service.Save("m1", Segs(), null, ifAbsent: true);
            Assert.True(r.Ok);
            Assert.False(r.Applied);
            Assert.Null(r.Draft);
            Assert.False(File.Exists(sidecar));
        }

        [Fact]
        public async Task Concurrent_first_writes_have_one_winner_and_the_others_see_it() {
            using var start = new System.Threading.Barrier(16);
            var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() => {
                start.SignalAndWait();
                return service.Save("m1", Segs((i, i + 1)), null);
            })));
            Assert.Single(results, r => r.Ok);
            Assert.Equal(15, results.Count(r => r.Code == EditDraftCodes.RevisionConflict));
            Assert.Equal(1, service.Get("m1").Draft.revision);
            Assert.Equal(results.Single(r => r.Ok).Draft.segments[0].start, service.Get("m1").Draft.segments[0].start);
        }

        [Fact]
        public async Task Writers_that_retry_after_a_conflict_all_land_and_the_revision_counts_them() {
            const int writers = 12;
            using var start = new System.Threading.Barrier(writers);
            await Task.WhenAll(Enumerable.Range(0, writers).Select(i => Task.Run(() => {
                start.SignalAndWait();
                for (int tries = 0; tries < 200; tries++) {
                    var have = service.Get("m1").Draft;
                    var r = service.Save("m1", Segs((i, i + 1)), have?.revision);
                    if (r.Ok) return;
                }
                throw new Exception("never landed");
            })));
            Assert.Equal(writers, service.Get("m1").Draft.revision);
        }

        [Fact]
        public async Task A_draft_and_the_bookmarks_written_at_the_same_time_both_survive() {
            using var start = new System.Threading.Barrier(2);
            var drafts = Task.Run(() => {
                start.SignalAndWait();
                for (int i = 0; i < 30; i++) service.Save("m1", Segs((i, i + 1)), service.Get("m1").Draft?.revision);
            });
            var marks = Task.Run(() => {
                start.SignalAndWait();
                for (int i = 0; i < 30; i++) h.Services.Metadata.Update(media, m => m.bookmarks.Add(new Bookmark { type = Bookmark.BookmarkType.Manual, time = i, label = "b" + i }));
            });
            await Task.WhenAll(drafts, marks);
            var read = h.Services.Metadata.Get(media);
            Assert.Equal(30, read.bookmarks.Count);
            Assert.Equal(30, read.editDraft.revision);
            Assert.Equal(29, read.editDraft.segments[0].start);
        }

        // ---- what is refused ----

        public static IEnumerable<object[]> BadSegments() {
            yield return [new List<EditDraftSegment> { new() { start = double.NaN, end = 2 } }];
            yield return [new List<EditDraftSegment> { new() { start = 1, end = double.PositiveInfinity } }];
            yield return [new List<EditDraftSegment> { new() { start = -1, end = 2 } }];
            yield return [new List<EditDraftSegment> { new() { start = 5, end = 5 } }];
            yield return [new List<EditDraftSegment> { new() { start = 6, end = 5 } }];
            yield return [new List<EditDraftSegment> { new() { start = 0, end = 7 * 3600 } }];
            yield return [new List<EditDraftSegment> { new() { start = 1, end = 2 }, null }];
            // past the 120 s of the video
            yield return [new List<EditDraftSegment> { new() { start = 100, end = 125 } }];
        }

        [Theory]
        [MemberData(nameof(BadSegments))]
        public void Segments_that_are_not_cuts_of_the_video_are_refused_and_nothing_is_written(List<EditDraftSegment> segments) {
            var r = service.Save("m1", segments, null);
            Assert.False(r.Ok);
            Assert.Equal(EditDraftCodes.InvalidSegments, r.Code);
            Assert.False(HasDraft());
        }

        [Fact]
        public void More_segments_than_an_export_takes_are_refused() {
            var many = Enumerable.Range(0, ExportCoordinator.MaxSegments + 1).Select(i => new EditDraftSegment { start = i * 0.5, end = i * 0.5 + 0.25 }).ToList();
            Assert.Equal(EditDraftCodes.TooManySegments, service.Save("m1", many, null).Code);
            Assert.True(service.Save("m1", many.Take(ExportCoordinator.MaxSegments).ToList(), null).Ok);
        }

        [Fact]
        public void A_missing_list_and_a_negative_revision_are_invalid_requests() {
            Assert.Equal(EditDraftCodes.InvalidRequest, service.Save("m1", null, null).Code);
            Assert.Equal(EditDraftCodes.InvalidRequest, service.Save("m1", Segs((1, 2)), -1).Code);
        }

        [Fact]
        public void A_refused_write_leaves_the_draft_as_it_was() {
            service.Save("m1", Segs((1, 2)), null);
            var bytes = File.ReadAllBytes(sidecar);
            Assert.Equal(EditDraftCodes.InvalidSegments, service.Save("m1", Segs((3, 4), (9, 8)), 1).Code);
            Assert.Equal(bytes, File.ReadAllBytes(sidecar));
        }

        [Fact]
        public void The_times_are_rounded_to_what_an_export_would_keep() {
            service.Save("m1", Segs((1.00000049, 2.12345678)), null);
            var s = service.Get("m1").Draft.segments[0];
            Assert.Equal(1.0, s.start);
            Assert.Equal(2.123457, s.end);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("nope")]
        [InlineData("../a-ses.mp4")]
        [InlineData("..\\..\\Windows\\win.ini")]
        [InlineData("C:\\Users\\x\\a-ses.mp4")]
        [InlineData("/etc/passwd")]
        public void An_id_the_host_does_not_know_is_unknown_media_and_nothing_is_written(string id) {
            Assert.Equal(EditDraftCodes.UnknownMedia, service.Get(id).Code);
            Assert.Equal(EditDraftCodes.UnknownMedia, service.Save(id, Segs((1, 2)), null).Code);
            Assert.False(Directory.Exists(Path.Combine(h.Root, "Game", ".thumbs")));
        }

        [Fact]
        public void With_the_real_resolver_an_id_cannot_name_a_path_or_a_file_outside_the_library() {
            string cfg = Path.Combine(h.Base, "cfg-real");
            var store = new JsonJournalStore(cfg);
            store.Load();
            store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = LibraryIndexer.MainRootId, Kind = RootKind.Library, Path = h.Root, State = RootState.Online }));
            store.Apply(JournalOp.Upsert(new MediaRecord { Id = "ok1", RootId = LibraryIndexer.MainRootId, Rel = "Game/a-ses.mp4", Kind = MediaKind.Clip, State = ItemState.Ok }));
            store.Apply(JournalOp.Upsert(new MediaRecord { Id = "esc", RootId = LibraryIndexer.MainRootId, Rel = "../outside.mp4", Kind = MediaKind.Clip, State = ItemState.Ok }));
            File.WriteAllText(Path.Combine(h.Base, "outside.mp4"), "x");
            var real = new EditDraftService(new LibraryExportMediaResolver(store, () => h.Root, _ => null), h.Services.Metadata, () => Now, h.AddLog);

            Assert.True(real.Save("ok1", Segs((1, 2)), null).Ok);
            Assert.Equal(EditDraftCodes.UnknownMedia, real.Save("esc", Segs((1, 2)), null).Code);
            Assert.Equal(EditDraftCodes.UnknownMedia, real.Save(media, Segs((1, 2)), null).Code);
            Assert.Equal(EditDraftCodes.UnknownMedia, real.Save("Game/a-ses.mp4", Segs((1, 2)), null).Code);
            Assert.False(Directory.Exists(Path.Combine(h.Base, ".thumbs")));
            Assert.Equal(["outside.mp4"], Directory.GetFiles(h.Base).Select(Path.GetFileName).ToArray());
        }

        [Fact]
        public void A_reference_to_a_file_elsewhere_is_refused_by_a_stable_code_and_nothing_is_written_near_it() {
            string ext = Path.Combine(h.Base, "External", "Games");
            Directory.CreateDirectory(ext);
            string file = Path.Combine(ext, "match.mp4");
            File.WriteAllText(file, "media");
            File.SetAttributes(file, FileAttributes.ReadOnly);
            resolver.Items["x1"] = new ExportMedia("x1", file, "match.mp4", "Games", true);
            string Snapshot() => string.Join("|", Directory.EnumerateFileSystemEntries(Path.Combine(h.Base, "External"), "*", SearchOption.AllDirectories).OrderBy(p => p)
                .Select(p => p + ":" + (File.Exists(p) ? File.GetLastWriteTimeUtc(p).Ticks + ":" + new FileInfo(p).Length : "dir")));
            string before = Snapshot();
            try {
                Assert.Equal(EditDraftCodes.ExternalReadOnly, service.Get("x1").Code);
                Assert.Equal(EditDraftCodes.ExternalReadOnly, service.Save("x1", Segs((1, 2)), null).Code);
                Assert.Equal(EditDraftCodes.ExternalReadOnly, service.Save("x1", Segs((1, 2)), null, ifAbsent: true).Code);
                Assert.Equal(before, Snapshot());
            }
            finally {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }

        [Fact]
        public void A_file_the_guard_does_not_allow_a_sidecar_for_gets_write_failed_not_a_write() {
            // the resolver says "library" but the file is outside the recording folder: the guarded write refuses it
            string outside = Path.Combine(h.Base, "Elsewhere");
            Directory.CreateDirectory(outside);
            string file = Path.Combine(outside, "z-ses.mp4");
            File.WriteAllText(file, "media");
            resolver.Items["w1"] = new ExportMedia("w1", file, "z-ses.mp4", "G", false);
            var r = service.Save("w1", Segs((1, 2)), null);
            Assert.False(r.Ok);
            Assert.Equal(EditDraftCodes.WriteFailed, r.Code);
            Assert.False(Directory.Exists(Path.Combine(outside, ".thumbs")));
        }

        // ---- the old browser draft's name, against the whole index ----

        EditDraftService WithIndex(Action<JsonJournalStore> fill) {
            var store = new JsonJournalStore(Path.Combine(h.Base, "cfg-legacy-" + Guid.NewGuid().ToString("N")));
            store.Load();
            store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = LibraryIndexer.MainRootId, Kind = RootKind.Library, Path = h.Root, State = RootState.Online }));
            store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "ext", Kind = RootKind.External, Path = Path.Combine(h.Base, "External"), State = RootState.Offline }));
            fill(store);
            return new EditDraftService(resolver, h.Services.Metadata, () => Now, h.AddLog, new StoreLegacyNameIndex(store));
        }

        static void Add(JsonJournalStore store, string id, string root, string rel, ItemState state = ItemState.Ok) =>
            store.Apply(JournalOp.Upsert(new MediaRecord { Id = id, RootId = root, Rel = rel, Kind = MediaKind.Session, State = state }));

        [Fact]
        public void A_name_held_by_one_media_of_the_index_is_unique_whatever_the_game_it_is_in() {
            var s = WithIndex(st => {
                Add(st, "m1", LibraryIndexer.MainRootId, "Game/a-ses.mp4");
                Add(st, "m2", LibraryIndexer.MainRootId, "Other/b-ses.mp4");
            });
            var check = s.CheckLegacyName("m1", "a-ses.mp4");
            Assert.True(check.Ok);
            Assert.True(check.Unique);
            Assert.True(s.CheckLegacyName("m1", "A-SES.MP4").Unique);
        }

        [Fact]
        public void The_same_name_in_another_game_or_folder_is_not_unique() {
            var s = WithIndex(st => {
                Add(st, "m1", LibraryIndexer.MainRootId, "Game/a-ses.mp4");
                Add(st, "m2", LibraryIndexer.MainRootId, "Other/a-ses.mp4");
            });
            Assert.False(s.CheckLegacyName("m1", "a-ses.mp4").Unique);
            Assert.False(s.CheckLegacyName("m2", "a-ses.mp4").Unique);
        }

        [Theory]
        [InlineData(ItemState.Offline)]
        [InlineData(ItemState.Missing)]
        [InlineData(ItemState.Unreadable)]
        [InlineData(ItemState.Incoming)]
        public void The_same_name_in_a_reference_or_a_state_the_player_does_not_list_still_counts(ItemState state) {
            var s = WithIndex(st => {
                Add(st, "m1", LibraryIndexer.MainRootId, "Game/a-ses.mp4");
                Add(st, "x1", "ext", "Elsewhere/a-ses.mp4", state);
            });
            Assert.False(s.CheckLegacyName("m1", "a-ses.mp4").Unique);
            Assert.False(s.CheckLegacyName("x1", "a-ses.mp4").Unique);
        }

        [Fact]
        public void A_reference_with_a_name_of_its_own_is_unique_and_a_name_that_is_not_the_medias_is_not() {
            var s = WithIndex(st => {
                Add(st, "m1", LibraryIndexer.MainRootId, "Game/a-ses.mp4");
                Add(st, "x1", "ext", "Elsewhere/match.mp4");
            });
            Assert.True(s.CheckLegacyName("x1", "match.mp4").Unique);
            Assert.False(s.CheckLegacyName("x1", "a-ses.mp4").Unique);
            Assert.False(s.CheckLegacyName("m1", "nothing.mp4").Unique);
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("..")]
        [InlineData("Game/a-ses.mp4")]
        [InlineData("Game\\a-ses.mp4")]
        [InlineData("C:\\x\\a-ses.mp4")]
        [InlineData("a\nb.mp4")]
        public void A_name_that_is_not_a_bare_file_name_is_refused(string name) {
            var s = WithIndex(st => Add(st, "m1", LibraryIndexer.MainRootId, "Game/a-ses.mp4"));
            var check = s.CheckLegacyName("m1", name);
            Assert.False(check.Ok);
            Assert.Equal(EditDraftCodes.InvalidRequest, check.Code);
            Assert.False(check.Unique);
        }

        [Fact]
        public void An_unknown_media_or_no_index_never_says_unique() {
            var s = WithIndex(st => Add(st, "m1", LibraryIndexer.MainRootId, "Game/a-ses.mp4"));
            Assert.Equal(EditDraftCodes.UnknownMedia, s.CheckLegacyName("nobody", "a-ses.mp4").Code);
            Assert.False(service.CheckLegacyName("m1", "a-ses.mp4").Unique);
        }

        [Fact]
        public void The_check_writes_nothing() {
            var s = WithIndex(st => Add(st, "m1", LibraryIndexer.MainRootId, "Game/a-ses.mp4"));
            Assert.True(s.CheckLegacyName("m1", "a-ses.mp4").Unique);
            Assert.False(File.Exists(sidecar));
        }

        [Fact]
        public void The_check_message_answers_with_the_request_id_and_unique() {
            var s = WithIndex(st => {
                Add(st, "m1", LibraryIndexer.MainRootId, "Game/a-ses.mp4");
                Add(st, "m2", LibraryIndexer.MainRootId, "Other/dup.mp4");
                Add(st, "m3", LibraryIndexer.MainRootId, "Third/dup.mp4");
            });
            var w = new Wire(s);
            w.Messages.Handle("EditDraftLegacyCheck", "{\"requestId\":\"r-9\",\"mediaId\":\"m1\",\"legacyName\":\"a-ses.mp4\"}");
            w.Messages.Handle("EditDraftLegacyCheck", "{\"requestId\":\"r-10\",\"mediaId\":\"m2\",\"legacyName\":\"dup.mp4\"}");
            w.Messages.Handle("EditDraftLegacyCheck", "not json");
            Assert.All(w.Sent, x => Assert.Equal("EditDraftLegacy", x.name));
            Assert.Equal("r-9", w.Sent[0].data.GetProperty("requestId").GetString());
            Assert.True(w.Sent[0].data.GetProperty("ok").GetBoolean());
            Assert.True(w.Sent[0].data.GetProperty("unique").GetBoolean());
            Assert.True(w.Sent[1].data.GetProperty("ok").GetBoolean());
            Assert.False(w.Sent[1].data.GetProperty("unique").GetBoolean());
            Assert.False(w.Sent[2].data.GetProperty("ok").GetBoolean());
            Assert.False(w.Sent[2].data.GetProperty("unique").GetBoolean());
        }

        // ---- the messages ----

        sealed class Wire {
            public List<(string name, JsonElement data)> Sent { get; } = [];
            public EditDraftMessages Messages;
            public Wire(EditDraftService service) {
                Messages = new EditDraftMessages(service, (n, d) => Sent.Add((n, JsonDocument.Parse(d).RootElement.Clone())));
            }
        }

        [Fact]
        public void Get_answers_with_the_request_id_and_the_draft_in_seconds() {
            service.Save("m1", Segs((1.5, 9)), null);
            var w = new Wire(service);
            w.Messages.Handle("EditDraftGet", "{\"requestId\":\"r-1\",\"mediaId\":\"m1\"}");
            var (name, data) = Assert.Single(w.Sent);
            Assert.Equal("EditDraft", name);
            Assert.Equal("r-1", data.GetProperty("requestId").GetString());
            Assert.Equal("m1", data.GetProperty("mediaId").GetString());
            Assert.True(data.GetProperty("ok").GetBoolean());
            var draft = data.GetProperty("draft");
            Assert.Equal(1, draft.GetProperty("revision").GetInt64());
            Assert.Equal(1.5, draft.GetProperty("segments")[0].GetProperty("start").GetDouble());
            Assert.Equal(9, draft.GetProperty("segments")[0].GetProperty("end").GetDouble());
            Assert.False(data.TryGetProperty("code", out _));
        }

        [Fact]
        public void Get_with_no_draft_has_no_draft_field() {
            var w = new Wire(service);
            w.Messages.Handle("EditDraftGet", "{\"mediaId\":\"m1\"}");
            var data = w.Sent.Single().data;
            Assert.True(data.GetProperty("ok").GetBoolean());
            Assert.False(data.TryGetProperty("draft", out _));
            Assert.False(data.TryGetProperty("requestId", out _));
        }

        [Fact]
        public void Save_answers_applied_and_the_new_revision_and_a_conflict_carries_the_current_draft() {
            var w = new Wire(service);
            w.Messages.Handle("EditDraftSave", "{\"requestId\":\"a\",\"mediaId\":\"m1\",\"segments\":[{\"start\":1,\"end\":2}]}");
            w.Messages.Handle("EditDraftSave", "{\"requestId\":\"b\",\"mediaId\":\"m1\",\"baseRevision\":0,\"segments\":[{\"start\":3,\"end\":4}]}");
            w.Messages.Handle("EditDraftSave", "{\"requestId\":\"c\",\"mediaId\":\"m1\",\"mode\":\"ifAbsent\",\"segments\":[{\"start\":3,\"end\":4}]}");
            w.Messages.Handle("EditDraftSave", "{\"requestId\":\"d\",\"mediaId\":\"m1\",\"baseRevision\":1,\"mode\":\"replace\",\"segments\":[{\"start\":5,\"end\":6}]}");
            Assert.All(w.Sent, s => Assert.Equal("EditDraftSaved", s.name));
            Assert.Equal(["a", "b", "c", "d"], w.Sent.Select(s => s.data.GetProperty("requestId").GetString()).ToArray());

            Assert.True(w.Sent[0].data.GetProperty("ok").GetBoolean());
            Assert.True(w.Sent[0].data.GetProperty("applied").GetBoolean());
            Assert.Equal(1, w.Sent[0].data.GetProperty("draft").GetProperty("revision").GetInt64());

            Assert.False(w.Sent[1].data.GetProperty("ok").GetBoolean());
            Assert.Equal("revision_conflict", w.Sent[1].data.GetProperty("code").GetString());
            Assert.Equal(1, w.Sent[1].data.GetProperty("draft").GetProperty("segments")[0].GetProperty("start").GetDouble());

            Assert.True(w.Sent[2].data.GetProperty("ok").GetBoolean());
            Assert.False(w.Sent[2].data.GetProperty("applied").GetBoolean());

            Assert.True(w.Sent[3].data.GetProperty("applied").GetBoolean());
            Assert.Equal(2, w.Sent[3].data.GetProperty("draft").GetProperty("revision").GetInt64());
        }

        [Fact]
        public void A_bad_message_gets_an_invalid_request_answer_and_writes_nothing() {
            var w = new Wire(service);
            w.Messages.Handle("EditDraftGet", "not json");
            w.Messages.Handle("EditDraftGet", null);
            w.Messages.Handle("EditDraftSave", "{\"mediaId\":\"m1\",\"mode\":\"overwrite\",\"segments\":[{\"start\":1,\"end\":2}]}");
            w.Messages.Handle("EditDraftSave", "{\"mediaId\":\"m1\"}");
            w.Messages.Handle("EditDraftSave", "{\"mediaId\":\"m1\",\"segments\":[{\"start\":\"x\",\"end\":2}]}");
            w.Messages.Handle("EditDraftSave", new string(' ', EditDraftMessages.MaxDataLength + 1));
            Assert.Equal(6, w.Sent.Count);
            Assert.All(w.Sent, s => {
                Assert.False(s.data.GetProperty("ok").GetBoolean());
                Assert.Equal("invalid_request", s.data.GetProperty("code").GetString());
            });
            Assert.False(File.Exists(sidecar));
        }

        [Fact]
        public void A_request_id_that_is_not_a_plain_word_is_not_repeated_and_a_long_media_id_is_clipped() {
            var w = new Wire(service);
            string longId = new('m', 500);
            w.Messages.Handle("EditDraftGet", "{\"requestId\":\"<script>\",\"mediaId\":\"" + longId + "\"}");
            var data = w.Sent.Single().data;
            Assert.False(data.TryGetProperty("requestId", out _));
            Assert.Equal(64, data.GetProperty("mediaId").GetString().Length);
            Assert.Equal("unknown_media", data.GetProperty("code").GetString());
        }

        [Fact]
        public void A_path_in_any_field_of_the_message_is_not_read_and_not_answered() {
            string other = h.Add("Game/b-ses.mp4", 10, new DateTime(2026, 12, 2, 10, 0, 0), duration: 60);
            var w = new Wire(service);
            string pathJson = JsonSerializer.Serialize(other);
            w.Messages.Handle("EditDraftSave", "{\"mediaId\":\"m1\",\"videoPath\":" + pathJson + ",\"path\":" + pathJson + ",\"filePath\":" + pathJson + ",\"segments\":[{\"start\":1,\"end\":2}]}");
            w.Messages.Handle("EditDraftSave", "{\"mediaId\":" + pathJson + ",\"segments\":[{\"start\":1,\"end\":2}]}");
            Assert.True(File.Exists(sidecar));
            Assert.False(File.Exists(MediaMetadataService.SidecarPath(other)));
            Assert.Equal("unknown_media", w.Sent[1].data.GetProperty("code").GetString());
            Assert.DoesNotContain(Path.GetFileName(h.Base), w.Sent[0].data.GetRawText());
            Assert.DoesNotContain("videoPath", w.Sent[0].data.GetRawText());
        }

        [Fact]
        public void A_sender_that_fails_does_not_take_the_handler_down() {
            var messages = new EditDraftMessages(service, (_, _) => throw new InvalidOperationException("socket closed"), h.AddLog);
            messages.Handle("EditDraftGet", "{\"mediaId\":\"m1\"}");
            Assert.Contains(h.Log, l => l.Contains("could not be sent"));
        }

        [Fact]
        public void Only_the_two_names_are_the_drafts() {
            Assert.True(EditDraftMessages.Handles("EditDraftGet"));
            Assert.True(EditDraftMessages.Handles("EditDraftSave"));
            Assert.False(EditDraftMessages.Handles("UpdateBookmarks"));
        }

        // ---- the host ----

        static string Source(string name) {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !File.Exists(Path.Combine(dir, "RePlays.csproj"))) dir = Path.GetDirectoryName(dir);
            Assert.NotNull(dir);
            return File.ReadAllText(Path.Combine(dir, name));
        }

        [Fact]
        public void The_host_switch_hands_the_draft_messages_to_the_handler_and_loads_the_index_first() {
            string messages = Source(Path.Combine("Classes", "Utils", "Messages.cs"));
            foreach (string name in EditDraftMessages.Names) Assert.Contains($"case \"{name}\":", messages);
            Assert.Contains("GetEditDraftMessages()", messages);
            string helpers = Source(Path.Combine("Classes", "Utils", "Helpers.cs"));
            int start = helpers.IndexOf("public static EditDraftMessages GetEditDraftMessages()", StringComparison.Ordinal);
            Assert.True(start >= 0);
            int load = helpers.IndexOf("facade.EnsureStoreLoaded();", start, StringComparison.Ordinal);
            int resolverAt = helpers.IndexOf("new LibraryExportMediaResolver(", start, StringComparison.Ordinal);
            Assert.True(load > 0 && resolverAt > load);
        }

        [Fact]
        public void The_messages_of_the_drafts_have_no_input_that_is_a_path() {
            string dtos = Source(Path.Combine("Classes", "Editing", "EditDraft.cs"));
            foreach (string field in new[] { "path", "Path", "folder", "dir", "file", "output", "temp", "source", "destination" }) {
                Assert.DoesNotMatch($@"public \w+(<[^>]+>)? {field}\w* \{{ get; set; \}}", dtos);
            }
            Assert.Contains("public string mediaId { get; set; }", dtos);
        }
    }
}
