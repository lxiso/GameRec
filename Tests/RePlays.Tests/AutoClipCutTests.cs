using RePlays.Capture;
using RePlays.Highlights;
using System;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // an auto clip has the length that was asked for, and not the one of the replay buffer it is saved from
    public class AutoClipCutTests {
        private const string Game = HighlightGames.CounterStrike2;

        private static FakeHost Host() => new() { Trim = cut => Task.FromResult<double?>(cut.Length) };

        private static void Kill(HighlightCoordinator c, FakeHost h, double r, int n) {
            h.Now = h.At(r);
            c.OnEvent(Game, HighlightEventTypes.Kill, $"cs2:m0:Kill#{n}", h.At(r));
        }

        private static async Task At(HighlightCoordinator c, FakeHost h, double r) {
            h.Now = h.At(r);
            await c.ProcessDueAsync();
        }

        [Fact]
        public async Task ALoneEventIsCutToBeforePlusAfter() {
            var host = Host();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            await At(c, host, 613);

            // the file holds [583, 613] and [590, 605] was asked for
            var cut = Assert.Single(host.Trims).Cut;
            Assert.Equal(7, cut.Start);
            Assert.Equal(15, cut.Length);
            var published = Assert.Single(host.Published);
            Assert.Equal(15, published.Info.actualLength);
            Assert.False(published.Info.shortened);
            Assert.Equal(10, published.Markers.Single().Time);
            Assert.False(c.HasPending);
        }

        [Fact]
        public async Task EventsTogetherAreCutFromTheFirstToTheLast() {
            var host = Host();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            Kill(c, host, 606, 2);
            await At(c, host, 613);

            var published = Assert.Single(host.Published);
            Assert.Equal(21, published.Info.actualLength);
            Assert.Equal(new[] { 10.0, 16.0 }, published.Markers.Select(m => m.Time).ToArray());
        }

        [Fact]
        public async Task AMarkerOutsideThePartThatIsKeptIsNotWritten() {
            var host = Host();
            host.Settings.games[Game].beforeSec = 3;
            host.Settings.games[Game].afterSec = 2;
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            await At(c, host, 605);
            Kill(c, host, 612, 2);
            await At(c, host, 617);

            // the second save still holds the first event, and its cut does not
            Assert.Equal(2, host.Published.Count);
            Assert.Equal("cs2:m0:Kill#2", host.Published[1].Markers.Single().EventId);
            Assert.Equal(3, host.Published[1].Markers.Single().Time);
        }

        [Fact]
        public async Task AClipThatCannotBeCutIsKeptWhole() {
            foreach (var trim in new Func<TrimPlan, Task<double?>>[] { null, _ => throw new InvalidOperationException("no ffmpeg") }) {
                var host = new FakeHost { Trim = trim };
                var c = new HighlightCoordinator(host);
                Kill(c, host, 600, 1);
                await At(c, host, 613);

                var published = Assert.Single(host.Published);
                Assert.Equal(30, published.Info.actualLength);
                Assert.Equal(17, published.Markers.Single().Time);
                Assert.Empty(host.Deleted);
            }
        }

        [Fact]
        public async Task TheHotkeyStillGetsTheWholeBuffer() {
            var host = Host();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            host.Now = host.At(603);
            Assert.True(await c.SaveManualAsync(host.Now, []));

            Assert.Empty(host.Trims);
            Assert.Equal(30, Assert.Single(host.Published).Info.actualLength);
        }

        [Fact]
        public async Task AClipCutShortByTheEndOfTheRecordingLosesOnlyWhatCameBefore() {
            var host = Host();
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            host.Now = host.At(602);
            await c.FlushAsync(FlushReason.GameClosed, closeIntake: true);

            var published = Assert.Single(host.Published);
            Assert.Equal(12, published.Info.actualLength);
            Assert.True(published.Info.shortened);
            Assert.Equal("game_closed", published.Info.reason);
        }

        [Fact]
        public async Task AWindowOfNothingStillHasTheMinimumLengthAndItsMarker() {
            var host = Host();
            host.Settings.games[Game].beforeSec = 0;
            host.Settings.games[Game].afterSec = 0;
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600.3, 1);
            await At(c, host, 602);

            var published = Assert.Single(host.Published);
            Assert.Equal(host.Settings.minClipSec, published.Info.actualLength, 6);
            Assert.Single(published.Markers);
        }

        [Fact]
        public async Task TheNextSaveDoesNotWaitForACutAndTheEndOfTheRecordingDoes() {
            var host = new FakeHost();
            var first = new TaskCompletionSource<double?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int cuts = 0;
            host.Trim = cut => ++cuts == 1 ? first.Task : Task.FromResult<double?>(cut.Length);
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            var slow = At(c, host, 613);
            Assert.False(slow.IsCompleted);
            Assert.True(c.HasPending);

            Kill(c, host, 650, 2);
            var next = At(c, host, 663);
            Assert.Equal(2, host.SaveCalls);
            Assert.Equal("clip2.mp4", Assert.Single(host.Published).Path);

            var flush = c.FlushAsync(FlushReason.Stopped, closeIntake: true);
            await Task.Delay(50);
            Assert.False(flush.IsCompleted);
            first.SetResult(15);
            await Task.WhenAll(slow, next, flush);
            Assert.Equal(2, host.Published.Count);
        }

        [Fact]
        public async Task AFileThatIsAlreadyThatLongIsLeftAlone() {
            var host = Host();
            host.SavedLength = 15.3;
            var c = new HighlightCoordinator(host);
            Kill(c, host, 600, 1);
            // the only thing past the window is a third of a second
            host.RequestedAtOverride[1] = host.At(605.1);
            await At(c, host, 613);
            Assert.Empty(host.Trims);
            Assert.Single(host.Published);
        }
    }
}
