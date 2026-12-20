using RePlays.Library;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // E3.5b1: what the library lists of what was imported (by reference and by copy), what it asks of the background queue
    // for them, and what taking a reference out of the library does
    sealed class PictureRunner : IToolRunner {
        public List<string[]> Calls { get; } = new();
        public Func<string[], ToolResult> Behave { get; set; }
        public ToolResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancel) {
            var args = arguments.ToArray();
            lock (Calls) Calls.Add(args);
            if (Behave != null) return Behave(args);
            File.WriteAllBytes(args[^1], [0xFF, 0xD8, 0xFF]);
            return new ToolResult();
        }
        public int Count { get { lock (Calls) return Calls.Count; } }
    }

    sealed class ImportedHarness : IDisposable {
        public ListingHarness H { get; } = new();
        public string Src => Path.Combine(H.Base, "Capturas");
        public string Thumbs => Path.Combine(H.Base, "cfg", "library", "thumbs");
        public PictureRunner Runner { get; } = new();
        public ExternalThumbnails Pictures { get; }
        public FakeImportProbe ImportProbe { get; } = new();
        public ImportSpyFs Spy { get; } = new();
        public ImportService Import { get; }
        public LibraryService Library { get; }

        public ImportedHarness() {
            Directory.CreateDirectory(Src);
            Pictures = new ExternalThumbnails(() => Thumbs, Runner, () => "ffmpeg", H.AddLog);
            H.Services.ExternalLinks = new ExternalMediaLinks(() => "http://srv/media/TOK");
            H.Services.ExternalThumbnails = Pictures;
            // the store is loaded and the recordings root is in it before anything is imported
            H.Facade.Refresh();
            Import = new ImportService(H.Facade.Store, new ImportServices {
                Probe = ImportProbe,
                LibraryFolder = () => H.Root,
                Zone = TimeZoneInfo.Utc,
                Log = H.AddLog,
                Volumes = new FakeVolume(),
            });
            Library = new LibraryService(H.Facade, H.Services, null, Spy) { Import = Import };
        }

        public string Put(string name, int size, int seed = 1) {
            string path = Path.Combine(Src, name);
            var bytes = new byte[size];
            for (int i = 0; i < size; i++) bytes[i] = (byte)((i * 31 + seed * 7) % 251);
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 11, 5, 8, 30, 0, DateTimeKind.Utc));
            return path;
        }

        public MediaRecord Bring(ImportMode mode, string path, string game = "Valorant") {
            var report = Import.Commit(new ImportCommitRequest { Mode = mode, Rows = [new ImportCommitRow { Path = path, Game = game }] });
            var item = Assert.Single(report.Items);
            Assert.Equal(ImportOutcome.Imported, item.Outcome);
            return H.Facade.Store.Find(item.MediaId);
        }

        public VideoList Settled(string game = "All Games", bool web = false) {
            H.Facade.Build(game, "Latest", web);
            Assert.True(H.Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)), "the background work did not finish");
            return H.Facade.Build(game, "Latest", web);
        }

        public void Dispose() => H.Dispose();
    }

    sealed class RefusingExternalInspector : IExternalFileInspector {
        readonly string refused;
        public RefusingExternalInspector(string refused) => this.refused = refused;
        public void Inspect(string path, bool directory, out bool exists, out bool link) {
            exists = directory ? Directory.Exists(path) : File.Exists(path);
            link = string.Equals(path, refused, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
    }

    sealed class WaitingExternalInspector : IExternalFileInspector {
        readonly string delayed;
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public WaitingExternalInspector(string delayed) => this.delayed = delayed;
        public void Inspect(string path, bool directory, out bool exists, out bool link) {
            if (string.Equals(path, delayed, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) {
                Entered.Set();
                Release.Wait(TimeSpan.FromSeconds(20));
            }
            exists = directory ? Directory.Exists(path) : File.Exists(path);
            link = false;
        }
    }

    public class ImportedListingTests {
        [Fact]
        public void A_slow_external_volume_does_not_hold_up_the_list_or_the_query_in_server_mode() {
            using var x = new ImportedHarness();
            string source = x.Put("a.mp4", 500);
            var reference = x.Bring(ImportMode.Reference, source);
            var inspector = new WaitingExternalInspector(source);
            x.H.Services.ExternalInspector = inspector;
            try {
                var first = Task.Run(() => x.H.Facade.Build("All Games", "Latest", false));
                Assert.True(first.Wait(TimeSpan.FromSeconds(5)), "the list waited for the external volume");
                Assert.StartsWith("http://srv/media/TOK/", Assert.Single(first.Result.clips, v => v.id == reference.Id).mediaUrl);
                Assert.True(inspector.Entered.Wait(TimeSpan.FromSeconds(5)), "the background worker did not start");
                var query = Task.Run(() => x.Library.Query(new LibraryQuery { Kinds = ["Import"] }, false));
                Assert.True(query.Wait(TimeSpan.FromSeconds(5)), "the query waited for the external volume");
                Assert.StartsWith("http://srv/media/TOK/", Assert.Single(query.Result.Items, i => i.Id == reference.Id).MediaUrl);
            }
            finally {
                inspector.Release.Set();
            }
            Assert.True(x.H.Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)));
        }

        [Fact]
        public void File_uri_opt_in_uses_a_reference_only_after_it_is_verified() {
            using var x = new ImportedHarness();
            string source = x.Put("a b.mp4", 500);
            var reference = x.Bring(ImportMode.Reference, source);
            x.H.Services.ExternalLinks = new ExternalMediaLinks(() => "http://srv/media/TOK", () => true);

            var list = x.H.Facade.Build("All Games", "Latest", true);
            Assert.Equal(new Uri(source).AbsoluteUri, Assert.Single(list.clips, v => v.id == reference.Id).mediaUrl);
            var page = x.Library.Query(new LibraryQuery { Kinds = ["Import"] }, true);
            Assert.Equal(new Uri(source).AbsoluteUri, Assert.Single(page.Items, i => i.Id == reference.Id).MediaUrl);
            Assert.True(x.H.Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)));
        }

        [Fact]
        public void A_reference_that_became_a_link_is_never_given_to_ffmpeg_or_as_a_file_uri() {
            using var x = new ImportedHarness();
            string source = x.Put("a.mp4", 500);
            var reference = x.Bring(ImportMode.Reference, source);
            x.H.Services.ExternalInspector = new RefusingExternalInspector(source);
            x.H.Services.ExternalLinks = new ExternalMediaLinks(() => "http://srv/media/TOK", () => true);

            var list = x.H.Facade.Build("All Games", "Latest", true);
            var shown = Assert.Single(list.clips, v => v.id == reference.Id);
            Assert.StartsWith("http://srv/media/TOK/", shown.mediaUrl);
            Assert.True(x.H.Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)));
            Assert.Equal(0, x.Runner.Count);

            var page = x.Library.Query(new LibraryQuery { Kinds = ["Import"] }, true);
            Assert.StartsWith("http://srv/media/TOK/", Assert.Single(page.Items, i => i.Id == reference.Id).MediaUrl);
        }

        [Fact]
        public void A_reference_with_a_path_outside_its_root_is_never_given_to_ffmpeg_or_as_a_file_uri() {
            using var x = new ImportedHarness();
            var reference = x.Bring(ImportMode.Reference, x.Put("a.mp4", 500));
            x.H.Services.ExternalLinks = new ExternalMediaLinks(() => "http://srv/media/TOK", () => true);
            reference.Rel = "../outside.mp4";
            x.H.Facade.Store.Apply(JournalOp.Upsert(reference));

            var list = x.H.Facade.Build("All Games", "Latest", true);
            var shown = Assert.Single(list.clips, v => v.id == reference.Id);
            Assert.StartsWith("http://srv/media/TOK/", shown.mediaUrl);
            Assert.True(x.H.Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)));
            Assert.Equal(0, x.Runner.Count);

            var page = x.Library.Query(new LibraryQuery { Kinds = ["Import"] }, true);
            Assert.StartsWith("http://srv/media/TOK/", Assert.Single(page.Items, i => i.Id == reference.Id).MediaUrl);
        }

        [Fact]
        public void A_reference_and_a_copy_are_in_the_lists_the_cards_are_made_from() {
            using var x = new ImportedHarness();
            x.H.Probe.Known["copied-imp.mp4"] = (120, 30);
            string refSource = x.Put("ref clip.mp4", 3000, 1);
            string copySource = x.Put("copied.mp4", 4000, 2);
            var reference = x.Bring(ImportMode.Reference, refSource);
            var copy = x.Bring(ImportMode.Copy, copySource);
            string sourceBefore = ImportEnv.Snapshot(x.Src);

            var list = x.Settled();

            var listedRef = Assert.Single(list.clips, v => v.id == reference.Id);
            Assert.True(listedRef.external);
            Assert.True(listedRef.imported);
            Assert.Equal("Valorant", listedRef.game);
            Assert.Equal("ref clip.mp4", listedRef.fileName);
            Assert.Equal(3000, listedRef.size);
            Assert.Equal(90, listedRef.metadata.duration);
            Assert.Equal(60, listedRef.metadata.fps);
            Assert.Equal($"http://srv/media/TOK/.ext/m/{reference.Id}/ref%20clip.mp4", listedRef.mediaUrl);
            Assert.Equal($"http://srv/media/TOK/.ext/t/{reference.Id}.jpg", listedRef.thumbUrl);
            Assert.False(listedRef.thumbnailPending);
            Assert.Equal("", listedRef.folder);

            var listedCopy = Assert.Single(list.clips, v => v.id == copy.Id);
            Assert.True(listedCopy.imported);
            Assert.False(listedCopy.external);
            Assert.EndsWith("-imp.mp4", listedCopy.fileName);
            Assert.Equal(120, listedCopy.metadata.duration);
            Assert.Null(listedCopy.mediaUrl);
            Assert.Equal("http://media", listedCopy.folder); // the same scheme as any recording
            Assert.NotEqual("", listedCopy.thumbnail);

            // a reference weighs nothing on the disk of the library, a copy does
            Assert.Equal(listedCopy.size, list.clipsSize);
            Assert.Empty(list.corrupted);
            Assert.Contains("Valorant", list.games);

            // nothing was written next to the file the reference is of, not a picture and not a sidecar
            Assert.Equal(sourceBefore, ImportEnv.Snapshot(x.Src));
            // the picture is the application's own, named by the media
            Assert.Equal([reference.Id + ".jpg"], Directory.GetFiles(x.Thumbs).Select(Path.GetFileName).ToArray());
            var call = Assert.Single(x.Runner.Calls);
            Assert.Equal(1, call.Count(a => a == refSource));
        }

        [Fact]
        public void A_reference_with_a_session_kind_is_listed_with_the_sessions_and_an_import_with_the_clips() {
            using var x = new ImportedHarness();
            var one = x.Bring(ImportMode.Reference, x.Put("one.mp4", 1000, 1));
            var two = x.Bring(ImportMode.Reference, x.Put("two.mp4", 1100, 2));
            Assert.Equal(1, x.Library.Mutate(new MutateRequest { Op = "reclassify", Target = new MutateTarget { Ids = [two.Id] }, Args = new MutateArgs { Kind = "Session" } }).Ok);

            var list = x.Settled();

            Assert.Contains(list.clips, v => v.id == one.Id);
            Assert.Contains(list.sessions, v => v.id == two.Id && v.external);
            Assert.Equal(0, list.sessionsSize);
        }

        [Fact]
        public void The_first_listing_does_not_wait_for_the_picture_and_says_it_is_coming() {
            using var x = new ImportedHarness();
            var gate = new ManualResetEventSlim();
            x.Runner.Behave = args => {
                gate.Wait(TimeSpan.FromSeconds(20));
                File.WriteAllBytes(args[^1], [1]);
                return new ToolResult();
            };
            var reference = x.Bring(ImportMode.Reference, x.Put("a.mp4", 500));
            try {
                var first = x.H.Facade.Build("All Games", "Latest", false);

                var listed = Assert.Single(first.clips, v => v.id == reference.Id);
                Assert.True(listed.thumbnailPending);
                Assert.Null(listed.thumbUrl);
                Assert.NotNull(listed.mediaUrl); // it can be played before the picture is there
            }
            finally {
                gate.Set();
            }
            Assert.True(x.H.Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)));
            Assert.NotNull(Assert.Single(x.H.Facade.Build("All Games", "Latest", false).clips, v => v.id == reference.Id).thumbUrl);
        }

        [Fact]
        public void While_a_recording_goes_the_picture_of_a_reference_waits_for_the_end() {
            using var x = new ImportedHarness();
            var reference = x.Bring(ImportMode.Reference, x.Put("a.mp4", 500));
            x.H.AnyRecording = true;

            var list = x.H.Facade.Build("All Games", "Latest", false);
            Assert.Contains(list.clips, v => v.id == reference.Id);
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            while (!x.H.Facade.Probes.Snapshot().Paused && DateTime.UtcNow < until) Thread.Sleep(2);
            Assert.True(x.H.Facade.Probes.Snapshot().Paused);
            x.H.Facade.Probes.Nudge();
            Thread.Sleep(30);
            Assert.Equal(0, x.Runner.Count);

            x.H.AnyRecording = false;
            x.H.Facade.Probes.Nudge();
            Assert.True(x.H.Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)));
            Assert.Equal(1, x.Runner.Count);
        }

        [Fact]
        public void A_reference_in_an_offline_root_is_not_listed_and_its_picture_is_not_asked_for_and_it_comes_back() {
            using var x = new ImportedHarness();
            var reference = x.Bring(ImportMode.Reference, x.Put("a.mp4", 500));
            var root = x.H.Facade.Store.FindRoot(reference.RootId);
            root.State = RootState.Offline;
            x.H.Facade.Store.Apply(JournalOp.ForRoot(root));

            var list = x.Settled();
            Assert.DoesNotContain(list.clips, v => v.id == reference.Id);
            Assert.Equal(0, x.Runner.Count);

            root.State = RootState.Online;
            x.H.Facade.Store.Apply(JournalOp.ForRoot(root));
            Assert.Contains(x.Settled().clips, v => v.id == reference.Id && v.thumbUrl != null);
        }

        [Fact]
        public void A_source_that_went_is_listed_without_looking_at_the_disk_and_the_picture_job_gives_up_quietly() {
            using var x = new ImportedHarness();
            string source = x.Put("a.mp4", 500);
            var reference = x.Bring(ImportMode.Reference, source);
            File.Delete(source);

            var list = x.Settled();

            var listed = Assert.Single(list.clips, v => v.id == reference.Id);
            Assert.True(listed.thumbnailPending);
            Assert.Equal(0, x.Runner.Count);
        }

        [Fact]
        public void A_picture_that_cannot_be_made_leaves_the_reference_listed_without_one_and_without_trying_forever() {
            using var x = new ImportedHarness();
            x.Runner.Behave = _ => new ToolResult { ExitCode = 1, StdErr = "Invalid data" };
            var reference = x.Bring(ImportMode.Reference, x.Put("a.mp4", 500));

            var list = x.Settled();
            x.Settled();

            Assert.True(Assert.Single(list.clips, v => v.id == reference.Id).thumbnailPending);
            Assert.True(x.Runner.Count <= 2, "tried " + x.Runner.Count + " times");
            Assert.Empty(Directory.Exists(x.Thumbs) ? Directory.GetFiles(x.Thumbs) : []);
        }

        [Fact]
        public void Without_a_way_to_make_pictures_the_reference_is_still_listed() {
            using var x = new ImportedHarness();
            x.H.Services.ExternalThumbnails = null;
            x.H.Services.ExternalLinks = null;
            var reference = x.Bring(ImportMode.Reference, x.Put("a.mp4", 500));

            var listed = Assert.Single(x.Settled().clips, v => v.id == reference.Id);

            Assert.Null(listed.mediaUrl);
            Assert.Null(listed.thumbUrl);
        }

        [Fact]
        public void The_legacy_listing_of_the_disk_does_not_know_what_was_imported_and_is_left_as_it_was() {
            using var x = new ImportedHarness();
            x.H.Populate();
            x.H.Probe.Known["copied-imp.mp4"] = (120, 30);
            x.Bring(ImportMode.Reference, x.Put("a.mp4", 500));
            x.Bring(ImportMode.Copy, x.Put("copied.mp4", 600, 3));

            var legacy = x.H.Legacy("All Games", "Latest");

            Assert.DoesNotContain(legacy.clips, v => v.fileName.EndsWith("-imp.mp4") || v.fileName == "a.mp4");
        }
    }

    public class ImportedQueryTests {
        static LibraryPage Query(ImportedHarness x, Action<LibraryQuery> shape = null, bool web = false) {
            var query = new LibraryQuery { Kinds = ["Import"] };
            shape?.Invoke(query);
            return x.Library.Query(query, web);
        }

        [Fact]
        public void The_query_gives_a_reference_its_address_and_picture_and_a_copy_the_old_names() {
            using var x = new ImportedHarness();
            x.H.Probe.Known["copied-imp.mp4"] = (120, 30);
            var reference = x.Bring(ImportMode.Reference, x.Put("ref clip.mp4", 3000, 1));
            var copy = x.Bring(ImportMode.Copy, x.Put("copied.mp4", 4000, 2));

            var first = Query(x);
            // the picture of the reference is asked of the queue behind the query, and the next answer has its address
            Assert.True(x.H.Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)));
            var second = Query(x);

            var shown = Assert.Single(first.Items, i => i.Id == reference.Id);
            Assert.Null(shown.ThumbUrl);
            Assert.Equal($"http://srv/media/TOK/.ext/m/{reference.Id}/ref%20clip.mp4", shown.MediaUrl);
            Assert.True(shown.External);
            Assert.Equal("import", shown.Kind.ToLowerInvariant());
            Assert.Contains("external", shown.Badges);
            Assert.Null(shown.Metadata);

            var again = Assert.Single(second.Items, i => i.Id == reference.Id);
            Assert.Equal($"http://srv/media/TOK/.ext/t/{reference.Id}.jpg", again.ThumbUrl);

            var theCopy = Assert.Single(second.Items, i => i.Id == copy.Id);
            Assert.False(theCopy.External);
            Assert.Null(theCopy.MediaUrl);
            Assert.Equal("http://media", theCopy.Folder);
        }

        [Fact]
        public void An_import_is_found_by_its_name_its_game_its_title_and_its_kind() {
            using var x = new ImportedHarness();
            var reference = x.Bring(ImportMode.Reference, x.Put("Chaotic Match.mp4", 1000, 1), "Rocket League");
            x.Library.Mutate(new MutateRequest { Op = "setTitle", Target = new MutateTarget { Ids = [reference.Id] }, Args = new MutateArgs { Title = "Overtime goal" } });

            foreach (string text in new[] { "chaotic", "overtime", "rocket", "game:rocket kind:import" }) {
                var page = x.Library.Query(new LibraryQuery { Text = text }, false);
                Assert.Contains(page.Items, i => i.Id == reference.Id);
            }
            Assert.DoesNotContain(x.Library.Query(new LibraryQuery { Text = "nothing like it" }, false).Items, i => i.Id == reference.Id);
            Assert.Contains(x.Library.Query(new LibraryQuery { Kinds = ["Import"] }, false).Items, i => i.Id == reference.Id);
            Assert.DoesNotContain(x.Library.Query(new LibraryQuery { Kinds = ["Clip"] }, false).Items, i => i.Id == reference.Id);
            Assert.Contains(x.Library.Query(new LibraryQuery { Games = ["Rocket League"] }, false).Items, i => i.Id == reference.Id);
        }

        [Fact]
        public void No_page_of_the_query_writes_next_to_the_source() {
            using var x = new ImportedHarness();
            x.Bring(ImportMode.Reference, x.Put("a.mp4", 1000, 1));
            string before = ImportEnv.Snapshot(x.Src);

            Query(x);
            Assert.True(x.H.Facade.Probes.WaitUntilIdle(TimeSpan.FromSeconds(20)));
            Query(x);

            Assert.Equal(before, ImportEnv.Snapshot(x.Src));
            Assert.Empty(x.Spy.Changes);
        }
    }

    public class RemoveFromLibraryTests {
        [Fact]
        public void A_reference_leaves_the_library_the_path_is_remembered_and_nothing_is_touched() {
            using var x = new ImportedHarness();
            string source = x.Put("a.mp4", 1500);
            var reference = x.Bring(ImportMode.Reference, source);
            x.Settled(); // its picture is made
            Assert.True(File.Exists(Path.Combine(x.Thumbs, reference.Id + ".jpg")));
            string before = ImportEnv.Snapshot(x.Src);
            var steps = new List<(int, int)>();

            var result = x.Library.Mutate(new MutateRequest { RequestId = "r1", Op = "removeFromLibrary", Target = new MutateTarget { Ids = [reference.Id] } }, (d, t) => steps.Add((d, t)));

            Assert.Equal("r1", result.RequestId);
            Assert.Equal(1, result.Ok);
            Assert.Empty(result.Failed);
            Assert.False(result.UndoAvailable);
            Assert.Equal([(1, 1)], steps);
            Assert.Null(x.H.Facade.Store.Find(reference.Id));
            Assert.Equal(before, ImportEnv.Snapshot(x.Src));
            Assert.Empty(x.Spy.Changes);
            // the picture the application made goes with it
            Assert.False(File.Exists(Path.Combine(x.Thumbs, reference.Id + ".jpg")));
            // it is not listed, and the import says it was taken out before (it does not come back by itself)
            Assert.DoesNotContain(x.Settled().clips, v => v.id == reference.Id);
            Assert.DoesNotContain(x.Library.Query(new LibraryQuery(), false).Items, i => i.Id == reference.Id);
            var row = Assert.Single(x.Import.Preview(new ImportPreviewRequest { Paths = [source] }).Rows);
            Assert.Equal(DuplicateKind.RemovedBefore, row.Duplicate);
            var entry = Assert.Single(x.H.Facade.Store.Ledger, l => l.MediaId == reference.Id);
            Assert.Equal(LedgerState.Ignored, entry.State);
        }

        [Fact]
        public void What_is_not_a_reference_is_refused_and_stays_where_it_is() {
            using var x = new ImportedHarness();
            x.H.Populate();
            var copy = x.Bring(ImportMode.Copy, x.Put("copied.mp4", 600, 3));
            string copyPath = Path.Combine(x.H.Root, "Valorant", Path.GetFileName(x.H.Facade.Store.Find(copy.Id).Rel));
            x.H.Facade.Refresh();
            var recorded = x.H.Facade.Store.Items.First(i => i.Kind == MediaKind.Session);

            var result = x.Library.Mutate(new MutateRequest { Op = "removeFromLibrary", Target = new MutateTarget { Ids = [copy.Id, recorded.Id, "nope"] } });

            Assert.Equal(0, result.Ok);
            Assert.Equal(2, result.Failed.Count);
            Assert.All(result.Failed, f => Assert.Equal(ImportFailure.NotAReference, f.Code));
            Assert.Contains(result.Skipped, s => s.Id == "nope" && s.Reason == "NotFound");
            Assert.NotNull(x.H.Facade.Store.Find(copy.Id));
            Assert.NotNull(x.H.Facade.Store.Find(recorded.Id));
            Assert.True(File.Exists(copyPath));
            Assert.Empty(x.Spy.Changes);
        }

        [Fact]
        public void A_batch_takes_out_the_references_and_reports_the_rest() {
            using var x = new ImportedHarness();
            var a = x.Bring(ImportMode.Reference, x.Put("a.mp4", 500, 1));
            var b = x.Bring(ImportMode.Reference, x.Put("b.mp4", 600, 2));
            var copy = x.Bring(ImportMode.Copy, x.Put("c.mp4", 700, 3));

            var result = x.Library.Mutate(new MutateRequest { Op = "removeFromLibrary", Target = new MutateTarget { Ids = [a.Id, copy.Id, b.Id] } });

            Assert.Equal(2, result.Ok);
            Assert.Equal([copy.Id], result.Failed.Select(f => f.Id).ToArray());
            Assert.Null(x.H.Facade.Store.Find(a.Id));
            Assert.Null(x.H.Facade.Store.Find(b.Id));
            Assert.NotNull(x.H.Facade.Store.Find(copy.Id));
        }

        [Fact]
        public void A_journal_that_cannot_be_written_is_a_failure_of_the_item_and_the_reference_stays() {
            using var x = new ImportedHarness();
            var reference = x.Bring(ImportMode.Reference, x.Put("a.mp4", 500));
            x.Settled();
            string journal = Path.Combine(x.H.StoreDir, JsonJournalStore.JournalName);
            File.Delete(journal);
            Directory.CreateDirectory(journal);

            var result = x.Library.Mutate(new MutateRequest { Op = "removeFromLibrary", Target = new MutateTarget { Ids = [reference.Id] } });

            Assert.Equal(0, result.Ok);
            Assert.Equal(ImportFailure.JournalFailed, Assert.Single(result.Failed).Code);
            Assert.NotNull(x.H.Facade.Store.Find(reference.Id));
            Assert.True(File.Exists(Path.Combine(x.Thumbs, reference.Id + ".jpg")));
        }

        [Fact]
        public void Without_the_import_service_the_request_is_refused_before_anything_is_done() {
            using var x = new ImportedHarness();
            var reference = x.Bring(ImportMode.Reference, x.Put("a.mp4", 500));
            x.Library.Import = null;

            var result = x.Library.Mutate(new MutateRequest { Op = "removeFromLibrary", Target = new MutateTarget { Ids = [reference.Id] } });

            Assert.Equal("ImportUnavailable", result.Refused);
            Assert.NotNull(x.H.Facade.Store.Find(reference.Id));
        }

        [Fact]
        public void Sending_a_reference_to_the_trash_is_still_skipped_there_is_no_file_to_delete() {
            using var x = new ImportedHarness();
            string source = x.Put("a.mp4", 500);
            var reference = x.Bring(ImportMode.Reference, source);

            var result = x.Library.Mutate(new MutateRequest { Op = "trash", Target = new MutateTarget { Ids = [reference.Id] } });

            Assert.Equal(0, result.Ok);
            Assert.Contains(result.Skipped, s => s.Id == reference.Id && s.Reason == "External");
            Assert.True(File.Exists(source));
            Assert.NotNull(x.H.Facade.Store.Find(reference.Id));
        }

        [Fact]
        public void The_folder_of_a_reference_is_found_by_id_for_the_references_and_the_recordings_and_by_nothing_else() {
            using var x = new ImportedHarness();
            x.H.Populate();
            string source = x.Put("a.mp4", 500);
            var reference = x.Bring(ImportMode.Reference, source);
            x.H.Facade.Refresh();
            var recorded = x.H.Facade.Store.Items.First(i => i.Kind == MediaKind.Session);

            Assert.Equal(source, x.Library.PathOf(reference.Id));
            Assert.Equal(Path.Combine(x.H.Root, recorded.Rel.Replace('/', Path.DirectorySeparatorChar)), x.Library.PathOf(recorded.Id));
            Assert.Null(x.Library.PathOf("nope"));
            Assert.Null(x.Library.PathOf(null));
            Assert.Null(x.Library.PathOf(source));
            File.Delete(source);
            Assert.Null(x.Library.PathOf(reference.Id));
        }
    }
}
