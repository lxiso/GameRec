using RePlays.Highlights;
using System.Linq;
using System.Text.Json;
using Xunit;

namespace RePlays.Tests {
    public class HighlightSettingsTests {
        [Fact]
        public void AFileWithoutTheSectionGetsTheOffDefaults() {
            var settings = JsonSerializer.Deserialize<HighlightSettings>("{}").Normalize();
            Assert.False(settings.autoClipsEnabled);
            var cs2 = settings.GetGame(HighlightGames.CounterStrike2);
            Assert.NotNull(cs2);
            Assert.False(cs2.enabled);
            Assert.Equal(new[] { "Kill" }, cs2.events.ToArray());
            Assert.Equal(10, cs2.beforeSec);
            Assert.Equal(5, cs2.afterSec);
        }

        [Fact]
        public void TheDocumentedJsonRoundTrips() {
            const string json = """
                { "autoClipsEnabled": true, "minClipSec": 3, "safetyMarginSec": 2,
                  "games": { "Counter-Strike 2": { "enabled": true, "events": ["Kill", "Death"], "beforeSec": 8, "afterSec": 4 } } }
                """;
            var settings = JsonSerializer.Deserialize<HighlightSettings>(json).Normalize();
            Assert.True(settings.IsEventEnabled(HighlightGames.CounterStrike2, "Kill"));
            Assert.True(settings.IsEventEnabled(HighlightGames.CounterStrike2, "Death"));
            Assert.False(settings.IsEventEnabled(HighlightGames.CounterStrike2, "Assist"));

            var again = JsonSerializer.Deserialize<HighlightSettings>(JsonSerializer.Serialize(settings)).Normalize();
            Assert.Equal(8, again.GetGame(HighlightGames.CounterStrike2).beforeSec);
        }

        [Fact]
        public void NormalizeClampsAndDropsUnknownEvents() {
            var settings = new HighlightSettings { minClipSec = 0, safetyMarginSec = 500 };
            settings.games[HighlightGames.CounterStrike2] = new GameHighlightSettings {
                enabled = true, beforeSec = -4, afterSec = 9999, events = ["Kill", "Kill", "Headshot"],
            };
            settings.Normalize();
            var cs2 = settings.GetGame(HighlightGames.CounterStrike2);
            Assert.Equal(1, settings.minClipSec);
            Assert.Equal(30, settings.safetyMarginSec);
            Assert.Equal(0, cs2.beforeSec);
            Assert.Equal(HighlightSettings.MaxWindowSec, cs2.afterSec);
            Assert.Equal(new[] { "Kill" }, cs2.events.ToArray());
        }

        [Fact]
        public void NormalizeSurvivesNullsFromAHandEditedFile() {
            var settings = JsonSerializer.Deserialize<HighlightSettings>("""{ "games": null }""").Normalize();
            Assert.NotNull(settings.GetGame(HighlightGames.CounterStrike2));
        }

        [Fact]
        public void TheAutoClipInfoKeepsItsJsonNames() {
            var json = JsonSerializer.Serialize(new AutoClipInfo { requestedBefore = 10, requestedAfter = 5, actualLength = 30, shortened = true, reason = "buffer_short" });
            Assert.Contains("\"requestedBefore\":10", json);
            Assert.Contains("\"reason\":\"buffer_short\"", json);
        }
    }
}
