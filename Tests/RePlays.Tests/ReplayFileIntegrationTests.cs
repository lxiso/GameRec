using RePlays.Integrations;
using System;
using System.Linq;
using System.Text;
using Xunit;

namespace RePlays.Tests {
    public class ReplayFileIntegrationTests {
        static string Event(string by, string victim, int at) {
            string data = Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"a1":"x","b2":"{{by}}","c3":7,"d4":"{{victim}}"}"""));
            return $$"""junk{"id":"1","group":"g","time1":{{at}},"time2":0,"data":"{{data}}"}zz""";
        }

        [Fact]
        public void A_pubg_match_and_its_events_are_read_past_the_bytes_around_them() {
            Assert.Equal(new PubgMatch(1700000000000, "Me"), PubgDemo.ReadMatch("\u0001\u0002{\"Timestamp\":1700000000000,\"RecordUserNickName\":\"Me\"}\u0000"));
            Assert.Equal(new PubgEvent("Me", "Foe", 1500), PubgDemo.ReadEvent(Event("Me", "Foe", 1500)));
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("}{")]
        [InlineData("{\"Timestamp\":17")]
        [InlineData("{}")]
        [InlineData("{\"time1\":1,\"data\":\"not base64!\"}")]
        [InlineData("{\"time1\":1,\"data\":null}")]
        [InlineData("{\"time1\":1,\"data\":\"e30=\"}")]
        [InlineData("{\"Timestamp\":1,\"RecordUserNickName\":\"\"}")]
        public void Half_written_or_strange_pubg_files_are_nothing_and_no_failure(string text) {
            Assert.Null(PubgDemo.ReadMatch(text));
            Assert.Null(PubgDemo.ReadEvent(text));
        }

        [Fact]
        public void Who_was_knocked_down_is_not_counted_again_at_the_kill() {
            var match = new PubgMatch(1700000000000, "Me");
            var start = DateTimeOffset.FromUnixTimeMilliseconds(1700000000000).LocalDateTime;
            var moments = PubgDemo.Moments(match,
                [new("Me", "A", 1000), new("Other", "B", 2000), new("Me", "Me", 3000)],
                [new("Me", "A", 9000), new("Me", "B", 5000), new("Other", "Me", 10000)]);
            Assert.Equal(new[] { start.AddSeconds(1), start.AddSeconds(5) }, moments);
        }

        static string Round(string feed, int type = 2, string profile = "p1") => $$"""
            { "timestamp": "2023-03-13T23:25:46Z", "matchType": { "name": "x", "id": {{type}} }, "recordingProfileID": "{{profile}}",
              "players": [ { "profileID": "p1", "username": "Me" }, { "profileID": "p2", "username": "Foe" }, { "username": "NoId" } ], "matchFeedback": {{feed}} }
            """;
        static string Kill(string by, string target, string seconds) =>
            $$"""{ "type": { "name": "Kill", "id": 0 }, "username": "{{by}}", "target": "{{target}}", "headshot": false, "time": "1:00", "timeInSeconds": {{seconds}} }""";

        [Fact]
        public void The_kills_and_deaths_of_a_siege_round_get_the_local_time_of_the_computer() {
            var events = SiegeMatch.Read($$"""{ "rounds": [ {{Round($"[{Kill("Me", "Foe", "200")},{Kill("Foe", "Me", "100.5")},{Kill("Foe", "NoId", "90")}]")}}, {{Round($"[{Kill("Me", "Foe", "190")}]", type: 1)}} ] }""", out int bad);
            var start = new DateTime(2023, 3, 13, 23, 25, 46);
            Assert.Equal(0, bad);
            Assert.Equal(new[] { new SiegeEvent(true, start.AddSeconds(25)), new SiegeEvent(false, start.AddSeconds(124.5)), new SiegeEvent(true, start.AddSeconds(5)) }, events);
            Assert.All(events, e => Assert.Equal(DateTimeKind.Unspecified, e.At.Kind));
        }

        [Fact]
        public void The_older_format_and_a_round_without_events_are_read() {
            string old = """[{ "type": "Kill", "username": "Me", "target": "Foe", "timeInSeconds": 200 }, { "type": "Other", "message": "Friendly Fire is now active", "timeInSeconds": 179 }]""";
            Assert.Single(SiegeMatch.Read($$"""{ "rounds": [ {{Round(old)}}, {{Round("null")}} ] }""", out int bad));
            Assert.Equal(0, bad);
        }

        [Fact]
        public void A_round_that_cannot_be_read_does_not_take_the_others_with_it() {
            var events = SiegeMatch.Read($$"""{ "rounds": [ { "timestamp": "x" }, {{Round("[]", profile: "")}}, {{Round($"[{Kill("Me", "Foe", "200")}]")}} ] }""", out int bad);
            Assert.Single(events);
            Assert.Equal(2, bad);
        }

        [Theory]
        [InlineData("")]
        [InlineData("null")]
        [InlineData("{}")]
        [InlineData("[1]")]
        public void What_is_not_a_siege_match_is_null(string json) {
            Assert.Null(SiegeMatch.Read(json, out _));
        }

        const string Vdf = """
            "libraryfolders"
            {
            	"0" { "path"		"C:\\Program Files (x86)\\Steam" "label" "" "totalsize" "359550" "apps" { "228980" "1" "240" "2" } }
            	"1" { "path"		"E:\\Empty" "label" "" }
            	"2" { "path"		"D:\\SteamLibrary" "apps" { "240" "359550" "359550"		"88" "730" "3" } }
            }
            """;

        [Fact]
        public void A_steam_game_is_found_wherever_it_is_in_the_list_of_its_library() {
            Assert.Equal(@"D:\SteamLibrary", SteamLibraries.FolderWith(Vdf, "359550"));
            Assert.Equal(@"C:\Program Files (x86)\Steam", SteamLibraries.FolderWith(Vdf, "228980"));
            Assert.Null(SteamLibraries.FolderWith(Vdf, "88"));
            Assert.Null(SteamLibraries.FolderWith("", "88"));
        }
    }
}
