using RePlays.Services;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Integrations {
    // the game writes a folder for each match when it ends. Every new one is read until all of it can be: the game may
    // still be writing it when it is first seen
    internal class PubgIntegration : Integration {
        const int Attempts = 12;
        static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(2500);

        readonly string demoDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"TslGame\Saved\Demos");
        readonly CancellationTokenSource stop = new();
        readonly HashSet<string> done = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, int> attempts = new(StringComparer.OrdinalIgnoreCase);
        Task watching = Task.CompletedTask;

        public override Task Start() {
            foreach (string demo in Demos()) done.Add(demo);
            watching = Task.Run(Watch);
            Logger.WriteLine("Successfully started PUBG integration");
            return Task.CompletedTask;
        }

        async Task Watch() {
            while (!stop.IsCancellationRequested) {
                try {
                    await Task.Delay(Interval, stop.Token);
                }
                catch (OperationCanceledException) {
                    return;
                }
                Scan(false);
            }
        }

        public override async Task Shutdown() {
            Logger.WriteLine("Shutting down PUBG integration");
            stop.Cancel();
            await watching;
            // the match that ended since the last look, with whatever can be read of it
            Scan(true);
        }

        // the folder only exists after the first replay
        string[] Demos() => Directory.Exists(demoDirectory) ? Directory.GetDirectories(demoDirectory) : [];

        void Scan(bool last) {
            try {
                foreach (string demo in Demos().Where(d => !done.Contains(d))) {
                    int attempt = attempts[demo] = attempts.GetValueOrDefault(demo) + 1;
                    if (ReadDemo(demo, last || attempt >= Attempts)) done.Add(demo);
                }
            }
            catch (Exception e) {
                Logger.WriteLine("PUBG integration error: " + e.Message);
            }
        }

        // false: not all of it could be read, to be tried again. The last time, what was read is what there is
        bool ReadDemo(string demo, bool final) {
            var match = PubgDemo.ReadMatch(ReadText(Path.Combine(demo, "PUBG.replayinfo")));
            var (downs, badDowns) = ReadEvents(demo, "groggy*");
            var (kills, badKills) = ReadEvents(demo, "kill*");
            bool complete = match != null && downs != null && badDowns + badKills == 0;
            if (!complete && !final) return false;

            string name = Path.GetFileName(demo);
            if (match == null || downs == null) {
                Logger.WriteLine($"The PUBG match {name} could not be read");
                return true;
            }
            if (badDowns + badKills > 0) Logger.WriteLine($"{badDowns + badKills} events of the PUBG match {name} could not be read");
            var moments = PubgDemo.Moments(match, downs, kills);
            Logger.WriteLine($"PUBG match {name}: {moments.Count} moments of the player");
            foreach (var moment in moments) BookmarkService.AddBookmark(new Bookmark { type = Bookmark.BookmarkType.Kill }, moment);
            return true;
        }

        static (List<PubgEvent> Events, int Unreadable) ReadEvents(string demo, string pattern) {
            string folder = Path.Combine(demo, "events");
            if (!Directory.Exists(folder)) return (null, 0);
            var read = Directory.GetFiles(folder, pattern).Select(f => PubgDemo.ReadEvent(ReadText(f))).ToList();
            return (read.Where(e => e != null).ToList(), read.Count(e => e == null));
        }

        // empty when the file is not there or the game has it open
        static string ReadText(string file) {
            try {
                return File.ReadAllText(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return "";
            }
        }
    }
}
