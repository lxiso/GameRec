using RePlays.Library;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace RePlays.Tests {
    public class LibraryServiceTests {
        sealed class Clock {
            public DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        }

        static (LibraryService service, Clock clock) Make(ListingHarness h) {
            var clock = new Clock();
            return (new LibraryService(h.Facade, h.Services, () => clock.Now), clock);
        }

        [Fact]
        public void A_page_comes_with_the_picture_the_folder_and_the_metadata_of_each_item() {
            using var h = new ListingHarness();
            h.Populate();
            h.Indexed("All Games", "Latest"); // the listing makes the pictures
            var (service, _) = Make(h);
            var page = service.Query(new LibraryQuery { Text = "valorant", Kinds = ["Session"], Sort = new LibrarySort { By = "size", Dir = "desc" } }, isRePlaysWebView: false);
            Assert.Equal(2, page.Total);
            var first = page.Items[0];
            Assert.Equal("http://media", first.Folder);
            Assert.EndsWith(".jpg", first.Thumbnail);
            Assert.NotNull(first.Metadata);
            Assert.Equal("file://root", service.Query(new LibraryQuery { Text = "valorant" }, true).Items[0].Folder);
        }

        [Fact]
        public void An_item_whose_picture_is_not_made_has_none_and_nothing_is_made_by_a_query() {
            using var h = new ListingHarness();
            h.Populate();
            var (service, _) = Make(h);
            int made = h.Thumbs.Made;
            int probes = h.Probe.DurationCalls;
            var page = service.Query(new LibraryQuery { Limit = 500 }, false);
            Assert.All(page.Items, i => Assert.Null(i.Thumbnail));
            Assert.Equal(made, h.Thumbs.Made);
            Assert.Equal(probes, h.Probe.DurationCalls); // a query never probes
        }

        [Fact]
        public void The_disk_is_not_scanned_again_within_the_time_a_search_box_needs_and_is_when_something_changed() {
            using var h = new ListingHarness();
            h.Populate();
            var (service, clock) = Make(h);
            int before = service.Query(new LibraryQuery(), false).Total;

            h.Add("Valorant/2026_07_07_10_00_00-ses.mp4", 42, new DateTime(2026, 7, 7, 10, 0, 0, DateTimeKind.Local), duration: 3);
            clock.Now += TimeSpan.FromSeconds(2);
            Assert.Equal(before, service.Query(new LibraryQuery(), false).Total);

            service.Changed();
            Assert.Equal(before + 1, service.Query(new LibraryQuery(), false).Total);

            h.Add("Valorant/2026_07_08_10_00_00-ses.mp4", 43, new DateTime(2026, 7, 8, 10, 0, 0, DateTimeKind.Local), duration: 3);
            clock.Now += LibraryService.RefreshAfter + TimeSpan.FromSeconds(1);
            Assert.Equal(before + 2, service.Query(new LibraryQuery(), false).Total);
        }

        [Fact]
        public void The_request_id_and_revision_come_back() {
            using var h = new ListingHarness();
            h.Populate();
            var (service, _) = Make(h);
            var page = service.Query(new LibraryQuery { RequestId = "abc" }, false);
            Assert.Equal("abc", page.RequestId);
            Assert.Equal(h.Facade.Store.Revision, page.Revision);
            Assert.True(page.Revision > 0);
        }

        [Fact]
        public void The_message_the_interface_sends_is_read_and_the_page_goes_back_in_camel_case() {
            const string sent = "{\"requestId\":\"r1\",\"text\":\"tag:x \\\"a b\\\"\",\"games\":[\"CS2\"],\"favoritesOnly\":true,\"sort\":{\"by\":\"size\",\"dir\":\"asc\"},\"from\":\"2026-01-01T00:00:00Z\",\"to\":\"2026-02-01T00:00:00Z\",\"offset\":5,\"limit\":10,\"group\":\"month\"}";
            var query = JsonSerializer.Deserialize<LibraryQuery>(sent, LibraryJson.Options);
            Assert.Equal("r1", query.RequestId);
            Assert.Equal("tag:x \"a b\"", query.Text);
            Assert.Equal(["CS2"], query.Games);
            Assert.True(query.FavoritesOnly);
            Assert.Equal("size", query.Sort.By);
            Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), query.From?.ToUniversalTime());
            Assert.Equal(5, query.Offset);
            Assert.Equal("month", query.Group);

            using var h = new ListingHarness();
            h.Populate();
            var (service, _) = Make(h);
            string json = LibraryService.Serialize(service.Query(new LibraryQuery { Limit = 2 }, false));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.True(root.TryGetProperty("items", out var items));
            Assert.True(root.TryGetProperty("total", out _));
            Assert.True(root.TryGetProperty("facets", out var facets));
            Assert.True(facets.TryGetProperty("years", out _));
            Assert.True(items[0].TryGetProperty("capturedAt", out _));
            Assert.Equal("session", items[0].GetProperty("kind").GetString()?.ToLowerInvariant());
        }

        // ---- albums are part of the state

        [Fact]
        public void Albums_survive_a_restart_and_what_is_handed_out_is_a_copy() {
            using var box = new LibraryFixture(withFiles: false);
            var store = box.NewStore();
            store.Load();
            var album = new LibraryAlbum { Id = "al1", Name = "Best", CreatedUtc = LibraryFixture.Now, MediaIds = ["a", "b"] };
            store.Apply(JournalOp.ForAlbum(album));
            album.MediaIds.Add("hacked");
            store.Albums[0].MediaIds.Add("also hacked");
            Assert.Equal(["a", "b"], store.Albums[0].MediaIds);

            Assert.True(store.Compact());
            store.Apply(JournalOp.ForAlbum(new LibraryAlbum { Id = "al2", Name = "Other" }));
            store.Apply(JournalOp.RemoveAlbumOp("al1"));
            var again = box.NewStore();
            again.Load();
            Assert.Equal(["al2"], again.Albums.Select(a => a.Id).ToArray());
        }
    }
}
