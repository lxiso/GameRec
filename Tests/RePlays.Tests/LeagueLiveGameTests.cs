using RePlays.Highlights;
using RePlays.Integrations;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    public class LeagueLiveGameTests {
        // the shape of the sample Riot publishes (liveclientdata_sample.json), cut to what is read
        static string Answer(string active = "\"summonerName\": \"Riot Tuxedo\"", string player = "\"summonerName\": \"Riot Tuxedo\"",
            int k = 0, int a = 0, int d = 0, string events = "{\"EventID\":0,\"EventName\":\"GameStart\",\"EventTime\":0.0}", double time = 60) => $$"""
            { "activePlayer": { {{active}}, "level": 1 },
              "allPlayers": [
                { "summonerName": "Other", "riotId": "Other#1", "rawChampionName": "game_character_displayname_Ashe", "scores": { "kills": 9, "assists": 9, "deaths": 9 } },
                { {{player}}, "rawChampionName": "game_character_displayname_FiddleSticks", "scores": { "assists": {{a}}, "creepScore": 0, "deaths": {{d}}, "kills": {{k}}, "wardScore": 0.0 } } ],
              "events": { "Events": [ {{events}} ] },
              "gameData": { "gameMode": "CLASSIC", "gameTime": {{time.ToString(System.Globalization.CultureInfo.InvariantCulture)}} } }
            """;

        [Fact]
        public void The_stats_of_the_player_are_read_from_the_published_sample() {
            var r = LeagueLiveGame.Read(Answer(k: 3, a: 2, d: 1));
            Assert.Equal(new Cs2Stats(3, 2, 1), r.Stats);
            Assert.Equal("Fiddlesticks", r.Champion);
            Assert.False(r.Ended);
            Assert.Null(r.Win);
            Assert.Equal(60, r.GameTime);
        }

        [Fact]
        public void The_riot_id_tells_apart_players_of_the_same_name() {
            var r = LeagueLiveGame.Read(Answer("\"riotId\": \"Me#BR1\", \"summonerName\": \"Other\"", "\"riotId\": \"Me#BR1\", \"summonerName\": \"Me\"", k: 4));
            Assert.Equal(4, r.Stats.Kills);
        }

        [Fact]
        public void An_empty_riot_id_falls_back_to_the_name() {
            Assert.Equal(2, LeagueLiveGame.Read(Answer("\"riotId\": \"\", \"summonerName\": \"Me\"", "\"riotId\": \"\", \"summonerName\": \"Me\"", k: 2)).Stats.Kills);
        }

        [Theory]
        [InlineData("Win", true)]
        [InlineData("Lose", false)]
        [InlineData("Other", null)]
        public void The_end_of_the_match_tells_the_result(string result, bool? win) {
            var r = LeagueLiveGame.Read(Answer(events: "{\"EventName\":\"GameStart\"},{\"EventName\":\"GameEnd\",\"Result\":\"" + result + "\"}"));
            Assert.True(r.Ended);
            Assert.Equal(win, r.Win);
        }

        [Theory]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("not json")]
        [InlineData("[]")]
        [InlineData("{}")]
        [InlineData("{\"events\":{\"Events\":[]}}")]
        [InlineData("{\"events\":{\"Events\":[{\"EventName\":\"GameStart\"}]},\"activePlayer\":{\"error\":\"Spectator mode\"},\"allPlayers\":[{\"summonerName\":\"x\"}]}")]
        [InlineData("{\"events\":{\"Events\":[{\"EventName\":\"GameStart\"}]},\"activePlayer\":{\"summonerName\":\"x\"},\"allPlayers\":[{\"summonerName\":\"x\",\"scores\":{\"kills\":\"a\"}}]}")]
        [InlineData("{\"events\":{\"Events\":[{\"EventName\":\"GameStart\"}]},\"activePlayer\":{\"summonerName\":\"x\"},\"allPlayers\":[{\"summonerName\":\"x\",\"scores\":{\"kills\":1.5,\"assists\":0,\"deaths\":0}}]}")]
        public void An_answer_that_is_not_the_expected_one_is_no_reading_and_no_failure(string json) {
            Assert.Null(LeagueLiveGame.Read(json));
        }

        static LeagueReading R(double time, int k, int a = 0, int d = 0, bool ended = false) => new(time, new Cs2Stats(k, a, d), "Ashe", ended, null);
        static string[] Ids(LeagueObservation o) => o.Events.Select(e => LeagueMatchTracker.EventId(o.MatchSeq, e.Type, e.Counter)).ToArray();

        [Fact]
        public void A_recording_that_begins_in_the_middle_of_a_match_has_no_event_for_what_came_before() {
            var t = new LeagueMatchTracker();
            Assert.Empty(t.Observe(R(900, 7, 3, 2)).Events);
            Assert.Equal(new[] { "lol:m0:Kill#8" }, Ids(t.Observe(R(901, 8, 3, 2))));
        }

        [Fact]
        public void Every_point_is_one_event_and_the_same_answer_twice_is_none() {
            var t = new LeagueMatchTracker();
            t.Observe(R(1, 0));
            Assert.Equal(new[] { "lol:m0:Kill#1", "lol:m0:Kill#2", "lol:m0:Assist#1", "lol:m0:Death#1" }, Ids(t.Observe(R(2, 2, 1, 1))));
            Assert.Empty(t.Observe(R(3, 2, 1, 1)).Events);
        }

        [Fact]
        public void The_next_match_starts_over_without_events_and_with_other_ids() {
            var t = new LeagueMatchTracker();
            t.Observe(R(1700, 5, 1, 4));
            Assert.True(t.Observe(R(1800, 5, 1, 4, ended: true)).JustEnded);
            var next = t.Observe(R(2, 0));
            Assert.True(next.NewMatch);
            Assert.Empty(next.Events);
            Assert.Equal(new[] { "lol:m1:Kill#1" }, Ids(t.Observe(R(300, 1))));
        }

        [Fact]
        public void A_next_match_with_the_same_numbers_is_told_by_its_clock() {
            var t = new LeagueMatchTracker();
            t.Observe(R(1800, 0));
            Assert.True(t.Observe(R(400, 1)).NewMatch);
            Assert.False(t.Observe(R(399, 1)).NewMatch);
        }

        [Fact]
        public void A_jump_no_match_can_have_is_an_anomaly_and_no_event() {
            var t = new LeagueMatchTracker();
            t.Observe(R(1, 0));
            var o = t.Observe(R(2, 500));
            Assert.Empty(o.Events);
            Assert.Single(o.Anomalies);
        }

        [Fact]
        public void The_auto_highlights_have_the_game_and_it_is_off() {
            var game = new HighlightSettings().GetGame(HighlightGames.LeagueOfLegends);
            Assert.False(game.enabled);
        }
    }
}
