using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    public class WatchMessagesTests {
        static string Json(object value) => JsonSerializer.Serialize(value);

        static JsonElement Last(HostEnv h, string message) {
            var all = h.Messages(message);
            Assert.NotEmpty(all);
            return JsonDocument.Parse(all[^1]).RootElement.Clone();
        }

        static string Notice(HostEnv h) => Last(h, "RootsNotice").GetProperty("code").GetString();

        [Fact]
        public void The_list_is_the_state_with_the_folders_and_the_counts() {
            using var h = new HostEnv();
            h.AddRoot(null, s => s.label = "Gravador");
            h.Put("a.mp4");
            h.Drive();
            h.Pass(6);

            h.Service.Coordinator.List();

            var state = Last(h, "RootsState");
            Assert.False(state.TryGetProperty("request", out _));
            var root = state.GetProperty("roots").EnumerateArray().Single();
            Assert.Equal("watched", root.GetProperty("kind").GetString());
            Assert.Equal("online", root.GetProperty("state").GetString());
            Assert.Equal("Gravador", root.GetProperty("label").GetString());
            Assert.Equal(1, root.GetProperty("items").GetInt32());
            Assert.Equal("active", root.GetProperty("watcher").GetString());
            Assert.Equal(1, state.GetProperty("imported").GetInt32());
            Assert.Equal(5, state.GetProperty("intervalMinutes").GetInt32());
        }

        [Fact]
        public void An_upsert_validates_keeps_the_folder_in_the_settings_and_the_next_turn_watches_it() {
            using var h = new HostEnv();
            h.Put("Jogo/a.mp4");

            h.Service.Coordinator.Upsert(Json(new { root = new { path = h.Obs, label = "OBS", gameFrom = "parentFolder", stableSeconds = 7, recursive = false } }));

            var answer = Last(h, "RootsState").GetProperty("request");
            Assert.True(answer.GetProperty("ok").GetBoolean());
            string id = answer.GetProperty("id").GetString();
            Assert.StartsWith("ext_", id);
            var saved = Assert.Single(h.Settings.roots);
            Assert.Equal(id, saved.id);
            Assert.Equal(7, saved.stableSeconds);
            Assert.False(saved.recursive);
            Assert.Equal(1, h.Saves);

            h.Drive();
            var root = h.Env.Store.FindRoot(id);
            Assert.True(root.Watch);
            Assert.False(root.Recursive);
            Assert.Equal(7, root.StableSeconds);
            Assert.False(h.LiveWatcher.Recursive);

            // the same folder again is the same entry, changed
            h.Service.Coordinator.Upsert(Json(new { root = new { id, path = h.Obs, enabled = false } }));
            Assert.Single(h.Settings.roots);
            Assert.False(h.Settings.roots[0].enabled);
        }

        [Fact]
        public void An_upsert_that_the_registry_turns_down_says_why_and_changes_nothing() {
            using var h = new HostEnv();
            var cases = new (object Root, string Code)[] {
                (new { path = "relativo/pasta" }, nameof(RootRejection.NotAbsolute)),
                (new { path = Path.Combine(h.Env.Base, "nao-existe") }, nameof(RootRejection.NotFound)),
                (new { path = h.Env.Lib }, nameof(RootRejection.OverlapsRecordings)),
                (new { path = Path.Combine(h.Env.Base, "cfg") }, nameof(RootRejection.OverlapsReserved)),
                (new { path = h.Obs, stableSeconds = 0 }, nameof(RootRejection.BadSettings)),
                (new { path = h.Obs, stableSeconds = 99999 }, nameof(RootRejection.BadSettings)),
                (new { path = h.Obs, gameFrom = "tudo" }, nameof(RootRejection.BadSettings)),
                (new { path = h.Obs, gameFrom = "fixed" }, nameof(RootRejection.BadSettings)),
                (new { path = h.Obs, label = new string('x', 150) }, nameof(RootRejection.BadSettings)),
                (new { path = Path.GetPathRoot(h.Obs) }, nameof(RootRejection.TooBroad)),
                (new { path = h.Obs + "\0" }, nameof(RootRejection.InvalidName)),
            };
            Directory.CreateDirectory(Path.Combine(h.Env.Base, "cfg"));
            foreach (var (root, code) in cases) {
                h.Sent.Clear();
                h.Service.Coordinator.Upsert(Json(new { root }));
                var answer = Last(h, "RootsState").GetProperty("request");
                Assert.False(answer.GetProperty("ok").GetBoolean());
                Assert.Equal(code, answer.GetProperty("code").GetString());
            }
            Assert.Empty(h.Settings.roots);
            Assert.Equal(0, h.Saves);
        }

        [Fact]
        public void An_upsert_that_overlaps_another_folder_names_the_one_in_the_way() {
            using var h = new HostEnv();
            h.AddRoot();
            h.Drive();
            string id = h.Root().Id;
            string inner = Path.Combine(h.Obs, "dentro");
            Directory.CreateDirectory(inner);

            h.Service.Coordinator.Upsert(Json(new { root = new { path = inner } }));

            var answer = Last(h, "RootsState").GetProperty("request");
            Assert.Equal(nameof(RootRejection.OverlapsRoot), answer.GetProperty("code").GetString());
            Assert.Equal(id, answer.GetProperty("conflictRootId").GetString());
            Assert.Single(h.Settings.roots);
        }

        [Fact]
        public void Messages_that_are_malformed_too_large_or_odd_are_turned_down_with_a_notice() {
            using var h = new HostEnv();
            var c = h.Service.Coordinator;
            var bad = new (Action Send, string Code)[] {
                (() => c.Upsert("{ not json"), "BadRequest"),
                (() => c.Upsert(null), "BadRequest"),
                (() => c.Upsert("{}"), "BadRequest"),
                (() => c.Upsert("{\"root\":{}}"), "BadRequest"),
                (() => c.Upsert("{\"root\":{\"path\":12}}"), "BadRequest"),
                (() => c.Upsert("{\"root\":{\"path\":\"x\",\"stableSeconds\":\"cinco\"}}"), "BadRequest"),
                (() => c.Upsert("{\"root\":{\"path\":\"x\",\"enabled\":\"sim\"}}"), "BadRequest"),
                (() => c.Upsert(Json(new { root = new { id = "../x", path = h.Obs } })), "BadRequest"),
                (() => c.Upsert(Json(new { root = new { id = new string('a', 65), path = h.Obs } })), "BadRequest"),
                (() => c.Upsert(Json(new { root = new { path = new string('a', WatchCoordinator.MaxPathChars + 1) } })), "PathTooLong"),
                (() => c.Upsert(Json(new { root = new { path = new string('a', WatchCoordinator.MaxMessageChars) } })), "TooLarge"),
                (() => c.Upsert(Json(new { root = new { path = h.Obs, fixedGame = new string('g', 201) } })), "BadRequest"),
                (() => c.Upsert(new string(' ', WatchCoordinator.MaxMessageChars + 1)), "TooLarge"),
                (() => c.Remove("[]"), "BadRequest"),
                (() => c.Remove("{}"), "BadRequest"),
                (() => c.Remove(Json(new { id = "a b" })), "BadRequest"),
                (() => c.Rescan("{\"id\":5}"), "BadRequest"),
                (() => c.Rescan(Json(new { id = "x/y" })), "BadRequest"),
                (() => c.Rescan(new string('x', WatchCoordinator.MaxMessageChars + 1)), "TooLarge"),
            };
            foreach (var (send, code) in bad) {
                h.Sent.Clear();
                send();
                Assert.Equal(code, Notice(h));
                Assert.Empty(h.Messages("RootsState"));
            }
            Assert.Empty(h.Settings.roots);
            Assert.Equal(0, h.Saves);
        }

        [Fact]
        public void The_request_id_is_echoed_in_the_answer_and_in_the_notice_when_it_can_be_read() {
            using var h = new HostEnv();
            var c = h.Service.Coordinator;
            string StateRequestId() => Last(h, "RootsState").GetProperty("request").GetProperty("requestId").GetString();

            c.Upsert(Json(new { requestId = "q-1", root = new { path = h.Obs } }));
            Assert.Equal("q-1", StateRequestId());
            string id = Last(h, "RootsState").GetProperty("request").GetProperty("id").GetString();
            c.Rescan(Json(new { requestId = "q_2", id }));
            Assert.Equal("q_2", StateRequestId());
            c.Remove(Json(new { requestId = "q3", id }));
            Assert.Equal("q3", StateRequestId());
            // a rejection by the registry is an answer too
            c.Upsert(Json(new { requestId = "q4", root = new { path = "relativo" } }));
            Assert.Equal("q4", StateRequestId());
            // one that is not sent (an older page) is not invented
            c.Rescan(Json(new { id }));
            Assert.False(Last(h, "RootsState").GetProperty("request").TryGetProperty("requestId", out _));

            // a notice names the request it turns down
            h.Sent.Clear();
            c.Remove(Json(new { requestId = "q5", id = "a b" }));
            Assert.Equal("q5", Last(h, "RootsNotice").GetProperty("requestId").GetString());
            c.Upsert(Json(new { requestId = "q6", root = new { path = new string('a', WatchCoordinator.MaxPathChars + 1) } }));
            Assert.Equal("q6", Last(h, "RootsNotice").GetProperty("requestId").GetString());
            // and one that cannot be read names nothing
            h.Sent.Clear();
            c.Upsert("{ not json");
            Assert.False(Last(h, "RootsNotice").TryGetProperty("requestId", out _));
        }

        [Fact]
        public void A_root_id_with_a_trailing_newline_is_refused_and_changes_neither_the_settings_nor_the_store() {
            using var h = new HostEnv();
            var c = h.Service.Coordinator;
            c.Upsert(Json(new { root = new { path = h.Obs } }));
            string id = Last(h, "RootsState").GetProperty("request").GetProperty("id").GetString();
            int saves = h.Saves;
            var before = JsonSerializer.Serialize(h.Settings.roots);

            h.Sent.Clear();
            c.Upsert(Json(new { requestId = "q1", root = new { id = id + "\n", path = h.Obs, label = "x" } }));
            c.Remove(Json(new { requestId = "q2", id = id + "\n" }));
            c.Rescan(Json(new { requestId = "q3", id = id + "\n" }));

            Assert.Equal(3, h.Messages("RootsNotice").Count);
            Assert.Empty(h.Messages("RootsState"));
            Assert.Equal(saves, h.Saves);
            Assert.Equal(before, JsonSerializer.Serialize(h.Settings.roots));
        }

        [Fact]
        public void A_request_id_that_is_too_long_or_has_odd_characters_is_turned_down_and_not_echoed() {
            using var h = new HostEnv();
            var c = h.Service.Coordinator;
            foreach (object bad in new object[] { new string('a', 65), "a b", "../x", "", 7, "q1\n" }) {
                h.Sent.Clear();
                c.Upsert(Json(new { requestId = bad, root = new { path = h.Obs } }));
                c.Remove(Json(new { requestId = bad, id = "x" }));
                c.Rescan(Json(new { requestId = bad }));
                Assert.Equal(3, h.Messages("RootsNotice").Count);
                Assert.All(h.Messages("RootsNotice"), n => {
                    var doc = JsonDocument.Parse(n).RootElement;
                    Assert.Equal("BadRequest", doc.GetProperty("code").GetString());
                    Assert.False(doc.TryGetProperty("requestId", out _));
                });
                Assert.Empty(h.Messages("RootsState"));
            }
            Assert.Empty(h.Settings.roots);
            Assert.Equal(0, h.Saves);
        }

        [Fact]
        public void The_number_of_folders_is_limited_and_a_settings_that_cannot_be_kept_is_said()
        {
            using var h = new HostEnv();
            for (int i = 0; i < WatchTimings.MaxRoots; i++) h.Settings.roots.Add(new LibraryRootSetting { id = "r" + i, path = Path.Combine(h.Env.Base, "r" + i) });

            h.Service.Coordinator.Upsert(Json(new { root = new { path = h.Obs } }));
            Assert.Equal("TooManyRoots", Last(h, "RootsState").GetProperty("request").GetProperty("code").GetString());
            Assert.Equal(WatchTimings.MaxRoots, h.Settings.roots.Count);

            h.Settings.roots.Clear();
            h.SaveSucceeds = false;
            h.Service.Coordinator.Upsert(Json(new { root = new { path = h.Obs } }));
            Assert.Equal("SettingsFailed", Last(h, "RootsState").GetProperty("request").GetProperty("code").GetString());
        }

        [Fact]
        public void Remove_takes_the_folder_out_of_the_settings_and_stops_watching_it_and_nothing_is_deleted() {
            using var h = new HostEnv();
            h.Put("a.mp4");
            h.AddRoot();
            h.Drive();
            h.Pass(6);
            string id = h.Root().Id;

            h.Service.Coordinator.Remove(Json(new { id = "desconhecido" }));
            Assert.Equal("UnknownRoot", Last(h, "RootsState").GetProperty("request").GetProperty("code").GetString());
            Assert.Single(h.Settings.roots);

            h.Service.Coordinator.Remove(Json(new { id }));
            Assert.True(Last(h, "RootsState").GetProperty("request").GetProperty("ok").GetBoolean());
            Assert.Empty(h.Settings.roots);
            h.Drive();

            Assert.False(h.Env.Store.FindRoot(id).Watch);
            Assert.Single(h.Env.Store.Items);
            Assert.Empty(h.Watchers.Live);
            Assert.True(File.Exists(Path.Combine(h.Obs, "a.mp4")));
        }

        [Fact]
        public void A_rescan_asks_for_a_scan_of_one_folder_or_all_and_pressing_it_again_and_again_is_one_scan() {
            using var h = new HostEnv();
            h.AddRoot();
            h.Drive();
            string id = h.Root().Id;
            h.Pass(6);
            int before = h.Scans;

            for (int i = 0; i < 50; i++) h.Service.Coordinator.Rescan(Json(new { id }));
            Assert.True(Last(h, "RootsState").GetProperty("request").GetProperty("ok").GetBoolean());
            h.Drive();
            h.Pass(2.1);
            h.Pass(0.1);
            Assert.Equal(before + 1, h.Scans);

            h.Service.Coordinator.Rescan("{}");
            Assert.True(Last(h, "RootsState").GetProperty("request").GetProperty("ok").GetBoolean());
            h.Pass(2.1);
            Assert.Equal(before + 2, h.Scans);

            h.Service.Coordinator.Rescan(Json(new { id = "desconhecido" }));
            Assert.Equal("UnknownRoot", Last(h, "RootsState").GetProperty("request").GetProperty("code").GetString());
        }

        [Fact]
        public void A_rescan_after_the_scheduler_was_stopped_is_refused_and_one_with_no_folders_says_so() {
            using var h = new HostEnv();
            h.Service.Coordinator.Rescan("{}");
            Assert.Equal("NothingToScan", Last(h, "RootsState").GetProperty("request").GetProperty("code").GetString());

            h.AddRoot();
            h.Drive();
            h.Service.Stop(TimeSpan.FromSeconds(1));
            h.Service.Coordinator.Rescan("{}");
            Assert.Equal("NotRunning", Last(h, "RootsState").GetProperty("request").GetProperty("code").GetString());
        }

        [Fact]
        public void What_is_sent_says_nothing_of_the_files_in_the_folder() {
            using var h = new HostEnv();
            h.Put("Segredo Do Jogo/nome-secreto-123.mp4");
            h.AddRoot(null, s => s.label = "Gravador");
            h.Drive();
            h.Pass(6);
            h.Service.Coordinator.List();
            h.Service.Coordinator.Rescan("{}");

            Assert.NotEmpty(h.Sent);
            foreach (var (message, data) in h.Sent.ToList()) {
                Assert.DoesNotContain("nome-secreto", data);
                Assert.DoesNotContain("Segredo", data);
            }
        }

        [Fact]
        public void Texts_that_go_out_are_short_and_have_no_control_characters() {
            Assert.Null(WatchScheduler.Bound(null));
            Assert.Null(WatchScheduler.Bound(""));
            string bounded = WatchScheduler.Bound("linha\r\nnova\t" + new string('x', 500));
            Assert.Equal(200, bounded.Length);
            Assert.DoesNotContain('\n', bounded);
            Assert.DoesNotContain('\t', bounded);
        }

        [Fact]
        public void The_capability_is_true_only_while_the_scheduler_runs() {
            using var h = new HostEnv(timings: new WatchTimings { WorkPoll = TimeSpan.FromMilliseconds(30), ConfigPoll = TimeSpan.FromMilliseconds(100), PausedPoll = TimeSpan.FromMilliseconds(30) }, realClock: true);
            Assert.False(h.Service.IsFunctional);
            Assert.False(Functional(h));

            h.Service.Start();
            Assert.True(HostEnv.Wait(() => h.Service.IsFunctional));
            Assert.True(Functional(h));

            Assert.True(h.Service.Stop(TimeSpan.FromSeconds(5)));
            Assert.False(h.Service.IsFunctional);
            Assert.False(Functional(h));
        }

        static bool Functional(HostEnv h) {
            var json = JsonSerializer.SerializeToElement(ImportCapabilities.Describe(true, h.Service.IsFunctional), LibraryJson.Options);
            return json.GetProperty("watcher").GetBoolean();
        }

        [Fact]
        public void The_capability_stays_off_while_the_library_cannot_be_opened() {
            using var h = new HostEnv(timings: new WatchTimings { PrepareRetry = TimeSpan.FromMilliseconds(100), WorkPoll = TimeSpan.FromMilliseconds(30) }, realClock: true);
            h.PrepareFails = new IOException("disk");

            h.Service.Start();
            Assert.True(HostEnv.Wait(() => h.Prepared >= 2));
            Assert.False(h.Service.IsFunctional);

            h.PrepareFails = null;
            Assert.True(HostEnv.Wait(() => h.Service.IsFunctional));
        }

        [Fact]
        public void The_folder_dialog_only_answers_a_path_and_registers_and_writes_nothing() {
            string picked = null;
            using var h = new HostEnv(o => o.PickFolder = () => picked);
            picked = h.Obs;
            h.Service.Coordinator.PickFolder();
            Assert.Equal(picked, Last(h, "RootsPicked").GetProperty("path").GetString());
            Assert.Empty(h.Settings.roots);
            Assert.True(h.Service.Coordinator.FolderPickerAvailable);
        }

        [Theory]
        [InlineData(null, "PickCancelled")]
        [InlineData("", "PickCancelled")]
        [InlineData("   ", "PickCancelled")]
        public void A_closed_folder_dialog_is_a_cancel_not_an_error(string chosen, string code) {
            using var h = new HostEnv(o => o.PickFolder = () => chosen);
            h.Service.Coordinator.PickFolder();
            Assert.Equal(code, Notice(h));
            Assert.Empty(h.Messages("RootsPicked"));
        }

        [Fact]
        public void A_folder_dialog_that_throws_or_returns_a_huge_path_or_is_missing_is_told_without_throwing() {
            using (var h = new HostEnv(o => o.PickFolder = () => throw new InvalidOperationException("no window"))) {
                h.Service.Coordinator.PickFolder();
                Assert.Equal("PickFailed", Notice(h));
            }
            using (var h = new HostEnv(o => o.PickFolder = () => new string('a', WatchCoordinator.MaxPathChars + 1))) {
                h.Service.Coordinator.PickFolder();
                Assert.Equal("PathTooLong", Notice(h));
                Assert.Empty(h.Messages("RootsPicked"));
            }
            using (var h = new HostEnv()) {
                Assert.False(h.Service.Coordinator.FolderPickerAvailable);
                h.Service.Coordinator.PickFolder();
                Assert.Equal("PickerUnavailable", Notice(h));
            }
        }

        [Fact]
        public void The_capabilities_say_whether_a_folder_dialog_exists() {
            var on = JsonSerializer.SerializeToElement(ImportCapabilities.Describe(true, true, true), LibraryJson.Options);
            Assert.True(on.GetProperty("folderPicker").GetBoolean());
            var off = JsonSerializer.SerializeToElement(ImportCapabilities.Describe(true), LibraryJson.Options);
            Assert.False(off.GetProperty("folderPicker").GetBoolean());
        }

        [Fact]
        public void The_default_description_still_says_no_watcher() {
            var json = JsonSerializer.SerializeToElement(ImportCapabilities.Describe(true), LibraryJson.Options);
            Assert.False(json.GetProperty("watcher").GetBoolean());
        }

        [Fact]
        public void The_thread_scans_imports_and_stops_cleanly_and_starting_again_makes_no_second_thread() {
            using var h = new HostEnv(timings: new WatchTimings {
                WorkPoll = TimeSpan.FromMilliseconds(30), ConfigPoll = TimeSpan.FromMilliseconds(100), PausedPoll = TimeSpan.FromMilliseconds(30),
                NotifyGap = TimeSpan.FromMilliseconds(30), Debounce = TimeSpan.FromMilliseconds(30), MinHintGap = TimeSpan.FromMilliseconds(30),
            }, realClock: true);
            h.Put("a.mp4");
            h.AddRoot(null, s => s.stableSeconds = 1);

            Parallel.For(0, 8, _ => h.Service.Start());

            Assert.Equal(1, h.Scheduler.ThreadsStarted);
            Assert.True(HostEnv.Wait(() => h.Env.Store.Items.Count == 1), "the file was not brought in by the thread");
            Assert.Equal(1, h.Prepared);
            Assert.Single(h.Watchers.Live);

            // an event of the watcher is a scan, soon
            int scans = h.Scans;
            h.Put("b.mp4", 5000, 2);
            h.LiveWatcher.Changed("b.mp4");
            Assert.True(HostEnv.Wait(() => h.Scans > scans));
            Assert.True(HostEnv.Wait(() => h.Env.Store.Items.Count == 2));

            Assert.True(h.Service.Stop(TimeSpan.FromSeconds(5)));
            Assert.Empty(h.Watchers.Live);
            Assert.False(h.Scheduler.IsRunning);
            // stopped for good: nothing moves, and stopping again is nothing
            int after = h.Scans;
            h.Put("c.mp4", 6000, 3);
            Thread.Sleep(300);
            Assert.Equal(after, h.Scans);
            Assert.Equal(2, h.Env.Store.Items.Count);
            Assert.True(h.Service.Stop(TimeSpan.FromSeconds(1)));
            h.Service.Start();
            Assert.Equal(1, h.Scheduler.ThreadsStarted);
        }

        [Fact]
        public void A_turn_that_throws_does_not_end_the_thread() {
            using var h = new HostEnv(timings: new WatchTimings { WorkPoll = TimeSpan.FromMilliseconds(30), FailureRetry = TimeSpan.FromMilliseconds(50), ConfigPoll = TimeSpan.FromMilliseconds(100) }, realClock: true);
            int throws = 0;
            h.Env.Files.OnStat = _ => {
                if (Interlocked.Increment(ref throws) <= 2) throw new InvalidOperationException("a disk that breaks");
            };
            h.Put("a.mp4");
            h.AddRoot(null, s => s.stableSeconds = 1);

            h.Service.Start();

            Assert.True(HostEnv.Wait(() => h.Env.Store.Items.Count == 1), string.Join("\n", h.Env.Log));
            Assert.True(h.Service.IsFunctional);
            Assert.Contains(h.Env.Log, l => l.Contains("a turn failed"));
        }

        [Fact]
        public void The_service_needs_its_parts() {
            Assert.Throws<ArgumentException>(() => new WatchService(new WatchServiceOptions()));
        }
    }

    public class WatchPartsTests {
        [Fact]
        public void A_probe_that_hangs_holds_one_call_and_not_one_for_each_look() {
            var gate = new ManualResetEventSlim(false);
            int calls = 0;
            var probe = new DiskRootProbe { Timeout = TimeSpan.FromMilliseconds(30), Exists = _ => { Interlocked.Increment(ref calls); gate.Wait(); return true; } };

            for (int i = 0; i < 10; i++) Assert.False(probe.IsAvailable("/lento"));

            // the pool may be slow to start the one call; what matters is that it is never more than one
            Assert.True(HostEnv.Wait(() => Volatile.Read(ref calls) == 1));
            Assert.False(probe.IsAvailable("/lento"));
            Assert.Equal(1, Volatile.Read(ref calls));
            gate.Set();
            Assert.True(HostEnv.Wait(() => probe.IsAvailable("/lento")));
            Assert.True(calls >= 2);
            // another folder is not held by the first
            Assert.True(new DiskRootProbe { Exists = _ => true }.IsAvailable("/outro"));
        }

        [Fact]
        public void A_registered_folder_that_is_gone_is_kept_only_when_asked_and_only_for_the_same_id_and_folder() {
            using var h = new HostEnv();
            h.AddRoot();
            h.Drive();
            string id = h.Root().Id;
            var setting = new LibraryRootSetting { id = id, path = h.Obs, stableSeconds = 9 };
            Directory.Delete(h.Obs);

            Assert.Equal(RootRejection.NotFound, h.Service.Registry.Validate(setting).Rejection);
            var kept = h.Service.Registry.Validate(setting, keepKnownOffline: true);
            Assert.True(kept.Ok);
            Assert.True(kept.Offline);
            // another id, or another folder, is a folder that is not there
            Assert.Equal(RootRejection.NotFound, h.Service.Registry.Validate(new LibraryRootSetting { id = "outro", path = h.Obs }, true).Rejection);
            Assert.Equal(RootRejection.NotFound, h.Service.Registry.Validate(new LibraryRootSetting { id = id, path = h.Obs2 }, true).Rejection);
            Assert.Equal(RootRejection.NotFound, h.Service.Registry.Validate(new LibraryRootSetting { path = h.Obs }, true).Rejection);
        }

        [Fact]
        public void A_setting_without_an_id_stands_for_the_folder_it_already_has() {
            using var h = new HostEnv();
            var registry = h.Service.Registry;
            Assert.Null(registry.IdFor(null));
            Assert.Null(registry.IdFor(new LibraryRootSetting { path = "relativo" }));
            Assert.Null(registry.IdFor(new LibraryRootSetting { path = "" }));
            Assert.Equal("meu", registry.IdFor(new LibraryRootSetting { id = "meu", path = "x" }));

            var made = registry.Register(new LibraryRootSetting { path = h.Obs });
            Assert.True(made.Ok);
            Assert.Equal(made.RootId, registry.IdFor(new LibraryRootSetting { path = h.Obs + Path.DirectorySeparatorChar }));
            Assert.Equal(RootRegistry.NewId(h.Obs2), registry.IdFor(new LibraryRootSetting { path = h.Obs2 }));
        }

        // the real FileSystemWatcher, on this machine's disk: only that its events reach the hint, filtered, and that it closes
        [Fact]
        public void The_real_watcher_hints_at_videos_in_the_folder_and_in_subfolders_and_not_at_other_files() {
            string dir = Path.Combine(Path.GetTempPath(), "replays-fsw-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, "sub"));
            try {
                var names = new List<string>();
                using (var watcher = FileSystemFolderWatcherFactory.Instance.Create(dir, true, name => { lock (names) names.Add(name); }, _ => { })) {
                    File.WriteAllText(Path.Combine(dir, "notes.txt"), "x");
                    File.WriteAllBytes(Path.Combine(dir, "sub", "novo.mp4"), new byte[10]);
                    Assert.True(HostEnv.Wait(() => { lock (names) return names.Any(n => n.EndsWith("novo.mp4")); }), "no event for the video");
                    lock (names) Assert.DoesNotContain(names, n => n.EndsWith("notes.txt"));
                }
                // closed: nothing more arrives
                int count;
                lock (names) count = names.Count;
                File.WriteAllBytes(Path.Combine(dir, "depois.mp4"), new byte[10]);
                Thread.Sleep(300);
                lock (names) Assert.Equal(count, names.Count);
                // a folder that is not there cannot be watched: the caller finds out and goes on with the periodic scan
                Assert.ThrowsAny<Exception>(() => FileSystemFolderWatcherFactory.Instance.Create(Path.Combine(dir, "nao-existe"), true, _ => { }, _ => { }));
            }
            finally {
                try { Directory.Delete(dir, true); } catch (Exception) { }
            }
        }

        [Fact]
        public void The_importer_forgets_the_files_of_one_folder_only() {
            using var h = new HostEnv();
            Directory.CreateDirectory(h.Obs2);
            h.Put("a.mp4");
            h.Put("b.mp4", 5000, 2, h.Obs2);
            h.AddRoot();
            h.AddRoot(h.Obs2);
            h.Drive();
            Assert.Equal(2, h.Importer().Waiting);

            Assert.Equal(1, h.Importer().Forget(h.Root().Id));

            Assert.Equal(1, h.Importer().Waiting);
        }
    }
}
