using RePlays.Library;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace RePlays.Tests {
    // The query engine was made faster for a large library (E3.6b2b2f). It has to answer exactly as it did: here the new one is
    // held against the old one (ReferenceQueryEngine) on a varied library with a few thousand records and a few hundred queries
    public class LibraryQueryEngineParityTests {
        static readonly DateTime Epoch = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        static readonly TimeZoneInfo Minus3 = TimeZoneInfo.CreateCustomTimeZone("m3", TimeSpan.FromHours(-3), "m3", "m3");
        static readonly string[] Games = ["Valorant", "CS2", "Ação Final", "acao final", "Dota 2", "Élan", "Zeta", "Game With Spaces", "alpha", "Alpha"];
        static readonly string[] Words = ["boss", "final", "ace", "clutch", "ação", "Élan", "noite", "win"];
        static readonly string[] Tags = ["clutch", "ace", "fun", "Boss", "ação", "x"];

        static (List<MediaRecord> Records, List<LibraryRoot> Roots, List<LibraryAlbum> Albums) Library(int n, int seed) {
            var rng = new Random(seed);
            var roots = new List<LibraryRoot> {
                new() { Id = "main", Kind = RootKind.Library, State = RootState.Online },
                new() { Id = "ext", Kind = RootKind.External, State = RootState.Online },
                new() { Id = "gone", Kind = RootKind.External, State = RootState.Offline },
                // a second root with the id of the first: the first is the one an item has
                new() { Id = "ext", Kind = RootKind.Library, State = RootState.Offline },
            };
            string[] rootIds = ["main", "main", "main", "ext", "gone", "nobody", null];
            var records = new List<MediaRecord>();
            for (int i = 0; i < n; i++) {
                string game = Games[rng.Next(Games.Length)];
                var captured = Epoch.AddMinutes(-rng.Next(0, 60 * 24 * 900));
                // a few records share a date, and a few a title, so that the keys tie and the id decides
                if (rng.Next(10) == 0) captured = Epoch.AddDays(-rng.Next(40));
                var record = new MediaRecord {
                    Id = "id" + rng.Next(1000000).ToString("D7") + "-" + i,
                    RootId = rootIds[rng.Next(rootIds.Length)],
                    Rel = (rng.Next(12) == 0 ? "" : game + "/") + "file" + rng.Next(50) + (rng.Next(3) == 0 ? "-clp" : "-ses") + ".mp4",
                    Kind = (MediaKind)rng.Next(8),
                    KindOverride = rng.Next(8) == 0 ? (MediaKind)rng.Next(8) : null,
                    Game = rng.Next(5) == 0 ? game : null,
                    Title = rng.Next(3) == 0 ? Words[rng.Next(Words.Length)] + " " + Words[rng.Next(Words.Length)] : null,
                    Favorite = rng.Next(10) == 0,
                    CapturedAtUtc = captured,
                    SizeBytes = rng.Next(5) == 0 ? 1000 : rng.Next(1, 1 << 30),
                    DurationSec = rng.Next(4) == 0 ? null : rng.Next(3) == 0 ? 60 : rng.NextDouble() * 5000,
                    State = (ItemState)(rng.Next(40) switch { < 30 => 0, < 33 => 1, < 36 => 2, < 38 => 3, _ => 4 }),
                    Origin = (MediaOrigin)rng.Next(3),
                    SidecarIssue = rng.Next(50) == 0 ? "bad" : null,
                    ParentId = rng.Next(20) == 0 ? "p" : null,
                };
                int tags = rng.Next(4);
                for (int t = 0; t < tags; t++) record.Tags.Add(Tags[rng.Next(Tags.Length)]);
                records.Add(record);
            }
            // an item with a state that is not one of the five
            records.Add(new MediaRecord { Id = "odd", RootId = "main", Rel = "Valorant/odd-ses.mp4", Kind = (MediaKind)42, State = (ItemState)9, CapturedAtUtc = Epoch });
            var albums = new List<LibraryAlbum>();
            for (int a = 0; a < 6; a++) {
                var album = new LibraryAlbum { Id = "album" + a, Name = "Album " + Words[a], CreatedUtc = Epoch };
                for (int k = 0; k < n / 10; k++) album.MediaIds.Add(records[rng.Next(records.Count)].Id);
                albums.Add(album);
            }
            return (records, roots, albums);
        }

        static List<LibraryQuery> Queries(List<MediaRecord> records, int seed) {
            var rng = new Random(seed);
            var list = new List<LibraryQuery> { new(), new() { Limit = 0 }, new() { Unbounded = true }, new() { Limit = 100000 }, new() { Offset = -5 }, new() { Offset = int.MaxValue, Limit = 7 }, new() { Offset = 100, Limit = int.MaxValue } };
            string[] sorts = ["capturedAt", "size", "duration", "title", "game", "unknown", null];
            string[] dirs = ["asc", "desc", "ASC", null, "sideways"];
            string[] groups = ["none", "game", "day", "month", null];
            string[] texts = [null, "", "boss", "final boss", "ACAO", "élan", "tag:clutch", "game:\"Ação Final\"", "kind:clip", "kind:clip kind:session", "is:fav", "is:fav boss", "ace tag:fun", "album", "zzzz", "\"final boss\"", "tag:", "game:cs2 win"];
            string[] states = ["ok", "offline", "missing", "unreadable", "incoming", "OK", "9", "bogus"];
            string[] kinds = ["Session", "clip", "AutoClip", "screenshot", "Import", "42"];
            for (int i = 0; i < 400; i++) {
                var q = new LibraryQuery {
                    Text = texts[rng.Next(texts.Length)],
                    Sort = new LibrarySort { By = sorts[rng.Next(sorts.Length)], Dir = dirs[rng.Next(dirs.Length)] },
                    Group = groups[rng.Next(groups.Length)],
                    Offset = rng.Next(4) == 0 ? rng.Next(0, records.Count) : 0,
                    Limit = rng.Next(3) == 0 ? rng.Next(-3, 700) : 120,
                    FavoritesOnly = rng.Next(8) == 0,
                    RequestId = rng.Next(2) == 0 ? "r" + i : null,
                };
                if (rng.Next(3) == 0) q.Games = Enumerable.Range(0, rng.Next(1, 3)).Select(_ => Games[rng.Next(Games.Length)]).ToList();
                if (rng.Next(3) == 0) q.Kinds = Enumerable.Range(0, rng.Next(1, 3)).Select(_ => kinds[rng.Next(kinds.Length)]).ToList();
                if (rng.Next(4) == 0) q.Roots = Enumerable.Range(0, rng.Next(1, 3)).Select(_ => new[] { "main", "ext", "gone", "nobody" }[rng.Next(4)]).ToList();
                if (rng.Next(4) == 0) q.States = Enumerable.Range(0, rng.Next(0, 3)).Select(_ => states[rng.Next(states.Length)]).ToList();
                if (rng.Next(5) == 0) q.Tags = Enumerable.Range(0, rng.Next(1, 3)).Select(_ => Tags[rng.Next(Tags.Length)].ToUpperInvariant()).ToList();
                if (rng.Next(5) == 0) q.AlbumId = rng.Next(8) == 0 ? "nope" : "album" + rng.Next(6);
                if (rng.Next(3) == 0) q.From = Epoch.AddDays(-rng.Next(10, 600));
                if (rng.Next(3) == 0) q.To = Epoch.AddDays(-rng.Next(0, 300));
                if (rng.Next(10) == 0) q.From = DateTime.SpecifyKind(q.From ?? Epoch.AddDays(-200), DateTimeKind.Unspecified);
                list.Add(q);
            }
            return list;
        }

        static string Json(LibraryPage page) => JsonSerializer.Serialize(page, LibraryJson.Options);

        [Theory]
        [InlineData(1500, 1, "utc")]
        [InlineData(2500, 2, "minus3")]
        [InlineData(2000, 3, "local")]
        public void The_new_engine_answers_exactly_as_the_old_one_did(int n, int seed, string zoneName) {
            var zone = zoneName switch { "utc" => TimeZoneInfo.Utc, "minus3" => Minus3, _ => TimeZoneInfo.Local };
            var (records, roots, albums) = Library(n, seed);
            int compared = 0;
            foreach (var query in Queries(records, seed + 100)) {
                string expected = Json(ReferenceQueryEngine.Run(records, roots, albums, query, "Replays", 7, zone));
                string actual = Json(LibraryQueryEngine.Run(records, roots, albums, query, "Replays", 7, zone));
                Assert.Equal(expected, actual);
                compared++;
            }
            Assert.True(compared > 400);
        }

        [Fact]
        public void Without_albums_roots_or_a_query_the_answer_is_still_the_same() {
            var (records, _, _) = Library(300, 9);
            Assert.Equal(
                Json(ReferenceQueryEngine.Run(records, [], null, null, "Replays", 1, TimeZoneInfo.Utc)),
                Json(LibraryQueryEngine.Run(records, [], null, null, "Replays", 1, TimeZoneInfo.Utc)));
            Assert.Equal(
                Json(ReferenceQueryEngine.Run([], [], null, new LibraryQuery(), "Replays", 1, TimeZoneInfo.Utc)),
                Json(LibraryQueryEngine.Run([], [], null, new LibraryQuery(), "Replays", 1, TimeZoneInfo.Utc)));
        }

        [Fact]
        public void The_order_of_a_page_does_not_depend_on_the_order_the_records_come_in() {
            var (records, roots, albums) = Library(800, 5);
            var shuffled = records.OrderBy(r => r.Id.GetHashCode() ^ 0x5bd1e995).ToList();
            foreach (string by in new[] { "capturedAt", "size", "duration", "title", "game" }) {
                var q = new LibraryQuery { Sort = new LibrarySort { By = by, Dir = "asc" }, Limit = 500 };
                Assert.Equal(
                    Json(LibraryQueryEngine.Run(records, roots, albums, q, "Replays", 1, TimeZoneInfo.Utc)),
                    Json(LibraryQueryEngine.Run(shuffled, roots, albums, q, "Replays", 1, TimeZoneInfo.Utc)));
            }
        }
    }
}
