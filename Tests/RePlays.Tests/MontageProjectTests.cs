using RePlays.Capture;
using RePlays.Editing;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // the projects of the editor: what is kept, who wins when two save, what a damaged file does, and that the cleanup never
    // takes a video a project uses
    public class MontageProjectTests : IDisposable {
        readonly string dir = Path.Combine(Path.GetTempPath(), "gamerec-projects-" + Guid.NewGuid().ToString("N"));
        DateTime now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
        readonly List<string> logged = [];
        readonly string a = Id('a'), b = Id('b'), c = Id('c');

        static string Id(char ch) => new(ch, 32);

        public void Dispose() {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        MontageProjectStore Open(IFileOps files = null, Func<string, IEnumerable<string>> list = null) => new(() => dir, files, () => now, logged.Add, list);

        static List<MontageClip> Clips(params (string id, double s, double e)[] clips) => clips.Select(x => new MontageClip(x.id, x.s, x.e)).ToList();

        string FileOf(string id) => Path.Combine(dir, id + ".json");

        [Fact]
        public void A_project_keeps_the_order_and_the_repeats_and_is_there_after_a_restart() {
            var made = Open().Create("  My\tmontage ", 1440, Clips((b, 5, 9), (a, 1.23456, 3), (b, 5, 9), (b, 0, 2)));
            Assert.True(made.Ok);
            var read = Open().Get(made.Project.Id).Project;
            Assert.Equal((1L, "My montage", 1440, MontageProjectStore.CurrentVersion), (read.Revision, read.Name, read.Height, read.Version));
            Assert.Equal([b, a, b, b], read.Clips.Select(x => x.MediaId));
            Assert.Equal(new MontageClip(b, 5, 9), read.Clips[2]);
            Assert.Equal(now, read.UpdatedAt);
        }

        [Fact]
        public void The_volumes_the_dissolves_and_the_music_are_kept_and_one_out_of_range_is_refused() {
            var store = Open();
            var p = store.Create("p").Project;
            string song = new('5', 32);
            List<MontageClip> clips = [new(a, 0, 4, [new(1, 0.5), new(2, 2)], 1.5), new(b, 0, 2, [])];
            Assert.True(store.Save(p.Id, 1, "p", null, clips, new MontageMusic(song, 0.3)).Ok);
            var read = Open().Get(p.Id).Project;
            Assert.Equal(new MontageMusic(song, 0.3), read.Music);
            Assert.Equal([new(1, 0.5), new(2, 2)], read.Clips[0].Tracks);
            Assert.Equal((1.5, 0), (read.Clips[0].Fade, read.Clips[1].Tracks.Count));
            // the dissolve is held to half of the shorter excerpt
            Assert.Equal(5, Assert.Single(Open().List()).TotalSec);
            foreach (var bad in new MontageClip[] { new(a, 0, 4, [new(1, 2.1)]), new(a, 0, 4, [new(1, double.NaN)]), new(a, 0, 4, [new(-1, 1)]), new(a, 0, 4, [new(1, 1), new(1, 1)]), new(a, 0, 4, [null]), new(a, 0, 4, null, 3), new(a, 0, 4, null, double.NaN) })
                Assert.Equal(MontageCodes.InvalidClips, store.Save(p.Id, 2, "p", null, [bad]).Code);
            Assert.Equal(MontageCodes.InvalidRequest, store.Save(p.Id, 2, "p", null, clips, new MontageMusic("C:/x.mp3", 1)).Code);
            Assert.True(store.Save(p.Id, 2, "p", null, clips).Ok);
            Assert.Null(Open().Get(p.Id).Project.Music);
        }

        [Fact]
        public void The_shape_the_framing_and_the_title_are_kept_and_one_out_of_range_is_refused() {
            var store = Open();
            var p = store.Create("p").Project;
            var title = new MontageTitle("Olá", "top", 3);
            Assert.True(store.Save(p.Id, 1, "p", null, [new(a, 0, 4, Crop: 0.25), new(a, 0, 4)], null, true, title).Ok);
            var read = Open().Get(p.Id).Project;
            Assert.Equal((true, title, 0.25, null), (read.Vertical, read.Title, read.Clips[0].Crop, read.Clips[1].Crop));
            foreach (double crop in new[] { -0.1, 1.1, double.NaN }) Assert.Equal(MontageCodes.InvalidClips, store.Save(p.Id, 2, "p", null, [new(a, 0, 4, Crop: crop)]).Code);
            foreach (var bad in new MontageTitle[] { new(" ", "top", 1), new(null, "top", 1), new("a\nb", "top", 1), new(new string('x', 121), "top", 1), new("a", "left", 1), new("a", null, 1), new("a", "top", -1), new("a", "top", double.NaN) })
                Assert.Equal(MontageCodes.InvalidRequest, store.Save(p.Id, 2, "p", null, [], null, false, bad).Code);
        }

        [Fact]
        public void A_project_of_the_first_version_opens_and_becomes_of_this_one_when_it_is_saved() {
            string id = new('7', 32);
            Directory.CreateDirectory(dir);
            File.WriteAllText(FileOf(id), $$"""{"version":1,"id":"{{id}}","revision":3,"name":"old","createdAt":"2026-12-23T08:00:00Z","updatedAt":"2026-12-23T08:00:00Z","height":1080,"clips":[{"mediaId":"{{a}}","start":1,"end":2}]}""");
            var store = Open();
            var p = store.Get(id).Project;
            Assert.Equal(new MontageClip(a, 1, 2), Assert.Single(p.Clips));
            Assert.Equal(MontageProjectStore.CurrentVersion, store.Save(id, 3, "old", null, p.Clips).Project.Version);
        }

        [Fact]
        public void The_page_gets_an_id_for_the_music_and_the_host_keeps_where_it_is() {
            string file = Path.Combine(dir, "music.list"), song = Path.Combine(dir, "my song.mp3");
            Directory.CreateDirectory(dir);
            File.WriteAllText(song, "x");
            var sent = new List<JsonElement>();
            string picked = song;
            MontageMusicMessages Messages() => new(new MontageMusicFiles(() => file), () => picked, p => "url", (_, json) => sent.Add(JsonDocument.Parse(json).RootElement));
            Messages().Handle("ProjectMusicPick", "{\"requestId\":\"r1\"}");
            Messages().Handle("ProjectMusicPick", null);
            string id = sent[0].GetProperty("music").GetProperty("id").GetString();
            Assert.Equal(id, sent[1].GetProperty("music").GetProperty("id").GetString());
            Assert.Equal("r1", sent[0].GetProperty("requestId").GetString());
            Assert.DoesNotContain(dir.Replace("\\", "\\\\"), sent[0].GetRawText());
            File.Delete(song);
            Messages().Handle("ProjectMusicGet", $$"""{"musicId":"{{id}}"}""");
            Assert.Equal(("missing", "my song.mp3"), (sent[^1].GetProperty("music").GetProperty("state").GetString(), sent[^1].GetProperty("music").GetProperty("name").GetString()));
            Messages().Handle("ProjectMusicGet", "{\"musicId\":\"zz\"}");
            Assert.Equal("unknown_music", sent[^1].GetProperty("code").GetString());
            picked = null;
            Messages().Handle("ProjectMusicPick", "{}");
            Assert.Equal("cancelled", sent[^1].GetProperty("code").GetString());
            picked = Path.Combine(dir, "setup.exe");
            Messages().Handle("ProjectMusicPick", "{}");
            Assert.Equal("invalid_music", sent[^1].GetProperty("code").GetString());
            Assert.Empty(Open().List());
        }

        [Fact]
        public void Of_two_saves_from_the_same_revision_the_second_is_told_and_changes_nothing() {
            var store = Open();
            var p = store.Create("p", null, Clips((a, 0, 1))).Project;
            Assert.True(store.Save(p.Id, 1, "first", null, Clips((a, 0, 2))).Ok);
            string before = File.ReadAllText(FileOf(p.Id));
            var late = store.Save(p.Id, 1, "second", null, Clips((b, 0, 2)));
            Assert.Equal((false, MontageCodes.RevisionConflict, "first", 2L), (late.Ok, late.Code, late.Project.Name, late.Project.Revision));
            Assert.Equal(before, File.ReadAllText(FileOf(p.Id)));
        }

        [Fact]
        public async Task Many_saves_at_the_same_time_have_one_winner() {
            var store = Open();
            var p = store.Create("p", null, Clips((a, 0, 1))).Project;
            var results = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => store.Save(p.Id, 1, "n" + i, null, Clips((a, 0, 1 + i))))));
            var winner = Assert.Single(results, r => r.Ok);
            Assert.All(results.Where(r => !r.Ok), r => Assert.Equal(MontageCodes.RevisionConflict, r.Code));
            Assert.Equal(winner.Project.Name, Open().Get(p.Id).Project.Name);
        }

        [Fact]
        public void A_damaged_file_is_served_from_the_save_before_and_protects_everything_until_it_is_saved() {
            var store = Open();
            var p = store.Create("p", null, Clips((a, 0, 1))).Project;
            store.Save(p.Id, 1, "p2", null, Clips((a, 0, 1), (b, 0, 1)));
            File.WriteAllText(FileOf(p.Id), "{ \"version\": 1, \"id\"");

            store = Open();
            var got = store.Get(p.Id);
            Assert.True(got.Ok && got.Recovered);
            Assert.Equal("p", got.Project.Name);
            Assert.Equal("recovered", Assert.Single(store.List()).State);
            Assert.True(store.IsReferenced(c));

            Assert.True(store.Save(p.Id, got.Project.Revision, "back", null, got.Project.Clips).Ok);
            Assert.False(store.IsReferenced(c));
            Assert.True(store.IsReferenced(a));
            Assert.Equal("{ \"version\": 1, \"id\"", File.ReadAllText(Assert.Single(Directory.GetFiles(dir, "*.damaged-*"))));
            Assert.Equal("back", Open().Get(p.Id).Project.Name);
        }

        [Theory]
        [InlineData("", "unreadable", MontageCodes.Unreadable)]
        [InlineData("null", "unreadable", MontageCodes.Unreadable)]
        [InlineData("{}", "unreadable", MontageCodes.Unreadable)]
        [InlineData("{\"version\":1}", "unreadable", MontageCodes.Unreadable)]
        [InlineData("{\"version\":1,\"clips\":[null]}", "unreadable", MontageCodes.Unreadable)]
        [InlineData("{\"version\":99,\"clips\":[]}", "newer", MontageCodes.NewerVersion)]
        public void What_cannot_be_read_is_listed_protects_everything_and_can_be_taken_out(string text, string state, string code) {
            Directory.CreateDirectory(dir);
            string id = Id('d');
            File.WriteAllText(FileOf(id), text);
            var store = Open();
            Assert.Equal(state, Assert.Single(store.List()).State);
            Assert.Equal(code, store.Get(id).Code);
            Assert.Equal(code, store.Save(id, 1, "x", null, []).Code);
            Assert.Equal(text, File.ReadAllText(FileOf(id)));
            Assert.True(store.IsReferenced(a));

            Assert.True(store.Delete(id).Ok);
            Assert.False(store.IsReferenced(a));
            Assert.Empty(Open().List());
            Assert.Equal(text, File.ReadAllText(Assert.Single(Directory.GetFiles(dir, "*.removed-*"))));
        }

        [Fact]
        public void A_project_that_was_removed_does_not_come_back_from_its_copy() {
            var store = Open();
            var p = store.Create("p", null, Clips((a, 0, 1))).Project;
            store.Save(p.Id, 1, "p", null, Clips((a, 0, 2)));
            Assert.True(store.Delete(p.Id).Ok);
            Assert.Empty(Open().List());
            Assert.Equal(MontageCodes.UnknownProject, store.Delete(p.Id).Code);
            Assert.False(store.IsReferenced(a));
        }

        [Fact]
        public void A_save_that_cannot_be_written_leaves_the_project_as_it_was() {
            var p = Open().Create("p", null, Clips((a, 0, 1))).Project;
            var store = Open(new NoWrites());
            Assert.Equal(MontageCodes.WriteFailed, store.Save(p.Id, 1, "new", null, Clips((b, 0, 1))).Code);
            Assert.Equal((1L, "p"), (store.Get(p.Id).Project.Revision, store.Get(p.Id).Project.Name));
            Assert.False(store.IsReferenced(b));
            Assert.Equal("p", Open().Get(p.Id).Project.Name);
        }

        [Fact]
        public void A_folder_that_cannot_be_listed_is_asked_again_and_meanwhile_the_cleanup_removes_nothing() {
            Open().Create("p", null, Clips((a, 0, 1)));
            bool down = true;
            var store = Open(list: path => down ? throw new IOException("in use") : Directory.GetFiles(path).Select(Path.GetFileName));
            Assert.Empty(Plan(store, a, b).Items);
            down = false;
            Assert.Equal([b], Plan(store, a, b).Items.Select(i => i.Item.Id));
        }

        // the real planner, with the disk over the limit
        static RetentionPlan Plan(IMediaReferenceProvider references, params string[] ids) {
            var when = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
            var roots = new List<LibraryRoot> { new() { Id = "main", Kind = RootKind.Library } };
            var items = ids.Select(id => new MediaRecord { Id = id, RootId = "main", Rel = "Game/" + id + "-ses.mp4", Kind = MediaKind.Session, SizeBytes = 1000, DurationSec = 60, Probe = ProbeState.Done, MtimeUtc = when.AddDays(-9), CapturedAtUtc = when.AddDays(-9) }).ToList();
            return RetentionPlanner.Plan(items, roots, [], new RetentionPolicy(), new VolumeInfo { Known = true, TotalBytes = 100000, FreeBytes = 1000 }, 1000 * ids.Length, when, new ProtectionContext { References = references });
        }

        [Fact]
        public void The_cleanup_of_a_full_disk_leaves_the_videos_of_a_project() {
            var store = Open();
            Assert.Equal(3, Plan(store, a, b, c).Items.Count);
            var p = store.Create("p", null, Clips((a, 0, 1), (c, 2, 3))).Project;
            var plan = Plan(store, a, b, c);
            Assert.Equal([b], plan.Items.Select(i => i.Item.Id));
            Assert.Equal(2, plan.Skipped.Count(s => s.Reason == SkipReason.ReferencedByProject));
            store.Save(p.Id, 1, "p", null, Clips((a, 0, 1)));
            Assert.Equal(2, Plan(store, a, b, c).Items.Count);
        }

        [Fact]
        public void The_rules_of_a_project() {
            var store = Open();
            Assert.Equal(MontageCodes.InvalidName, store.Create(" \n ").Code);
            Assert.Equal(MontageCodes.InvalidName, store.Create(new string('x', 101)).Code);
            Assert.Equal(MontageCodes.InvalidRequest, store.Create("p", 1081).Code);
            Assert.Equal(MontageCodes.InvalidClips, store.Create("p", null, Clips((@"C:\a.mp4", 0, 1))).Code);
            Assert.Equal(MontageCodes.InvalidClips, store.Create("p", null, Clips((a, 2, 2))).Code);
            Assert.Equal(MontageCodes.InvalidClips, store.Create("p", null, Clips((a, -1, 2))).Code);
            Assert.Equal(MontageCodes.InvalidClips, store.Create("p", null, Clips((a, 0, double.NaN))).Code);
            Assert.Equal(MontageCodes.InvalidClips, store.Create("p", null, [null]).Code);
            Assert.Equal(MontageCodes.TooManyClips, store.Create("p", null, Enumerable.Repeat(new MontageClip(a, 0, 1), 201).ToList()).Code);
            Assert.Equal(MontageCodes.TooLong, store.Create("p", null, Clips((a, 0, 6 * 3600), (a, 0, 1))).Code);
            Assert.Equal(MontageCodes.InvalidRequest, store.Get("../x").Code);
            Assert.Empty(store.List());
            Assert.False(Directory.Exists(dir));
        }

        [Fact]
        public void The_messages_answer_with_the_request_and_no_path() {
            var sent = new List<(string Name, JsonElement Data)>();
            var messages = new MontageProjectMessages(Open(), (n, json) => sent.Add((n, JsonDocument.Parse(json).RootElement)), logged.Add);
            JsonElement Ask(string name, object data) {
                messages.Handle(name, JsonSerializer.Serialize(data));
                return sent[^1].Data;
            }
            var made = Ask("ProjectCreate", new { requestId = "r1", name = "p", clips = new[] { new { mediaId = a, start = 1, end = 2.5 } } });
            Assert.Equal(("ProjectSaved", "r1", true), (sent[^1].Name, made.GetProperty("requestId").GetString(), made.GetProperty("ok").GetBoolean()));
            string id = made.GetProperty("projectId").GetString();
            var got = Ask("ProjectGet", new { projectId = id });
            Assert.Equal(2.5, got.GetProperty("project").GetProperty("clips")[0].GetProperty("end").GetDouble());
            Assert.True(Ask("ProjectSave", new { projectId = id, baseRevision = 1, name = "q", clips = Array.Empty<object>() }).GetProperty("ok").GetBoolean());
            Assert.Equal(MontageCodes.RevisionConflict, Ask("ProjectSave", new { projectId = id, baseRevision = 1, name = "r", clips = Array.Empty<object>() }).GetProperty("code").GetString());
            var row = Ask("ProjectList", new { }).GetProperty("projects")[0];
            Assert.Equal(("q", "ok"), (row.GetProperty("name").GetString(), row.GetProperty("state").GetString()));
            Assert.True(Ask("ProjectDelete", new { projectId = id }).GetProperty("ok").GetBoolean());
            messages.Handle("ProjectSave", "{not json");
            Assert.Equal(MontageCodes.InvalidRequest, sent[^1].Data.GetProperty("code").GetString());
            Assert.DoesNotContain(sent, s => s.Data.ToString().Contains(Path.GetFileName(dir)));
        }

        sealed class NoWrites : IFileOps {
            public bool Exists(string path) => File.Exists(path);
            public string ReadAllText(string path) => File.ReadAllText(path);
            public void WriteAllText(string path, string content) => throw new IOException("full");
            public void Move(string source, string destination, bool overwrite) => File.Move(source, destination, overwrite);
            public void Replace(string source, string destination) => File.Replace(source, destination, null);
            public void Copy(string source, string destination, bool overwrite) => File.Copy(source, destination, overwrite);
            public void Delete(string path) => File.Delete(path);
        }
    }
}
