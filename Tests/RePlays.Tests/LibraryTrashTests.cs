using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    // every call that changes a file, and where, so that nothing outside the recordings folder can slip by
    sealed class SpyFs : IFileOps {
        readonly DiskFileOps disk = DiskFileOps.Instance;
        public List<string> Changes { get; } = new();
        public bool Exists(string path) => disk.Exists(path);
        public string ReadAllText(string path) => disk.ReadAllText(path);
        public void WriteAllText(string path, string content) {
            Changes.Add("write " + path);
            disk.WriteAllText(path, content);
        }
        public void Move(string source, string destination, bool overwrite) {
            Changes.Add("move " + source);
            Changes.Add("moveto " + destination);
            disk.Move(source, destination, overwrite);
        }
        public void Replace(string source, string destination) {
            Changes.Add("replace " + destination);
            disk.Replace(source, destination);
        }
        public void Copy(string source, string destination, bool overwrite) {
            Changes.Add("copy " + destination);
            disk.Copy(source, destination, overwrite);
        }
        public void Delete(string path) {
            Changes.Add("delete " + path);
            disk.Delete(path);
        }
    }

    public class LibraryTrashTests {
        sealed class Env : IDisposable {
            public ListingHarness H = new();
            public LibraryService Service;
            public SpyFs Spy = new();
            public DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
            public Env() {
                H.Populate();
                H.Indexed("All Games", "Latest");
                Service = new LibraryService(H.Facade, H.Services, () => Now, Spy);
            }
            public JsonJournalStore Store => H.Facade.Store;
            public MediaRecord Session(string game) => Store.Items.First(i => i.Kind == MediaKind.Session && i.Rel.StartsWith(game + "/"));
            public string Full(string rel) => Path.Combine(H.Root, rel.Replace('/', Path.DirectorySeparatorChar));
            public MutateResult Run(string op, IEnumerable<string> ids) => Service.Mutate(new MutateRequest { Op = op, Target = new MutateTarget { Ids = ids.ToList() } });
            public string Thumb(MediaRecord r) => Path.Combine(Path.GetDirectoryName(Full(r.Rel)), ".thumbs", Path.GetFileNameWithoutExtension(r.Rel) + ".jpg");
            public JsonJournalStore Reload() {
                var store = new JsonJournalStore(H.StoreDir);
                store.Load();
                return store;
            }
            public void Dispose() => H.Dispose();
        }

        // ---- sending

        [Fact]
        public void Sending_to_the_trash_moves_the_video_and_what_is_next_to_it_frees_nothing_and_leaves_the_index() {
            using var e = new Env();
            var item = e.Session("Valorant");
            long size = new FileInfo(e.Full(item.Rel)).Length;
            string content = File.ReadAllText(e.Full(item.Rel));

            var result = e.Run("trash", [item.Id]);
            Assert.Equal(1, result.Ok);
            Assert.False(File.Exists(e.Full(item.Rel)));
            Assert.False(File.Exists(e.Thumb(item)));
            var entry = Assert.Single(e.Store.Trash);
            Assert.Equal(TrashState.InTrash, entry.State);
            Assert.Matches("^t_[0-9a-f]{8}$", entry.TrashId);
            Assert.Equal(".trash/" + entry.TrashId + "/" + Path.GetFileName(item.Rel), entry.TrashRel);
            // the same bytes, on the same volume: renamed, not copied
            Assert.Equal(content, File.ReadAllText(e.Full(entry.TrashRel)));
            Assert.Equal(size, new FileInfo(e.Full(entry.TrashRel)).Length);
            Assert.True(File.Exists(Path.Combine(e.H.Root, ".trash", entry.TrashId, ".thumbs", Path.GetFileNameWithoutExtension(item.Rel) + ".jpg")));
            Assert.Null(e.Store.Find(item.Id));
            Assert.Equal(item.Id, entry.Snapshot.Id);
        }

        [Fact]
        public void The_trash_is_not_scanned_back_into_the_library_and_not_listed() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            LibraryIndexer.Reconcile(e.Store, "main", RootKind.Library, e.H.Root, e.Now, TimeZoneInfo.Local);
            Assert.DoesNotContain(e.Store.Items, i => i.Rel.Contains(".trash"));
            Assert.DoesNotContain(e.Store.Items, i => i.Id == item.Id);
            var list = e.H.Indexed("All Games", "Largest");
            Assert.DoesNotContain(list.sessions, v => v.fileName == Path.GetFileName(item.Rel));
        }

        [Fact]
        public void The_trash_survives_a_restart_and_the_overview_counts_it_apart_from_the_root() {
            using var e = new Env();
            var item = e.Session("Valorant");
            long bytesBefore = e.Service.Overview().Roots.Single(r => r.Id == "main").Bytes;
            e.Run("trash", [item.Id]);
            var again = e.Reload();
            Assert.Equal(TrashState.InTrash, Assert.Single(again.Trash).State);
            var overview = e.Service.Overview();
            Assert.Equal(1, overview.Trash.Items);
            Assert.Equal(item.SizeBytes, overview.Trash.Bytes);
            Assert.Equal(bytesBefore - item.SizeBytes, overview.Roots.Single(r => r.Id == "main").Bytes);
        }

        [Fact]
        public void An_item_that_is_being_recorded_missing_or_outside_is_left_alone_with_its_reason() {
            using var e = new Env();
            var recording = e.Session("Valorant");
            e.H.Recording = e.Full(recording.Rel);
            string external = Path.Combine(e.H.Base, "External");
            Directory.CreateDirectory(external);
            string file = Path.Combine(external, "outside-ses.mp4");
            File.WriteAllText(file, "outside");
            LibraryIndexer.Reconcile(e.Store, "ext", RootKind.External, external, e.Now, TimeZoneInfo.Local);
            var outside = e.Store.Items.Single(i => i.RootId == "ext");
            var gone = e.Store.Items.First(i => i.Kind == MediaKind.Session && i.Rel.StartsWith("CS2/"));
            File.Delete(e.Full(gone.Rel));
            LibraryIndexer.Reconcile(e.Store, "main", RootKind.Library, e.H.Root, e.Now, TimeZoneInfo.Local);
            e.Spy.Changes.Clear();

            var result = e.Run("trash", [recording.Id, outside.Id, gone.Id]);
            Assert.Equal(0, result.Ok);
            Assert.Equal("InUse", result.Skipped.Single(s => s.Id == recording.Id).Reason);
            Assert.Equal("External", result.Skipped.Single(s => s.Id == outside.Id).Reason);
            Assert.Equal("Missing", result.Skipped.Single(s => s.Id == gone.Id).Reason);
            Assert.Empty(e.Store.Trash);
            Assert.Equal("outside", File.ReadAllText(file));
            Assert.Empty(e.Spy.Changes);
        }

        [Fact]
        public void A_move_that_fails_halfway_puts_back_what_it_moved_and_the_item_stays_in_the_library() {
            using var e = new Env();
            var item = e.Session("Valorant");
            string before = File.ReadAllText(e.Full(item.Rel));
            var service = new LibraryService(e.H.Facade, e.H.Services, () => e.Now, new FailOnVideoNameFs(Path.GetFileName(item.Rel)));
            var result = service.Mutate(new MutateRequest { Op = "trash", Target = new MutateTarget { Ids = [item.Id] } });
            Assert.Equal(0, result.Ok);
            Assert.Equal("IoError", Assert.Single(result.Failed).Code);
            Assert.Equal(before, File.ReadAllText(e.Full(item.Rel)));
            Assert.True(File.Exists(e.Thumb(item)));
            Assert.NotNull(e.Store.Find(item.Id));
            Assert.Equal(TrashState.Aborted, Assert.Single(e.Store.Trash).State);
        }

        sealed class FailOnVideoNameFs : IFileOps {
            readonly string name;
            public FailOnVideoNameFs(string name) {
                this.name = name;
            }
            public bool Exists(string path) => File.Exists(path);
            public string ReadAllText(string path) => File.ReadAllText(path);
            public void WriteAllText(string path, string content) => File.WriteAllText(path, content);
            public void Move(string source, string destination, bool overwrite) {
                if (Path.GetFileName(destination) == name && !destination.Contains(".thumbs")) throw new IOException("in use by another process");
                File.Move(source, destination, overwrite);
            }
            public void Replace(string source, string destination) => File.Replace(source, destination, null);
            public void Copy(string source, string destination, bool overwrite) => File.Copy(source, destination, overwrite);
            public void Delete(string path) => File.Delete(path);
        }

        // ---- restoring

        [Fact]
        public void Restoring_gives_back_the_same_identity_what_the_user_said_and_the_files_next_to_it() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("favorite", [item.Id]);
            e.Service.Mutate(new MutateRequest { Op = "tagAdd", Target = new MutateTarget { Ids = [item.Id] }, Args = new MutateArgs { Tag = "keep" } });
            var before = e.Store.Find(item.Id);
            e.Run("trash", [item.Id]);
            string trashId = e.Store.Trash.Single().TrashId;

            var result = e.Run("restore", [trashId]);
            Assert.Equal(1, result.Ok);
            var back = e.Store.Find(item.Id);
            Assert.NotNull(back);
            Assert.Equal(before.Rel, back.Rel);
            Assert.True(back.Favorite);
            Assert.Equal(["keep"], back.Tags);
            Assert.True(File.Exists(e.Full(item.Rel)));
            Assert.True(File.Exists(e.Thumb(item)));
            Assert.False(Directory.Exists(Path.Combine(e.H.Root, ".trash", trashId)));
            Assert.Equal(TrashState.Restored, e.Store.FindTrash(trashId).State);
        }

        [Fact]
        public void A_name_that_is_taken_is_never_overwritten_the_media_comes_back_under_another_name_with_its_suffix() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            File.WriteAllText(e.Full(item.Rel), "a new file with the same name");

            var result = e.Run("restore", [e.Store.Trash.Single().TrashId]);
            Assert.Equal(1, result.Ok);
            Assert.Equal("a new file with the same name", File.ReadAllText(e.Full(item.Rel)));
            var back = e.Store.Find(item.Id);
            Assert.NotEqual(item.Rel, back.Rel);
            Assert.Contains("_restored", back.Rel);
            Assert.True(MediaKinds.IsListed(back.Rel), "it is still named as what it is");
            Assert.True(File.Exists(e.Full(back.Rel)));
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(e.Full(back.Rel)), ".thumbs", Path.GetFileNameWithoutExtension(back.Rel) + ".jpg")));
        }

        [Fact]
        public void A_folder_that_is_gone_is_made_again() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            // everything else of the game goes too
            Directory.Delete(Path.Combine(e.H.Root, "Valorant"), true);
            Assert.False(Directory.Exists(Path.Combine(e.H.Root, "Valorant")));

            Assert.Equal(1, e.Run("restore", [e.Store.Trash.Single().TrashId]).Ok);
            Assert.True(File.Exists(e.Full(item.Rel)));
        }

        [Fact]
        public void With_the_root_not_there_the_media_stays_in_the_trash() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            string trashId = e.Store.Trash.Single().TrashId;
            string away = e.H.Root + "-unplugged";
            Directory.Move(e.H.Root, away);

            var result = e.Run("restore", [trashId]);
            Assert.Equal(0, result.Ok);
            Assert.Equal("OriginUnavailable", Assert.Single(result.Skipped).Reason);
            Assert.Equal(TrashState.InTrash, e.Store.FindTrash(trashId).State);
            Directory.Move(away, e.H.Root);
            Assert.Equal(1, e.Run("restore", [trashId]).Ok);
        }

        [Fact]
        public void A_file_that_was_taken_from_the_trash_by_someone_else_is_lost_and_said_so() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            var entry = e.Store.Trash.Single();
            File.Delete(e.Full(entry.TrashRel));

            var result = e.Run("restore", [entry.TrashId]);
            Assert.Equal("Lost", Assert.Single(result.Failed).Code);
            Assert.Equal(TrashState.Lost, e.Store.FindTrash(entry.TrashId).State);
            Assert.Null(e.Store.Find(item.Id));
            Assert.Equal("NotInTrash", Assert.Single(e.Run("restore", [entry.TrashId]).Skipped).Reason);
        }

        [Fact]
        public void Restoring_something_that_is_not_in_the_trash_does_nothing() {
            using var e = new Env();
            var result = e.Run("restore", ["t_deadbeef", "../../etc"]);
            Assert.Equal(0, result.Ok);
            Assert.All(result.Skipped, s => Assert.Equal("NotInTrash", s.Reason));
        }

        // ---- albums

        [Fact]
        public void An_album_keeps_what_is_in_the_trash_and_loses_it_when_it_is_purged_for_good() {
            using var e = new Env();
            var item = e.Session("Valorant");
            string album = e.Service.Mutate(new MutateRequest { Op = "albumCreate", Args = new MutateArgs { AlbumName = "A" }, Target = new MutateTarget { Ids = [item.Id] } }).AlbumId;
            e.Run("trash", [item.Id]);
            Assert.Contains(item.Id, e.Store.Albums.Single().MediaIds);
            string trashId = e.Store.Trash.Single().TrashId;
            e.Run("restore", [trashId]);
            Assert.Contains(item.Id, e.Store.Albums.Single().MediaIds);

            e.Run("trash", [item.Id]);
            e.Run("purge", [e.Store.Trash.Single(t => t.State == TrashState.InTrash).TrashId]);
            Assert.DoesNotContain(item.Id, e.Store.Albums.Single().MediaIds);
        }

        // ---- purging

        [Fact]
        public void Purging_deletes_what_the_ledger_names_and_the_folder_and_nothing_else() {
            using var e = new Env();
            var one = e.Session("Valorant");
            var two = e.Store.Items.First(i => i.Kind == MediaKind.Session && i.Id != one.Id);
            e.Run("trash", [one.Id, two.Id]);
            var entries = e.Store.Trash;
            var purgeEntry = entries.Single(t => t.MediaId == one.Id);
            var keepEntry = entries.Single(t => t.MediaId == two.Id);

            Assert.Equal(1, e.Run("purge", [purgeEntry.TrashId]).Ok);
            Assert.False(File.Exists(e.Full(purgeEntry.TrashRel)));
            Assert.False(Directory.Exists(Path.Combine(e.H.Root, ".trash", purgeEntry.TrashId)));
            Assert.True(File.Exists(e.Full(keepEntry.TrashRel)));
            Assert.Equal(TrashState.Purged, e.Store.FindTrash(purgeEntry.TrashId).State);
        }

        [Fact]
        public void A_ledger_that_was_edited_to_point_outside_its_trash_folder_deletes_nothing() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            var entry = e.Store.Trash.Single();
            string victim = Path.Combine(e.H.Base, "Outside");
            Directory.CreateDirectory(victim);
            string victimFile = Path.Combine(victim, "precious-ses.mp4");
            File.WriteAllText(victimFile, "precious");
            File.WriteAllText(Path.Combine(e.H.Root, "inside-ses.mp4"), "also precious");

            foreach (string hostile in new[] { "../Outside/precious-ses.mp4", ".trash/" + entry.TrashId + "/../../inside-ses.mp4", "inside-ses.mp4", ".trash/t_00000000/x-ses.mp4", ".trash/" + entry.TrashId + "/" })
            {
                var tampered = entry.Clone();
                tampered.TrashRel = hostile;
                e.Store.Apply(JournalOp.ForTrash(tampered));
                var result = e.Run("purge", [entry.TrashId]);
                Assert.Equal(0, result.Ok);
                Assert.Equal("LedgerRefused", Assert.Single(result.Failed).Code);
                Assert.Equal("precious", File.ReadAllText(victimFile));
                Assert.Equal("also precious", File.ReadAllText(Path.Combine(e.H.Root, "inside-ses.mp4")));
            }
            // a sidecar entry in the ledger that points elsewhere is refused as well
            var other = entry.Clone();
            other.Sidecars = [new TrashedFile { Rel = "../Outside/precious-ses.mp4", OriginalRel = "x" }];
            e.Store.Apply(JournalOp.ForTrash(other));
            Assert.Equal("LedgerRefused", Assert.Single(e.Run("purge", [entry.TrashId]).Failed).Code);
            Assert.Equal("precious", File.ReadAllText(victimFile));
        }

        [Fact]
        public void A_trash_id_that_is_not_one_the_application_makes_is_refused() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            var entry = e.Store.Trash.Single();
            var tampered = entry.Clone();
            tampered.TrashId = "..";
            tampered.TrashRel = "../x-ses.mp4";
            e.Store.Apply(JournalOp.ForTrash(tampered));
            var result = e.Run("purge", [".."]);
            Assert.Equal("LedgerRefused", Assert.Single(result.Failed).Code);
        }

        [RequiresJunctionFact]
        public void A_trash_folder_that_is_a_junction_to_outside_is_not_used() {
            using var e = new Env();
            string outside = Path.Combine(e.H.Base, "Outside");
            Directory.CreateDirectory(outside);
            var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") {
                ArgumentList = { "/c", "mklink", "/J", Path.Combine(e.H.Root, ".trash"), outside },
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
            var item = e.Session("Valorant");
            var result = e.Run("trash", [item.Id]);
            Assert.Equal(0, result.Ok);
            Assert.Equal("PathRefused", Assert.Single(result.Failed).Code);
            Assert.Empty(Directory.GetFileSystemEntries(outside));
            Assert.True(File.Exists(e.Full(item.Rel)));
            Assert.NotNull(e.Store.Find(item.Id));
        }

        [Fact]
        public void The_whole_trash_is_emptied_with_one_request() {
            using var e = new Env();
            var ids = e.Store.Items.Where(i => i.Kind == MediaKind.Session).Take(3).Select(i => i.Id).ToList();
            e.Run("trash", ids);
            var result = e.Service.Mutate(new MutateRequest { Op = "emptyTrash" });
            Assert.Equal(3, result.Ok);
            Assert.All(e.Store.Trash, t => Assert.Equal(TrashState.Purged, t.State));
            Assert.False(Directory.Exists(Path.Combine(e.H.Root, ".trash")) && Directory.EnumerateFileSystemEntries(Path.Combine(e.H.Root, ".trash")).Any(d => File.Exists(d) || Directory.Exists(d) && Directory.GetFiles(d, "*", SearchOption.AllDirectories).Length > 0));
        }

        // ---- a crash in the middle

        [Fact]
        public void A_pending_entry_whose_video_reached_the_trash_is_finished_at_start() {
            using var e = new Env();
            var item = e.Session("Valorant");
            e.Run("trash", [item.Id]);
            var entry = e.Store.Trash.Single();
            // as if the application died before the last write: the item is still in the index and the entry is pending
            var pending = entry.Clone();
            pending.State = TrashState.Pending;
            e.Store.ApplyBatch([JournalOp.ForTrash(pending), JournalOp.Upsert(entry.Snapshot)]);
            Assert.NotNull(e.Store.Find(item.Id));

            var fresh = new LibraryService(e.H.Facade, e.H.Services, () => e.Now, e.Spy);
            fresh.Query(new LibraryQuery(), false); // the first query reconciles
            Assert.Equal(TrashState.InTrash, e.Store.FindTrash(entry.TrashId).State);
            Assert.Null(e.Store.Find(item.Id));
        }

        [Fact]
        public void A_pending_entry_whose_video_never_left_is_aborted_and_what_moved_goes_back() {
            using var e = new Env();
            var item = e.Session("Valorant");
            string thumbOriginal = e.Thumb(item);
            string thumbsInTrashDir = Path.Combine(e.H.Root, ".trash", "t_0000abcd", ".thumbs");
            Directory.CreateDirectory(thumbsInTrashDir);
            // only the picture got moved before the crash
            string movedThumb = Path.Combine(thumbsInTrashDir, Path.GetFileName(thumbOriginal));
            File.Move(thumbOriginal, movedThumb);
            string relOriginal = item.Rel;
            string stem = Path.GetFileNameWithoutExtension(relOriginal);
            string dir = relOriginal.Substring(0, relOriginal.LastIndexOf('/') + 1);
            var entry = new TrashEntry {
                TrashId = "t_0000abcd", MediaId = item.Id, RootId = "main", OriginalRel = relOriginal, TrashedUtc = e.Now, Reason = TrashReason.User, SizeBytes = 1,
                TrashRel = ".trash/t_0000abcd/" + Path.GetFileName(relOriginal),
                Sidecars = [new TrashedFile { Rel = ".trash/t_0000abcd/.thumbs/" + stem + ".jpg", OriginalRel = dir + ".thumbs/" + stem + ".jpg" }],
                Snapshot = item, State = TrashState.Pending, StateSinceUtc = e.Now,
            };
            e.Store.Apply(JournalOp.ForTrash(entry));

            var fresh = new LibraryService(e.H.Facade, e.H.Services, () => e.Now, e.Spy);
            fresh.Query(new LibraryQuery(), false);
            Assert.Equal(TrashState.Aborted, e.Store.FindTrash("t_0000abcd").State);
            Assert.True(File.Exists(thumbOriginal));
            Assert.False(File.Exists(movedThumb));
            Assert.True(File.Exists(e.Full(relOriginal)));
            Assert.NotNull(e.Store.Find(item.Id));
        }

        // ---- what the interface calls Delete

        [Fact]
        public void Delete_by_name_goes_to_the_trash_and_a_name_the_library_does_not_know_is_reported() {
            using var e = new Env();
            var item = e.Session("Valorant");
            var result = e.Service.TrashByKeys([item.Rel, "Valorant/not-there-ses.mp4"]);
            Assert.Equal(1, result.Ok);
            Assert.Equal("NotFound", Assert.Single(result.Skipped).Reason);
            Assert.Single(e.Store.Trash);
            Assert.False(File.Exists(e.Full(item.Rel)));
        }

        [Fact]
        public void An_exported_clip_is_found_where_it_is_though_it_carries_the_name_of_its_game() {
            using var e = new Env();
            var when = new DateTime(2026, 8, 8, 10, 0, 0, DateTimeKind.Local);
            const string name = "2026_08_08_10_00_00-clp.mp4";
            e.H.Add("Exports/" + name, 31, when, "{\"duration\":3,\"fps\":60,\"game\":\"Counter-Strike Source\",\"source\":\"edit\",\"parentFile\":\"a-ses.mp4\"}");
            e.H.Add("Valorant/2026_08_08_11_00_00-clp.mp4", 32, when.AddHours(1), duration: 3);
            var listed = e.H.Facade.Build("All Games", "Latest", true);
            var clip = listed.clips.Single(c => c.fileName == name);
            Assert.Equal("Counter-Strike Source", clip.game);
            Assert.Equal("file://root/Exports/" + name, clip.mediaUrl);
            Assert.Null(listed.clips.Single(c => c.fileName == "2026_08_08_11_00_00-clp.mp4").mediaUrl);

            var item = e.Service.Query(new LibraryQuery(), true).Items.Single(i => i.FileName == name);
            Assert.Equal("file://root/Exports/" + name, item.MediaUrl);

            // what the interface asks for by name: the exact path first, then the one media of that game and name, never a guess
            Assert.Equal("Exports/" + name, e.H.Facade.RelOf("/Counter-Strike Source/" + name));
            Assert.Equal("Valorant/2026_08_08_11_00_00-clp.mp4", e.H.Facade.RelOf("Valorant/2026_08_08_11_00_00-clp.mp4"));
            Assert.Equal("Counter-Strike Source/other.mp4", e.H.Facade.RelOf("Counter-Strike Source/other.mp4"));
            Assert.Equal(1, e.Service.TrashByKeys(["Counter-Strike Source/" + name]).Ok);
            Assert.False(File.Exists(e.Full("Exports/" + name)));
        }

        [Fact]
        public void A_file_made_a_moment_ago_is_found_by_delete_after_the_index_is_brought_up_to_date() {
            using var e = new Env();
            e.H.Add("Valorant/2026_08_08_10_00_00-ses.mp4", 31, new DateTime(2026, 8, 8, 10, 0, 0, DateTimeKind.Local), duration: 3);
            var result = e.Service.TrashByKeys(["Valorant/2026_08_08_10_00_00-ses.mp4"]);
            Assert.Equal(1, result.Ok);
        }
    }
}
