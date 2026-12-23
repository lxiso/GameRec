using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Xunit;

namespace RePlays.Tests {
    public class LibraryRulesTests {
        [Theory]
        [InlineData("  Clutch  ", "clutch")]
        [InlineData("ACE   Of  Spades", "ace of spades")]
        [InlineData("ação", "ação")]
        public void A_tag_is_trimmed_lower_cased_and_has_single_inner_spaces(string raw, string expected) {
            Assert.Equal(expected, LibraryTags.Normalize(raw));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("a,b")]
        [InlineData("#tag")]
        [InlineData("a\tb\u0001")]
        [InlineData("123456789012345678901234567890123")]
        public void What_is_not_a_tag_is_not_normalized(string raw) {
            Assert.Null(LibraryTags.Normalize(raw));
        }

        [Fact]
        public void A_tag_may_be_exactly_the_longest() {
            Assert.NotNull(LibraryTags.Normalize(new string('a', LibraryTags.MaxLength)));
        }

        [Theory]
        [InlineData("  My   title ", "My title")]
        [InlineData("", null)]
        [InlineData("   ", null)]
        public void A_title_is_trimmed_and_empty_goes_back_to_the_file_name(string raw, string expected) {
            Assert.True(LibraryTitles.TryNormalize(raw, out string title));
            Assert.Equal(expected, title);
        }

        [Fact]
        public void A_title_cannot_be_too_long_or_hold_control_characters() {
            Assert.False(LibraryTitles.TryNormalize(new string('x', LibraryTitles.MaxLength + 1), out _));
            Assert.False(LibraryTitles.TryNormalize("a\u0007b", out _));
            Assert.True(LibraryTitles.TryNormalize(null, out string none));
            Assert.Null(none);
        }

        [Theory]
        [InlineData("Counter-Strike 2", "Counter-Strike 2")]
        [InlineData("  Valorant  ", "Valorant")]
        [InlineData("a/b\\c", "abc")]
        [InlineData("What: if?", "What if")]
        [InlineData("Game.", "Game")]
        public void A_game_name_loses_what_a_folder_cannot_hold(string raw, string expected) {
            Assert.Equal(expected, GameNames.Sanitize(raw));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("..")]
        [InlineData(".")]
        [InlineData(".thumbs")]
        [InlineData(".trash")]
        [InlineData("../x")]
        [InlineData("???")]
        [InlineData("CON")]
        [InlineData("nul.txt")]
        public void A_game_name_that_would_be_a_way_up_or_a_folder_of_the_app_is_refused(string raw) {
            Assert.Null(GameNames.Sanitize(raw));
        }

        [Theory]
        [InlineData("2026_01_01-ses.mp4", "2026_01_01_2-ses.mp4")]
        [InlineData("2026_01_01_10_00_00-clp.mp4", "2026_01_01_10_00_00_2-clp.mp4")]
        [InlineData("x-shot.png", "x_2-shot.png")]
        [InlineData("plain.mp4", "plain_2.mp4")]
        public void A_taken_name_gets_its_number_before_the_suffix_of_the_kind(string name, string expected) {
            Assert.Equal(expected, NameCollision.Next(name, n => n == name));
        }

        [Fact]
        public void The_number_goes_up_until_a_name_is_free_and_a_free_name_is_kept() {
            var taken = new HashSet<string> { "x-ses.mp4", "x_2-ses.mp4", "x_3-ses.mp4" };
            Assert.Equal("x_4-ses.mp4", NameCollision.Next("x-ses.mp4", taken.Contains));
            Assert.Equal("free-ses.mp4", NameCollision.Next("free-ses.mp4", taken.Contains));
        }

        // ---- the clips and their sessions

        static MediaRecord Rec(string id, string rel, MediaKind kind, DateTime at, double? duration = null, string parentFile = null) => new() {
            Id = id, RootId = "main", Rel = rel, Kind = kind, CapturedAtUtc = at, DurationSec = duration, ParentFile = parentFile,
        };

        static readonly DateTime T = new(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void A_clip_is_linked_to_the_session_its_producer_named() {
            var records = new List<MediaRecord> {
                Rec("s1", "G/a-ses.mp4", MediaKind.Session, T, 600),
                Rec("s2", "G/b-ses.mp4", MediaKind.Session, T, 600),
                Rec("c", "G/c-clp.mp4", MediaKind.Clip, T.AddMinutes(5), parentFile: "b-ses.mp4"),
            };
            var changed = ParentLinker.Resolve(records).Single();
            Assert.Equal("s2", changed.ParentId);
            Assert.False(changed.ParentInferred);
        }

        [Fact]
        public void An_older_clip_is_linked_by_time_when_exactly_one_session_was_running_and_it_is_said_to_be_inferred() {
            var records = new List<MediaRecord> {
                Rec("s1", "G/a-ses.mp4", MediaKind.Session, T, 600),
                Rec("s2", "G/b-ses.mp4", MediaKind.Session, T.AddHours(5), 600),
                Rec("c", "G/c-clp.mp4", MediaKind.AutoClip, T.AddMinutes(5)),
            };
            var changed = ParentLinker.Resolve(records).Single();
            Assert.Equal("s1", changed.ParentId);
            Assert.True(changed.ParentInferred);
        }

        [Fact]
        public void Two_sessions_at_the_same_time_or_none_leave_a_clip_without_a_parent() {
            var overlapping = new List<MediaRecord> {
                Rec("s1", "G/a-ses.mp4", MediaKind.Session, T, 600),
                Rec("s2", "G/b-ses.mp4", MediaKind.Session, T.AddMinutes(2), 600),
                Rec("c", "G/c-clp.mp4", MediaKind.Clip, T.AddMinutes(5)),
            };
            Assert.Empty(ParentLinker.Resolve(overlapping));
            var none = new List<MediaRecord> { Rec("s1", "G/a-ses.mp4", MediaKind.Session, T, 600), Rec("c", "G/c-clp.mp4", MediaKind.Clip, T.AddHours(3)) };
            Assert.Empty(ParentLinker.Resolve(none));
        }

        [Fact]
        public void A_session_in_another_game_or_with_no_known_duration_is_never_a_guess() {
            var records = new List<MediaRecord> {
                Rec("s1", "Other/a-ses.mp4", MediaKind.Session, T, 600),
                Rec("s2", "G/b-ses.mp4", MediaKind.Session, T, null),
                Rec("c", "G/c-clp.mp4", MediaKind.Clip, T.AddMinutes(5)),
            };
            Assert.Empty(ParentLinker.Resolve(records));
        }

        [Fact]
        public void A_parent_written_by_a_producer_is_not_replaced_by_a_guess_and_a_guess_is_dropped_when_it_stops_holding() {
            var written = Rec("c", "G/c-clp.mp4", MediaKind.Clip, T.AddMinutes(5));
            written.ParentId = "s9";
            var records = new List<MediaRecord> { Rec("s1", "G/a-ses.mp4", MediaKind.Session, T, 600), written };
            Assert.Empty(ParentLinker.Resolve(records));

            var guessed = Rec("g", "G/g-clp.mp4", MediaKind.Clip, T.AddHours(9));
            guessed.ParentId = "s1";
            guessed.ParentInferred = true;
            var dropped = ParentLinker.Resolve([Rec("s1", "G/a-ses.mp4", MediaKind.Session, T, 600), guessed]).Single();
            Assert.Null(dropped.ParentId);
            Assert.False(dropped.ParentInferred);
        }
    }

    public class LibraryMutationTests {
        sealed class Setup : IDisposable {
            public ListingHarness H = new();
            public LibraryService Service;
            public Setup() {
                H.Populate();
                H.Indexed("All Games", "Latest");
                Service = new LibraryService(H.Facade, H.Services, () => new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc));
            }
            public IReadOnlyList<MediaRecord> Items => H.Facade.Store.Items;
            public MediaRecord ByRel(string rel) => Items.Single(i => i.Rel == rel);
            public string FullOf(string rel) => Path.Combine(H.Root, rel.Replace('/', Path.DirectorySeparatorChar));
            public MutateResult Run(string op, IEnumerable<string> ids, MutateArgs args = null) =>
                Service.Mutate(new MutateRequest { RequestId = "r", Op = op, Target = new MutateTarget { Ids = ids.ToList() }, Args = args });
            public string Sha(string rel) {
                using var sha = SHA256.Create();
                return Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(FullOf(rel))));
            }
            public JsonJournalStore Reload() {
                var store = new JsonJournalStore(H.StoreDir);
                store.Load();
                return store;
            }
            public void Dispose() => H.Dispose();
        }

        static string[] Ids(Setup s, params string[] rels) => rels.Select(r => s.ByRel(r).Id).ToArray();
        const string Ses1 = "Valorant/2026_01_10_10_00_00-ses.mkv";

        string FirstSession(Setup s) => s.Items.First(i => i.Kind == MediaKind.Session && i.Rel.StartsWith("Valorant/")).Rel;

        // ---- favorites, tags, title

        [Fact]
        public void A_favorite_is_kept_across_a_restart_and_copied_next_to_the_file_without_losing_what_was_there() {
            using var s = new Setup();
            string rel = FirstSession(s);
            string sidecar = Path.Combine(Path.GetDirectoryName(s.FullOf(rel)), ".thumbs", Path.GetFileNameWithoutExtension(rel) + ".metadata");
            File.WriteAllText(sidecar, "{\"duration\":12,\"fps\":30,\"kills\":7,\"unknownFutureField\":{\"a\":1}}");
            var id = s.ByRel(rel).Id;

            var result = s.Run("favorite", [id]);
            Assert.Equal(1, result.Ok);
            Assert.True(s.Reload().Find(id).Favorite);

            var node = JsonNode.Parse(File.ReadAllText(sidecar)).AsObject();
            Assert.Equal(id, (string)node["mediaId"]);
            Assert.True((bool)node["favorite"]);
            Assert.Equal(7, (int)node["kills"]);
            Assert.Equal(1, (int)node["unknownFutureField"]["a"]);
            Assert.Equal(12, (double)node["duration"]);
        }

        [Fact]
        public void Unfavoriting_removes_the_copy_and_changing_nothing_writes_nothing() {
            using var s = new Setup();
            string rel = FirstSession(s);
            var id = s.ByRel(rel).Id;
            s.Run("favorite", [id]);
            long revision = s.H.Facade.Store.Revision;
            s.Run("favorite", [id]); // already
            Assert.Equal(revision, s.H.Facade.Store.Revision);

            s.Run("unfavorite", [id]);
            Assert.False(s.Reload().Find(id).Favorite);
            string sidecar = Path.Combine(Path.GetDirectoryName(s.FullOf(rel)), ".thumbs", Path.GetFileNameWithoutExtension(rel) + ".metadata");
            Assert.Null(JsonNode.Parse(File.ReadAllText(sidecar)).AsObject()["favorite"]);
        }

        [Fact]
        public void A_title_does_not_touch_the_media_file_and_empty_goes_back_to_the_name() {
            using var s = new Setup();
            string rel = FirstSession(s);
            string before = s.Sha(rel);
            var time = File.GetLastWriteTimeUtc(s.FullOf(rel));
            var id = s.ByRel(rel).Id;

            Assert.Equal(1, s.Run("setTitle", [id], new MutateArgs { Title = "  My   best round " }).Ok);
            Assert.Equal("My best round", s.Reload().Find(id).Title);
            Assert.Equal(before, s.Sha(rel));
            Assert.Equal(time, File.GetLastWriteTimeUtc(s.FullOf(rel)));
            Assert.True(File.Exists(s.FullOf(rel)));

            s.Run("setTitle", [id], new MutateArgs { Title = "  " });
            Assert.Null(s.Reload().Find(id).Title);
        }

        [Fact]
        public void A_title_that_is_too_long_is_refused_before_anything_changes() {
            using var s = new Setup();
            long revision = s.H.Facade.Store.Revision;
            var result = s.Run("setTitle", s.Items.Select(i => i.Id), new MutateArgs { Title = new string('x', 500) });
            Assert.Equal("InvalidTitle", result.Refused);
            Assert.Equal(revision, s.H.Facade.Store.Revision);
        }

        [Fact]
        public void Tags_are_normalized_added_without_duplicates_and_removed() {
            using var s = new Setup();
            string rel = FirstSession(s);
            var id = s.ByRel(rel).Id;
            s.Run("tagAdd", [id], new MutateArgs { Tags = [" Clutch ", "ACE", "clutch"] });
            Assert.Equal(["clutch", "ace"], s.Reload().Find(id).Tags);
            s.Run("tagRemove", [id], new MutateArgs { Tag = "CLUTCH" });
            Assert.Equal(["ace"], s.Reload().Find(id).Tags);
        }

        [Fact]
        public void One_bad_tag_refuses_the_whole_request_and_nothing_is_written() {
            using var s = new Setup();
            long revision = s.H.Facade.Store.Revision;
            var result = s.Run("tagAdd", s.Items.Select(i => i.Id), new MutateArgs { Tags = ["fine", "bad,tag"] });
            Assert.Equal("InvalidTag", result.Refused);
            Assert.Equal(0, result.Ok);
            Assert.Equal(revision, s.H.Facade.Store.Revision);
            Assert.All(s.Items, i => Assert.Empty(i.Tags));
        }

        [Fact]
        public void An_item_that_would_have_too_many_tags_fails_alone_and_the_others_get_theirs() {
            using var s = new Setup();
            var full = s.Items.First();
            var withMany = full.Clone();
            withMany.Tags = Enumerable.Range(0, LibraryTags.MaxPerItem).Select(i => "t" + i).ToList();
            s.H.Facade.Store.Apply(JournalOp.Upsert(withMany));
            var other = s.Items.First(i => i.Id != full.Id);

            var result = s.Run("tagAdd", [full.Id, other.Id], new MutateArgs { Tag = "extra" });
            Assert.Equal(1, result.Ok);
            var failure = Assert.Single(result.Failed);
            Assert.Equal("TooManyTags", failure.Code);
            Assert.Equal(full.Id, failure.Id);
            Assert.DoesNotContain("extra", s.H.Facade.Store.Find(full.Id).Tags);
            Assert.Contains("extra", s.H.Facade.Store.Find(other.Id).Tags);
        }

        // ---- batches

        [Fact]
        public void A_batch_with_unknown_items_is_partial_with_the_reason_of_each_that_was_left_out() {
            using var s = new Setup();
            var ids = s.Items.Take(5).Select(i => i.Id).Concat(["ghost1", "ghost2"]).ToList();
            var result = s.Run("favorite", ids);
            Assert.Equal(5, result.Ok);
            Assert.Equal(["ghost1", "ghost2"], result.Skipped.Select(k => k.Id).ToArray());
            Assert.All(result.Skipped, k => Assert.Equal("NotFound", k.Reason));
            Assert.Equal(5, s.Reload().Items.Count(i => i.Favorite));
        }

        [Fact]
        public void A_batch_of_the_results_is_refused_when_the_count_on_screen_is_not_the_count_now() {
            using var s = new Setup();
            var query = new LibraryQuery { Kinds = ["Session"] };
            int count = new LibraryService(s.H.Facade, s.H.Services).Query(query, false).Total;
            Assert.True(count > 1);

            var stale = s.Service.Mutate(new MutateRequest { Op = "favorite", Target = new MutateTarget { Query = new LibraryQuery { Kinds = ["Session"] }, ExpectedCount = count + 1 } });
            Assert.Equal("CountMismatch", stale.Refused);
            Assert.All(s.Items, i => Assert.False(i.Favorite));

            var good = s.Service.Mutate(new MutateRequest { Op = "favorite", Target = new MutateTarget { Query = new LibraryQuery { Kinds = ["Session"] }, ExpectedCount = count } });
            Assert.Null(good.Refused);
            Assert.Equal(count, good.Ok);
            Assert.Equal(count, s.Items.Count(i => i.Favorite));
            Assert.All(s.Items.Where(i => i.Favorite), i => Assert.Equal(MediaKind.Session, i.Kind));
        }

        [Fact]
        public void More_than_the_limit_is_refused_and_a_request_without_a_target_or_an_op_is_too() {
            using var s = new Setup();
            Assert.Equal("TooMany", s.Run("favorite", Enumerable.Range(0, LibraryService.MaxBatch + 1).Select(i => "id" + i)).Refused);
            Assert.Equal("NoTarget", s.Service.Mutate(new MutateRequest { Op = "favorite" }).Refused);
            Assert.Equal("UnknownOp", s.Service.Mutate(new MutateRequest { Op = "launchRockets", Target = new MutateTarget { Ids = [] } }).Refused);
            Assert.Equal("UnknownOp", s.Service.Mutate(null).Refused);
        }

        [Fact]
        public void The_metadata_of_a_whole_batch_is_one_write_to_the_journal() {
            using var s = new Setup();
            string journal = Path.Combine(s.H.StoreDir, JsonJournalStore.JournalName);
            int before = File.ReadAllLines(journal).Length;
            s.Run("favorite", s.Items.Select(i => i.Id));
            // one line per changed item, in a single append: the revision moved by that many and the file by as many lines
            Assert.Equal(s.Items.Count, File.ReadAllLines(journal).Length - before);
        }

        [Fact]
        public void An_item_of_an_external_root_can_be_a_favorite_but_nothing_is_written_next_to_its_file() {
            using var s = new Setup();
            string external = Path.Combine(s.H.Base, "External");
            Directory.CreateDirectory(external);
            string file = Path.Combine(external, "outside-ses.mp4");
            File.WriteAllText(file, "outside");
            LibraryIndexer.Reconcile(s.H.Facade.Store, "ext", RootKind.External, external, DateTime.UtcNow, TimeZoneInfo.Local);
            var id = s.H.Facade.Store.Items.Single(i => i.RootId == "ext").Id;
            var before = Directory.GetFileSystemEntries(external, "*", SearchOption.AllDirectories);

            Assert.Equal(1, s.Run("favorite", [id]).Ok);
            Assert.True(s.Reload().Find(id).Favorite);
            Assert.Equal(before, Directory.GetFileSystemEntries(external, "*", SearchOption.AllDirectories));
            Assert.Equal("outside", File.ReadAllText(file));
        }

        [Fact]
        public void A_sidecar_that_cannot_be_read_is_not_rewritten_for_a_copy() {
            using var s = new Setup();
            string rel = FirstSession(s);
            string sidecar = Path.Combine(Path.GetDirectoryName(s.FullOf(rel)), ".thumbs", Path.GetFileNameWithoutExtension(rel) + ".metadata");
            byte[] garbage = [0x7B, 0x00, 0xFF];
            File.WriteAllBytes(sidecar, garbage);
            var id = s.ByRel(rel).Id;
            Assert.Equal(1, s.Run("favorite", [id]).Ok); // the library's state has it
            Assert.True(s.Reload().Find(id).Favorite);
            Assert.Equal(garbage, File.ReadAllBytes(sidecar));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(sidecar), "*.corrupt*"));
        }

        [Fact]
        public void The_library_can_be_built_again_with_the_favorites_tags_titles_and_ids_from_the_copies() {
            using var s = new Setup();
            string rel = FirstSession(s);
            var id = s.ByRel(rel).Id;
            s.Run("favorite", [id]);
            s.Run("tagAdd", [id], new MutateArgs { Tags = ["clutch", "ace"] });
            s.Run("setTitle", [id], new MutateArgs { Title = "Round 12" });

            // the state of the library is lost
            foreach (string f in Directory.GetFiles(s.H.StoreDir)) File.Delete(f);
            var rebuilt = new LibraryFacade(new JsonJournalStore(s.H.StoreDir), s.H.Services, () => DateTime.UtcNow);
            rebuilt.Refresh();
            var item = rebuilt.Store.Items.Single(i => i.Rel == rel);
            Assert.Equal(id, item.Id);
            Assert.True(item.Favorite);
            Assert.Equal(["clutch", "ace"], item.Tags);
            Assert.Equal("Round 12", item.Title);
        }

        // ---- albums

        [Fact]
        public void An_album_is_made_filled_emptied_renamed_and_deleted_and_the_media_stay() {
            using var s = new Setup();
            var ids = s.Items.Take(3).Select(i => i.Id).ToList();
            var created = s.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = " Best of 2026 " }, Target = new MutateTarget { Ids = ids.Take(1).ToList() } });
            Assert.Null(created.Refused);
            string album = created.AlbumId;
            Assert.Equal(["Best of 2026"], s.Reload().Albums.Select(a => a.Name).ToArray());

            Assert.Equal(3, s.Run("albumAdd", ids, new MutateArgs { AlbumId = album }).Ok);
            Assert.Equal(3, s.Reload().Albums.Single().MediaIds.Count);
            s.Run("albumRemove", ids.Take(2), new MutateArgs { AlbumId = album });
            Assert.Equal([ids[2]], s.Reload().Albums.Single().MediaIds);

            Assert.Null(s.Service.Mutate(new MutateRequest { Op = "albumRename", Args = new MutateArgs { AlbumId = album, AlbumName = "Renamed" } }).Refused);
            Assert.Equal("Renamed", s.Reload().Albums.Single().Name);

            int itemCount = s.Items.Count;
            s.Service.Mutate(new MutateRequest { Op = "albumDelete", Args = new MutateArgs { AlbumId = album } });
            Assert.Empty(s.Reload().Albums);
            Assert.Equal(itemCount, s.Reload().Items.Count);
        }

        [Fact]
        public void Album_names_are_unique_without_regard_to_case_and_must_be_usable() {
            using var s = new Setup();
            s.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = "Best" } });
            Assert.Equal("AlbumExists", s.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = "BEST" } }).Refused);
            Assert.Equal("InvalidName", s.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = "  " } }).Refused);
            Assert.Equal("InvalidName", s.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = new string('x', 61) } }).Refused);
            Assert.Single(s.Reload().Albums);
        }

        [Fact]
        public void Adding_to_an_album_that_does_not_exist_is_refused() {
            using var s = new Setup();
            Assert.Equal("NoSuchAlbum", s.Run("albumAdd", s.Items.Take(1).Select(i => i.Id), new MutateArgs { AlbumId = "nope" }).Refused);
        }

        // ---- undo

        [Fact]
        public void Undo_puts_back_what_the_last_batch_changed_and_only_once() {
            using var s = new Setup();
            var ids = s.Items.Take(3).Select(i => i.Id).ToList();
            s.Run("tagAdd", ids, new MutateArgs { Tag = "keep" });
            var result = s.Run("favorite", ids);
            Assert.True(result.UndoAvailable);
            Assert.Equal(3, s.Items.Count(i => i.Favorite));

            Assert.Null(s.Run("undo", []).Refused);
            Assert.Empty(s.Items.Where(i => i.Favorite));
            Assert.All(ids, id => Assert.Equal(["keep"], s.H.Facade.Store.Find(id).Tags)); // the batch before it is not undone
            Assert.Equal("NothingToUndo", s.Run("undo", []).Refused);
        }

        [Fact]
        public void Undo_of_an_album_batch_and_of_an_album_made() {
            using var s = new Setup();
            string album = s.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = "A" } }).AlbumId;
            var ids = s.Items.Take(2).Select(i => i.Id).ToList();
            s.Run("albumAdd", ids, new MutateArgs { AlbumId = album });
            s.Run("undo", []);
            Assert.Empty(s.H.Facade.Store.Albums.Single().MediaIds);
            // and the one before: the album that was made
            s.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = "B" } });
            s.Run("undo", []);
            Assert.DoesNotContain(s.H.Facade.Store.Albums, a => a.Name == "B");
        }

        // ---- the game of a media

        [Fact]
        public void Moving_to_another_game_moves_the_video_and_what_is_next_to_it_and_keeps_the_identity_and_what_the_user_said() {
            using var s = new Setup();
            string rel = "Valorant/" + s.Items.First(i => i.Rel.StartsWith("Valorant/") && i.Kind == MediaKind.Session).Rel.Substring("Valorant/".Length);
            var id = s.ByRel(rel).Id;
            s.Run("favorite", [id]);
            s.Run("tagAdd", [id], new MutateArgs { Tag = "keep" });
            string stem = Path.GetFileNameWithoutExtension(rel);
            string content = File.ReadAllText(s.FullOf(rel));
            string oldThumbs = Path.Combine(s.H.Root, "Valorant", ".thumbs");
            File.WriteAllText(Path.Combine(oldThumbs, stem + ".metadata.corrupt"), "old bytes");

            var result = s.Run("setGame", [id], new MutateArgs { Game = "Counter Strike" });
            Assert.Equal(1, result.Ok);
            string newRel = "Counter Strike/" + Path.GetFileName(rel);
            Assert.False(File.Exists(s.FullOf(rel)));
            Assert.Equal(content, File.ReadAllText(s.FullOf(newRel)));
            string newThumbs = Path.Combine(s.H.Root, "Counter Strike", ".thumbs");
            Assert.True(File.Exists(Path.Combine(newThumbs, stem + ".jpg")));
            Assert.True(File.Exists(Path.Combine(newThumbs, stem + ".metadata")));
            Assert.Equal("old bytes", File.ReadAllText(Path.Combine(newThumbs, stem + ".metadata.corrupt")));
            Assert.False(File.Exists(Path.Combine(oldThumbs, stem + ".jpg")));
            Assert.False(File.Exists(Path.Combine(oldThumbs, stem + ".metadata")));

            var moved = s.Reload().Find(id);
            Assert.Equal(newRel, moved.Rel);
            Assert.True(moved.Favorite);
            Assert.Equal(["keep"], moved.Tags);
            // and the next scan finds the same item where it now is, not a new one
            LibraryIndexer.Reconcile(s.H.Facade.Store, "main", RootKind.Library, s.H.Root, DateTime.UtcNow, TimeZoneInfo.Local);
            Assert.Single(s.Items, i => i.Rel == newRel);
            Assert.DoesNotContain(s.Items, i => i.Rel == rel && i.State == ItemState.Ok);
        }

        [Fact]
        public void A_taken_name_in_the_new_game_gets_a_number_before_its_suffix_and_nothing_is_overwritten() {
            using var s = new Setup();
            var item = s.Items.First(i => i.Rel.StartsWith("Valorant/") && i.Kind == MediaKind.Session);
            string name = Path.GetFileName(item.Rel);
            Directory.CreateDirectory(Path.Combine(s.H.Root, "Other"));
            File.WriteAllText(Path.Combine(s.H.Root, "Other", name), "already there");

            Assert.Equal(1, s.Run("setGame", [item.Id], new MutateArgs { Game = "Other" }).Ok);
            Assert.Equal("already there", File.ReadAllText(Path.Combine(s.H.Root, "Other", name)));
            string stem = Path.GetFileNameWithoutExtension(name);
            string expected = stem.Substring(0, stem.Length - "-ses".Length) + "_2-ses" + Path.GetExtension(name);
            Assert.Equal("Other/" + expected, s.H.Facade.Store.Find(item.Id).Rel);
            Assert.True(File.Exists(Path.Combine(s.H.Root, "Other", expected)));
            // it is still a session
            Assert.True(MediaKinds.IsListed(expected));
        }

        [Theory]
        [InlineData("..")]
        [InlineData(".thumbs")]
        [InlineData("a/../../b")]
        [InlineData("CON")]
        [InlineData("")]
        public void A_game_that_is_not_a_folder_name_refuses_the_batch_and_moves_nothing(string game) {
            using var s = new Setup();
            var before = s.Items.ToDictionary(i => i.Id, i => i.Rel);
            var result = s.Run("setGame", s.Items.Select(i => i.Id), new MutateArgs { Game = game });
            if (game == "a/../../b") {
                // slashes are taken out of a name, and what is left is a plain name: the folder is "ab"
                Assert.Null(result.Refused);
                Assert.Empty(Directory.GetDirectories(s.H.Base).Where(d => Path.GetFileName(d) == "b"));
                return;
            }
            Assert.Equal("InvalidGame", result.Refused);
            Assert.Equal(before, s.Items.ToDictionary(i => i.Id, i => i.Rel));
        }

        [Fact]
        public void The_same_game_and_the_recording_in_progress_are_skipped_with_their_reasons() {
            using var s = new Setup();
            var inGame = s.Items.First(i => i.Rel.StartsWith("Valorant/") && i.Kind == MediaKind.Session);
            var recording = s.Items.First(i => i.Rel.StartsWith("CS2/") && i.Kind == MediaKind.Session);
            s.H.Recording = s.FullOf(recording.Rel);
            var result = s.Run("setGame", [inGame.Id, recording.Id], new MutateArgs { Game = "Valorant" });
            Assert.Equal(0, result.Ok);
            Assert.Equal("SameGame", result.Skipped.Single(k => k.Id == inGame.Id).Reason);
            Assert.Equal("InUse", result.Skipped.Single(k => k.Id == recording.Id).Reason);
            Assert.True(File.Exists(s.FullOf(recording.Rel)));
        }

        [Fact]
        public void A_missing_item_is_skipped_not_failed() {
            using var s = new Setup();
            var item = s.Items.First(i => i.Rel.StartsWith("CS2/") && i.Kind == MediaKind.Session);
            File.Delete(s.FullOf(item.Rel));
            LibraryIndexer.Reconcile(s.H.Facade.Store, "main", RootKind.Library, s.H.Root, DateTime.UtcNow, TimeZoneInfo.Local);
            var result = s.Run("setGame", [item.Id], new MutateArgs { Game = "Elsewhere" });
            Assert.Empty(result.Failed);
            Assert.Equal("Missing", result.Skipped.Single().Reason);
            Assert.False(Directory.Exists(Path.Combine(s.H.Root, "Elsewhere")));
        }

        [Fact]
        public void For_an_item_outside_the_recordings_folder_only_the_label_changes_and_the_file_is_not_touched() {
            using var s = new Setup();
            string external = Path.Combine(s.H.Base, "External");
            Directory.CreateDirectory(external);
            string file = Path.Combine(external, "outside-ses.mp4");
            File.WriteAllText(file, "outside");
            LibraryIndexer.Reconcile(s.H.Facade.Store, "ext", RootKind.External, external, DateTime.UtcNow, TimeZoneInfo.Local);
            var id = s.H.Facade.Store.Items.Single(i => i.RootId == "ext").Id;
            var before = Directory.GetFileSystemEntries(external, "*", SearchOption.AllDirectories);

            Assert.Equal(1, s.Run("setGame", [id], new MutateArgs { Game = "Chosen" }).Ok);
            Assert.Equal("Chosen", s.Reload().Find(id).Game);
            Assert.Equal(before, Directory.GetFileSystemEntries(external, "*", SearchOption.AllDirectories));
            Assert.False(Directory.Exists(Path.Combine(s.H.Root, "Chosen")));
            // and the query says the game the user chose
            Assert.Equal("Chosen", s.Service.Query(new LibraryQuery { Roots = ["ext"] }, false).Items.Single().Game);
        }

        [Fact]
        public void A_move_that_fails_halfway_puts_back_what_it_moved() {
            using var s = new Setup();
            var item = s.Items.First(i => i.Rel.StartsWith("Valorant/") && i.Kind == MediaKind.Session);
            string stem = Path.GetFileNameWithoutExtension(item.Rel);
            var guarded = MediaPathGuard.ResolveOrThrow(s.H.Root, item.Rel);
            string before = s.Sha(item.Rel);

            var fs = new FailOnVideoFs(Path.GetFileName(item.Rel));
            var moved = MediaMover.MoveToGame(guarded, "Target", fs);
            Assert.False(moved.Ok);
            Assert.Equal("IoError", moved.Code);
            Assert.Equal(before, s.Sha(item.Rel));
            Assert.True(File.Exists(Path.Combine(s.H.Root, "Valorant", ".thumbs", stem + ".jpg")));
            Assert.True(File.Exists(Path.Combine(s.H.Root, "Valorant", ".thumbs", stem + ".metadata")) || !File.Exists(Path.Combine(s.H.Root, "Target", ".thumbs", stem + ".metadata")));
            Assert.False(File.Exists(Path.Combine(s.H.Root, "Target", ".thumbs", stem + ".jpg")));
        }

        sealed class FailOnVideoFs : IFileOps {
            readonly string video;
            public FailOnVideoFs(string video) {
                this.video = video;
            }
            public bool Exists(string path) => File.Exists(path);
            public string ReadAllText(string path) => File.ReadAllText(path);
            public void WriteAllText(string path, string content) => File.WriteAllText(path, content);
            public void Move(string source, string destination, bool overwrite) {
                if (Path.GetFileName(destination) == video && !destination.Contains(".thumbs")) throw new IOException("in use by another process");
                File.Move(source, destination, overwrite);
            }
            public void Replace(string source, string destination) => File.Replace(source, destination, null);
            public void Copy(string source, string destination, bool overwrite) => File.Copy(source, destination, overwrite);
            public void Delete(string path) => File.Delete(path);
        }

        [RequiresJunctionFact]
        public void A_game_folder_that_is_a_junction_to_outside_is_not_a_destination() {
            using var s = new Setup();
            string outside = Path.Combine(s.H.Base, "Outside");
            Directory.CreateDirectory(outside);
            var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") {
                ArgumentList = { "/c", "mklink", "/J", Path.Combine(s.H.Root, "Jump"), outside },
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
            var item = s.Items.First(i => i.Rel.StartsWith("Valorant/") && i.Kind == MediaKind.Session);
            var result = s.Run("setGame", [item.Id], new MutateArgs { Game = "Jump" });
            Assert.Equal(0, result.Ok);
            Assert.Equal("PathRefused", Assert.Single(result.Failed).Code);
            Assert.Empty(Directory.GetFileSystemEntries(outside));
            Assert.True(File.Exists(s.FullOf(item.Rel)));
        }

        [Fact]
        public void A_batch_cancelled_in_the_middle_leaves_every_item_either_moved_with_its_index_entry_or_not_moved() {
            using var s = new Setup();
            var sessions = s.Items.Where(i => i.Kind == MediaKind.Session).ToList();
            using var cts = new CancellationTokenSource();
            int seen = 0;
            var result = s.Service.Mutate(new MutateRequest { Op = "setGame", Target = new MutateTarget { Ids = sessions.Select(i => i.Id).ToList() }, Args = new MutateArgs { Game = "Moved" } },
                (done, total) => {
                    if (++seen == 2) cts.Cancel();
                }, cts.Token);
            Assert.True(result.Cancelled);
            Assert.InRange(result.Ok, 1, sessions.Count - 1);
            var store = s.Reload();
            foreach (var original in sessions) {
                var now = store.Find(original.Id);
                // wherever the index says it is, the file is there
                Assert.True(File.Exists(s.FullOf(now.Rel)), now.Rel);
            }
        }

        [Fact]
        public void The_progress_is_reported_up_to_the_total() {
            using var s = new Setup();
            var sessions = s.Items.Where(i => i.Kind == MediaKind.Session).Select(i => i.Id).ToList();
            var seen = new List<(int, int)>();
            s.Service.Mutate(new MutateRequest { Op = "setGame", Target = new MutateTarget { Ids = sessions }, Args = new MutateArgs { Game = "P" } }, (d, t) => seen.Add((d, t)));
            Assert.Equal((sessions.Count, sessions.Count), seen.Last());
            Assert.All(seen, x => Assert.Equal(sessions.Count, x.Item2));
        }

        // ---- reclassify

        [Fact]
        public void A_media_can_be_treated_as_another_kind_but_an_image_stays_an_image_and_auto_goes_back() {
            using var s = new Setup();
            var clip = s.Items.First(i => i.Kind == MediaKind.Clip);
            var shot = s.Items.First(i => i.Kind == MediaKind.Screenshot);
            Assert.Equal(1, s.Run("reclassify", [clip.Id], new MutateArgs { Kind = "Session" }).Ok);
            Assert.Equal(MediaKind.Session, s.Reload().Find(clip.Id).KindOverride);
            Assert.Contains(s.Service.Query(new LibraryQuery { Kinds = ["Session"], Limit = 500 }, false).Items, i => i.Id == clip.Id);

            var wrong = s.Run("reclassify", [shot.Id], new MutateArgs { Kind = "Session" });
            Assert.Equal("KindMismatch", Assert.Single(wrong.Failed).Code);
            Assert.Equal("InvalidKind", s.Run("reclassify", [clip.Id], new MutateArgs { Kind = "Montage" }).Refused);

            s.Run("reclassify", [clip.Id], new MutateArgs { Kind = "auto" });
            Assert.Null(s.Reload().Find(clip.Id).KindOverride);
        }

        [Fact]
        public void The_clips_of_a_library_are_linked_to_their_sessions_when_it_is_scanned() {
            using var s = new Setup();
            // a clip that names its session in its sidecar
            var session = s.Items.First(i => i.Rel.StartsWith("Valorant/") && i.Kind == MediaKind.Session);
            string clipRel = "Valorant/2026_01_10_10_30_00-clp.mp4";
            s.H.Add(clipRel, 77, new DateTime(2026, 1, 10, 10, 30, 0, DateTimeKind.Local), "{\"duration\":20,\"fps\":60,\"parentFile\":\"" + Path.GetFileName(session.Rel) + "\"}");
            LibraryIndexer.Reconcile(s.H.Facade.Store, "main", RootKind.Library, s.H.Root, DateTime.UtcNow, TimeZoneInfo.Local);
            var clip = s.ByRel(clipRel);
            Assert.Equal(session.Id, clip.ParentId);
            Assert.False(clip.ParentInferred);
            Assert.Equal(session.Id, s.Service.Query(new LibraryQuery { Text = "2026_01_10_10_30_00" }, false).Items.Single().ParentId);
        }
    }
}
