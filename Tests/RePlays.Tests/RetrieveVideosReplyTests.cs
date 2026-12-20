using RePlays.Utils;
using System.Collections.Generic;
using System.Text.Json;
using Xunit;

namespace RePlays.Tests {
    public class RetrieveVideosReplyTests {
        static VideoList Sample() => new() {
            game = "All Games",
            games = new List<string> { "G" },
            sortBy = "Latest",
            sessions = new List<Video>(),
            clips = new List<Video>(),
            screenshots = new List<Video>(),
            corrupted = new List<Video>(),
        };

        [Fact]
        public void The_reply_repeats_the_id_of_the_request_and_keeps_the_lists() {
            var root = JsonDocument.Parse(Sample().ToJson("rv7")).RootElement;
            Assert.Equal("rv7", root.GetProperty("requestId").GetString());
            Assert.Equal("All Games", root.GetProperty("game").GetString());
            Assert.Equal("Latest", root.GetProperty("sortBy").GetString());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("clips").ValueKind);
        }

        [Fact]
        public void A_list_the_host_pushes_by_itself_carries_no_id() {
            Assert.False(JsonDocument.Parse(Sample().ToJson()).RootElement.TryGetProperty("requestId", out _));
            Assert.False(JsonDocument.Parse(Sample().ToJson("")).RootElement.TryGetProperty("requestId", out _));
        }
    }
}
