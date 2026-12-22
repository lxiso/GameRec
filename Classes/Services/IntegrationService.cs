using RePlays.Integrations;
using RePlays.Utils;
using System.Threading.Tasks;

namespace RePlays.Services {
    public static class IntegrationService {
        private const string LEAGUE_OF_LEGENDS = RePlays.Highlights.HighlightGames.LeagueOfLegends;
        private const string PUBG = "PLAYERUNKNOWN'S BATTLEGROUNDS";
        private const string CS2 = RePlays.Highlights.HighlightGames.CounterStrike2;
        private const string CSGO = "Counter-Strike Global Offensive";
        private const string RAINBOW_SIX = "Tom Clancy's Rainbow Six Siege";
        private const string DEADLOCK = "Deadlock";
        private static readonly IntegrationRunner runner = new(line => Logger.WriteLine(line));

        // returns at once: the recording does not wait for an integration to be ready
        public static void Start(string gameName) {
            _ = runner.StartAsync(() => gameName switch {
                LEAGUE_OF_LEGENDS => new LeagueOfLegendsIntegration(),
                PUBG => new PubgIntegration(),
                RAINBOW_SIX => new RainbowSixIntegration(),
                CSGO or CS2 => new CS2Integration(),
                DEADLOCK => new DeadlockIntegration(),
                _ => null,
            });
        }

        // the one that was running, stopped: some only know what happened (and add their bookmarks) when they stop, so this
        // comes before the bookmarks of the recording are saved
        public static Task<Integration> StopAsync() => runner.StopAsync();
    }
}
