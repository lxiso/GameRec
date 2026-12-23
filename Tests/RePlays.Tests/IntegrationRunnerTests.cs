using RePlays.Integrations;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    public class IntegrationRunnerTests {
        sealed class Fake(string name, List<string> calls) : Integration {
            public Func<Task> OnStart = () => Task.CompletedTask;
            public Func<Task> OnShutdown = () => Task.CompletedTask;
            public override Task Start() {
                calls.Add(name + " start");
                return OnStart();
            }
            public override Task Shutdown() {
                calls.Add(name + " stop");
                return OnShutdown();
            }
        }

        readonly List<string> calls = new();
        readonly List<string> log = new();
        IntegrationRunner Runner() => new(line => { lock (log) log.Add(line); });

        [Fact]
        public async Task A_start_that_fails_goes_to_the_log_and_the_integration_is_still_shut_down() {
            var runner = Runner();
            var now = new Fake("now", calls) { OnStart = () => throw new InvalidOperationException("no folder") };
            await runner.StartAsync(() => now);
            Assert.Contains(log, l => l.Contains("no folder"));
            Assert.Same(now, await runner.StopAsync());
            Assert.Equal(new[] { "now start", "now stop" }, calls);
        }

        [Fact]
        public async Task A_shutdown_that_fails_does_not_keep_the_integration_nor_reach_the_recorder() {
            var runner = Runner();
            var bad = new Fake("bad", calls) { OnShutdown = () => Task.FromException(new Exception("stuck")) };
            await runner.StartAsync(() => bad);
            Assert.Same(bad, await runner.StopAsync());
            Assert.Null(runner.Active);
            Assert.Null(await runner.StopAsync());
        }

        [Fact]
        public async Task A_start_that_lasts_the_whole_recording_is_not_waited_for() {
            var runner = Runner();
            var end = new TaskCompletionSource();
            var listening = new Fake("cs2", calls) { OnStart = () => end.Task, OnShutdown = () => { end.SetResult(); return Task.CompletedTask; } };
            await runner.StartAsync(() => listening).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(listening, runner.Active);
            await runner.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public async Task A_restart_during_a_slow_shutdown_waits_for_it_and_the_new_one_stays() {
            var runner = Runner();
            var slow = new TaskCompletionSource();
            await runner.StartAsync(() => new Fake("old", calls) { OnShutdown = () => slow.Task });
            var stopping = runner.StopAsync();
            var next = new Fake("new", calls);
            var starting = runner.StartAsync(() => next);
            Assert.False(starting.IsCompleted);
            slow.SetResult();
            await stopping;
            await starting;
            Assert.Same(next, runner.Active);
            Assert.Equal(new[] { "old start", "old stop", "new start" }, calls);
        }

        [Fact]
        public async Task Another_game_stops_the_one_that_was_running_even_when_it_has_no_integration() {
            var runner = Runner();
            await runner.StartAsync(() => new Fake("a", calls));
            await runner.StartAsync(() => null);
            Assert.Null(runner.Active);
            Assert.Equal(new[] { "a start", "a stop" }, calls);
        }

        [Fact]
        public async Task An_integration_that_cannot_be_created_is_none() {
            var runner = Runner();
            await runner.StartAsync(() => throw new Exception("no"));
            Assert.Null(runner.Active);
        }

        [Theory]
        [InlineData(@"C:\Steam\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe", @"C:\Steam\steamapps\common\Counter-Strike Global Offensive\game\csgo\cfg\gamestate_integration_gamerec.cfg")]
        [InlineData("D:/Games/CS/game/Bin/Win64/CS2.exe", @"D:\Games\CS\game\csgo\cfg\gamestate_integration_gamerec.cfg")]
        [InlineData(@"D:\CSGO\csgo.exe", @"D:\CSGO\csgo\cfg\gamestate_integration_gamerec.cfg")]
        [InlineData(@"D:\other\game.exe", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void The_config_file_goes_to_the_folder_of_the_game(string exe, string expected) {
            Assert.Equal(expected, Cs2ConfigPath.From(exe));
        }
    }
}
