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
    // the messages of the import as the interface sees them: what it asks, what the host answers, and what the host refuses
    sealed class FlowHost : IDisposable {
        public ImportEnv Env { get; } = new();
        public List<(string Message, JsonElement Data)> Sent { get; } = new();
        public ImportCoordinator Coordinator { get; }
        public List<string> Picked { get; set; }
        public Func<List<string>> Picker;
        public string DefaultMode = "reference";
        public List<string> Log { get; } = new();
        public Action<string, string> Sink;

        public FlowHost(bool picker = true, bool inline = true) {
            Picker = () => Picked;
            Coordinator = new ImportCoordinator(
                Env.Import,
                (message, data) => {
                    lock (Sent) Sent.Add((message, JsonDocument.Parse(data).RootElement.Clone()));
                    Sink?.Invoke(message, data);
                },
                picker ? () => Picker() : null,
                () => DefaultMode,
                () => Env.Now,
                line => { lock (Log) Log.Add(line); },
                inline ? work => { work(); return Task.CompletedTask; } : null);
        }

        public void Dispose() => Env.Dispose();

        public List<JsonElement> Of(string message) { lock (Sent) return Sent.Where(s => s.Message == message).Select(s => s.Data).ToList(); }
        public string LastNotice() => Of("ImportNotice").Last().GetProperty("code").GetString();
        public string LastScope() => Of("ImportNotice").Last().TryGetProperty("scope", out var scope) && scope.ValueKind == JsonValueKind.String ? scope.GetString() : null;
        public JsonElement Plan() => Of("ImportPlan").Last();
        public string PlanId() => Plan().GetProperty("planId").GetString();

        public static string PreviewJson(params string[] paths) => JsonSerializer.Serialize(new { paths });

        public string CommitJson(string mode, string planId, params object[] rows) => JsonSerializer.Serialize(new { planId, mode, rows });

        public static object Row(string path, string game = "Valorant", string title = null, bool anyway = false, DateTime? capturedAtUtc = null) =>
            new { path, game, title, importAnyway = anyway, capturedAtUtc };

        // a preview of these paths, and the id of its plan
        public string PlanOf(params string[] paths) {
            Coordinator.Preview(PreviewJson(paths)).Wait();
            return PlanId();
        }
    }

    public class ImportFlowCapabilityTests {
        [Fact]
        public void Dragging_files_in_is_not_offered_because_no_runtime_has_been_verified() {
            Assert.False(ImportCapabilities.DragPathsVerified);
            var json = JsonSerializer.SerializeToElement(ImportCapabilities.Describe(true), LibraryJson.Options);
            Assert.False(json.GetProperty("dragPaths").GetBoolean());
            Assert.True(json.GetProperty("picker").GetBoolean());
            Assert.True(json.GetProperty("pathField").GetBoolean());
            Assert.False(json.GetProperty("watcher").GetBoolean());
        }

        [Fact]
        public void Without_a_dialog_the_interface_is_told_so_and_keeps_the_typed_path() {
            var json = JsonSerializer.SerializeToElement(ImportCapabilities.Describe(false), LibraryJson.Options);
            Assert.False(json.GetProperty("picker").GetBoolean());
            Assert.True(json.GetProperty("pathField").GetBoolean());
        }
    }

    public class ImportFlowPickTests {
        [Fact]
        public void The_picker_answers_with_the_preview_of_the_files_chosen() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000);
            h.Picked = [a];
            h.Coordinator.Pick().Wait();
            var plan = h.Plan();
            Assert.StartsWith("p_", plan.GetProperty("planId").GetString());
            var row = Assert.Single(plan.GetProperty("rows").EnumerateArray());
            Assert.Equal(a, row.GetProperty("path").GetString());
            Assert.Equal("ready", row.GetProperty("status").GetString());
            Assert.Equal("a", row.GetProperty("suggestedTitle").GetString());
            Assert.Equal("Capturas", row.GetProperty("suggestedGame").GetString());
            Assert.Equal("reference", plan.GetProperty("defaultMode").GetString());
            Assert.False(h.Coordinator.IsBusy);
        }

        [Fact]
        public void The_default_mode_of_the_settings_is_in_the_plan() {
            using var h = new FlowHost();
            h.DefaultMode = "copy";
            h.Picked = [h.Env.Put(h.Env.Src, "a.mp4", 3000)];
            h.Coordinator.Pick().Wait();
            Assert.Equal("copy", h.Plan().GetProperty("defaultMode").GetString());
            // whatever else the setting holds, it is one of the two
            h.DefaultMode = "move";
            h.Coordinator.Pick().Wait();
            Assert.Equal("reference", h.Plan().GetProperty("defaultMode").GetString());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("Copy")]
        [InlineData("externalMediaUri")]
        public void A_default_mode_that_is_not_exactly_reference_or_copy_is_reference(string saved) {
            using var h = new FlowHost();
            h.DefaultMode = saved;
            h.Picked = [h.Env.Put(h.Env.Src, "a.mp4", 3000)];
            h.Coordinator.Pick().Wait();
            Assert.Equal("reference", h.Plan().GetProperty("defaultMode").GetString());
        }

        [Fact]
        public void A_change_of_the_setting_is_in_the_next_plan_without_a_new_coordinator() {
            using var h = new FlowHost();
            h.Picked = [h.Env.Put(h.Env.Src, "a.mp4", 3000)];
            h.Coordinator.Pick().Wait();
            Assert.Equal("reference", h.Plan().GetProperty("defaultMode").GetString());
            h.DefaultMode = "copy";
            h.Coordinator.Pick().Wait();
            Assert.Equal("copy", h.Plan().GetProperty("defaultMode").GetString());
            h.DefaultMode = "reference";
            h.Coordinator.Pick().Wait();
            Assert.Equal("reference", h.Plan().GetProperty("defaultMode").GetString());
        }

        [Fact]
        public void A_closed_dialog_is_said_and_makes_no_plan() {
            using var h = new FlowHost();
            h.Picked = [];
            h.Coordinator.Pick().Wait();
            Assert.Equal("PickCancelled", h.LastNotice());
            Assert.Empty(h.Of("ImportPlan"));
            h.Picked = null;
            h.Coordinator.Pick().Wait();
            Assert.Equal("PickCancelled", h.LastNotice());
        }

        [Fact]
        public void A_dialog_that_fails_does_not_throw_into_the_message_loop() {
            using var h = new FlowHost();
            h.Picker = () => throw new InvalidOperationException("no window");
            h.Coordinator.Pick().Wait();
            Assert.Equal("PickFailed", h.LastNotice());
            Assert.False(h.Coordinator.IsBusy);
        }

        [Fact]
        public void Where_there_is_no_dialog_the_pick_is_refused_and_the_typed_path_still_works() {
            using var h = new FlowHost(picker: false);
            Assert.False(h.Coordinator.PickerAvailable);
            h.Coordinator.Pick().Wait();
            Assert.Equal("PickerUnavailable", h.LastNotice());
            string a = h.Env.Put(h.Env.Src, "a.mkv", 3000);
            h.Coordinator.Preview(FlowHost.PreviewJson(a)).Wait();
            Assert.Equal(1, h.Plan().GetProperty("ready").GetInt32());
        }
    }

    public class ImportFlowPreviewTests {
        [Fact]
        public void A_typed_path_loses_the_quotes_of_copy_as_path_and_blank_lines_are_nothing() {
            Assert.Equal(@"C:\a b\c.mp4", ImportCoordinator.CleanTyped("  \"C:\\a b\\c.mp4\"  "));
            Assert.Null(ImportCoordinator.CleanTyped("   "));
            Assert.Null(ImportCoordinator.CleanTyped("\"\""));
            Assert.Null(ImportCoordinator.CleanTyped(null));
            // a quote inside is part of the name, and the host decides whether it is one
            Assert.Equal("/v/a\"b.mp4", ImportCoordinator.CleanTyped("/v/a\"b.mp4"));
        }

        [Fact]
        public void The_preview_says_ready_rejected_and_duplicate_per_row_with_what_is_needed_to_confirm() {
            using var h = new FlowHost();
            string ok = h.Env.Put(h.Env.Src, "ok.mp4", 5000, 1);
            string again = h.Env.Put(h.Env.Src, "again.mp4", 7000, 2);
            string text = Path.Combine(h.Env.Src, "notes.txt");
            File.WriteAllText(text, "x");
            string gone = Path.Combine(h.Env.Src, "gone.mp4");
            // one of them is already in the library
            Assert.Equal(1, h.Env.Import.Commit(h.Env.Commit(ImportMode.Reference, again)).Imported);

            h.Coordinator.Preview(FlowHost.PreviewJson("\"" + ok + "\"", again, text, gone, "  ")).Wait();

            var rows = h.Plan().GetProperty("rows").EnumerateArray().ToDictionary(r => r.GetProperty("fileName").GetString());
            Assert.Equal(4, rows.Count);
            Assert.Equal("ready", rows["ok.mp4"].GetProperty("status").GetString());
            Assert.False(rows["ok.mp4"].GetProperty("needsConfirmation").GetBoolean());
            Assert.Equal("duplicate", rows["again.mp4"].GetProperty("status").GetString());
            Assert.Equal("samePath", rows["again.mp4"].GetProperty("duplicate").GetString());
            Assert.Equal("rejected", rows["notes.txt"].GetProperty("status").GetString());
            Assert.Equal("extension", rows["notes.txt"].GetProperty("rejection").GetString());
            Assert.Equal("notFound", rows["gone.mp4"].GetProperty("rejection").GetString());
            Assert.Equal(1, h.Plan().GetProperty("ready").GetInt32());
            Assert.Equal(1, h.Plan().GetProperty("duplicates").GetInt32());
            Assert.Equal(2, h.Plan().GetProperty("rejected").GetInt32());
        }

        [Fact]
        public void A_folder_becomes_rows_and_subfolders_only_when_asked() {
            using var h = new FlowHost();
            h.Env.Put(h.Env.Src, "top.mp4", 1000, 1);
            h.Env.Put(Path.Combine(h.Env.Src, "sub"), "deep.mp4", 1000, 2);
            h.Coordinator.Preview(FlowHost.PreviewJson(h.Env.Src)).Wait();
            Assert.Single(h.Plan().GetProperty("rows").EnumerateArray());
            h.Coordinator.Preview(JsonSerializer.Serialize(new { paths = new[] { h.Env.Src }, includeSubfolders = true })).Wait();
            Assert.Equal(2, h.Plan().GetProperty("rows").GetArrayLength());
        }

        [Theory]
        [InlineData("not json")]
        [InlineData("")]
        [InlineData("null")]
        [InlineData("{}")]
        [InlineData("{\"paths\":\"C:\\\\a.mp4\"}")]
        [InlineData("{\"paths\":[1,2]}")]
        [InlineData("{\"paths\":[\"x\"],\"includeSubfolders\":\"yes\"}")]
        [InlineData("{\"paths\":[\"x\"],\"gameFrom\":\"nowhere\"}")]
        [InlineData("[]")]
        [InlineData("{\"paths\":[null,\"\"]}")]
        public void A_malformed_preview_is_refused_with_a_notice_and_nothing_throws(string json) {
            using var h = new FlowHost();
            h.Coordinator.Preview(json).Wait();
            Assert.Empty(h.Of("ImportPlan"));
            Assert.NotEmpty(h.Of("ImportNotice"));
            Assert.False(h.Coordinator.IsBusy);
            Assert.Null(h.Coordinator.CurrentPlanId);
        }

        [Fact]
        public void A_path_too_long_and_a_list_too_long_are_refused_before_anything_is_read() {
            using var h = new FlowHost();
            h.Coordinator.Preview(FlowHost.PreviewJson(new string('a', ImportCoordinator.MaxPathLength + 1))).Wait();
            Assert.Equal("PathTooLong", h.LastNotice());
            h.Coordinator.Preview(FlowHost.PreviewJson(Enumerable.Range(0, ImportService.MaxRows + 1).Select(i => "/x/" + i + ".mp4").ToArray())).Wait();
            Assert.Equal("TooManyPaths", h.LastNotice());
            Assert.Empty(h.Of("ImportPlan"));
            Assert.Empty(h.Env.Probe.Calls);
        }

        [Fact]
        public void A_path_that_is_a_link_or_relative_is_a_rejected_row_not_a_failure_of_the_preview() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 1000);
            h.Env.Files.Links.Add(a);
            h.Coordinator.Preview(FlowHost.PreviewJson(a, "..\\..\\x.mp4")).Wait();
            var rows = h.Plan().GetProperty("rows").EnumerateArray().ToList();
            Assert.All(rows, r => Assert.Equal("rejected", r.GetProperty("status").GetString()));
            Assert.Contains(rows, r => r.GetProperty("rejection").GetString() == "link");
        }

        [Fact]
        public void A_preview_cannot_start_while_another_runs_and_a_cancel_ends_it() {
            using var h = new FlowHost(inline: false);
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000);
            var inRead = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            h.Env.Files.OnStat = p => {
                if (p == a) { inRead.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
            };
            var first = h.Coordinator.Preview(FlowHost.PreviewJson(a));
            Assert.True(inRead.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(h.Coordinator.IsBusy);
            h.Coordinator.Preview(FlowHost.PreviewJson(a)).Wait();
            Assert.Equal("Busy", h.LastNotice());
            h.Coordinator.Cancel();
            release.Set();
            Assert.True(first.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(h.Coordinator.IsBusy);
            Assert.Empty(h.Of("ImportPlan"));
            Assert.Equal("PreviewCancelled", h.LastNotice());
        }
    }

    public class ImportFlowCommitTests {
        [Fact]
        public void A_commit_imports_with_the_game_title_and_date_the_user_edited_and_reports_each_row() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000, 1);
            string b = h.Env.Put(h.Env.Src, "b.mp4", 4000, 2);
            string before = ImportEnv.Snapshot(h.Env.Src);
            string id = h.PlanOf(a, b);

            var date = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a, "Apex", "My clutch", capturedAtUtc: date), FlowHost.Row(b, "Apex"))).Wait();

            var done = Assert.Single(h.Of("ImportDone"));
            Assert.Equal("reference", done.GetProperty("mode").GetString());
            Assert.False(done.GetProperty("cancelled").GetBoolean());
            var report = done.GetProperty("report");
            Assert.Equal(2, report.GetProperty("imported").GetInt32());
            Assert.Equal(0, report.GetProperty("failed").GetInt32());
            var items = report.GetProperty("items").EnumerateArray().ToList();
            Assert.All(items, i => Assert.Equal("imported", i.GetProperty("outcome").GetString()));
            var first = h.Env.Store.Find(items[0].GetProperty("mediaId").GetString());
            Assert.Equal("Apex", first.Game);
            Assert.Equal("My clutch", first.Title);
            // the source is as it was
            Assert.Equal(before, ImportEnv.Snapshot(h.Env.Src));
            Assert.False(h.Coordinator.IsBusy);
            Assert.NotEmpty(h.Of("ImportProgress"));
        }

        [Fact]
        public void A_duplicate_is_skipped_unless_the_user_confirmed_that_row() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000, 1);
            string copy = h.Env.Put(Path.Combine(h.Env.Src, "other"), "a-copy.mp4", 3000, 1);
            Assert.Equal(1, h.Env.Import.Commit(h.Env.Commit(ImportMode.Reference, a)).Imported);

            string id = h.PlanOf(a, copy);
            var rows = h.Plan().GetProperty("rows").EnumerateArray().ToDictionary(r => r.GetProperty("fileName").GetString());
            Assert.True(rows["a-copy.mp4"].GetProperty("needsConfirmation").GetBoolean());
            Assert.True(rows["a.mp4"].GetProperty("needsConfirmation").GetBoolean());

            // no to one, yes to the other
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a), FlowHost.Row(copy, anyway: true))).Wait();
            var report = h.Of("ImportDone").Last().GetProperty("report");
            Assert.Equal(1, report.GetProperty("imported").GetInt32());
            Assert.Equal(1, report.GetProperty("duplicates").GetInt32());
            var items = report.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal("skippedDuplicate", items[0].GetProperty("outcome").GetString());
            Assert.Equal("SamePath", items[0].GetProperty("code").GetString());
            Assert.Equal("imported", items[1].GetProperty("outcome").GetString());
            Assert.Equal(2, h.Env.Store.Items.Count(i => i.Kind == MediaKind.Import));
        }

        [Fact]
        public void A_commit_names_only_what_the_preview_showed() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000, 1);
            string stranger = h.Env.Put(h.Env.Src, "stranger.mp4", 3000, 2);
            string id = h.PlanOf(a);
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a), FlowHost.Row(stranger))).Wait();
            Assert.Equal("PathNotInPlan", h.LastNotice());
            Assert.Equal("commit", h.LastScope());
            Assert.Empty(h.Of("ImportDone"));
            // nothing was done, not even the row that was in the plan
            Assert.Empty(h.Env.Store.Items.Where(i => i.Kind == MediaKind.Import));
            Assert.False(h.Coordinator.IsBusy);
        }

        [Fact]
        public void A_commit_of_a_plan_that_is_not_the_current_one_is_refused() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000);
            string old = h.PlanOf(a);
            string current = h.PlanOf(a);
            Assert.NotEqual(old, current);
            h.Coordinator.Commit(h.CommitJson("reference", old, FlowHost.Row(a))).Wait();
            Assert.Equal("UnknownPlan", h.LastNotice());
            Assert.Equal("commit", h.LastScope());
            h.Coordinator.Commit(h.CommitJson("reference", "p_made_up", FlowHost.Row(a))).Wait();
            Assert.Equal("UnknownPlan", h.LastNotice());
            Assert.Empty(h.Of("ImportDone"));
        }

        [Fact]
        public void A_commit_without_a_plan_is_refused() {
            using var h = new FlowHost();
            h.Coordinator.Commit(h.CommitJson("reference", "p_x", FlowHost.Row("/x/a.mp4"))).Wait();
            Assert.Equal("UnknownPlan", h.LastNotice());
        }

        [Theory]
        [InlineData("not json")]
        [InlineData("")]
        [InlineData("{}")]
        [InlineData("{\"planId\":\"p\",\"mode\":\"copy\"}")]
        [InlineData("{\"planId\":\"p\",\"mode\":\"move\",\"rows\":[]}")]
        [InlineData("{\"planId\":\"p\",\"mode\":\"reference\",\"rows\":\"a\"}")]
        [InlineData("{\"planId\":\"p\",\"mode\":\"reference\",\"rows\":[{\"path\":5}]}")]
        [InlineData("{\"planId\":\"p\",\"mode\":\"reference\",\"rows\":[{\"path\":\"a\",\"capturedAtUtc\":\"yesterday\"}]}")]
        [InlineData("{\"planId\":7,\"mode\":\"reference\",\"rows\":[]}")]
        public void A_malformed_commit_is_refused_with_a_notice_and_nothing_throws(string json) {
            using var h = new FlowHost();
            h.Env.Put(h.Env.Src, "a.mp4", 3000);
            h.Coordinator.Commit(json).Wait();
            Assert.NotEmpty(h.Of("ImportNotice"));
            Assert.Equal("commit", h.LastScope());
            Assert.Empty(h.Of("ImportDone"));
            Assert.False(h.Coordinator.IsBusy);
        }

        [Fact]
        public void A_commit_with_no_rows_and_a_row_with_no_path_do_nothing() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000);
            string id = h.PlanOf(a);
            h.Coordinator.Commit(h.CommitJson("reference", id)).Wait();
            Assert.Equal("NoRows", h.LastNotice());
            Assert.Equal("commit", h.LastScope());
            h.Coordinator.Commit("{\"planId\":\"" + id + "\",\"mode\":\"reference\",\"rows\":[{\"game\":\"x\"}]}").Wait();
            Assert.Equal("PathNotInPlan", h.LastNotice());
            Assert.Empty(h.Of("ImportDone"));
        }

        [Fact]
        public void A_row_the_preview_rejected_is_reported_as_a_failure_by_the_host_check_not_imported() {
            using var h = new FlowHost();
            string text = Path.Combine(h.Env.Src, "notes.txt");
            File.WriteAllText(text, "x");
            string id = h.PlanOf(text);
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(text))).Wait();
            var report = h.Of("ImportDone").Last().GetProperty("report");
            Assert.Equal(0, report.GetProperty("imported").GetInt32());
            Assert.Equal(1, report.GetProperty("failed").GetInt32());
            Assert.Equal("Extension", report.GetProperty("items")[0].GetProperty("code").GetString());
        }

        [Fact]
        public void A_file_that_changes_after_the_preview_is_checked_again_at_the_commit() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000);
            string id = h.PlanOf(a);
            File.Delete(a);
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a))).Wait();
            var item = h.Of("ImportDone").Last().GetProperty("report").GetProperty("items")[0];
            Assert.Equal("failed", item.GetProperty("outcome").GetString());
            Assert.Equal("NotFound", item.GetProperty("code").GetString());
        }

        [Fact]
        public void A_failure_is_reported_for_its_row_and_the_others_still_go_in_a_partial_report() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000, 1);
            string bad = h.Env.Put(h.Env.Src, "bad.mp4", 3100, 2);
            string c = h.Env.Put(h.Env.Src, "c.mp4", 3200, 3);
            h.Env.Probe.Answer = p => p == bad
                ? new ImportProbeResult { Outcome = ProbeOutcome.NotMedia, Message = "no video stream" }
                : new ImportProbeResult { Outcome = ProbeOutcome.Ok, DurationSec = 10, Fps = 30, HasVideo = true };
            string id = h.PlanOf(a, bad, c);
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a), FlowHost.Row(bad), FlowHost.Row(c))).Wait();
            var report = h.Of("ImportDone").Last().GetProperty("report");
            Assert.Equal((2, 1, 0), (report.GetProperty("imported").GetInt32(), report.GetProperty("failed").GetInt32(), report.GetProperty("cancelled").GetInt32()));
            var items = report.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal("failed", items[1].GetProperty("outcome").GetString());
            Assert.Equal("NotPlayable", items[1].GetProperty("code").GetString());
            Assert.Equal("imported", items[2].GetProperty("outcome").GetString());
        }

        [Fact]
        public void Without_room_to_copy_the_row_fails_with_the_offer_of_a_reference_and_the_retry_works() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 50_000, 1);
            h.Env.Volume.Info = new VolumeInfo { Known = true, TotalBytes = 1L << 30, FreeBytes = 10_000 };
            string id = h.PlanOf(a);
            string before = ImportEnv.Snapshot(h.Env.Lib);

            h.Coordinator.Commit(h.CommitJson("copy", id, FlowHost.Row(a))).Wait();
            var item = h.Of("ImportDone").Last().GetProperty("report").GetProperty("items")[0];
            Assert.Equal("failed", item.GetProperty("outcome").GetString());
            Assert.Equal("InsufficientSpace", item.GetProperty("code").GetString());
            Assert.True(item.GetProperty("offerReference").GetBoolean());
            Assert.Equal("copy", item.GetProperty("mode").GetString());
            // nothing was created for the copy
            Assert.Equal(before, ImportEnv.Snapshot(h.Env.Lib));
            Assert.Empty(h.Env.Parts());

            // the plan is still valid: the same row, by reference
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a))).Wait();
            var retried = h.Of("ImportDone").Last().GetProperty("report");
            Assert.Equal(1, retried.GetProperty("imported").GetInt32());
            Assert.False(retried.GetProperty("items")[0].GetProperty("offerReference").GetBoolean());
        }

        [Fact]
        public void A_copy_goes_into_the_library_and_leaves_the_source_alone() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 20_000, 1);
            string before = ImportEnv.Snapshot(h.Env.Src);
            string id = h.PlanOf(a);
            h.Coordinator.Commit(h.CommitJson("copy", id, FlowHost.Row(a, "Apex", "Mine"))).Wait();
            var item = h.Of("ImportDone").Last().GetProperty("report").GetProperty("items")[0];
            Assert.Equal("imported", item.GetProperty("outcome").GetString());
            Assert.Equal(before, ImportEnv.Snapshot(h.Env.Src));
            Assert.True(File.Exists(Path.Combine(h.Env.Lib, "Apex", "a-imp.mp4")));
        }

        [Fact]
        public void The_end_of_the_job_is_told_to_the_caller_to_refresh_the_lists_and_a_refresh_that_throws_hides_nothing() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000);
            ImportReport seen = null;
            h.Coordinator.Commit(h.CommitJson("reference", h.PlanOf(a), FlowHost.Row(a)), r => seen = r).Wait();
            Assert.Equal(1, seen.Imported);
            string b = h.Env.Put(h.Env.Src, "b.mp4", 3100, 2);
            h.Coordinator.Commit(h.CommitJson("reference", h.PlanOf(b), FlowHost.Row(b)), _ => throw new InvalidOperationException("x")).Wait();
            Assert.Equal(2, h.Of("ImportDone").Count);
            Assert.False(h.Coordinator.IsBusy);
        }
    }

    public class ImportFlowJobTests {
        [Fact]
        public void A_cancel_during_the_job_stops_it_marks_the_rest_and_removes_the_partial_copy() {
            using var h = new FlowHost(inline: false);
            string a = h.Env.Put(h.Env.Src, "a.mp4", 60_000, 1);
            string b = h.Env.Put(h.Env.Src, "b.mp4", 3000, 2);
            string c = h.Env.Put(h.Env.Src, "c.mp4", 3000, 3);
            string id = h.PlanOf(a, b, c);
            var midCopy = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            h.Env.Files.AfterRead = (path, n) => {
                if (path == a && n == 3) { midCopy.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
            };

            var job = h.Coordinator.Commit(h.CommitJson("copy", id, FlowHost.Row(a), FlowHost.Row(b), FlowHost.Row(c)));
            Assert.True(midCopy.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(h.Coordinator.IsBusy);
            Assert.NotEmpty(h.Env.Parts());
            h.Coordinator.Cancel();
            release.Set();
            Assert.True(job.Wait(TimeSpan.FromSeconds(10)));

            var done = h.Of("ImportDone").Single();
            Assert.True(done.GetProperty("cancelled").GetBoolean());
            var report = done.GetProperty("report");
            Assert.Equal(0, report.GetProperty("imported").GetInt32());
            Assert.Equal(3, report.GetProperty("cancelled").GetInt32());
            Assert.All(report.GetProperty("items").EnumerateArray(), i => Assert.Equal("cancelled", i.GetProperty("outcome").GetString()));
            Assert.Empty(h.Env.Parts());
            Assert.Empty(Directory.EnumerateFiles(h.Env.Lib, "*", SearchOption.AllDirectories));
            Assert.False(h.Coordinator.IsBusy);
            // the plan is kept: the user can start over from the same preview
            Assert.Equal(id, h.Coordinator.CurrentPlanId);
        }

        [Fact]
        public void A_cancel_between_files_keeps_what_was_done_in_a_partial_report() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000, 1);
            string b = h.Env.Put(h.Env.Src, "b.mp4", 3100, 2);
            string c = h.Env.Put(h.Env.Src, "c.mp4", 3200, 3);
            string id = h.PlanOf(a, b, c);
            // the user presses cancel while the second file is being looked at
            h.Env.Probe.OnProbe = p => { if (p == b) h.Coordinator.Cancel(); };
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a), FlowHost.Row(b), FlowHost.Row(c))).Wait();
            var done = h.Of("ImportDone").Single();
            Assert.True(done.GetProperty("cancelled").GetBoolean());
            var report = done.GetProperty("report");
            Assert.Equal(1, report.GetProperty("imported").GetInt32());
            Assert.Equal(2, report.GetProperty("cancelled").GetInt32());
            var items = report.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("outcome").GetString()).ToList();
            Assert.Equal(new[] { "imported", "cancelled", "cancelled" }, items);
            Assert.Single(h.Env.Store.Items.Where(i => i.Kind == MediaKind.Import));
        }

        [Fact]
        public void A_cancel_with_no_job_drops_the_plan() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000);
            string id = h.PlanOf(a);
            h.Coordinator.Cancel();
            Assert.Null(h.Coordinator.CurrentPlanId);
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a))).Wait();
            Assert.Equal("UnknownPlan", h.LastNotice());
            // and a cancel with nothing to cancel is harmless
            h.Coordinator.Cancel();
        }

        [Fact]
        public void Only_one_job_runs_at_a_time() {
            using var h = new FlowHost(inline: false);
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000, 1);
            string b = h.Env.Put(h.Env.Src, "b.mp4", 3100, 2);
            string id = h.PlanOf(a, b);
            var inProbe = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            h.Env.Probe.OnProbe = p => { if (p == a) { inProbe.Set(); release.Wait(TimeSpan.FromSeconds(10)); } };

            var job = h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a)));
            Assert.True(inProbe.Wait(TimeSpan.FromSeconds(10)));

            // a second commit, a preview, and a pick: all turned down, and the first goes on untouched
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(b))).Wait();
            Assert.Equal("Busy", h.LastNotice());
            Assert.Equal("commit", h.LastScope());
            h.Coordinator.Preview(FlowHost.PreviewJson(b)).Wait();
            Assert.Equal("Busy", h.LastNotice());
            // a refused preview says nothing about a job: only a commit's refusal is scoped
            Assert.Null(h.LastScope());
            h.Picked = [b];
            h.Coordinator.Pick().Wait();
            Assert.Equal("Busy", h.LastNotice());
            Assert.Equal(id, h.Coordinator.CurrentPlanId);

            release.Set();
            Assert.True(job.Wait(TimeSpan.FromSeconds(10)));
            var done = Assert.Single(h.Of("ImportDone"));
            Assert.Equal(1, done.GetProperty("report").GetProperty("imported").GetInt32());
            // free again
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(b))).Wait();
            Assert.Equal(2, h.Of("ImportDone").Count);
        }

        [Fact]
        public void Progress_is_said_when_the_file_or_phase_changes_and_not_for_every_chunk_while_bytes_move() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 400_000, 1);
            string id = h.PlanOf(a);
            // the clock does not move: only a change of phase, file or count is worth a message
            h.Coordinator.Commit(h.CommitJson("copy", id, FlowHost.Row(a))).Wait();
            var progress = h.Of("ImportProgress");
            // ~100 chunks of 4 KiB were copied, and only a few messages left
            Assert.InRange(progress.Count, 1, 10);
            Assert.Contains(progress, p => p.GetProperty("phase").GetString() == "copying");
            Assert.All(progress, p => Assert.Equal(1, p.GetProperty("total").GetInt32()));
        }

        [Fact]
        public void Progress_while_a_recording_is_on_says_it_is_paused() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000, 1);
            string id = h.PlanOf(a);
            h.Env.Recording = true;
            h.Env.OnWait = n => h.Env.Recording = false;
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a))).Wait();
            Assert.Contains(h.Of("ImportProgress"), p => p.GetProperty("paused").GetBoolean());
            Assert.Equal(1, h.Of("ImportDone").Single().GetProperty("report").GetProperty("imported").GetInt32());
        }

        [Fact]
        public void A_sender_that_throws_does_not_break_the_job_and_the_job_ends_free() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000);
            string id = h.PlanOf(a);
            h.Sink = (_, _) => throw new InvalidOperationException("the interface is gone");
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a))).Wait();
            Assert.False(h.Coordinator.IsBusy);
            Assert.Single(h.Env.Store.Items.Where(i => i.Kind == MediaKind.Import));
            Assert.Contains(h.Log, l => l.Contains("could not be sent"));
        }

        [Fact]
        public void A_probe_that_fails_in_a_way_nobody_planned_fails_its_row_and_frees_the_job() {
            using var h = new FlowHost();
            string a = h.Env.Put(h.Env.Src, "a.mp4", 3000);
            string id = h.PlanOf(a);
            h.Env.Probe.Answer = _ => throw new InvalidOperationException("boom");
            h.Coordinator.Commit(h.CommitJson("reference", id, FlowHost.Row(a))).Wait();
            var item = h.Of("ImportDone").Single().GetProperty("report").GetProperty("items")[0];
            Assert.Equal("failed", item.GetProperty("outcome").GetString());
            Assert.Equal("Unexpected", item.GetProperty("code").GetString());
            Assert.False(h.Coordinator.IsBusy);
        }
    }
}
