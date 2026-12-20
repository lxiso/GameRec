using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace RePlays.Tests {
    // E3.6b2b2c: what LibraryRootSetting.watch means. On: the folder is walked for new videos and what is found is brought in.
    // Off: the folder is kept (name, path) and only looked at to say whether what it holds is still there
    public class WatchSettingTests {
        static string Json(object value) => JsonSerializer.Serialize(value);

        static JsonElement Last(HostEnv h, string message) {
            var all = h.Messages(message);
            Assert.NotEmpty(all);
            return JsonDocument.Parse(all[^1]).RootElement.Clone();
        }

        static string Snapshot(string folder) => string.Join("|", Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => p + ":" + (File.Exists(p) ? new FileInfo(p).Length + ":" + File.GetLastWriteTimeUtc(p).Ticks : "dir")));

        // brings one file in by the watcher, the way it is done every day
        static MediaRecord Bring(HostEnv h, string rel, int seed = 1, string folder = null) {
            if (folder == null && !h.Settings.roots.Any(r => r.path == h.Obs)) h.AddRoot();
            h.Put(rel, 4000 + seed, seed, folder);
            h.Drive();
            // the periodic scan sees it, and a second look says it stopped changing
            h.Pass(310);
            h.Pass(6);
            return h.Env.Store.Items.Single(i => i.Rel == rel.Replace('\\', '/'));
        }

        // ---------------------------------------------------------------- an entry with watch off (a migrated folder)

        [Fact]
        public void An_entry_with_watch_off_is_kept_and_nothing_is_ever_brought_in_from_it() {
            using var h = new HostEnv();
            h.Put("Jogo/a.mp4");
            h.Put("b.mkv", 5000, 2);
            string before = Snapshot(h.Obs);
            h.AddRoot(null, s => { s.watch = false; s.label = "Antiga"; });

            h.Drive();
            h.Pass(400);
            h.Pass(400);

            var root = h.Env.Store.Roots.Single(r => r.Kind == RootKind.External);
            Assert.False(root.Watch);
            Assert.Empty(h.Env.Store.Items);
            Assert.Empty(h.Env.Store.Ledger);
            Assert.Empty(h.Watchers.Made);
            Assert.Empty(h.Env.Probe.Calls);
            Assert.Equal(0, h.Importer().Waiting);
            Assert.Equal(0, h.Importer().Ready);
            Assert.Equal(before, Snapshot(h.Obs));
            var shown = h.Scheduler.Status().Roots.Single();
            Assert.Equal("unwatched", shown.Kind);
            Assert.Equal("unwatched", shown.State);
            Assert.Equal("Antiga", shown.Label);
            Assert.Equal(h.Obs, shown.Path);
            Assert.Equal("off", shown.Watcher);
            Assert.Equal(0, h.Scheduler.Status().ReferenceRootsTotal);
        }

        [Fact]
        public void A_migrated_settings_file_never_turns_into_automatic_import() {
            // the real migration writes watch=false, and what is read back from the file must be read as off
            var json = JsonNode.Parse("{\"version\":2,\"storageSettings\":{\"extraVideoSaveDir\":[\"X\"]}}").AsObject();
            using var h = new HostEnv();
            json["storageSettings"]["extraVideoSaveDir"] = new JsonArray(h.Obs);
            RePlays.Capture.SettingsMigration.Apply(json);
            var migrated = json["storageSettings"]["library"].Deserialize<LibrarySettings>(LibraryJson.Options);
            var setting = Assert.Single(migrated.roots);
            Assert.False(setting.watch);
            lock (h.Settings) h.Settings.roots.AddRange(migrated.roots);
            h.Put("a.mp4");
            h.Service.Reconfigure();

            h.Drive();
            h.Pass(60);

            Assert.Empty(h.Env.Store.Items);
            Assert.Empty(h.Watchers.Made);
            Assert.False(h.Env.Store.Roots.Single(r => r.Kind == RootKind.External).Watch);
        }

        [Fact]
        public void An_entry_that_does_not_say_watch_is_read_as_not_watched() {
            var setting = JsonSerializer.Deserialize<LibraryRootSetting>("{\"path\":\"C:\\\\x\"}", LibraryJson.Options);
            Assert.False(setting.watch);
        }

        [Fact]
        public void A_kept_entry_says_whether_what_it_holds_is_there_without_walking_the_folder() {
            using var h = new HostEnv();
            var item = Bring(h, "a.mp4");
            var setting = Assert.Single(h.Settings.roots);
            string id = h.Root().Id;

            setting.watch = false;
            h.Service.Reconfigure();
            h.Drive();
            h.Put("novo.mp4", 7000, 7);
            h.Pass(400);
            // what is new is not looked for, what was brought in is still checked
            Assert.Single(h.Env.Store.Items);
            File.Delete(Path.Combine(h.Obs, "a.mp4"));
            h.Pass(400);

            Assert.Equal(ItemState.Missing, h.Env.Store.Find(item.Id).State);
            Assert.Equal("unwatched", h.Root(id).Kind);
            Assert.Equal(1, h.Root(id).Missing);
            // and it comes back as it always did
            h.Put("a.mp4", item.SizeBytes > 0 ? (int)item.SizeBytes : 4001, 1);
            File.SetLastWriteTimeUtc(Path.Combine(h.Obs, "a.mp4"), item.MtimeUtc);
            h.Pass(400);
            Assert.Equal(ItemState.Ok, h.Env.Store.Find(item.Id).State);
            Assert.Single(h.Env.Store.Items);
        }

        // ---------------------------------------------------------------- watching turned off and on again

        [Fact]
        public void Turning_watch_off_closes_the_watcher_drops_what_waited_and_keeps_every_item() {
            using var h = new HostEnv();
            var item = Bring(h, "a.mp4");
            h.Env.Store.Apply(JournalOp.Upsert(Favorite(item)));
            var album = new LibraryAlbum { Id = "alb", Name = "Meus", CreatedUtc = h.Env.Now, MediaIds = [item.Id] };
            h.Env.Store.Apply(JournalOp.ForAlbum(album));
            // a file that is still being waited on when the user turns it off
            h.Put("espera.mp4", 5000, 2);
            h.Pass(310);
            Assert.True(h.Importer().Waiting > 0);
            Assert.Single(h.Watchers.Live);

            h.Settings.roots[0].watch = false;
            h.Service.Reconfigure();
            h.Drive();
            h.Pass(60);

            Assert.Empty(h.Watchers.Live);
            Assert.Equal(0, h.Importer().Waiting);
            Assert.Equal(0, h.Importer().Ready);
            var items = h.Env.Store.Items;
            Assert.Single(items);
            Assert.True(h.Env.Store.Find(item.Id).Favorite);
            Assert.Contains(item.Id, h.Env.Store.Albums.Single().MediaIds);
            Assert.Equal(LedgerState.Imported, h.Env.Store.Ledger.Single().State);
            Assert.True(File.Exists(Path.Combine(h.Obs, "espera.mp4")));
            Assert.False(h.Env.Store.FindRoot(item.RootId).Watch);
        }

        [Fact]
        public void Turning_watch_back_on_looks_at_the_folder_again_and_brings_in_only_what_is_new() {
            using var h = new HostEnv();
            var item = Bring(h, "a.mp4");
            h.Settings.roots[0].watch = false;
            h.Service.Reconfigure();
            h.Drive();
            h.Put("b.mp4", 5000, 2);
            h.Pass(400);
            Assert.Single(h.Env.Store.Items);

            h.Settings.roots[0].watch = true;
            h.Service.Reconfigure();
            h.Drive();
            h.Pass(6);

            Assert.Equal(2, h.Env.Store.Items.Count);
            Assert.Same(h.Env.Store.Find(item.Id).Id, item.Id);
            Assert.Single(h.Watchers.Live);
            Assert.True(h.Env.Store.FindRoot(item.RootId).Watch);
        }

        [Fact]
        public void A_folder_kept_with_watch_off_inside_a_watched_one_wins_and_the_watched_one_is_refused_with_the_reason() {
            using var h = new HostEnv();
            string inner = Path.Combine(h.Obs, "dentro");
            Directory.CreateDirectory(inner);
            h.AddRoot();
            h.AddRoot(inner, s => s.watch = false);
            h.Drive();

            var refused = h.Scheduler.Status().Roots.Single(r => r.State == "rejected");
            Assert.Equal(nameof(RootRejection.OverlapsRoot), refused.Rejection);
            Assert.Equal("watched", refused.Kind);
            Assert.Equal(h.Obs, refused.Path);
            Assert.Contains(h.Env.Store.Roots, r => r.Path == inner && r.Configured && !r.Watch);
            Assert.DoesNotContain(h.Env.Store.Roots, r => r.Watch);
        }

        [Fact]
        public void Turning_watch_on_for_a_folder_that_holds_one_kept_with_watch_off_is_refused_and_it_stays_off() {
            using var h = new HostEnv();
            string inner = Path.Combine(h.Obs, "dentro");
            Directory.CreateDirectory(inner);
            // the kept folder comes first; the one that holds it is added off and then turned on
            h.AddRoot(inner, s => s.watch = false);
            h.AddRoot(h.Obs, s => s.watch = false);
            h.Drive();
            var outer = h.Env.Store.Roots.Single(r => r.Path == h.Obs);
            Assert.False(outer.Watch);

            h.Settings.roots[1].watch = true;
            h.Service.Reconfigure();
            h.Drive();

            Assert.False(h.Env.Store.FindRoot(outer.Id).Watch);
            Assert.DoesNotContain(h.Env.Store.Roots, r => r.Watch);
            var refused = h.Scheduler.Status().Roots.Single(r => r.State == "rejected");
            Assert.Equal(nameof(RootRejection.OverlapsRoot), refused.Rejection);
            Assert.Equal("watched", refused.Kind);
        }

        [Fact]
        public void An_entry_that_is_off_and_cannot_be_registered_is_said_as_not_watched() {
            using var h = new HostEnv();
            h.AddRoot(Path.Combine(h.Env.Base, "nao-existe"), s => s.watch = false);
            h.Drive();

            var no = h.Scheduler.Status().Roots.Single();
            Assert.Equal("rejected", no.State);
            Assert.Equal("unwatched", no.Kind);
            Assert.Equal(nameof(RootRejection.NotFound), no.Rejection);
        }

        // ---------------------------------------------------------------- offline folders

        [Fact]
        public void Watch_changes_on_a_folder_that_is_not_there_are_kept_and_nothing_is_lost() {
            using var h = new HostEnv();
            var item = Bring(h, "a.mp4");
            h.Probe.Down.Add(h.Obs);
            h.Pass(400);
            Assert.Equal(RootState.Offline, h.Env.Store.FindRoot(item.RootId).State);

            // off while it is away
            h.Settings.roots[0].watch = false;
            h.Service.Reconfigure();
            h.Drive();
            Assert.False(h.Env.Store.FindRoot(item.RootId).Watch);
            Assert.Equal(RootState.Offline, h.Env.Store.FindRoot(item.RootId).State);
            Assert.Equal(ItemState.Offline, Availability.Effective(h.Env.Store.Find(item.Id), h.Env.Store.Roots));
            Assert.Equal("offline", h.Root(item.RootId).State);

            // on while it is away: nothing is walked, and when it is back the new file is found
            h.Settings.roots[0].watch = true;
            h.Service.Reconfigure();
            h.Drive();
            h.Put("b.mp4", 5000, 2);
            Assert.True(h.Env.Store.FindRoot(item.RootId).Watch);
            Assert.Single(h.Env.Store.Items);
            h.Probe.Down.Clear();
            h.Pass(400);
            h.Pass(6);

            Assert.Equal(RootState.Online, h.Env.Store.FindRoot(item.RootId).State);
            Assert.Equal(2, h.Env.Store.Items.Count);
            Assert.Equal(ItemState.Ok, Availability.Effective(h.Env.Store.Find(item.Id), h.Env.Store.Roots));
        }

        [Fact]
        public void An_offline_kept_folder_is_reconnected_by_the_availability_check_only() {
            using var h = new HostEnv();
            var item = Bring(h, "a.mp4");
            h.Settings.roots[0].watch = false;
            h.Service.Reconfigure();
            h.Drive();
            h.Probe.Down.Add(h.Obs);
            h.Pass(400);
            Assert.Equal("offline", h.Root(item.RootId).State);
            h.Put("c.mp4", 6000, 3);

            h.Probe.Down.Clear();
            h.Service.Scheduler.RequestScan(item.RootId);
            h.Pass(60);

            Assert.Equal(RootState.Online, h.Env.Store.FindRoot(item.RootId).State);
            Assert.Single(h.Env.Store.Items);
            Assert.Equal("unwatched", h.Root(item.RootId).State);
        }

        // ---------------------------------------------------------------- the messages

        [Fact]
        public void An_upsert_carries_watch_and_defaults_to_on() {
            using var h = new HostEnv();
            h.Service.Coordinator.Upsert(Json(new { root = new { path = h.Obs } }));
            Assert.True(Assert.Single(h.Settings.roots).watch);
            string id = h.Settings.roots[0].id;

            h.Service.Coordinator.Upsert(Json(new { root = new { id, path = h.Obs, watch = false } }));
            Assert.False(Assert.Single(h.Settings.roots).watch);
            var answer = Last(h, "RootsState").GetProperty("request");
            Assert.True(answer.GetProperty("ok").GetBoolean());
            Assert.False(answer.TryGetProperty("promoted", out var p) && p.GetBoolean());
            h.Drive();
            Assert.False(h.Env.Store.FindRoot(id).Watch);
            Assert.Equal("unwatched", h.Root(id).Kind);

            h.Service.Coordinator.Upsert(Json(new { root = new { id, path = h.Obs, watch = true } }));
            Assert.True(h.Settings.roots[0].watch);
            Assert.True(Last(h, "RootsState").GetProperty("request").GetProperty("promoted").GetBoolean());
            h.Drive();
            Assert.True(h.Env.Store.FindRoot(id).Watch);
            Assert.Equal("watched", h.Root(id).Kind);
        }

        [Fact]
        public void A_watch_that_is_not_a_boolean_is_turned_down() {
            using var h = new HostEnv();
            h.Service.Coordinator.Upsert("{\"root\":{\"path\":\"x\",\"watch\":\"sim\"}}");
            Assert.Equal("BadRequest", Last(h, "RootsNotice").GetProperty("code").GetString());
            h.Service.Coordinator.Remove("{\"id\":\"x\",\"forgetItems\":\"sim\"}");
            Assert.Equal("BadRequest", Last(h, "RootsNotice").GetProperty("code").GetString());
            Assert.Empty(h.Settings.roots);
        }

        // ---------------------------------------------------------------- stopping, and forgetting what the folder brought

        static MediaRecord Favorite(MediaRecord item) {
            var c = item.Clone();
            c.Favorite = true;
            return c;
        }

        [Fact]
        public void Stopping_a_folder_keeps_its_items_favorites_and_albums_by_default() {
            using var h = new HostEnv();
            var item = Bring(h, "a.mp4");
            h.Env.Store.Apply(JournalOp.Upsert(Favorite(item)));
            h.Env.Store.Apply(JournalOp.ForAlbum(new LibraryAlbum { Id = "alb", Name = "Meus", CreatedUtc = h.Env.Now, MediaIds = [item.Id] }));
            string id = h.Root().Id;
            var forgotten = new List<string>();
            h.Service.Coordinator.ItemsForgotten = ids => forgotten.AddRange(ids);

            h.Service.Coordinator.Remove(Json(new { id }));

            var answer = Last(h, "RootsState").GetProperty("request");
            Assert.True(answer.GetProperty("ok").GetBoolean());
            Assert.False(answer.TryGetProperty("forgotten", out _));
            Assert.Empty(h.Settings.roots);
            h.Drive();
            Assert.Single(h.Env.Store.Items);
            Assert.True(h.Env.Store.Find(item.Id).Favorite);
            Assert.Contains(item.Id, h.Env.Store.Albums.Single().MediaIds);
            Assert.Equal(LedgerState.Imported, h.Env.Store.Ledger.Single().State);
            Assert.Empty(forgotten);
            Assert.Equal("reference", h.Root(id).Kind);
        }

        [Fact]
        public void The_status_of_a_folder_counts_the_references_apart_from_all_its_items() {
            using var h = new HostEnv();
            var a = Bring(h, "a.mp4");
            Bring(h, "b.mp4", 2);
            var odd = a.Clone();
            odd.Id = "odd";
            odd.Rel = "odd.mp4";
            odd.ImportMode = null;
            h.Env.Store.Apply(JournalOp.Upsert(odd));

            var root = h.Scheduler.Status().Roots.Single(r => r.Id == a.RootId);
            Assert.Equal(3, root.Items);
            Assert.Equal(2, root.References);
            // what "stop and forget" then takes out is exactly that number
            var report = h.Service.Coordinator;
            report.Remove(Json(new { id = a.RootId, forgetItems = true }));
            Assert.Equal(2, Last(h, "RootsState").GetProperty("request").GetProperty("forgotten").GetInt32());
            Assert.Equal(1, Last(h, "RootsState").GetProperty("request").GetProperty("forgetKept").GetInt32());
        }

        [Fact]
        public void Stopping_and_forgetting_takes_only_the_references_of_that_folder_out_of_the_library() {
            using var h = new HostEnv();
            Directory.CreateDirectory(h.Obs2);
            var a = Bring(h, "Jogo/a.mp4");
            var b = Bring(h, "b.mp4", 2);
            h.AddRoot(h.Obs2);
            h.Drive();
            var other = Bring(h, "o.mp4", 3, h.Obs2);
            h.Env.Store.Apply(JournalOp.Upsert(Favorite(a)));
            h.Env.Store.Apply(JournalOp.Upsert(Favorite(other)));
            h.Env.Store.Apply(JournalOp.ForAlbum(new LibraryAlbum { Id = "alb", Name = "Meus", CreatedUtc = h.Env.Now, MediaIds = [a.Id, other.Id, b.Id] }));
            string id = a.RootId;
            string before = Snapshot(h.Obs) + Snapshot(h.Obs2);
            var forgotten = new List<string>();
            h.Service.Coordinator.ItemsForgotten = ids => forgotten.AddRange(ids);
            // an item of the folder that is not a reference stays (it is not this feature's to take)
            var odd = a.Clone();
            odd.Id = "odd";
            odd.Rel = "odd.mp4";
            odd.ImportMode = null;
            h.Env.Store.Apply(JournalOp.Upsert(odd));

            h.Service.Coordinator.Remove(Json(new { requestId = "q1", id, forgetItems = true }));

            var answer = Last(h, "RootsState").GetProperty("request");
            Assert.True(answer.GetProperty("ok").GetBoolean());
            Assert.Equal(2, answer.GetProperty("forgotten").GetInt32());
            Assert.Equal(1, answer.GetProperty("forgetKept").GetInt32());
            Assert.Equal(0, answer.GetProperty("forgetFailed").GetInt32());
            Assert.Equal(new[] { a.Id, b.Id }.OrderBy(x => x), forgotten.OrderBy(x => x));
            Assert.Null(h.Env.Store.Find(a.Id));
            Assert.Null(h.Env.Store.Find(b.Id));
            Assert.NotNull(h.Env.Store.Find("odd"));
            // the other folder is not touched, with its favorite, and the album keeps only what is still there
            Assert.True(h.Env.Store.Find(other.Id).Favorite);
            Assert.Equal([other.Id], h.Env.Store.Albums.Single().MediaIds);
            // the paths are remembered as taken out, so that a scan does not bring them back
            foreach (var entry in h.Env.Store.Ledger.Where(l => l.MediaId == a.Id || l.MediaId == b.Id)) Assert.Equal(LedgerState.Ignored, entry.State);
            Assert.Equal(before, Snapshot(h.Obs) + Snapshot(h.Obs2));
            Assert.Single(h.Settings.roots);
            h.Drive();
            h.Pass(400);
            Assert.Null(h.Env.Store.Find(a.Id));
            Assert.Equal(0, h.Importer().Waiting);
        }

        [Fact]
        public void A_forgotten_folder_added_again_does_not_bring_back_what_was_taken_out_but_takes_what_is_new() {
            using var h = new HostEnv();
            var a = Bring(h, "a.mp4");
            string id = a.RootId;
            h.Service.Coordinator.Remove(Json(new { id, forgetItems = true }));
            Assert.Empty(h.Env.Store.Items);

            h.Service.Coordinator.Upsert(Json(new { root = new { path = h.Obs } }));
            h.Put("novo.mp4", 6000, 5);
            h.Drive();
            h.Pass(6);

            var only = Assert.Single(h.Env.Store.Items);
            Assert.Equal("novo.mp4", only.Rel);
        }

        [Fact]
        public void Forgetting_works_for_a_folder_that_is_offline_without_touching_it() {
            using var h = new HostEnv();
            var a = Bring(h, "a.mp4");
            h.Probe.Down.Add(h.Obs);
            h.Pass(400);
            Assert.Equal(RootState.Offline, h.Env.Store.FindRoot(a.RootId).State);
            int looked = 0;
            h.Env.Files.OnStat = _ => looked++;

            h.Service.Coordinator.Remove(Json(new { id = a.RootId, forgetItems = true }));

            Assert.Equal(1, Last(h, "RootsState").GetProperty("request").GetProperty("forgotten").GetInt32());
            Assert.Empty(h.Env.Store.Items);
            Assert.Equal(0, looked);
        }

        [Fact]
        public void Forgetting_is_not_done_when_the_removal_from_the_settings_did_not_take() {
            using var h = new HostEnv();
            var a = Bring(h, "a.mp4");
            h.SaveSucceeds = false;

            h.Service.Coordinator.Remove(Json(new { id = a.RootId, forgetItems = true }));

            var answer = Last(h, "RootsState").GetProperty("request");
            Assert.False(answer.GetProperty("ok").GetBoolean());
            Assert.Equal("SettingsFailed", answer.GetProperty("code").GetString());
            Assert.Single(h.Env.Store.Items);
            Assert.Single(h.Settings.roots);
        }

        [Fact]
        public void Forgetting_a_folder_that_is_still_watched_is_refused_by_the_scheduler() {
            using var h = new HostEnv();
            var a = Bring(h, "a.mp4");

            var report = h.Scheduler.StopAndForget(a.RootId);

            Assert.Equal("StillWatched", report.Code);
            Assert.Single(h.Env.Store.Items);
            Assert.Equal(LedgerState.Imported, h.Env.Store.Ledger.Single().State);
        }

        [Fact]
        public void Forgetting_an_unknown_or_the_recordings_root_does_nothing() {
            using var h = new HostEnv();
            Bring(h, "a.mp4");
            Assert.Equal(ImportFailure.NotFound, h.Scheduler.StopAndForget("nao-existe").Code);
            Assert.Equal(ImportFailure.NotFound, h.Scheduler.StopAndForget(LibraryIndexer.MainRootId).Code);
            Assert.Single(h.Env.Store.Items);
        }

        [Fact]
        public void An_id_that_is_not_in_the_settings_cannot_be_forgotten_by_a_remove() {
            using var h = new HostEnv();
            var a = Bring(h, "a.mp4");
            h.Settings.roots.Clear();

            h.Service.Coordinator.Remove(Json(new { id = a.RootId, forgetItems = true }));

            Assert.Equal("UnknownRoot", Last(h, "RootsState").GetProperty("request").GetProperty("code").GetString());
            Assert.Single(h.Env.Store.Items);
        }

        [Fact]
        public void Forgetting_a_kept_folder_that_is_off_removes_its_items_too() {
            using var h = new HostEnv();
            var a = Bring(h, "a.mp4");
            h.Settings.roots[0].watch = false;
            h.Service.Reconfigure();
            h.Drive();

            h.Service.Coordinator.Remove(Json(new { id = a.RootId, forgetItems = true }));

            Assert.Empty(h.Env.Store.Items);
            Assert.Empty(h.Settings.roots);
            h.Drive();
            Assert.DoesNotContain(h.Scheduler.Status().Roots, r => r.Id == a.RootId);
        }

        [Fact]
        public void ForgetRoot_takes_every_ledger_path_of_a_relinked_item_and_is_one_pass() {
            using var h = new HostEnv();
            var a = Bring(h, "a.mp4");
            var moved = Path.Combine(h.Obs, "movido.mp4");
            // the second path the same item came from (a relink leaves the old one)
            h.Env.Store.Apply(JournalOp.ForLedger(new LedgerEntry { PathKey = ImportPaths.Key(moved), Size = a.SizeBytes, MtimeUtc = a.MtimeUtc, Fp = a.Fp, MediaId = a.Id, State = LedgerState.Imported, SinceUtc = h.Env.Now }));

            var report = h.Env.Import.ForgetRoot(a.RootId);

            Assert.Equal(1, report.Forgotten);
            Assert.All(h.Env.Store.Ledger.Where(l => l.MediaId == a.Id), l => Assert.Equal(LedgerState.Ignored, l.State));
            Assert.Equal(2, h.Env.Store.Ledger.Count(l => l.MediaId == a.Id));
            Assert.Equal(ImportFailure.NotFound, h.Env.Import.ForgetRoot("nada").Code);
        }
    }
}
