using RePlays.Library;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace RePlays.Tests {
    public class LibraryQueryEngineTests {
        static readonly TimeZoneInfo Minus3 = TimeZoneInfo.CreateCustomTimeZone("m3", TimeSpan.FromHours(-3), "m3", "m3");
        static readonly LibraryRoot Main = new() { Id = "main", Kind = RootKind.Library, State = RootState.Online };

        static MediaRecord Rec(string id, string rel, DateTime utc, long size = 100, MediaKind kind = MediaKind.Session, string title = null,
            bool fav = false, string[] tags = null, string root = "main", ItemState state = ItemState.Ok, double? duration = null) => new() {
                Id = id, RootId = root, Rel = rel, Kind = kind, CapturedAtUtc = utc, SizeBytes = size, Title = title, Favorite = fav,
                Tags = (tags ?? []).ToList(), State = state, DurationSec = duration,
            };

        static List<MediaRecord> Library() => [
            Rec("a1", "Valorant/2026_01_10-ses.mp4", new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc), 500, title: "Clutch da noite", fav: true, tags: ["clutch", "ace"], duration: 1800),
            Rec("a2", "Valorant/2026_01_11-clp.mp4", new DateTime(2026, 1, 11, 12, 0, 0, DateTimeKind.Utc), 50, MediaKind.Clip, tags: ["clutch"], duration: 30),
            Rec("a3", "CS2/ação-final-ses.mp4", new DateTime(2026, 2, 3, 12, 0, 0, DateTimeKind.Utc), 900, duration: 2400),
            Rec("a4", "CS2/other-shot.png", new DateTime(2026, 2, 4, 12, 0, 0, DateTimeKind.Utc), 10, MediaKind.Screenshot),
            Rec("a5", "Valorant/gone-ses.mp4", new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc), 70, state: ItemState.Missing),
            Rec("a6", "Folder/ext-ses.mp4", new DateTime(2025, 12, 31, 23, 0, 0, DateTimeKind.Utc), 300, MediaKind.Import, root: "ext"),
        ];

        static LibraryPage Run(IEnumerable<MediaRecord> records, LibraryQuery query, IEnumerable<LibraryRoot> roots = null, IEnumerable<LibraryAlbum> albums = null) =>
            LibraryQueryEngine.Run(records, roots ?? [Main, new LibraryRoot { Id = "ext", Kind = RootKind.External, State = RootState.Online }], albums, query, "Plays", 7, Minus3);

        static string[] Ids(LibraryPage page) => page.Items.Select(i => i.Id).ToArray();

        // ---- by id

        [Fact]
        public void The_media_of_a_project_are_asked_by_id_and_the_ones_that_are_gone_are_told_as_gone() {
            var query = JsonSerializer.Deserialize<LibraryQuery>("""{"requestId":"r","ids":["a5","a1","nobody"],"states":["ok","missing"],"limit":500}""", LibraryJson.Options);
            var page = Run(Library(), query);
            Assert.Equal(["a1", "a5"], Ids(page).OrderBy(x => x));
            Assert.Equal("missing", page.Items.Single(i => i.Id == "a5").State);
            // no ids asked for is none, not all
            Assert.Empty(Run(Library(), new LibraryQuery { Ids = [] }).Items);
        }

        // ---- text

        [Theory]
        [InlineData("acao", new[] { "a3" })]
        [InlineData("AÇÃO", new[] { "a3" })]
        [InlineData("clutch", new[] { "a1", "a2" })]
        [InlineData("clutch noite", new[] { "a1" })]
        [InlineData("noite clutch", new[] { "a1" })]
        [InlineData("valorant ace", new[] { "a1" })]
        [InlineData("ses.mp4 cs2", new[] { "a3" })]
        [InlineData("nothing", new string[0])]
        public void Words_match_case_and_accent_blind_in_the_title_game_name_and_tags_and_all_must_match(string text, string[] expected) {
            var page = Run(Library(), new LibraryQuery { Text = text, Sort = new LibrarySort { By = "size", Dir = "asc" } });
            Assert.Equal(expected.OrderBy(x => x), Ids(page).OrderBy(x => x));
        }

        [Theory]
        [InlineData("tag:ace", new[] { "a1" })]
        [InlineData("tag:clu", new[] { "a1", "a2" })]
        [InlineData("tag:clutch tag:ace", new[] { "a1" })]
        [InlineData("game:valorant", new[] { "a1", "a2" })]
        [InlineData("game:\"CS2\"", new[] { "a3", "a4" })]
        [InlineData("kind:clip", new[] { "a2" })]
        [InlineData("kind:clip kind:screenshot", new[] { "a2", "a4" })]
        [InlineData("is:fav", new[] { "a1" })]
        [InlineData("is:fav tag:clutch", new[] { "a1" })]
        [InlineData("kind:import", new[] { "a6" })]
        public void The_operators_are_tag_game_kind_and_is_fav(string text, string[] expected) {
            var page = Run(Library(), new LibraryQuery { Text = text });
            Assert.Equal(expected.OrderBy(x => x), Ids(page).OrderBy(x => x));
        }

        [Fact]
        public void A_quoted_game_with_spaces_is_one_token_and_an_unknown_operator_is_a_word() {
            var records = new List<MediaRecord> {
                Rec("b1", "Counter Strike/x-ses.mp4", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
                Rec("b2", "Counter/x-ses.mp4", new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc)),
                Rec("b3", "Misc/note:colon-ses.mp4", new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc)),
            };
            Assert.Equal(["b1"], Ids(Run(records, new LibraryQuery { Text = "game:\"Counter Strike\"" })));
            Assert.Equal(["b3"], Ids(Run(records, new LibraryQuery { Text = "note:colon" })));
            Assert.Equal(["b1", "b2", "b3"], Ids(Run(records, new LibraryQuery { Text = "   ", Sort = new LibrarySort { By = "capturedAt", Dir = "asc" } })));
        }

        [Fact]
        public void The_title_replaces_the_name_in_the_sort_and_the_name_is_still_searched() {
            var records = new List<MediaRecord> {
                Rec("t1", "G/zzz-ses.mp4", DateTime.UtcNow, title: "Alpha"),
                Rec("t2", "G/bbb-ses.mp4", DateTime.UtcNow, title: null),
            };
            Assert.Equal(["t1", "t2"], Ids(Run(records, new LibraryQuery { Sort = new LibrarySort { By = "title", Dir = "asc" } })));
            Assert.Equal(["t1"], Ids(Run(records, new LibraryQuery { Text = "zzz" })));
        }

        // ---- filters

        [Fact]
        public void Filters_combine_with_and_between_groups_and_or_inside_one() {
            var q = new LibraryQuery { Games = ["Valorant", "CS2"], Kinds = ["Session", "Clip"] };
            Assert.Equal(["a1", "a2", "a3"], Ids(Run(Library(), q)).OrderBy(x => x));
            q.FavoritesOnly = true;
            Assert.Equal(["a1"], Ids(Run(Library(), q)));
        }

        [Fact]
        public void Roots_and_tags_filters() {
            Assert.Equal(["a6"], Ids(Run(Library(), new LibraryQuery { Roots = ["ext"] })));
            Assert.Equal(["a1"], Ids(Run(Library(), new LibraryQuery { Tags = ["clutch", "ACE"] })));
        }

        [Fact]
        public void Missing_is_hidden_by_default_and_shown_when_asked_for() {
            Assert.DoesNotContain("a5", Ids(Run(Library(), new LibraryQuery())));
            Assert.Equal(["a5"], Ids(Run(Library(), new LibraryQuery { States = ["missing"] })));
        }

        [Fact]
        public void Items_of_an_offline_root_are_shown_with_the_offline_state_and_badge() {
            var roots = new[] { Main, new LibraryRoot { Id = "ext", Kind = RootKind.External, State = RootState.Offline } };
            var page = Run(Library(), new LibraryQuery { Roots = ["ext"] }, roots);
            var item = Assert.Single(page.Items);
            Assert.Equal("offline", item.State);
            Assert.Contains("offline", item.Badges);
            Assert.Contains("external", item.Badges);
            Assert.True(item.External);
            // and they can be asked for as what they are
            Assert.Equal(["a6"], Ids(Run(Library(), new LibraryQuery { States = ["offline"] }, roots)));
            Assert.DoesNotContain("a6", Ids(Run(Library(), new LibraryQuery { States = ["ok"] }, roots)));
        }

        // ---- order

        [Theory]
        [InlineData("capturedAt", "desc", new[] { "a4", "a3", "a2", "a1", "a6" })]
        [InlineData("capturedAt", "asc", new[] { "a6", "a1", "a2", "a3", "a4" })]
        [InlineData("size", "desc", new[] { "a3", "a1", "a6", "a2", "a4" })]
        [InlineData("size", "asc", new[] { "a4", "a2", "a6", "a1", "a3" })]
        [InlineData("duration", "desc", new[] { "a3", "a1", "a2", "a4", "a6" })]
        [InlineData("game", "asc", new[] { "a3", "a4", "a6", "a1", "a2" })]
        public void Sorts_by_the_key_and_the_direction(string by, string dir, string[] expected) {
            Assert.Equal(expected, Ids(Run(Library(), new LibraryQuery { Sort = new LibrarySort { By = by, Dir = dir } })));
        }

        [Fact]
        public void Equal_keys_are_ordered_by_id_so_two_calls_agree() {
            var same = new DateTime(2026, 5, 5, 0, 0, 0, DateTimeKind.Utc);
            var records = new[] { "k", "c", "x", "a", "m" }.Select(id => Rec(id, "G/" + id + "-ses.mp4", same, 10)).ToList();
            var first = Ids(Run(records, new LibraryQuery { Sort = new LibrarySort { By = "size", Dir = "desc" } }));
            Assert.Equal(["a", "c", "k", "m", "x"], first);
            records.Reverse();
            Assert.Equal(first, Ids(Run(records, new LibraryQuery { Sort = new LibrarySort { By = "size", Dir = "desc" } })));
        }

        // ---- dates and the timeline

        [Fact]
        public void The_timeline_counts_months_in_the_local_zone_not_in_utc() {
            // 2026-01-01 01:00 UTC is still the 31st of December in a zone three hours behind
            var records = new List<MediaRecord> {
                Rec("d1", "G/a-ses.mp4", new DateTime(2026, 1, 1, 1, 0, 0, DateTimeKind.Utc)),
                Rec("d2", "G/b-ses.mp4", new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc)),
            };
            var page = Run(records, new LibraryQuery());
            Assert.Equal(1, page.Facets.Years["2025"]["12"]);
            Assert.Equal(1, page.Facets.Years["2026"]["1"]);
        }

        [Fact]
        public void The_facets_ignore_the_date_filter_so_other_months_stay_visible_but_obey_the_other_filters() {
            var query = new LibraryQuery { From = new DateTime(2026, 2, 1, 3, 0, 0, DateTimeKind.Utc), To = new DateTime(2026, 3, 1, 3, 0, 0, DateTimeKind.Utc), Games = ["Valorant", "CS2"] };
            var page = Run(Library(), query);
            Assert.Equal(["a3", "a4"], Ids(page).OrderBy(x => x));
            Assert.Equal(2, page.Total);
            // January still shows, with the two Valorant items, though only February is selected
            Assert.Equal(2, page.Facets.Years["2026"]["1"]);
            Assert.Equal(2, page.Facets.Years["2026"]["2"]);
            // the import (another game, not asked for) is not counted
            Assert.False(page.Facets.Years.ContainsKey("2025"));
        }

        [Fact]
        public void The_date_range_includes_from_and_excludes_to() {
            var at = new DateTime(2026, 1, 10, 12, 0, 0, DateTimeKind.Utc);
            Assert.Contains("a1", Ids(Run(Library(), new LibraryQuery { From = at })));
            Assert.DoesNotContain("a1", Ids(Run(Library(), new LibraryQuery { To = at })));
        }

        [Fact]
        public void Months_come_in_calendar_order() {
            var records = new[] { 12, 2, 10, 1 }.Select(m => Rec("m" + m, "G/" + m + "-ses.mp4", new DateTime(2026, m, 15, 12, 0, 0, DateTimeKind.Utc))).ToList();
            var page = Run(records, new LibraryQuery());
            Assert.Equal(["1", "2", "10", "12"], page.Facets.Years["2026"].Keys);
        }

        // ---- pages, totals, groups

        [Fact]
        public void A_page_is_a_window_and_the_total_and_the_totals_are_of_everything_that_matches() {
            var records = Enumerable.Range(0, 250).Select(i => Rec("i" + i.ToString("D3"), "G/" + i + "-ses.mp4", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(i), i + 1)).ToList();
            var page = Run(records, new LibraryQuery { Offset = 100, Limit = 50, Sort = new LibrarySort { By = "capturedAt", Dir = "asc" } });
            Assert.Equal(50, page.Items.Count);
            Assert.Equal("i100", page.Items[0].Id);
            Assert.Equal(250, page.Total);
            Assert.Equal(250, page.Totals.Count);
            Assert.Equal(Enumerable.Range(1, 250).Sum(), page.Totals.Bytes);
            Assert.Equal(7, page.Revision);
            Assert.Empty(Run(records, new LibraryQuery { Offset = 1000 }).Items);
        }

        [Theory]
        [InlineData(0, 120)]
        [InlineData(-5, 120)]
        [InlineData(100000, 500)]
        public void The_page_size_is_kept_in_bounds(int asked, int expected) {
            var records = Enumerable.Range(0, 700).Select(i => Rec("i" + i, "G/" + i + "-ses.mp4", DateTime.UtcNow)).ToList();
            Assert.Equal(expected, Run(records, new LibraryQuery { Limit = asked }).Items.Count);
        }

        [Fact]
        public void The_request_id_comes_back_so_the_interface_can_drop_an_old_answer() {
            Assert.Equal("r-42", Run(Library(), new LibraryQuery { RequestId = "r-42" }).RequestId);
        }

        [Fact]
        public void Groups_are_labelled_by_game_day_or_month_in_the_local_zone() {
            var items = Run(Library(), new LibraryQuery { Group = "month", Sort = new LibrarySort { By = "capturedAt", Dir = "asc" } }).Items;
            Assert.Equal("2025-12", items[0].Group);
            Assert.Equal("2026-01", items[1].Group);
            Assert.Equal("Valorant", Run(Library(), new LibraryQuery { Group = "game", Sort = new LibrarySort { By = "capturedAt", Dir = "asc" } }).Items[1].Group);
            Assert.Equal("2026-01-10", Run(Library(), new LibraryQuery { Group = "day", Sort = new LibrarySort { By = "capturedAt", Dir = "asc" } }).Items[1].Group);
            Assert.Null(Run(Library(), new LibraryQuery()).Items[0].Group);
        }

        // ---- albums

        [Fact]
        public void An_album_filters_and_its_name_is_searched_and_counted_on_the_item() {
            var albums = new[] { new LibraryAlbum { Id = "al1", Name = "Melhores de 2026", MediaIds = ["a1", "a3"] }, new LibraryAlbum { Id = "al2", Name = "Outro", MediaIds = ["a1"] } };
            Assert.Equal(["a1", "a3"], Ids(Run(Library(), new LibraryQuery { AlbumId = "al1", Sort = new LibrarySort { By = "size", Dir = "asc" } }, null, albums)).OrderBy(x => x));
            Assert.Equal(["a1", "a3"], Ids(Run(Library(), new LibraryQuery { Text = "melhores" }, null, albums)).OrderBy(x => x));
            Assert.Equal(2, Run(Library(), new LibraryQuery { Text = "melhores" }, null, albums).Items.Single(i => i.Id == "a1").InAlbums);
            Assert.Empty(Run(Library(), new LibraryQuery { AlbumId = "nope" }, null, albums).Items);
        }

        [Fact]
        public void The_dto_carries_what_the_cards_need() {
            var dto = Run(Library(), new LibraryQuery { Text = "noite" }).Items.Single();
            Assert.Equal("a1", dto.Id);
            Assert.Equal("Session", dto.Kind);
            Assert.Equal("Valorant", dto.Game);
            Assert.Equal("2026_01_10-ses.mp4", dto.FileName);
            Assert.True(dto.Favorite);
            Assert.Equal(["clutch", "ace"], dto.Tags);
            Assert.Equal(1800, dto.DurationSec);
            Assert.Equal(DateTimeKind.Utc, dto.CapturedAt.Kind);
            Assert.Contains("favorite", dto.Badges);
        }
    }
}
