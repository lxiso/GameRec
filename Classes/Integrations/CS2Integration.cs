using RePlays.Highlights;
using RePlays.Services;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Integrations {
    internal class CS2Integration : Integration {

        // the identity of the match and the events, from the updates in order (see Cs2MatchTracker)
        private Cs2MatchTracker tracker = new();
        private SemaphoreSlim semaphore = new SemaphoreSlim(1, 1);
        private HttpListener listener = new HttpListener();

        // the game reads the file when it starts. Not being able to put it there is no reason not to listen: it may be
        // there under another name, or the game may be running from a folder that cannot be told from its path
        private static void EnsureConfigFileIsInstalled() {
            string exe = RecordingService.GetCurrentSession()?.Exe;
            string target = Cs2ConfigPath.From(exe);
            if (target == null) {
                Logger.WriteLine($"Could not tell the CS2 folder from '{exe}', its config file was not installed");
                return;
            }
            try {
                if (File.Exists(target)) return;
                File.Copy(Functions.GetResourcesFolder() + "cs2.cfg", target);
                Logger.WriteLine("Installed the CS2 config file. The game reports its state from its next start on");
            }
            catch (Exception ex) {
                Logger.WriteLine($"Could not install the CS2 config file: {ex.Message}");
            }
        }

        private async Task HandleRequest(HttpListenerContext context) {
            HttpListenerRequest request = context.Request;
            HttpListenerResponse response = context.Response;

            if (request.HttpMethod == "POST") {
                // a post that cannot be read or lacks parts of the state is skipped: it must
                // never end the loop that keeps the listener running
                try {
                    var body = await ReadRequestBodyAsync(request);
                    ProcessState(DeserializeState(body), DateTime.Now);
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Ignored a CS2 game state update that could not be used: {ex.Message}");
                }

                try {
                    await WriteResponseAsync(response);
                }
                catch (Exception ex) {
                    Logger.WriteLine($"Could not answer the CS2 game state update: {ex.Message}");
                }
            }

            response.Close();
        }

        // the stats count only when the player themself is the one the state is about (not
        // when spectating) and the match is live; the tracker decides the rest
        private void ProcessState(State state, DateTime observedAt) {
            string phase = state?.Map?.Phase;
            Cs2Stats? stats = null;
            if (phase == "live" && state.Player?.MatchStats != null && state.Provider?.SteamId != null &&
                state.Player.SteamId == state.Provider.SteamId) {
                stats = ToStats(state.Player.MatchStats);
            }

            var observation = tracker.Observe(phase, stats);
            if (observation.Ignored) return;
            foreach (var anomaly in observation.Anomalies) Logger.WriteLine("CS2 game state anomaly: " + anomaly);

            // a group of auto highlights does not take events of the next phase or match
            if (observation.PhaseChanged || observation.NewMatch) HighlightService.SealOpenGroup();
            if (observation.Current == null) return;

            ReportEvents(observation, observedAt);
        }

        // an event of a game with auto highlights turned on goes to the HighlightService, one event
        // per point the counter went up. Everything else keeps being a single plain bookmark
        private void ReportEvents(Cs2Observation observation, DateTime observedAt) {
            var stats = observation.Current.Value;
            var previous = observation.Previous;
            string game = RecordingService.GetCurrentSession().GameTitle;

            ReportType(HighlightEventTypes.Kill, Bookmark.BookmarkType.Kill, stats.Kills > previous?.Kills, game, observation, observedAt);
            ReportType(HighlightEventTypes.Assist, Bookmark.BookmarkType.Assist, stats.Assists > previous?.Assists, game, observation, observedAt);
            ReportType(HighlightEventTypes.Death, Bookmark.BookmarkType.Death, stats.Deaths > previous?.Deaths, game, observation, observedAt);
        }

        private void ReportType(string type, Bookmark.BookmarkType bookmarkType, bool increased, string game, Cs2Observation observation, DateTime observedAt) {
            if (!increased) return;
            if (HighlightService.IsEnabledFor(game, type)) {
                foreach (var ev in observation.Events.Where(e => e.Type == type)) {
                    HighlightService.TryHandleEvent(game, type, Cs2StatDiff.EventId(observation.MatchSeq, type, ev.Counter), observedAt);
                }
                return;
            }
            BookmarkService.AddBookmark(new Bookmark { type = bookmarkType });
        }

        private static Cs2Stats ToStats(MatchStats stats) {
            return new Cs2Stats(stats.Kills, stats.Assists, stats.Deaths);
        }

        private void InitializeListener() {
            Logger.WriteLine("Starting CS2 integration");
            tracker = new Cs2MatchTracker();
            listener.Prefixes.Add($"http://127.0.0.1:{RePlays.Identity.AppIdentity.Cs2Port}/");
            listener.Start();
            Logger.WriteLine($"Listening at http://127.0.0.1:{RePlays.Identity.AppIdentity.Cs2Port}/");
        }
        private async Task<string> ReadRequestBodyAsync(HttpListenerRequest request) {
            using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
            return await reader.ReadToEndAsync();
        }

        private State DeserializeState(string body) {
            return JsonSerializer.Deserialize<State>(body);
        }

        async Task WriteResponseAsync(HttpListenerResponse response) {
            byte[] buffer = Encoding.UTF8.GetBytes("");
            response.ContentLength64 = buffer.Length;
            using (Stream output = response.OutputStream) {
                await output.WriteAsync(buffer, 0, buffer.Length);
            }
        }

        private class MatchStats {
            [JsonPropertyName("kills")]
            public int Kills { get; set; }
            [JsonPropertyName("assists")]
            public int Assists { get; set; }
            [JsonPropertyName("deaths")]
            public int Deaths { get; set; }
        }

        private class Player {
            [JsonPropertyName("steamid")]
            public string SteamId { get; set; }

            [JsonPropertyName("match_stats")]
            public MatchStats MatchStats { get; set; }
        }

        private class Provider {
            [JsonPropertyName("steamid")]
            public string SteamId { get; set; }

        }

        private class Map {
            [JsonPropertyName("phase")]
            public string Phase { get; set; }
        }

        private class State {
            [JsonPropertyName("player")]
            public Player Player { get; set; }
            [JsonPropertyName("provider")]
            public Provider Provider { get; set; }
            [JsonPropertyName("map")]
            public Map Map { get; set; }
        }

        public override async Task Start() {
            EnsureConfigFileIsInstalled();
            InitializeListener();

            while (listener.IsListening) {
                try {
                    HttpListenerContext context = await listener.GetContextAsync();

                    await semaphore.WaitAsync();

                    try {
                        await HandleRequest(context);
                    }
                    finally {
                        semaphore.Release();
                    }
                }
                catch (Exception ex) {
                    Logger.WriteLine(RecordingService.IsRecording ? $"The listener has stopped unexpectedly. Error {ex.Message}" : "The listener has stopped successfully");
                    break;
                }
            }
        }

        public override Task Shutdown() {
            Logger.WriteLine("Shutting down CS2 integration");
            try {
                listener.Stop();
                listener.Close();
            }
            catch (Exception ex) {
                Logger.WriteLine($"{ex.Message}");
            }

            return Task.CompletedTask;
        }
    }
}