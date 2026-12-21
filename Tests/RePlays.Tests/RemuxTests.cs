using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // a folder watched, a video of it brought in and then gone (the recorder turned it into another file): what is offered, what
    // is refused, and what a yes does. The names are the tests' own: nothing here says what any recorder does
    sealed class RemuxEnv : IDisposable {
        public WatchEnv W { get; } = new();
        public ImportEnv Env => W.Env;
        public double OriginalLength = 90;
        public double RemuxLength = 90.4;

        public RemuxEnv() {
            W.Watch();
            Env.Probe.Answer = path => new ImportProbeResult {
                Outcome = ProbeOutcome.Ok,
                DurationSec = path.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase) ? OriginalLength : RemuxLength,
                Fps = 60,
                HasVideo = true,
            };
        }

        public void Dispose() => W.Dispose();

        // brought in by the watcher, given what the user does with a video, then removed from the disk and marked missing by a scan
        public string Lost(string stem = "partida", string ext = ".mkv", bool userData = true) {
            W.Put(stem + ext, 5000, seed: 1);
            W.Cycle();
            var item = W.Env.Store.Items.Single(i => i.Rel == stem + ext);
            Id = item.Id;
            if (userData) {
                Env.Store.Update(Id, r => {
                    r.Favorite = true;
                    r.Tags = ["clutch", "ace"];
                    r.Title = "Minha jogada";
                    return true;
                });
                Env.Store.Apply(JournalOp.ForAlbum(new LibraryAlbum { Id = "alb1", Name = "Favoritos", MediaIds = [Id] }));
            }
            File.Delete(Path.Combine(W.Obs, stem + ext));
            // a scan that only marks: the importer is not offered what it finds
            W.Reconciler.Reconcile(W.RootId);
            Assert.Equal(ItemState.Missing, Env.Store.Find(Id).State);
            return Id;
        }

        public string Id;

        // what a recorder may leave: another file with the same base name
        public string PutRemux(string stem = "partida", string ext = ".mp4", int size = 4200, int seed = 9) => W.Put(stem + ext, size, seed);

        public string Snapshot() => ImportEnv.Snapshot(W.Obs);
    }

    public class RemuxSuggestionTests {
        [Fact]
        public void A_stable_file_with_the_same_name_and_length_is_offered_and_nothing_changes() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            string folder = h.Snapshot();
            long revision = h.Env.Store.Revision;

            var suggestion = h.Env.Import.SuggestRemux(id);

            Assert.True(suggestion.Ok, suggestion.Code + " " + suggestion.Message);
            Assert.Null(suggestion.Code);
            Assert.Equal(remux, suggestion.Candidate.Path, ignoreCase: true);
            Assert.Equal("partida.mp4", suggestion.Candidate.FileName);
            Assert.Equal(90.4, suggestion.Candidate.DurationSec, 3);
            Assert.Equal(90, suggestion.Candidate.OriginalDurationSec, 3);
            Assert.True(suggestion.Candidate.DeltaSec < 1);
            Assert.Null(suggestion.Candidate.NewMediaId);
            // read only: the index, the ledger and the folder are as they were
            Assert.Equal(revision, h.Env.Store.Revision);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
            Assert.Null(h.Env.Store.FindLedger(ImportPaths.Key(remux)));
            Assert.Equal(folder, h.Snapshot());
            Assert.Empty(h.Env.Spy.Changes);
        }

        [Fact]
        public void The_watcher_alone_never_links_a_remux_it_imports_it_as_a_video_of_its_own() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();

            var results = h.W.Cycle();

            Assert.Contains(results, r => r.Outcome == WatchOutcome.Imported);
            Assert.DoesNotContain(results, r => r.Outcome == WatchOutcome.Relinked);
            var original = h.Env.Store.Find(id);
            Assert.Equal(ItemState.Missing, original.State);
            Assert.Equal("partida.mkv", original.Rel);
            Assert.Equal(2, h.Env.Store.Items.Count);
            // and the suggestion knows the new video is there, so that the user is told what a yes does
            var suggestion = h.Env.Import.SuggestRemux(id);
            Assert.True(suggestion.Ok, suggestion.Code);
            Assert.NotNull(suggestion.Candidate.NewMediaId);
            Assert.Equal(h.Env.Store.Items.Single(i => i.Id != id).Id, suggestion.Candidate.NewMediaId);
            // the watcher marks what it makes, in the same write that creates it
            Assert.Equal(MediaOrigin.Watched, h.Env.Store.Items.Single(i => i.Id != id).Origin);
        }

        [Theory]
        [InlineData(90.0, true)]
        [InlineData(90.99, true)]
        [InlineData(89.01, true)]
        [InlineData(91.0, false)]
        [InlineData(89.0, false)]
        [InlineData(120.0, false)]
        [InlineData(0.5, false)]
        public void Only_a_length_within_one_second_is_accepted(double length, bool offered) {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            h.RemuxLength = length;

            var suggestion = h.Env.Import.SuggestRemux(id);

            Assert.Equal(offered, suggestion.Ok);
            if (!offered) Assert.Equal(RemuxFailure.DurationMismatch, suggestion.Code);
        }

        [Fact]
        public void The_length_is_the_one_the_probe_says_and_a_name_alone_is_not_enough() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            h.RemuxLength = 3600;
            Assert.Equal(RemuxFailure.DurationMismatch, h.Env.Import.SuggestRemux(id).Code);
            Assert.Contains(h.Env.Probe.Calls, c => c.EndsWith("partida.mp4", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void A_probe_that_fails_or_cannot_run_is_not_a_match() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            h.Env.Probe.Answer = _ => ImportProbeResult.Of(ProbeOutcome.NotMedia, "no");
            Assert.Equal(ImportFailure.NotPlayable, h.Env.Import.SuggestRemux(id).Code);
            h.Env.Probe.Answer = _ => ImportProbeResult.Of(ProbeOutcome.ToolMissing, "no ffprobe");
            Assert.Equal(ImportFailure.ProbeUnavailable, h.Env.Import.SuggestRemux(id).Code);
            h.Env.Probe.Answer = _ => ImportProbeResult.Of(ProbeOutcome.TimedOut, "slow");
            Assert.Equal(ImportFailure.ProbeTimedOut, h.Env.Import.SuggestRemux(id).Code);
        }

        [Fact]
        public void An_item_without_a_length_has_nothing_to_be_compared_with() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            h.Env.Store.Update(id, r => { r.DurationSec = null; return true; });
            Assert.Equal(RemuxFailure.NoDuration, h.Env.Import.SuggestRemux(id).Code);
            h.Env.Store.Update(id, r => { r.DurationSec = 0; return true; });
            Assert.Equal(RemuxFailure.NoDuration, h.Env.Import.SuggestRemux(id).Code);
        }

        [Fact]
        public void Another_name_another_folder_the_same_extension_or_a_file_that_is_not_a_video_are_not_candidates() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.W.Put("partida2.mp4");
            h.W.Put("outra/partida.mp4");
            h.W.Put("partida.txt");
            h.W.Put("partida.srt");
            h.W.Put("partida.mkv.part");
            Assert.Equal(RemuxFailure.NoCandidate, h.Env.Import.SuggestRemux(id).Code);
            // an extension the library does not take as a video
            h.W.Put("partida.webm");
            Assert.Equal(RemuxFailure.NoCandidate, h.Env.Import.SuggestRemux(id).Code);
        }

        [Fact]
        public void Two_files_that_could_be_it_are_not_guessed_between() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux(ext: ".mp4");
            h.PutRemux(ext: ".mov", seed: 3);
            var suggestion = h.Env.Import.SuggestRemux(id);
            Assert.False(suggestion.Ok);
            Assert.Equal(RemuxFailure.Ambiguous, suggestion.Code);
            Assert.Null(suggestion.Candidate);
        }

        [Fact]
        public void Two_videos_that_are_missing_with_the_same_name_do_not_both_get_the_same_file() {
            using var h = new RemuxEnv();
            string first = h.Lost(ext: ".mkv", userData: false);
            h.W.Put("partida.flv", 3000, seed: 5);
            h.W.Cycle();
            var second = h.Env.Store.Items.Single(i => i.Rel == "partida.flv");
            File.Delete(Path.Combine(h.W.Obs, "partida.flv"));
            h.W.Reconciler.Reconcile(h.W.RootId);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(second.Id).State);
            h.PutRemux();

            Assert.Equal(RemuxFailure.Ambiguous, h.Env.Import.SuggestRemux(first).Code);
            Assert.Equal(RemuxFailure.Ambiguous, h.Env.Import.SuggestRemux(second.Id).Code);
        }

        [Fact]
        public void A_file_written_a_moment_ago_waits_for_the_time_of_the_folder() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            File.SetLastWriteTimeUtc(remux, h.Env.Now.AddSeconds(-2));
            var suggestion = h.Env.Import.SuggestRemux(id);
            Assert.Equal(RemuxFailure.NotStable, suggestion.Code);
            Assert.DoesNotContain(h.Env.Probe.Calls, c => c.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
            // later, with nothing else changed
            h.W.Advance(10);
            Assert.True(h.Env.Import.SuggestRemux(id).Ok);
            // a date in the future (a clock that was wrong) is not stable either
            File.SetLastWriteTimeUtc(remux, h.Env.Now.AddHours(1));
            Assert.Equal(RemuxFailure.NotStable, h.Env.Import.SuggestRemux(id).Code);
        }

        [Fact]
        public void Nothing_is_read_while_a_recording_goes_on_unless_the_user_allowed_it() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            h.Env.Recording = true;
            Assert.Equal(RemuxFailure.Recording, h.Env.Import.SuggestRemux(id).Code);
            Assert.DoesNotContain(h.Env.Probe.Calls, c => c.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
            h.Env.Settings.pauseWhileRecording = false;
            Assert.True(h.Env.Import.SuggestRemux(id).Ok);
        }

        [Fact]
        public void The_file_the_application_is_recording_is_never_offered() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.Env.Recorded = h.PutRemux();
            Assert.Equal(nameof(ImportRejection.BeingRecorded), h.Env.Import.SuggestRemux(id).Code);
        }

        [Fact]
        public void A_link_an_empty_file_and_a_file_that_cannot_be_read_are_turned_down() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            h.Env.Files.Links.Add(remux);
            Assert.Equal(nameof(ImportRejection.Link), h.Env.Import.SuggestRemux(id).Code);
            h.Env.Files.Links.Clear();
            h.Env.Files.CannotOpen.Add(remux);
            Assert.Equal(nameof(ImportRejection.Unreadable), h.Env.Import.SuggestRemux(id).Code);
            h.Env.Files.CannotOpen.Clear();
            File.WriteAllBytes(remux, []);
            Assert.Equal(nameof(ImportRejection.ZeroSize), h.Env.Import.SuggestRemux(id).Code);
        }

        [Fact]
        public void A_folder_that_is_not_reachable_a_file_that_is_back_and_an_item_that_is_not_a_reference_are_not_missing_in_this_sense() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();

            var root = h.Env.Store.FindRoot(h.Env.Store.Find(id).RootId).Clone();
            root.State = RootState.Offline;
            h.Env.Store.Apply(JournalOp.ForRoot(root));
            Assert.Equal(RelinkFailure.RootOffline, h.Env.Import.SuggestRemux(id).Code);
            root.State = RootState.Online;
            h.Env.Store.Apply(JournalOp.ForRoot(root));

            // the original is there again
            h.W.Put("partida.mkv", 5000, seed: 1);
            Assert.Equal(RelinkFailure.NotMissing, h.Env.Import.SuggestRemux(id).Code);
            File.Delete(Path.Combine(h.W.Obs, "partida.mkv"));

            Assert.Equal(RelinkFailure.UnknownMedia, h.Env.Import.SuggestRemux("nao-existe").Code);
            h.Env.Store.Update(id, r => { r.ImportMode = "copy"; return true; });
            Assert.Equal(RelinkFailure.NotAReference, h.Env.Import.SuggestRemux(id).Code);
        }

        [Fact]
        public void A_folder_that_was_removed_says_so_instead_of_throwing() {
            using var h = new RemuxEnv();
            h.W.Put("sub/partida.mkv");
            h.W.Cycle();
            var item = h.Env.Store.Items.Single(i => i.Rel == "sub/partida.mkv");
            Directory.Delete(Path.Combine(h.W.Obs, "sub"), true);
            h.W.Reconciler.Reconcile(h.W.RootId);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(item.Id).State);
            var suggestion = h.Env.Import.SuggestRemux(item.Id);
            Assert.False(suggestion.Ok);
            Assert.Equal(RemuxFailure.FolderUnreadable, suggestion.Code);
        }

        [Fact]
        public void The_answer_of_the_probe_is_kept_for_the_same_file_and_not_for_a_changed_one() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            Assert.True(h.Env.Import.SuggestRemux(id).Ok);
            Assert.True(h.Env.Import.SuggestRemux(id).Ok);
            Assert.Single(h.Env.Probe.Calls, c => c.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
            File.SetLastWriteTimeUtc(remux, new DateTime(2026, 11, 6, 8, 30, 0, DateTimeKind.Utc));
            Assert.True(h.Env.Import.SuggestRemux(id).Ok);
            Assert.Equal(2, h.Env.Probe.Calls.Count(c => c.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)));
        }
    }

    public class RemuxAcceptTests {
        static RemuxResult Accept(RemuxEnv h, string id, RemuxSuggestion suggestion) => h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, suggestion.Candidate.Stamp);

        [Fact]
        public void A_yes_points_the_same_item_at_the_new_file_and_keeps_what_the_user_had_said() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            var before = h.Env.Store.Find(id);
            var suggestion = h.Env.Import.SuggestRemux(id);
            string folder = h.Snapshot();

            var result = Accept(h, id, suggestion);

            Assert.True(result.Ok, result.Code + " " + result.Message);
            Assert.Null(result.RemovedMediaId);
            var item = h.Env.Store.Find(id);
            Assert.Equal(ItemState.Ok, item.State);
            Assert.Equal("partida.mp4", item.Rel);
            Assert.Equal(before.RootId, item.RootId);
            Assert.Equal(4200, item.SizeBytes);
            Assert.NotEqual(before.Fp, item.Fp);
            Assert.Equal(90.4, item.DurationSec!.Value, 3);
            Assert.True(item.Favorite);
            Assert.Equal(["clutch", "ace"], item.Tags);
            Assert.Equal("Minha jogada", item.Title);
            Assert.Equal(before.Game, item.Game);
            Assert.Equal(before.CapturedAtUtc, item.CapturedAtUtc);
            Assert.Equal(before.AddedAtUtc, item.AddedAtUtc);
            Assert.Equal("reference", item.ImportMode);
            Assert.Contains(id, h.Env.Store.Albums.Single(a => a.Id == "alb1").MediaIds);
            Assert.Single(h.Env.Store.Items);
            // the new path is the item's, the old one is no way to it
            var now = h.Env.Store.FindLedger(ImportPaths.Key(remux));
            Assert.Equal(id, now.MediaId);
            Assert.Equal(LedgerState.Imported, now.State);
            Assert.Equal(item.Fp, now.Fp);
            var old = h.Env.Store.FindLedger(ImportPaths.Key(Path.Combine(h.W.Obs, "partida.mkv")));
            Assert.Equal(LedgerState.Ignored, old.State);
            Assert.Null(old.MediaId);
            // the folder was only read
            Assert.Equal(folder, h.Snapshot());
            Assert.Empty(h.Env.Spy.Changes);
        }

        [Fact]
        public void A_yes_after_the_watcher_brought_the_file_in_takes_that_new_video_out_without_touching_a_file() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            h.W.Cycle();
            var newItem = h.Env.Store.Items.Single(i => i.Id != id);
            var suggestion = h.Env.Import.SuggestRemux(id);
            Assert.Equal(newItem.Id, suggestion.Candidate.NewMediaId);
            string folder = h.Snapshot();

            var result = Accept(h, id, suggestion);

            Assert.True(result.Ok, result.Code + " " + result.Message);
            Assert.Equal(newItem.Id, result.RemovedMediaId);
            Assert.Null(h.Env.Store.Find(newItem.Id));
            Assert.Single(h.Env.Store.Items);
            var item = h.Env.Store.Find(id);
            Assert.Equal("partida.mp4", item.Rel);
            Assert.True(item.Favorite);
            Assert.Contains(id, h.Env.Store.Albums.Single().MediaIds);
            var entry = h.Env.Store.FindLedger(ImportPaths.Key(remux));
            Assert.Equal(id, entry.MediaId);
            Assert.Equal(LedgerState.Imported, entry.State);
            // both files are where they were: the one that is not there is not there, the new one is
            Assert.Equal(folder, h.Snapshot());
            Assert.True(File.Exists(remux));
            Assert.Empty(h.Env.Spy.Changes);

            // and later scans do not make another video of it, nor touch the item
            var again = h.W.Cycle();
            Assert.DoesNotContain(again, r => r.Outcome == WatchOutcome.Imported);
            Assert.Single(h.Env.Store.Items);
            Assert.Equal("partida.mp4", h.Env.Store.Find(id).Rel);
            Assert.Equal(ItemState.Ok, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void The_old_file_coming_back_is_not_taken_for_the_item_and_is_not_brought_in() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            Assert.True(Accept(h, id, h.Env.Import.SuggestRemux(id)).Ok);

            string back = h.W.Put("partida.mkv", 5000, seed: 1);
            h.W.Advance(20);
            var results = h.W.Cycle();

            Assert.DoesNotContain(results, r => r.Outcome is WatchOutcome.Imported or WatchOutcome.Relinked);
            var item = h.Env.Store.Find(id);
            Assert.Equal("partida.mp4", item.Rel);
            Assert.Equal(4200, item.SizeBytes);
            Assert.Single(h.Env.Store.Items);
            Assert.True(File.Exists(back));
        }

        [Fact]
        public void A_new_video_the_user_made_something_of_is_not_merged_and_nothing_changes() {
            foreach (string what in new[] { "favorite", "tag", "title", "album", "child", "copy", "game", "kind", "parentId", "parentFile", "origin" }) {
                using var h = new RemuxEnv();
                string id = h.Lost();
                h.PutRemux();
                h.W.Cycle();
                var newItem = h.Env.Store.Items.Single(i => i.Id != id);
                switch (what) {
                    case "favorite": h.Env.Store.Update(newItem.Id, r => { r.Favorite = true; return true; }); break;
                    case "tag": h.Env.Store.Update(newItem.Id, r => { r.Tags = ["x"]; return true; }); break;
                    case "title": h.Env.Store.Update(newItem.Id, r => { r.Title = "Meu"; return true; }); break;
                    case "album": h.Env.Store.Apply(JournalOp.ForAlbum(new LibraryAlbum { Id = "alb2", Name = "Outro", MediaIds = [newItem.Id] })); break;
                    case "child": h.Env.Store.Apply(JournalOp.Upsert(new MediaRecord { Id = "filho", RootId = newItem.RootId, Rel = "filho.mp4", ParentId = newItem.Id, ImportMode = "reference" })); break;
                    case "copy": h.Env.Store.Update(newItem.Id, r => { r.ImportMode = "copy"; return true; }); break;
                    case "game": h.Env.Store.Update(newItem.Id, r => { r.Game = "Outro jogo"; return true; }); break;
                    case "kind": h.Env.Store.Update(newItem.Id, r => { r.KindOverride = MediaKind.Session; return true; }); break;
                    case "parentId": h.Env.Store.Update(newItem.Id, r => { r.ParentId = id; return true; }); break;
                    case "parentFile": h.Env.Store.Update(newItem.Id, r => { r.ParentFile = "sessao.mp4"; return true; }); break;
                    case "origin": h.Env.Store.Update(newItem.Id, r => { r.Origin = MediaOrigin.Imported; return true; }); break;
                }
                long revision = h.Env.Store.Revision;
                var suggestion = h.Env.Import.SuggestRemux(id);
                Assert.False(suggestion.Ok);
                Assert.Equal(RemuxFailure.NewItemHasUserData, suggestion.Code);
                // the file is told, so that the user can see what the problem is
                Assert.Equal(newItem.Id, suggestion.Candidate.NewMediaId);

                var result = h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, suggestion.Candidate.Stamp);
                Assert.False(result.Ok);
                Assert.Equal(RemuxFailure.NewItemHasUserData, result.Code);
                Assert.Equal(revision, h.Env.Store.Revision);
                Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
                Assert.NotNull(h.Env.Store.Find(newItem.Id));
            }
        }

        [Fact]
        public void A_pure_watcher_item_is_merged_and_no_file_is_lost() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            h.W.Cycle();
            var newItem = h.Env.Store.Items.Single(i => i.Id != id);
            Assert.Equal(MediaOrigin.Watched, newItem.Origin);
            string folder = h.Snapshot();

            var result = Accept(h, id, h.Env.Import.SuggestRemux(id));

            Assert.True(result.Ok, result.Code);
            Assert.Equal(newItem.Id, result.RemovedMediaId);
            Assert.True(File.Exists(remux));
            Assert.Equal(folder, h.Snapshot());
        }

        [Fact]
        public void An_item_the_user_imported_by_hand_at_the_same_path_is_never_merged_even_with_nothing_on_it() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            var report = h.Env.Import.Commit(h.Env.Commit(ImportMode.Reference, remux));
            Assert.Equal(1, report.Imported);
            var manual = h.Env.Store.Find(report.Items[0].MediaId);
            Assert.Equal(MediaOrigin.Imported, manual.Origin);
            long revision = h.Env.Store.Revision;

            var suggestion = h.Env.Import.SuggestRemux(id);
            Assert.False(suggestion.Ok);
            Assert.Equal(RemuxFailure.NewItemHasUserData, suggestion.Code);
            Assert.Equal(manual.Id, suggestion.Candidate.NewMediaId);
            var result = h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, suggestion.Candidate.Stamp);
            Assert.False(result.Ok);
            Assert.Equal(RemuxFailure.NewItemHasUserData, result.Code);
            Assert.Equal(revision, h.Env.Store.Revision);
            Assert.NotNull(h.Env.Store.Find(manual.Id));
            Assert.True(File.Exists(remux));
        }

        [Fact]
        public void The_origin_cannot_be_asked_for_by_the_request_of_the_interface() {
            using var h = new RemuxEnv();
            string other = h.Env.Put(h.Env.Src, "avulso.mp4", 3000, seed: 8);
            var report = h.Env.Import.Commit(h.Env.Commit(ImportMode.Reference, other));
            Assert.Equal(MediaOrigin.Imported, h.Env.Store.Find(report.Items[0].MediaId).Origin);
        }

        [Fact]
        public void After_the_user_takes_the_new_video_out_the_remux_can_be_accepted() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            h.W.Cycle();
            var newItem = h.Env.Store.Items.Single(i => i.Id != id);
            h.Env.Store.Update(newItem.Id, r => { r.Favorite = true; return true; });
            Assert.Equal(RemuxFailure.NewItemHasUserData, h.Env.Import.SuggestRemux(id).Code);

            Assert.Null(h.Env.Import.ForgetReference(newItem.Id));
            Assert.Equal(LedgerState.Ignored, h.Env.Store.FindLedger(ImportPaths.Key(remux)).State);
            var suggestion = h.Env.Import.SuggestRemux(id);
            Assert.True(suggestion.Ok, suggestion.Code);
            Assert.Null(suggestion.Candidate.NewMediaId);
            var result = Accept(h, id, suggestion);
            Assert.True(result.Ok, result.Code);
            Assert.Equal(id, h.Env.Store.FindLedger(ImportPaths.Key(remux)).MediaId);
            Assert.Equal(LedgerState.Imported, h.Env.Store.FindLedger(ImportPaths.Key(remux)).State);
        }

        [Fact]
        public void A_file_that_changed_after_the_user_saw_it_is_not_the_one_agreed_to() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            var suggestion = h.Env.Import.SuggestRemux(id);
            File.SetLastWriteTimeUtc(remux, new DateTime(2026, 11, 9, 8, 30, 0, DateTimeKind.Utc));
            long revision = h.Env.Store.Revision;

            var result = Accept(h, id, suggestion);

            Assert.False(result.Ok);
            Assert.Equal(RemuxFailure.SuggestionStale, result.Code);
            Assert.Equal(revision, h.Env.Store.Revision);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void A_path_or_a_stamp_the_interface_made_up_is_not_a_yes() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            string other = h.W.Put("outra/partida.mp4");
            var suggestion = h.Env.Import.SuggestRemux(id);
            long revision = h.Env.Store.Revision;

            Assert.Equal(RemuxFailure.SuggestionStale, h.Env.Import.AcceptRemux(id, other, suggestion.Candidate.Stamp).Code);
            Assert.Equal(RemuxFailure.SuggestionStale, h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, "1:1").Code);
            Assert.Equal(RemuxFailure.SuggestionStale, h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, "").Code);
            Assert.Equal(RemuxFailure.SuggestionStale, h.Env.Import.AcceptRemux(id, "", suggestion.Candidate.Stamp).Code);
            Assert.Equal(RemuxFailure.SuggestionStale, h.Env.Import.AcceptRemux(id, "no\0pe", suggestion.Candidate.Stamp).Code);
            Assert.Equal(RelinkFailure.UnknownMedia, h.Env.Import.AcceptRemux("nao-existe", suggestion.Candidate.Path, suggestion.Candidate.Stamp).Code);
            Assert.Equal(revision, h.Env.Store.Revision);
        }

        [Fact]
        public void A_yes_is_checked_again_and_the_length_is_read_again() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            var suggestion = h.Env.Import.SuggestRemux(id);
            // the probe is asked again, whatever it said before
            h.RemuxLength = 200;
            var result = Accept(h, id, suggestion);
            Assert.False(result.Ok);
            Assert.Equal(RemuxFailure.DurationMismatch, result.Code);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void A_second_file_that_appears_before_the_yes_makes_it_ambiguous() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            var suggestion = h.Env.Import.SuggestRemux(id);
            h.PutRemux(ext: ".mov", seed: 4);
            var result = Accept(h, id, suggestion);
            Assert.Equal(RemuxFailure.Ambiguous, result.Code);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void Races_during_the_check_turn_the_yes_down() {
            // the original comes back while the new file is probed
            using (var h = new RemuxEnv()) {
                string id = h.Lost();
                h.PutRemux();
                var suggestion = h.Env.Import.SuggestRemux(id);
                h.Env.Probe.OnProbe = _ => h.W.Put("partida.mkv", 5000, seed: 1);
                var result = h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, suggestion.Candidate.Stamp);
                Assert.False(result.Ok);
                Assert.Equal(RelinkFailure.NotMissing, result.Code);
                Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
                Assert.Equal("partida.mkv", h.Env.Store.Find(id).Rel);
            }
            // the file is written again while it is probed
            using (var h = new RemuxEnv()) {
                string id = h.Lost();
                string remux = h.PutRemux();
                var suggestion = h.Env.Import.SuggestRemux(id);
                h.Env.Probe.OnProbe = _ => File.SetLastWriteTimeUtc(remux, new DateTime(2026, 11, 20, 8, 30, 0, DateTimeKind.Utc));
                var result = h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, suggestion.Candidate.Stamp);
                Assert.False(result.Ok);
                Assert.Equal(nameof(ImportRejection.BeingWritten), result.Code);
            }
            // the item is taken out of the library while the file is probed
            using (var h = new RemuxEnv()) {
                string id = h.Lost();
                h.PutRemux();
                var suggestion = h.Env.Import.SuggestRemux(id);
                h.Env.Probe.OnProbe = _ => h.Env.Import.ForgetReference(id);
                var result = h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, suggestion.Candidate.Stamp);
                Assert.False(result.Ok);
                Assert.Equal(RelinkFailure.UnknownMedia, result.Code);
                Assert.Empty(h.Env.Store.Items);
            }
        }

        [Fact]
        public void A_new_video_made_while_the_file_is_checked_is_merged_one_the_user_changed_meanwhile_is_not() {
            using (var h = new RemuxEnv()) {
                string id = h.Lost();
                h.PutRemux();
                var suggestion = h.Env.Import.SuggestRemux(id);
                Assert.Null(suggestion.Candidate.NewMediaId);
                // the watcher imports the file between the check and the writing
                h.Env.Probe.OnProbe = _ => {
                    h.Env.Probe.OnProbe = null;
                    h.W.Cycle();
                };
                var result = h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, suggestion.Candidate.Stamp);
                Assert.True(result.Ok, result.Code);
                Assert.NotNull(result.RemovedMediaId);
                Assert.Single(h.Env.Store.Items);
                Assert.Equal("partida.mp4", h.Env.Store.Find(id).Rel);
            }
            using (var h = new RemuxEnv()) {
                string id = h.Lost();
                h.PutRemux();
                var suggestion = h.Env.Import.SuggestRemux(id);
                h.Env.Probe.OnProbe = _ => {
                    h.Env.Probe.OnProbe = null;
                    h.W.Cycle();
                    var made = h.Env.Store.Items.Single(i => i.Id != id);
                    h.Env.Store.Update(made.Id, r => { r.Favorite = true; return true; });
                };
                var result = h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, suggestion.Candidate.Stamp);
                Assert.False(result.Ok);
                Assert.Equal(RemuxFailure.NewItemHasUserData, result.Code);
                Assert.Equal(2, h.Env.Store.Items.Count);
                Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
            }
        }

        [Fact]
        public void The_index_is_written_in_the_turn_of_the_scheduler_and_the_suggestion_does_not_need_it() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            int turns = 0;
            h.Env.Import.ExclusiveTurn = work => { turns++; work(); };
            var suggestion = h.Env.Import.SuggestRemux(id);
            Assert.Equal(0, turns);
            Assert.True(Accept(h, id, suggestion).Ok);
            Assert.Equal(1, turns);
        }

        [Fact]
        public void An_import_in_progress_is_waited_for_and_the_yes_is_not_lost_silently() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            var suggestion = h.Env.Import.SuggestRemux(id);
            // an import of the user's, running, is what holds the index
            RemuxResult result = null;
            string other = h.Env.Put(h.Env.Src, "avulso.mp4", 3000, seed: 8);
            h.Env.Probe.OnProbe = path => {
                if (!path.EndsWith("avulso.mp4", StringComparison.OrdinalIgnoreCase)) return;
                result = h.Env.Import.AcceptRemux(id, suggestion.Candidate.Path, suggestion.Candidate.Stamp);
            };
            h.Env.Import.Commit(h.Env.Commit(ImportMode.Reference, other));
            Assert.NotNull(result);
            Assert.Equal(ImportFailure.Busy, result.Code);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
        }

        [Fact]
        public void When_the_index_cannot_be_written_nothing_changes_and_it_is_said() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            h.PutRemux();
            var suggestion = h.Env.Import.SuggestRemux(id);
            h.Env.BreakJournal();
            var result = Accept(h, id, suggestion);
            Assert.False(result.Ok);
            Assert.Equal(ImportFailure.JournalFailed, result.Code);
            Assert.Equal(ItemState.Missing, h.Env.Store.Find(id).State);
            Assert.Equal("partida.mkv", h.Env.Store.Find(id).Rel);
            Assert.Empty(h.Env.Spy.Changes);
        }

        [Fact]
        public void The_files_outside_the_library_are_never_written_moved_or_deleted() {
            using var h = new RemuxEnv();
            string id = h.Lost();
            string remux = h.PutRemux();
            h.W.Cycle();
            string hash = ImportEnv.Hash(remux);
            string folder = h.Snapshot();
            Assert.True(Accept(h, id, h.Env.Import.SuggestRemux(id)).Ok);
            h.W.Cycle();
            Assert.Equal(hash, ImportEnv.Hash(remux));
            Assert.Equal(folder, h.Snapshot());
            Assert.Empty(h.Env.Spy.Changes);
        }
    }

    public class RemuxCoordinatorTests {
        sealed class Host {
            public List<(string Message, JsonElement Data)> Sent { get; } = new();
            public Func<string, RemuxSuggestion> Suggest = id => new RemuxSuggestion { Ok = true, MediaId = id, Candidate = new RemuxCandidate { Path = "C:\\v\\a.mp4", FileName = "a.mp4", SizeBytes = 5, DurationSec = 9.5, OriginalDurationSec = 9.2, DeltaSec = 0.3, Stamp = "5:1", NewMediaId = null } };
            public Func<string, string, string, RemuxResult> Accept = (id, path, stamp) => new RemuxResult { Ok = true, MediaId = id, RemovedMediaId = "novo1" };
            public List<(string Id, string Path, string Stamp)> Accepted { get; } = new();
            public List<string> Removed { get; } = new();
            public int Suggested;
            public int Changes;
            public List<string> Log { get; } = new();
            public RelinkCoordinator Coordinator;

            public Host(bool remux = true, bool inline = true) {
                Coordinator = new RelinkCoordinator(
                    (id, path) => new RelinkResult { Ok = true },
                    (message, data) => { lock (Sent) Sent.Add((message, JsonDocument.Parse(data).RootElement.Clone())); },
                    changed: () => Changes++,
                    log: line => Log.Add(line),
                    run: inline ? work => { work(); return Task.CompletedTask; } : null,
                    suggestRemux: remux ? id => { Suggested++; return Suggest(id); } : null,
                    acceptRemux: remux ? (id, path, stamp) => { Accepted.Add((id, path, stamp)); return Accept(id, path, stamp); } : null,
                    itemRemoved: id => Removed.Add(id));
            }

            public static string Json(object message) => JsonSerializer.Serialize(message);
            public JsonElement Last(string message) { lock (Sent) return Sent.Last(s => s.Message == message).Data; }
        }

        [Fact]
        public void A_suggestion_is_answered_with_the_candidate_and_changes_nothing() {
            var h = new Host();
            h.Coordinator.SuggestRemux(Host.Json(new { requestId = "q1", mediaId = "m1" })).Wait();
            var answer = h.Last("LibraryRemuxSuggestion");
            Assert.True(answer.GetProperty("ok").GetBoolean());
            Assert.Equal("q1", answer.GetProperty("requestId").GetString());
            Assert.Equal("m1", answer.GetProperty("mediaId").GetString());
            var candidate = answer.GetProperty("candidate");
            Assert.Equal("a.mp4", candidate.GetProperty("fileName").GetString());
            Assert.Equal("5:1", candidate.GetProperty("stamp").GetString());
            Assert.Equal(0, h.Changes);
            Assert.Empty(h.Accepted);
            Assert.Empty(h.Removed);
        }

        [Fact]
        public void A_refused_suggestion_says_why_and_a_blocked_one_still_names_the_file() {
            var h = new Host();
            h.Suggest = id => new RemuxSuggestion { MediaId = id, Code = RemuxFailure.NewItemHasUserData, Candidate = new RemuxCandidate { Path = "C:\\v\\a.mp4", FileName = "a.mp4", Stamp = "5:1", NewMediaId = "n1" } };
            h.Coordinator.SuggestRemux(Host.Json(new { requestId = "q1", mediaId = "m1" })).Wait();
            var answer = h.Last("LibraryRemuxSuggestion");
            Assert.False(answer.GetProperty("ok").GetBoolean());
            Assert.Equal(RemuxFailure.NewItemHasUserData, answer.GetProperty("code").GetString());
            Assert.Equal("n1", answer.GetProperty("candidate").GetProperty("newMediaId").GetString());
        }

        [Fact]
        public void A_yes_links_announces_one_change_and_takes_the_picture_of_the_merged_item() {
            var h = new Host();
            h.Coordinator.AcceptRemux(Host.Json(new { requestId = "a1", mediaId = "m1", path = "\"C:\\v\\a.mp4\"", stamp = "5:1" })).Wait();
            var answer = h.Last("LibraryRemuxResult");
            Assert.True(answer.GetProperty("ok").GetBoolean());
            Assert.Equal("a1", answer.GetProperty("requestId").GetString());
            Assert.Equal("novo1", answer.GetProperty("removedMediaId").GetString());
            Assert.Equal(("m1", "C:\\v\\a.mp4", "5:1"), h.Accepted.Single());
            Assert.Equal(["novo1"], h.Removed);
            Assert.Equal(1, h.Changes);
            Assert.DoesNotContain("a.mp4", answer.GetRawText());
        }

        [Fact]
        public void A_refused_yes_changes_nothing_and_announces_nothing() {
            var h = new Host();
            h.Accept = (id, _, _) => new RemuxResult { Code = RemuxFailure.SuggestionStale, MediaId = id };
            h.Coordinator.AcceptRemux(Host.Json(new { requestId = "a1", mediaId = "m1", path = "C:\\v\\a.mp4", stamp = "5:1" })).Wait();
            Assert.False(h.Last("LibraryRemuxResult").GetProperty("ok").GetBoolean());
            Assert.Equal(RemuxFailure.SuggestionStale, h.Last("LibraryRemuxResult").GetProperty("code").GetString());
            Assert.Equal(0, h.Changes);
            Assert.Empty(h.Removed);
        }

        [Fact]
        public void Nothing_but_a_complete_request_with_a_good_id_gets_to_the_host() {
            var h = new Host();
            h.Coordinator.AcceptRemux(Host.Json(new { requestId = "a1", mediaId = "m1", path = "C:\\v\\a.mp4" })).Wait();
            h.Coordinator.AcceptRemux(Host.Json(new { requestId = "a2", mediaId = "m1", path = "", stamp = "5:1" })).Wait();
            h.Coordinator.AcceptRemux(Host.Json(new { requestId = "a3", mediaId = "m 1", path = "C:\\v\\a.mp4", stamp = "5:1" })).Wait();
            h.Coordinator.AcceptRemux(Host.Json(new { requestId = "a4", mediaId = "m1", path = "C:\\v\\a.mp4", stamp = new string('1', 65) })).Wait();
            h.Coordinator.AcceptRemux("not json").Wait();
            h.Coordinator.AcceptRemux(null).Wait();
            h.Coordinator.SuggestRemux(Host.Json(new { requestId = "bad id", mediaId = "m1" })).Wait();
            h.Coordinator.SuggestRemux(Host.Json(new { mediaId = "m1" })).Wait();
            Assert.Empty(h.Accepted);
            Assert.Equal(0, h.Suggested);
            Assert.Equal(0, h.Changes);
        }

        [Fact]
        public void Without_a_host_for_it_the_answer_is_that_it_is_unavailable() {
            var h = new Host(remux: false);
            Assert.False(h.Coordinator.RemuxAvailable);
            h.Coordinator.SuggestRemux(Host.Json(new { requestId = "q1", mediaId = "m1" })).Wait();
            Assert.Equal("RemuxUnavailable", h.Last("LibraryRemuxSuggestion").GetProperty("code").GetString());
            h.Coordinator.AcceptRemux(Host.Json(new { requestId = "a1", mediaId = "m1", path = "C:\\v\\a.mp4", stamp = "5:1" })).Wait();
            Assert.Equal("RemuxUnavailable", h.Last("LibraryRemuxResult").GetProperty("code").GetString());
        }

        [Fact]
        public void One_at_a_time_and_a_failure_of_the_host_is_not_thrown_at_the_caller() {
            var gate = new TaskCompletionSource();
            var h = new Host(inline: false);
            h.Suggest = id => { gate.Task.Wait(); return new RemuxSuggestion { MediaId = id, Code = RemuxFailure.NoCandidate }; };
            var first = h.Coordinator.SuggestRemux(Host.Json(new { requestId = "q1", mediaId = "m1" }));
            // the second finds the first at work
            h.Coordinator.AcceptRemux(Host.Json(new { requestId = "a1", mediaId = "m1", path = "C:\\v\\a.mp4", stamp = "5:1" })).Wait();
            Assert.Equal(ImportFailure.Busy, h.Last("LibraryRemuxResult").GetProperty("code").GetString());
            Assert.Empty(h.Accepted);
            gate.SetResult();
            first.Wait();
            Assert.Equal(RemuxFailure.NoCandidate, h.Last("LibraryRemuxSuggestion").GetProperty("code").GetString());
            Assert.False(h.Coordinator.IsBusy);

            var broken = new Host();
            broken.Accept = (_, _, _) => throw new InvalidOperationException("boom");
            broken.Coordinator.AcceptRemux(Host.Json(new { requestId = "a1", mediaId = "m1", path = "C:\\v\\a.mp4", stamp = "5:1" })).Wait();
            Assert.Equal("Unexpected", broken.Last("LibraryRemuxResult").GetProperty("code").GetString());
            Assert.False(broken.Coordinator.IsBusy);
            broken.Suggest = _ => throw new InvalidOperationException("boom");
            broken.Coordinator.SuggestRemux(Host.Json(new { requestId = "q2", mediaId = "m1" })).Wait();
            Assert.Equal("Unexpected", broken.Last("LibraryRemuxSuggestion").GetProperty("code").GetString());
            Assert.False(broken.Coordinator.IsBusy);
        }

        [Fact]
        public void The_capability_is_announced_to_the_interface() {
            var json = JsonSerializer.SerializeToElement(ImportCapabilities.Describe(false));
            Assert.True(json.GetProperty("remux").GetBoolean());
        }
    }
}
