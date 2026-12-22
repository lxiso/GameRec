using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Highlights {
    // names of the games with a highlight source; the keys of HighlightSettings.games match the
    // session's game title
    public static class HighlightGames {
        public const string CounterStrike2 = "Counter-Strike 2";
        public const string LeagueOfLegends = "League of Legends";

        public static readonly string[] Supported = [CounterStrike2, LeagueOfLegends];
    }

    public static class HighlightEventTypes {
        public const string Kill = "Kill";
        public const string Assist = "Assist";
        public const string Death = "Death";
        // not a game event: the manual bookmark hotkey, merged into a pending group
        public const string Manual = "Manual";

        public static readonly string[] Selectable = [Kill, Assist, Death];
    }

    public class GameHighlightSettings {
        public bool enabled { get; set; } = false;
        public List<string> events { get; set; } = [HighlightEventTypes.Kill];
        public int beforeSec { get; set; } = 10;
        public int afterSec { get; set; } = 5;
    }

    // persisted as "highlightSettings" in userSettings.json. everything is off by default, and a
    // settings file written before this section existed simply gets these defaults
    public class HighlightSettings {
        public const int MaxWindowSec = 300;

        public bool autoClipsEnabled { get; set; } = false;
        public int minClipSec { get; set; } = 3;
        public int safetyMarginSec { get; set; } = 2;
        public Dictionary<string, GameHighlightSettings> games { get; set; } = new();

        public HighlightSettings() {
            Normalize();
        }

        // fills in missing entries and clamps what the UI (or a hand edited file) sent. it never
        // looks at the replay buffer: a window that does not fit is reduced by the ClipPlanner
        // when a clip is made, and the UI warns about it
        public HighlightSettings Normalize() {
            minClipSec = Math.Clamp(minClipSec, 1, MaxWindowSec);
            safetyMarginSec = Math.Clamp(safetyMarginSec, 0, 30);
            games ??= new();
            foreach (var game in HighlightGames.Supported) {
                if (!games.ContainsKey(game) || games[game] == null) games[game] = new GameHighlightSettings();
            }
            foreach (var game in games.Values) {
                game.beforeSec = Math.Clamp(game.beforeSec, 0, MaxWindowSec);
                game.afterSec = Math.Clamp(game.afterSec, 0, MaxWindowSec);
                game.events = (game.events ?? [])
                    .Where(e => HighlightEventTypes.Selectable.Contains(e))
                    .Distinct()
                    .ToList();
            }
            return this;
        }

        public GameHighlightSettings GetGame(string gameTitle) {
            if (gameTitle == null) return null;
            return games.TryGetValue(gameTitle, out var game) ? game : null;
        }

        public bool IsEventEnabled(string gameTitle, string eventType) {
            if (!autoClipsEnabled) return false;
            var game = GetGame(gameTitle);
            return game != null && game.enabled && game.events.Contains(eventType);
        }
    }
}
