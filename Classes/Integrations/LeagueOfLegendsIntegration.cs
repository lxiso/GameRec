using RePlays.Highlights;
using RePlays.Services;
using RePlays.Utils;
using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Integrations {
    internal class LeagueOfLegendsIntegration : Integration {
        const string Address = "https://127.0.0.1:2999/liveclientdata/allgamedata";
        static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

        readonly CancellationTokenSource stop = new();
        readonly LeagueMatchTracker tracker = new();
        Task polling = Task.CompletedTask;
        bool unreadableLogged;

        // of the last match seen, null while there was none
        volatile LeagueReading latest;

        public override Task Start() {
            Logger.WriteLine("Starting League Of Legends integration");
            polling = Task.Run(Poll);
            return Task.CompletedTask;
        }

        // one question at a time: the next one waits for the answer, so an event is never seen twice
        async Task Poll() {
            // the game signs its own certificate, and this address never leaves the computer
            using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true, UseProxy = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            while (!stop.IsCancellationRequested) {
                try {
                    var askedAt = DateTime.Now;
                    string answer = await client.GetStringAsync(Address, stop.Token);
                    Process(answer, askedAt);
                }
                catch (HttpRequestException) { } // no match going on
                catch (OperationCanceledException) { } // stopping, or no answer in time
                catch (Exception e) {
                    Logger.WriteLine($"League Of Legends integration: {e.Message}");
                }
                try {
                    await Task.Delay(Interval, stop.Token);
                }
                catch (OperationCanceledException) { }
            }
        }

        void Process(string answer, DateTime observedAt) {
            var reading = LeagueLiveGame.Read(answer);
            if (reading == null) {
                // normal while a match loads. The text has the names of the players, so only its size is written
                if (!unreadableLogged) Logger.WriteLine($"League Of Legends: no stats of the player in the answer yet ({answer.Length} characters)");
                unreadableLogged = true;
                return;
            }
            unreadableLogged = false;
            latest = reading;

            var observation = tracker.Observe(reading);
            foreach (string anomaly in observation.Anomalies) Logger.WriteLine("League Of Legends anomaly: " + anomaly);
            // a group of auto highlights does not take events of the next match
            if (observation.NewMatch) HighlightService.SealOpenGroup();

            foreach (var type in observation.Events.GroupBy(e => e.Type)) {
                if (HighlightService.IsEnabledFor(HighlightGames.LeagueOfLegends, type.Key)) {
                    foreach (var ev in type) {
                        HighlightService.TryHandleEvent(HighlightGames.LeagueOfLegends, ev.Type, LeagueMatchTracker.EventId(observation.MatchSeq, ev.Type, ev.Counter), observedAt);
                    }
                }
                else {
                    BookmarkService.AddBookmark(new Bookmark { type = Enum.Parse<Bookmark.BookmarkType>(type.Key) }, observedAt);
                }
            }
            if (observation.JustEnded) HighlightService.SealOpenGroup();
        }

        public override async Task Shutdown() {
            Logger.WriteLine("Shutting down League Of Legends integration");
            stop.Cancel();
            await polling;
        }

        public void UpdateMetadataWithStats(string videoPath) {
            var stats = latest;
            if (stats == null) return; // no match in this recording: nothing to say of it
            Functions.UpdateMetadata(videoPath, metadata => {
                metadata.kills = stats.Stats.Kills;
                metadata.assists = stats.Stats.Assists;
                metadata.deaths = stats.Stats.Deaths;
                metadata.champion = stats.Champion;
                metadata.win = stats.Win;
            });
        }
    }
}
