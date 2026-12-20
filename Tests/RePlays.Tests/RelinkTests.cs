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
    // "Locate..." for a video of the library that is not where it was: the same item, pointed at the file the user chose, and
    // only when that file is the content the item had
    sealed class RelinkEnv : IDisposable {
        public ImportEnv Env { get; } = new();
        public string Elsewhere => Path.Combine(Env.Base, "Outro");
        public string Moved => Path.Combine(Env.Base, "Movidos");

        public void Dispose() => Env.Dispose();

        // a video brought in by reference and then lost: the file is moved to another place and the item marked missing, as the
        // scan of its folder does. Returns the id and the old and the new path
        public (string Id, string Old, string New) Lost(string name = "partida.mp4", int size = 5000, int seed = 1, string to = null) {
            string old = Env.Put(Env.Src, name, size, seed);
            var report = Env.Import.Commit(Env.Commit(ImportMode.Reference, old));
            Assert.Equal(1, report.Imported);
            string id = report.Items[0].MediaId;
            Env.Store.Update(id, r => {
                r.Favorite = true;
                r.Tags = ["clutch", "ace"];
                r.Title = "Minha jogada";
                return true;
            });
            Env.Store.Apply(JournalOp.ForAlbum(new LibraryAlbum { Id = "alb1", Name = "Favoritos", MediaIds = [id] }));
            Directory.CreateDirectory(to ?? Moved);
            string target = Path.Combine(to ?? Moved, name);
            File.Move(old, target);
            MarkMissing(id);
            return (id, old, target);
        }

        public void MarkMissing(string id) => Env.Store.Update(id, r => {
            r.State = ItemState.Missing;
            r.StateSinceUtc = Env.Now;
            return true;
        });

        public string Full(MediaRecord item) {
            var root = Env.Store.FindRoot(item.RootId);
            return Path.Combine(root.Path, item.Rel.Replace('/', Path.DirectorySeparatorChar));
        }
    }

    public class RelinkCoreTests {
        [Fact]
        public void The_same_content_in_another_folder_is_the_same_item_with_everything_it_had() {
            using var h = new RelinkEnv();
            var (id, old, target) = h.Lost();
            var before = h.Env.Store.Find(id);
            string folderBefore = ImportEnv.Snapshot(h.Moved);

            var result = h.Env.Import.Relink(id, target);

            Assert.True(result.Ok, result.Code + " " + result.Message);
            Assert.Null(result.Code);
            var item = h.Env.Store.Find(id);
            Assert.Equal(id, item.Id);
            Assert.Equal(ItemState.Ok, item.State);
            Assert.Equal(target, h.Full(item), ignoreCase: true);
            Assert.NotEqual(before.RootId, item.RootId);
            Assert.True(item.Favorite);
            Assert.Equal(["clutch", "ace"], item.Tags);
            Assert.Equal("Minha jogada", item.Title);
            Assert.Equal(before.Game, item.Game);
            Assert.Equal(before.CapturedAtUtc, item.CapturedAtUtc);
            Assert.Equal(before.Fp, item.Fp);
            Assert.Equal("reference", item.ImportMode);
            Assert.Contains(id, h.Env.Store.Albums.Single(a => a.Id == "alb1").MediaIds);
            // one item, not two
            Assert.Single(h.Env.Store.Items);
            // the file was only read
            Assert.Equal(folderBefore, ImportEnv.Snapshot(h.Moved));
            Assert.Empty(h.Env.Spy.Changes);
            Assert.False(File.Exists(old));
        }

        [Fact]
        public void The_new_path_is_in_the_ledger_so_it_is_not_brought_in_again() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            Assert.True(h.Env.Import.Relink(id, target).Ok);

            var entry = h.Env.Store.FindLedger(ImportPaths.Key(target));
            Assert.NotNull(entry);
            Assert.Equal(id, entry.MediaId);
            Assert.Equal(LedgerState.Imported, entry.State);
            Assert.Equal(h.Env.Store.Find(id).Fp, entry.Fp);

            var plan = h.Env.Import.Preview(new ImportPreviewRequest { Paths = [target] });
            Assert.Equal(DuplicateKind.SamePath, plan.Rows[0].Duplicate);
            var report = h.Env.Import.Commit(h.Env.Commit(ImportMode.Reference, target));
            Assert.Equal(1, report.Duplicates);
            Assert.Equal(0, report.Imported);
            Assert.Single(h.Env.Store.Items);
        }

        [Fact]
        public void Taking_the_item_out_afterwards_forgets_every_path_it_was_brought_in_from() {
            using var h = new RelinkEnv();
            var (id, old, target) = h.Lost();
            Assert.True(h.Env.Import.Relink(id, target).Ok);
            Assert.Null(h.Env.Import.ForgetReference(id));
            Assert.Equal(LedgerState.Ignored, h.Env.Store.FindLedger(ImportPaths.Key(target)).State);
            Assert.Equal(LedgerState.Ignored, h.Env.Store.FindLedger(ImportPaths.Key(old)).State);
        }

        [Fact]
        public void Another_content_is_refused_and_nothing_changes() {
            using var h = new RelinkEnv();
            var (id, _, _) = h.Lost(size: 5000, seed: 1);
            string other = h.Env.Put(h.Elsewhere, "outra.mp4", 5000, seed: 2);
            var before = h.Env.Store.Find(id);
            long revision = h.Env.Store.Revision;

            var result = h.Env.Import.Relink(id, other);

            Assert.False(result.Ok);
            Assert.Equal(RelinkFailure.DifferentContent, result.Code);
            Assert.Equal(revision, h.Env.Store.Revision);
            var item = h.Env.Store.Find(id);
            Assert.Equal(ItemState.Missing, item.State);
            Assert.Equal(before.Rel, item.Rel);
            Assert.Equal(before.RootId, item.RootId);
            Assert.Null(h.Env.Store.FindLedger(ImportPaths.Key(other)));
        }

        [Fact]
        public void A_file_of_another_size_is_refused() {
            using var h = new RelinkEnv();
            var (id, _, _) = h.Lost(size: 5000);
            string other = h.Env.Put(h.Elsewhere, "longa.mp4", 7000, seed: 1);
            Assert.Equal(RelinkFailure.DifferentContent, h.Env.Import.Relink(id, other).Code);
        }

        [Fact]
        public void An_item_without_a_fingerprint_cannot_be_checked_and_is_refused() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Store.Update(id, r => { r.Fp = null; return true; });
            foreach (var entry in h.Env.Store.Ledger) { entry.Fp = null; h.Env.Store.Apply(JournalOp.ForLedger(entry)); }
            var result = h.Env.Import.Relink(id, target);
            Assert.Equal(RelinkFailure.NoFingerprint, result.Code);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void The_fingerprint_of_the_ledger_is_used_when_the_item_has_none() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Store.Update(id, r => { r.Fp = null; return true; });
            Assert.True(h.Env.Import.Relink(id, target).Ok);
            Assert.NotNull(h.Env.Store.Find(id).Fp);
        }

        [Fact]
        public void Only_a_missing_reference_can_be_located() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            Assert.Equal(RelinkFailure.UnknownMedia, h.Env.Import.Relink("nao-existe", target).Code);
            Assert.Equal(RelinkFailure.UnknownMedia, h.Env.Import.Relink(null, target).Code);

            // not missing: the file is there (or the scan has not noticed it is not)
            h.Env.Store.Update(id, r => { r.State = ItemState.Ok; return true; });
            Assert.Equal(RelinkFailure.NotMissing, h.Env.Import.Relink(id, target).Code);
            h.Env.Store.Update(id, r => { r.State = ItemState.Unreadable; return true; });
            Assert.Equal(RelinkFailure.NotMissing, h.Env.Import.Relink(id, target).Code);

            // a recording of the recordings folder is not a reference
            h.Env.Store.Apply(JournalOp.Upsert(new MediaRecord { Id = "rec1", RootId = "main", Rel = "Valorant/a-ses.mp4", Kind = MediaKind.Session, State = ItemState.Missing, SizeBytes = 5000 }));
            Assert.Equal(RelinkFailure.NotAReference, h.Env.Import.Relink("rec1", target).Code);
            // and a copy is not either
            h.Env.Store.Apply(JournalOp.Upsert(new MediaRecord { Id = "cpy1", RootId = "main", Rel = "Valorant/b-imp.mp4", Kind = MediaKind.Import, ImportMode = "copy", State = ItemState.Missing, SizeBytes = 5000 }));
            Assert.Equal(RelinkFailure.NotAReference, h.Env.Import.Relink("cpy1", target).Code);
        }

        [Fact]
        public void An_item_whose_folder_is_offline_is_not_missing_and_waits_for_the_folder() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            var root = h.Env.Store.FindRoot(h.Env.Store.Find(id).RootId);
            root.State = RootState.Offline;
            h.Env.Store.Apply(JournalOp.ForRoot(root));
            var result = h.Env.Import.Relink(id, target);
            Assert.Equal(RelinkFailure.RootOffline, result.Code);
            Assert.Equal(root.Id, h.Env.Store.Find(id).RootId);
        }

        [Fact]
        public void A_file_in_a_folder_that_is_marked_unreachable_is_refused_until_the_folder_is_scanned() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "ext_down", Kind = RootKind.External, Path = h.Moved, State = RootState.Offline }));
            var result = h.Env.Import.Relink(id, target);
            Assert.Equal(RelinkFailure.RootOffline, result.Code);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void A_file_that_belongs_to_another_item_is_refused_and_names_it() {
            using var h = new RelinkEnv();
            var (id, _, _) = h.Lost(name: "a.mp4");
            // the same content, already a video of the library, at its own path
            string theirs = h.Env.Put(h.Elsewhere, "b.mp4", 5000, seed: 1);
            var forced = h.Env.Commit(ImportMode.Reference, theirs);
            forced.Rows[0].ImportAnyway = true;
            var report = h.Env.Import.Commit(forced);
            string other = report.Items[0].MediaId;
            Assert.NotNull(other);

            var result = h.Env.Import.Relink(id, theirs);

            Assert.Equal(RelinkFailure.AlreadyInLibrary, result.Code);
            Assert.Equal(other, result.OtherMediaId);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
            Assert.Equal(other, h.Env.Store.FindLedger(ImportPaths.Key(theirs)).MediaId);
        }

        [Fact]
        public void A_path_the_ledger_gave_to_another_item_that_is_still_there_is_refused() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Store.Apply(JournalOp.Upsert(new MediaRecord { Id = "owner", RootId = "main", Rel = "x/y.mp4", Kind = MediaKind.Session, State = ItemState.Ok }));
            h.Env.Store.Apply(JournalOp.ForLedger(new LedgerEntry { PathKey = ImportPaths.Key(target), MediaId = "owner", State = LedgerState.Imported, Size = 5000 }));
            var result = h.Env.Import.Relink(id, target);
            Assert.Equal(RelinkFailure.AlreadyInLibrary, result.Code);
            Assert.Equal("owner", result.OtherMediaId);
        }

        [Fact]
        public void A_path_the_user_took_out_of_the_library_before_can_be_chosen_again() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Store.Apply(JournalOp.ForLedger(new LedgerEntry { PathKey = ImportPaths.Key(target), MediaId = "gone", State = LedgerState.Ignored, Size = 5000 }));
            Assert.True(h.Env.Import.Relink(id, target).Ok);
            var entry = h.Env.Store.FindLedger(ImportPaths.Key(target));
            Assert.Equal(id, entry.MediaId);
            Assert.Equal(LedgerState.Imported, entry.State);
        }

        [Fact]
        public void The_file_back_where_it_was_is_the_same_item_in_the_same_place() {
            using var h = new RelinkEnv();
            var (id, old, target) = h.Lost();
            string rel = h.Env.Store.Find(id).Rel;
            string root = h.Env.Store.Find(id).RootId;
            File.Move(target, old);
            Assert.True(h.Env.Import.Relink(id, old).Ok);
            var item = h.Env.Store.Find(id);
            Assert.Equal(ItemState.Ok, item.State);
            Assert.Equal(rel, item.Rel);
            Assert.Equal(root, item.RootId);
        }

        [Fact]
        public void A_file_in_a_registered_folder_goes_under_that_folder_with_a_relative_name() {
            using var h = new RelinkEnv();
            var (id, _, _) = h.Lost();
            Directory.CreateDirectory(h.Moved);
            h.Env.Store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "ext_obs", Kind = RootKind.External, Path = h.Moved, Watch = true, Enabled = true }));
            string target = Path.Combine(h.Moved, "Valorant", "partida.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Move(Path.Combine(h.Moved, "partida.mp4"), target);

            Assert.True(h.Env.Import.Relink(id, target).Ok);

            var item = h.Env.Store.Find(id);
            Assert.Equal("ext_obs", item.RootId);
            Assert.Equal("Valorant/partida.mp4", item.Rel);
            // no folder of its own was made for it
            Assert.DoesNotContain(h.Env.Store.Roots, r => r.Id != "ext_obs" && r.Kind == RootKind.External && r.Path != null && r.Path.EndsWith("Valorant"));
        }

        // ---------------------------------------------------------------- a file that is not one to point at

        [Fact]
        public void A_file_in_the_recordings_folder_is_refused() {
            using var h = new RelinkEnv();
            var (id, _, _) = h.Lost();
            string inside = h.Env.Put(Path.Combine(h.Env.Lib, "Valorant"), "x.mp4", 5000);
            Assert.Equal(nameof(ImportRejection.InsideLibrary), h.Env.Import.Relink(id, inside).Code);
        }

        [Fact]
        public void A_file_in_a_folder_that_holds_the_recordings_folder_is_refused() {
            using var h = new RelinkEnv();
            var (id, _, _) = h.Lost();
            string holder = h.Env.Put(h.Env.Base, "solto.mp4", 5000);
            var result = h.Env.Import.Relink(id, holder);
            Assert.Equal(nameof(ImportRejection.OverlapsLibrary), result.Code);
            Assert.DoesNotContain(h.Env.Store.Roots, r => r.Path != null && ImportPaths.SameFolder(r.Path, h.Env.Base));
        }

        [Fact]
        public void A_file_that_is_a_link_or_under_a_link_is_refused() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Files.Links.Add(target);
            Assert.Equal(nameof(ImportRejection.Link), h.Env.Import.Relink(id, target).Code);
            h.Env.Files.Links.Clear();
            h.Env.Inspector.Links.Add(h.Moved);
            Assert.Equal(nameof(ImportRejection.Link), h.Env.Import.Relink(id, target).Code);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("relativo.mp4")]
        [InlineData("..\\..\\x.mp4")]
        [InlineData("C:\\a\\b\0.mp4")]
        public void A_path_that_is_not_a_full_path_of_a_file_is_refused(string path) {
            using var h = new RelinkEnv();
            var (id, _, _) = h.Lost();
            var result = h.Env.Import.Relink(id, path);
            Assert.False(result.Ok);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void A_folder_a_missing_file_another_extension_an_empty_file_and_a_recording_in_progress_are_refused() {
            using var h = new RelinkEnv();
            var (id, _, _) = h.Lost();
            Assert.Equal(nameof(ImportRejection.NotARegularFile), h.Env.Import.Relink(id, h.Env.Src).Code);
            Assert.Equal(nameof(ImportRejection.NotFound), h.Env.Import.Relink(id, Path.Combine(h.Elsewhere, "nada.mp4")).Code);
            string text = h.Env.Put(h.Elsewhere, "nota.txt", 5000);
            Assert.Equal(nameof(ImportRejection.Extension), h.Env.Import.Relink(id, text).Code);
            string empty = h.Env.Put(h.Elsewhere, "vazio.mp4", 0);
            Assert.Equal(nameof(ImportRejection.ZeroSize), h.Env.Import.Relink(id, empty).Code);
            string live = h.Env.Put(h.Elsewhere, "ao-vivo.mp4", 5000);
            h.Env.Recorded = live;
            Assert.Equal(nameof(ImportRejection.BeingRecorded), h.Env.Import.Relink(id, live).Code);
        }

        [Fact]
        public void A_file_that_cannot_be_read_is_refused() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Files.CannotOpen.Add(target);
            Assert.Equal(nameof(ImportRejection.Unreadable), h.Env.Import.Relink(id, target).Code);
        }

        // ---------------------------------------------------------------- races

        [Fact]
        public void A_scan_that_restored_the_item_while_the_file_was_checked_leaves_nothing_to_locate() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Import.Exclusive = work => {
                h.Env.Store.Update(id, r => { r.State = ItemState.Ok; return true; });
                return work();
            };
            var result = h.Env.Import.Relink(id, target);
            Assert.Equal(RelinkFailure.NotMissing, result.Code);
            Assert.Null(h.Env.Store.FindLedger(ImportPaths.Key(target)));
        }

        [Fact]
        public void An_item_taken_out_while_the_file_was_checked_is_not_brought_back() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Import.Exclusive = work => {
                Assert.Null(h.Env.Import.ForgetReference(id));
                return work();
            };
            var result = h.Env.Import.Relink(id, target);
            Assert.Equal(RelinkFailure.UnknownMedia, result.Code);
            Assert.Empty(h.Env.Store.Items);
            Assert.Equal(LedgerState.Ignored, h.Env.Store.Ledger.First(l => l.MediaId == id).State);
        }

        [Fact]
        public void A_file_that_changed_while_it_was_checked_is_not_linked() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Import.Exclusive = work => {
                File.AppendAllText(target, "mais");
                return work();
            };
            Assert.Equal(RelinkFailure.SourceChanged, h.Env.Import.Relink(id, target).Code);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void Another_item_that_took_the_path_while_the_file_was_checked_wins() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.Import.Exclusive = work => {
                string folder = Path.GetDirectoryName(target);
                h.Env.Store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "ext_x", Kind = RootKind.External, Path = folder }));
                h.Env.Store.Apply(JournalOp.Upsert(new MediaRecord { Id = "late", RootId = "ext_x", Rel = Path.GetFileName(target), Kind = MediaKind.Import, ImportMode = "reference", State = ItemState.Ok }));
                return work();
            };
            var result = h.Env.Import.Relink(id, target);
            Assert.Equal(RelinkFailure.AlreadyInLibrary, result.Code);
            Assert.Equal("late", result.OtherMediaId);
        }

        [Fact]
        public void While_an_import_runs_the_relink_waits_its_turn_with_a_clear_code() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            string other = h.Env.Put(h.Elsewhere, "novo.mp4", 4000, seed: 5);
            RelinkResult during = null;
            h.Env.Probe.OnProbe = _ => during = h.Env.Import.Relink(id, target);
            h.Env.Import.Commit(h.Env.Commit(ImportMode.Reference, other));
            Assert.Equal(ImportFailure.Busy, during.Code);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
            // and once the import is over it is free again
            Assert.True(h.Env.Import.Relink(id, target).Ok);
        }

        [Fact]
        public void A_journal_that_fails_leaves_the_item_missing_and_says_so() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            h.Env.BreakJournal();
            var result = h.Env.Import.Relink(id, target);
            Assert.Equal(ImportFailure.JournalFailed, result.Code);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
            // the next one is not stuck behind a flag
            Assert.NotEqual(ImportFailure.Busy, h.Env.Import.Relink(id, target).Code);
        }

        [Fact]
        public void A_second_item_cannot_take_the_file_of_the_first() {
            using var h = new RelinkEnv();
            var (first, _, target) = h.Lost(name: "a.mp4");
            // the same video was brought in twice, on purpose, from the same path
            string again = h.Env.Put(h.Env.Src, "a.mp4", 5000, seed: 1);
            var forced = h.Env.Commit(ImportMode.Reference, again);
            forced.Rows[0].ImportAnyway = true;
            var report = h.Env.Import.Commit(forced);
            string second = report.Items[0].MediaId;
            File.Delete(again);
            h.MarkMissing(second);

            Assert.True(h.Env.Import.Relink(first, target).Ok);
            var result = h.Env.Import.Relink(second, target);
            Assert.Equal(RelinkFailure.AlreadyInLibrary, result.Code);
            Assert.Equal(first, result.OtherMediaId);
        }
    }

    public class RelinkCoordinatorTests {
        sealed class Host {
            public List<(string Message, JsonElement Data)> Sent { get; } = new();
            public List<(string Id, string Path)> Calls { get; } = new();
            public Func<string, string, RelinkResult> Relink = (id, path) => new RelinkResult { Ok = true, MediaId = id, Path = path };
            public Func<string, string> Dialog = _ => null;
            public string StartedIn;
            public int Changes;
            public Action Change;
            public List<string> Log { get; } = new();
            public RelinkCoordinator Coordinator;

            public Host(bool dialog = true, bool inline = true) {
                Coordinator = new RelinkCoordinator(
                    (id, path) => {
                        lock (Calls) Calls.Add((id, path));
                        return Relink(id, path);
                    },
                    (message, data) => { lock (Sent) Sent.Add((message, JsonDocument.Parse(data).RootElement.Clone())); },
                    dialog ? folder => { StartedIn = folder; return Dialog(folder); } : null,
                    id => "C:\\onde\\estava",
                    () => { Changes++; Change?.Invoke(); },
                    line => Log.Add(line),
                    inline ? work => { work(); return Task.CompletedTask; } : null);
            }

            public static string Json(object message) => JsonSerializer.Serialize(message);
            public JsonElement Last() { lock (Sent) return Sent.Last(s => s.Message == "LibraryRelinkResult").Data; }
            public string Code() => Last().TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null;
        }

        [Fact]
        public void A_typed_path_is_linked_and_the_interface_is_told_once() {
            var h = new Host();
            h.Coordinator.Relink(Host.Json(new { requestId = "r1", mediaId = "m1", path = "\"C:\\Videos\\a.mp4\"" })).Wait();
            var answer = h.Last();
            Assert.True(answer.GetProperty("ok").GetBoolean());
            Assert.Equal("r1", answer.GetProperty("requestId").GetString());
            Assert.Equal("m1", answer.GetProperty("mediaId").GetString());
            // the quotes Explorer puts around "Copy as path" are not part of it
            Assert.Equal(("m1", "C:\\Videos\\a.mp4"), h.Calls.Single());
            Assert.Equal(1, h.Changes);
            // the path is not sent back
            Assert.DoesNotContain("Videos", answer.GetRawText());
        }

        [Fact]
        public void A_refusal_is_answered_with_its_code_and_does_not_announce_a_change() {
            var h = new Host();
            h.Relink = (id, _) => new RelinkResult { Code = RelinkFailure.DifferentContent, Message = "the file does not have the content", MediaId = id };
            h.Coordinator.Relink(Host.Json(new { requestId = "r2", mediaId = "m1", path = "C:\\x.mp4" })).Wait();
            Assert.False(h.Last().GetProperty("ok").GetBoolean());
            Assert.Equal(RelinkFailure.DifferentContent, h.Code());
            Assert.Equal(0, h.Changes);
        }

        [Fact]
        public void The_other_item_of_a_collision_is_told() {
            var h = new Host();
            h.Relink = (id, _) => new RelinkResult { Code = RelinkFailure.AlreadyInLibrary, OtherMediaId = "m9", MediaId = id };
            h.Coordinator.Relink(Host.Json(new { requestId = "r2", mediaId = "m1", path = "C:\\x.mp4" })).Wait();
            Assert.Equal("m9", h.Last().GetProperty("otherMediaId").GetString());
        }

        [Fact]
        public void The_dialog_starts_where_the_video_was_and_its_choice_is_the_path() {
            var h = new Host();
            h.Dialog = _ => "D:\\novo\\b.mp4";
            h.Coordinator.Pick(Host.Json(new { requestId = "r3", mediaId = "m1" })).Wait();
            Assert.Equal("C:\\onde\\estava", h.StartedIn);
            Assert.Equal(("m1", "D:\\novo\\b.mp4"), h.Calls.Single());
            Assert.True(h.Last().GetProperty("ok").GetBoolean());
        }

        [Fact]
        public void A_dialog_that_is_closed_a_dialog_that_fails_and_no_dialog_at_all_say_so() {
            var h = new Host();
            h.Dialog = _ => null;
            h.Coordinator.Pick(Host.Json(new { requestId = "r4", mediaId = "m1" })).Wait();
            Assert.Equal("PickCancelled", h.Code());
            h.Dialog = _ => throw new InvalidOperationException("no window");
            h.Coordinator.Pick(Host.Json(new { requestId = "r5", mediaId = "m1" })).Wait();
            Assert.Equal("PickFailed", h.Code());
            Assert.Empty(h.Calls);
            Assert.False(h.Coordinator.IsBusy);

            var none = new Host(dialog: false);
            Assert.False(none.Coordinator.PickerAvailable);
            none.Coordinator.Pick(Host.Json(new { requestId = "r6", mediaId = "m1" })).Wait();
            Assert.Equal("PickerUnavailable", none.Code());
            Assert.Empty(none.Calls);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not json")]
        [InlineData("[]")]
        [InlineData("{}")]
        [InlineData("{\"requestId\":\"r\",\"mediaId\":\"m1\",\"path\":5}")]
        [InlineData("{\"requestId\":\"r\\n\",\"mediaId\":\"m1\",\"path\":\"C:\\\\a.mp4\"}")]
        [InlineData("{\"requestId\":\"r r\",\"mediaId\":\"m1\",\"path\":\"C:\\\\a.mp4\"}")]
        [InlineData("{\"requestId\":\"r\",\"mediaId\":\"m1\\n\",\"path\":\"C:\\\\a.mp4\"}")]
        [InlineData("{\"requestId\":\"r\",\"mediaId\":\"..\\\\x\",\"path\":\"C:\\\\a.mp4\"}")]
        [InlineData("{\"requestId\":\"r\",\"mediaId\":\"a/b\",\"path\":\"C:\\\\a.mp4\"}")]
        [InlineData("{\"requestId\":\"r\",\"mediaId\":\"\",\"path\":\"C:\\\\a.mp4\"}")]
        [InlineData("{\"requestId\":\"r\",\"path\":\"C:\\\\a.mp4\"}")]
        [InlineData("{\"mediaId\":\"m1\",\"path\":\"C:\\\\a.mp4\"}")]
        public void A_malformed_message_is_turned_down_without_touching_the_library(string json) {
            var h = new Host();
            h.Coordinator.Relink(json).Wait();
            h.Coordinator.Pick(json).Wait();
            Assert.Empty(h.Calls);
            Assert.Equal(0, h.Changes);
            Assert.All(h.Sent, s => Assert.False(s.Data.GetProperty("ok").GetBoolean()));
            Assert.NotEmpty(h.Sent);
        }

        [Fact]
        public void An_id_with_a_trailing_newline_or_65_characters_is_not_echoed() {
            var h = new Host();
            h.Coordinator.Relink(Host.Json(new { requestId = new string('a', 65), mediaId = "m1", path = "C:\\a.mp4" })).Wait();
            Assert.False(h.Last().TryGetProperty("requestId", out _));
            Assert.Equal("BadRequest", h.Code());
            h.Coordinator.Relink(Host.Json(new { requestId = new string('a', 64), mediaId = new string('b', 64), path = "C:\\a.mp4" })).Wait();
            Assert.True(h.Last().GetProperty("ok").GetBoolean());
        }

        [Fact]
        public void A_missing_or_enormous_path_is_turned_down() {
            var h = new Host();
            h.Coordinator.Relink(Host.Json(new { requestId = "r", mediaId = "m1", path = "  " })).Wait();
            Assert.Equal("Empty", h.Code());
            h.Coordinator.Relink(Host.Json(new { requestId = "r", mediaId = "m1" })).Wait();
            Assert.Equal("Empty", h.Code());
            h.Coordinator.Relink(Host.Json(new { requestId = "r", mediaId = "m1", path = "C:\\" + new string('a', RelinkCoordinator.MaxPathChars) })).Wait();
            Assert.Equal("PathTooLong", h.Code());
            h.Coordinator.Relink(Host.Json(new { requestId = "r", mediaId = "m1", path = "C:\\" + new string('a', RelinkCoordinator.MaxMessageChars) })).Wait();
            Assert.Equal("TooLarge", h.Code());
            Assert.Empty(h.Calls);
        }

        [Fact]
        public void One_relink_at_a_time_and_the_next_is_accepted_after_the_end() {
            var h = new Host(inline: false);
            var release = new ManualResetEventSlim();
            h.Relink = (id, path) => {
                release.Wait(TimeSpan.FromSeconds(10));
                return new RelinkResult { Ok = true, MediaId = id };
            };
            var first = h.Coordinator.Relink(Host.Json(new { requestId = "r1", mediaId = "m1", path = "C:\\a.mp4" }));
            Assert.True(h.Coordinator.IsBusy);
            h.Coordinator.Relink(Host.Json(new { requestId = "r2", mediaId = "m2", path = "C:\\b.mp4" })).Wait();
            Assert.Equal(ImportFailure.Busy, h.Code());
            Assert.Equal("r2", h.Last().GetProperty("requestId").GetString());
            // a dialog is not opened for a second click either
            h.Dialog = _ => throw new InvalidOperationException("no second dialog");
            h.Coordinator.Pick(Host.Json(new { requestId = "r3", mediaId = "m3" })).Wait();
            Assert.Equal(ImportFailure.Busy, h.Code());
            release.Set();
            first.Wait();
            Assert.False(h.Coordinator.IsBusy);
            h.Coordinator.Relink(Host.Json(new { requestId = "r4", mediaId = "m4", path = "C:\\c.mp4" })).Wait();
            Assert.True(h.Last().GetProperty("ok").GetBoolean());
        }

        [Fact]
        public void A_core_that_throws_and_a_sender_that_throws_do_not_reach_the_caller_or_leave_it_busy() {
            var h = new Host();
            h.Relink = (_, _) => throw new InvalidOperationException("boom");
            h.Coordinator.Relink(Host.Json(new { requestId = "r1", mediaId = "m1", path = "C:\\a.mp4" })).Wait();
            Assert.Equal("Unexpected", h.Code());
            Assert.False(h.Coordinator.IsBusy);

            var broken = new RelinkCoordinator((id, _) => new RelinkResult { Ok = true }, (_, _) => throw new InvalidOperationException("closed"), changed: () => throw new InvalidOperationException("no list"));
            broken.Relink(Host.Json(new { requestId = "r1", mediaId = "m1", path = "C:\\a.mp4" })).Wait();
            Assert.False(broken.IsBusy);
        }

        [Fact]
        public void The_dialog_choice_goes_through_the_same_checks_as_a_typed_path_in_the_real_core() {
            using var h = new RelinkEnv();
            var (id, _, target) = h.Lost();
            var sent = new List<(string, JsonElement)>();
            int changes = 0;
            var coordinator = new RelinkCoordinator(h.Env.Import.Relink, (m, d) => sent.Add((m, JsonDocument.Parse(d).RootElement.Clone())),
                _ => Path.Combine(h.Env.Lib, "x.mp4"), h.Env.Import.FolderOf, () => changes++, run: work => { work(); return Task.CompletedTask; });
            h.Env.Put(h.Env.Lib, "x.mp4", 5000);
            coordinator.Pick(JsonSerializer.Serialize(new { requestId = "r1", mediaId = id })).Wait();
            Assert.Equal(nameof(ImportRejection.InsideLibrary), sent.Last().Item2.GetProperty("code").GetString());
            Assert.Equal(0, changes);

            coordinator.Relink(JsonSerializer.Serialize(new { requestId = "r2", mediaId = id, path = target })).Wait();
            Assert.True(sent.Last().Item2.GetProperty("ok").GetBoolean());
            Assert.Equal(1, changes);
            Assert.Equal(ItemState.Ok, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void The_dialog_starts_in_the_old_folder_of_a_reference_and_nowhere_for_the_rest() {
            using var h = new RelinkEnv();
            var (id, old, _) = h.Lost();
            Assert.Equal(Path.GetDirectoryName(old), h.Env.Import.FolderOf(id), ignoreCase: true);
            Assert.Null(h.Env.Import.FolderOf("nope"));
            Assert.Null(h.Env.Import.FolderOf(null));
        }

        [Fact]
        public void The_capabilities_say_that_the_host_can_locate() {
            var json = JsonSerializer.SerializeToElement(ImportCapabilities.Describe(false), LibraryJson.Options);
            Assert.True(json.GetProperty("relink").GetBoolean());
        }
    }

    public class RelinkSchedulerTests {
        [Fact]
        public void The_watch_service_makes_the_relink_wait_for_the_turn_in_hand() {
            using var h = new HostEnv();
            Task<RelinkResult> relinking = null;
            // a missing reference in the library of this host
            string old = h.Env.Put(h.Env.Src, "t.mp4", 5000);
            string id = h.Env.Import.Commit(h.Env.Commit(ImportMode.Reference, old)).Items[0].MediaId;
            Directory.CreateDirectory(h.Obs2);
            string target = Path.Combine(h.Obs2, "t.mp4");
            File.Move(old, target);
            h.Env.Store.Update(id, r => { r.State = ItemState.Missing; return true; });

            h.Scheduler.Exclusive(() => {
                relinking = Task.Run(() => h.Env.Import.Relink(id, target));
                // the turn is held: the relink has read the file but cannot rewrite the index
                Assert.False(relinking.Wait(300));
                Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
                return 0;
            });
            Assert.True(relinking.Wait(10000));
            Assert.True(relinking.Result.Ok, relinking.Result.Code);
            Assert.Equal(ItemState.Ok, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void A_scan_after_the_relink_keeps_the_item_where_it_was_put() {
            using var h = new HostEnv();
            h.AddRoot();
            string file = h.Put("jogo.mp4");
            h.Drive();
            h.Pass(10);
            h.Pass(10);
            var item = Assert.Single(h.Env.Store.Items);
            string id = item.Id;
            // the file leaves the watched folder: the scan marks it missing
            Directory.CreateDirectory(h.Obs2);
            string target = Path.Combine(h.Obs2, "jogo.mp4");
            File.Move(file, target);
            h.Pass(600);
            h.Pass(10);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);

            Assert.True(h.Env.Import.Relink(id, target).Ok);

            h.Pass(600);
            h.Pass(600);
            var after = h.Env.Store.Find(id);
            Assert.Equal(ItemState.Ok, after.State);
            Assert.Single(h.Env.Store.Items);
            Assert.Equal(target, Path.Combine(h.Env.Store.FindRoot(after.RootId).Path, after.Rel.Replace('/', Path.DirectorySeparatorChar)), ignoreCase: true);
        }
    }
}
