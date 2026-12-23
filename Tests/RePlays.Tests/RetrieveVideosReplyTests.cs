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

        [Theory]
        [InlineData(null)]
        [InlineData("rv1")]
        [InlineData("q7_a-B")]
        [InlineData("0123456789012345678901234567890123456789012345678901234567890123")]
        public void An_id_of_one_to_64_plain_characters_is_taken_and_so_is_none(string id) {
            Assert.True(VideoList.IsValidRequestId(id));
        }

        [Theory]
        [InlineData("")]
        [InlineData("01234567890123456789012345678901234567890123456789012345678901234")]
        [InlineData("rv 1")]
        [InlineData("rv1\n")]
        [InlineData("rv1\r\n")]
        [InlineData("rv.1")]
        [InlineData("rv\"1")]
        [InlineData("<script>")]
        [InlineData("..\\x")]
        [InlineData("ação")]
        [InlineData("rv١")]
        public void An_id_that_is_empty_too_long_or_not_plain_ASCII_is_turned_down(string id) {
            Assert.False(VideoList.IsValidRequestId(id));
        }

        [Fact]
        public void An_id_of_a_megabyte_is_turned_down_without_being_echoed() {
            Assert.False(VideoList.IsValidRequestId(new string('a', 1_000_000)));
        }

        [Fact]
        public void The_revision_goes_up_with_each_reading_and_travels_with_the_list() {
            long a = VideoList.NextRevision();
            long b = VideoList.NextRevision();
            Assert.True(b > a);
            var list = Sample();
            list.revision = b;
            Assert.Equal(b, JsonDocument.Parse(list.ToJson("rv1")).RootElement.GetProperty("revision").GetInt64());
            Assert.Equal(b, JsonDocument.Parse(list.ToJson()).RootElement.GetProperty("revision").GetInt64());
        }

        [Fact]
        public void A_list_that_was_not_numbered_sends_no_revision() {
            Assert.False(JsonDocument.Parse(Sample().ToJson()).RootElement.TryGetProperty("revision", out _));
        }
    }
}
