using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    sealed class FakeRootProbe : IRootProbe {
        // folders that answer "not there" whatever the disk says (a drive that was pulled)
        public HashSet<string> Down { get; } = new(StringComparer.OrdinalIgnoreCase);
        // answers given first, in order, to the next calls
        public Queue<bool> Script { get; } = new();
        public int Calls;
        public bool IsAvailable(string path) {
            Calls++;
            if (Script.Count > 0) return Script.Dequeue();
            return !Down.Contains(path) && Directory.Exists(path);
        }
    }

    // a watched folder, the library around it, and every part of E3.6a wired to the same fake clock
    sealed class WatchEnv : IDisposable {
        public ImportEnv Env { get; } = new();
        public string Obs => Path.Combine(Env.Base, "Gravador");
        public FakeRootProbe Probe { get; } = new();
        public RootRegistry Registry { get; }
        public ExternalReconciler Reconciler { get; }
        public WatchedImporter Importer { get; }
        public ScanSeams Seams { get; } = new();
        public string RootId;

        public WatchEnv(Action<WatchedServices> tune = null) {
            Directory.CreateDirectory(Obs);
            Registry = new RootRegistry(Env.Store, new RootRegistryServices { Inspector = Env.Inspector, LibraryFolder = () => Env.Lib, Clock = () => Env.Now });
            Reconciler = new ExternalReconciler(Env.Store, new ExternalReconcilerServices { Probe = Probe, Files = Env.Files, Seams = Seams, Clock = () => Env.Now, Log = line => Env.Log.Add(line) });
            var services = new WatchedServices {
                Files = Env.Files,
                Clock = () => Env.Now,
                IsRecording = () => Env.Recording,
                IsBeingRecorded = Env.Services.IsBeingRecorded,
                Settings = () => Env.Settings,
                Log = line => Env.Log.Add(line),
            };
            tune?.Invoke(services);
            Importer = new WatchedImporter(Env.Store, Env.Import, services);
        }

        public RootValidation Watch(string path = null, Action<LibraryRootSetting> tune = null) {
            var setting = new LibraryRootSetting { path = path ?? Obs, watch = true };
            tune?.Invoke(setting);
            var result = Registry.Register(setting);
            if (result.Ok && path == null) RootId = result.RootId;
            return result;
        }

        public string Put(string rel, int size = 4000, int seed = 1) {
            string full = Path.Combine(Obs, rel.Replace('/', Path.DirectorySeparatorChar));
            return Env.Put(Path.GetDirectoryName(full), Path.GetFileName(full), size, seed);
        }

        public void Advance(double seconds) => Env.Now = Env.Now.AddSeconds(seconds);

        // a scan, and what it found handed to the importer
        public ExternalReconcileResult Scan(string rootId = null) {
            var found = Reconciler.Reconcile(rootId ?? RootId);
            Importer.Offer(found);
            return found;
        }

        // everything: scan, wait for the files to be stable, bring in what is stable (one at a time), until nothing is left to do
        public List<WatchStepResult> Cycle(double wait = 6) {
            Scan();
            Advance(wait);
            var results = Importer.Poll();
            while (true) {
                var step = Importer.Step();
                if (step.Outcome is WatchOutcome.Idle or WatchOutcome.Paused or WatchOutcome.Deferred) break;
                results.Add(step);
            }
            return results;
        }

        public MediaRecord ItemAt(string rel) => Env.Store.Items.FirstOrDefault(i => i.Rel == rel && i.State != ItemState.Missing);

        public void Dispose() => Env.Dispose();
    }

    public class WatchedRootRegistrationTests {
        [Fact]
        public void A_folder_is_registered_with_its_canonical_path_and_its_settings() {
            using var w = new WatchEnv();
            string typed = w.Obs + Path.DirectorySeparatorChar;
            var result = w.Watch(typed, s => { s.recursive = false; s.gameFrom = "fixed"; s.fixedGame = "Minecraft"; s.stableSeconds = 12; s.label = " OBS "; });

            Assert.True(result.Ok, result.Detail);
            Assert.Equal(w.Obs, result.CanonicalPath);
            var root = w.Env.Store.FindRoot(result.RootId);
            Assert.Equal(RootKind.External, root.Kind);
            Assert.Equal(w.Obs, root.Path);
            Assert.True(root.Watch);
            Assert.False(root.Recursive);
            Assert.Equal("fixed", root.GameFrom);
            Assert.Equal("Minecraft", root.FixedGame);
            Assert.Equal(12, root.StableSeconds);
            Assert.Equal("OBS", root.Label);
        }

        [Fact]
        public void A_registration_that_is_not_safe_or_not_valid_is_refused_and_nothing_is_stored() {
            using var w = new WatchEnv();
            string file = w.Put("a.mp4");
            string drive = Path.GetPathRoot(w.Obs);
            var cases = new List<(string Path, Action<LibraryRootSetting> Tune, RootRejection Expected)> {
                ("", null, RootRejection.Empty),
                ("   ", null, RootRejection.Empty),
                ("relative/folder", null, RootRejection.NotAbsolute),
                (w.Obs + "\0x", null, RootRejection.InvalidName),
                (Path.Combine(w.Env.Base, "NaoExiste"), null, RootRejection.NotFound),
                (file, null, RootRejection.NotADirectory),
                (drive, null, RootRejection.TooBroad),
                (w.Obs, s => s.stableSeconds = 0, RootRejection.BadSettings),
                (w.Obs, s => s.stableSeconds = RootRegistry.MaxStableSeconds + 1, RootRejection.BadSettings),
                (w.Obs, s => s.gameFrom = "anything", RootRejection.BadSettings),
                (w.Obs, s => { s.gameFrom = "fixed"; s.fixedGame = ".."; }, RootRejection.BadSettings),
                (w.Obs, s => s.id = "../x", RootRejection.BadId),
                (Path.Combine(w.Obs, "..", "Gravador"), null, RootRejection.InvalidName),
            };
            if (OperatingSystem.IsWindows()) {
                cases.Add((@"\\.\C:\", null, RootRejection.InvalidName));
                cases.Add((Path.Combine(w.Obs, "CON"), null, RootRejection.InvalidName));
                cases.Add((w.Obs + ":stream", null, RootRejection.InvalidName));
            }
            foreach (var (path, tune, expected) in cases) {
                var result = w.Watch(path, tune);
                Assert.False(result.Ok, $"'{path}' was accepted");
                Assert.Equal(expected, result.Rejection);
            }
            Assert.DoesNotContain(w.Env.Store.Roots, r => r.Kind == RootKind.External);
            Assert.Equal(w.Env.Store.Roots.Count, w.Env.Store.Roots.Count(r => r.Id == "main"));
        }

        [Fact]
        public void A_folder_that_is_a_link_or_under_one_is_refused() {
            using var w = new WatchEnv();
            string inside = Path.Combine(w.Obs, "Jogo");
            Directory.CreateDirectory(inside);
            w.Env.Inspector.Links.Add(inside);
            var direct = w.Watch(inside);
            Assert.Equal(RootRejection.Link, direct.Rejection);

            string deeper = Path.Combine(inside, "Sub");
            Directory.CreateDirectory(deeper);
            Assert.Equal(RootRejection.Link, w.Watch(deeper).Rejection);
            Assert.DoesNotContain(w.Env.Store.Roots, r => r.Kind == RootKind.External);
        }

        [Fact]
        public void A_junction_is_refused_for_real() {
            if (!OperatingSystem.IsWindows()) return;
            using var w = new WatchEnv();
            string target = Path.Combine(w.Env.Base, "Alvo");
            Directory.CreateDirectory(target);
            string link = Path.Combine(w.Env.Base, "Atalho");
            var make = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
            make.WaitForExit();
            if (!Directory.Exists(link)) return;
            var registry = new RootRegistry(w.Env.Store, new RootRegistryServices { LibraryFolder = () => w.Env.Lib });
            Assert.Equal(RootRejection.Link, registry.Register(new LibraryRootSetting { path = link, watch = true }).Rejection);
        }

        [Fact]
        public void A_folder_that_overlaps_the_recordings_folder_is_refused_whichever_way() {
            using var w = new WatchEnv();
            Assert.Equal(RootRejection.OverlapsRecordings, w.Watch(w.Env.Lib).Rejection);
            string game = Path.Combine(w.Env.Lib, "Valorant");
            Directory.CreateDirectory(game);
            Assert.Equal(RootRejection.OverlapsRecordings, w.Watch(game).Rejection);
            // the folder that holds the recordings folder: watching it would watch the recordings
            Assert.Equal(RootRejection.OverlapsRecordings, w.Watch(w.Env.Base).Rejection);
            // and the folder the library last saw, when the settings now say another
            string old = Path.Combine(w.Env.Base, "Antiga");
            Directory.CreateDirectory(Path.Combine(old, "Sub"));
            w.Env.Store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "main", Kind = RootKind.Library, Path = old }));
            Assert.Equal(RootRejection.OverlapsRecordings, w.Watch(Path.Combine(old, "Sub")).Rejection);
            Assert.True(w.Watch().Ok);
        }

        [Fact]
        public void A_name_that_only_starts_like_the_recordings_folder_is_not_an_overlap() {
            using var w = new WatchEnv();
            string sibling = w.Env.Lib + "2";
            Directory.CreateDirectory(sibling);
            Assert.True(w.Watch(sibling).Ok);
        }

        [Fact]
        public void Two_watched_folders_cannot_overlap() {
            using var w = new WatchEnv();
            string inner = Path.Combine(w.Obs, "Jogos");
            Directory.CreateDirectory(inner);
            string lookalike = w.Obs + "2";
            Directory.CreateDirectory(lookalike);

            Assert.True(w.Watch().Ok);
            var nested = w.Watch(inner);
            Assert.Equal(RootRejection.OverlapsRoot, nested.Rejection);
            Assert.Equal(w.RootId, nested.ConflictRootId);
            // the same folder under another id, and in another case where the file system does not tell them apart
            Assert.Equal(RootRejection.OverlapsRoot, w.Watch(w.Obs, s => s.id = "other").Rejection);
            if (OperatingSystem.IsWindows()) Assert.Equal(RootRejection.OverlapsRoot, w.Watch(w.Obs.ToUpperInvariant(), s => s.id = "other2").Rejection);
            Assert.True(w.Watch(lookalike).Ok);
            Assert.Equal(2, w.Env.Store.Roots.Count(r => r.Watch));
        }

        [Fact]
        public void A_folder_that_holds_a_watched_one_is_refused() {
            using var w = new WatchEnv();
            string outer = Path.Combine(w.Env.Base, "Fora");
            string inner = Path.Combine(outer, "Dentro");
            Directory.CreateDirectory(inner);
            Assert.True(w.Watch(inner).Ok);
            Assert.Equal(RootRejection.OverlapsRoot, w.Watch(outer).Rejection);
        }

        [Fact]
        public void The_same_id_can_be_changed_but_not_pointed_somewhere_else() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            var changed = w.Watch(w.Obs, s => { s.id = w.RootId; s.stableSeconds = 30; s.recursive = false; });
            Assert.True(changed.Ok, changed.Detail);
            Assert.Equal(w.RootId, changed.RootId);
            Assert.Equal(30, w.Env.Store.FindRoot(w.RootId).StableSeconds);
            Assert.Single(w.Env.Store.Roots.Where(r => r.Watch));

            string other = Path.Combine(w.Env.Base, "Outra");
            Directory.CreateDirectory(other);
            Assert.Equal(RootRejection.PathChanged, w.Watch(other, s => s.id = w.RootId).Rejection);
            Assert.Equal(w.Obs, w.Env.Store.FindRoot(w.RootId).Path);
            // the recordings folder is not a root that can be watched, by any id
            Assert.Equal(RootRejection.NotWatchable, w.Watch(other, s => s.id = "main").Rejection);
        }

        [Fact]
        public void A_folder_of_files_imported_by_reference_stays_valid_and_can_be_watched_with_its_items() {
            using var w = new WatchEnv();
            string file = w.Put("Valorant/a.mp4");
            var report = w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, file));
            Assert.Equal(1, report.Imported);
            var item = Assert.Single(w.Env.Store.Items);
            var implicitRoot = w.Env.Store.FindRoot(item.RootId);
            Assert.False(implicitRoot.Watch);
            string before = w.Env.Store.FindRoot(item.RootId).Path;

            // a watched folder over it: the same root, now watched; nothing is imported again and the item keeps its identity
            var inside = w.Watch(Path.Combine(w.Obs, "Valorant"));
            Assert.True(inside.Ok, inside.Detail);
            Assert.True(inside.Promoted);
            Assert.Equal(item.RootId, inside.RootId);
            Assert.True(w.Env.Store.FindRoot(item.RootId).Watch);
            Assert.Equal(before, w.Env.Store.FindRoot(item.RootId).Path);
            Assert.Equal(item.Id, Assert.Single(w.Env.Store.Items).Id);
        }

        [Fact]
        public void A_folder_of_a_reference_can_be_inside_a_watched_one_and_the_other_way() {
            using var w = new WatchEnv();
            string one = w.Put("Jogo/a.mp4");
            Assert.Equal(1, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, one)).Imported);
            var item = Assert.Single(w.Env.Store.Items);

            // the folder of the reference is inside the watched one: they do not collide, the file belongs to the first
            var outer = w.Watch();
            Assert.True(outer.Ok, outer.Detail);
            Assert.NotEqual(item.RootId, outer.RootId);
            Assert.False(w.Env.Store.FindRoot(item.RootId).Watch);
            // and the scan of the watched folder does not take it again
            var scan = w.Scan();
            Assert.Empty(scan.New);
            Assert.Equal(1, scan.Known);
            Assert.Single(w.Env.Store.Items);

            // a watched folder inside the folder of a reference
            string wide = Path.Combine(w.Env.Base, "Largo");
            string deep = Path.Combine(wide, "Fundo");
            Directory.CreateDirectory(deep);
            string two = w.Env.Put(wide, "b.mp4", 3000, 2);
            Assert.Equal(1, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, two)).Imported);
            var inner = w.Watch(deep);
            Assert.True(inner.Ok, inner.Detail);
            Assert.Equal(2, w.Env.Store.Roots.Count(r => r.Watch));
        }

        [Fact]
        public void Not_watching_any_more_keeps_the_root_and_its_items() {
            using var w = new WatchEnv();
            Assert.True(w.Watch().Ok);
            w.Put("a.mp4");
            w.Cycle();
            Assert.Single(w.Env.Store.Items);
            Assert.True(w.Registry.Unwatch(w.RootId));
            Assert.False(w.Env.Store.FindRoot(w.RootId).Watch);
            Assert.Single(w.Env.Store.Items);
            Assert.False(w.Registry.Unwatch(w.RootId));
            Assert.False(w.Registry.Unwatch("main"));
            // the folder can be watched again and keeps its items
            Assert.True(w.Watch().Ok);
            Assert.Equal(w.RootId, Assert.Single(w.Env.Store.Roots.Where(r => r.Watch)).Id);
        }

        [Fact]
        public void A_snapshot_from_before_the_settings_existed_reads_with_the_defaults() {
            var root = System.Text.Json.JsonSerializer.Deserialize<LibraryRoot>("{\"id\":\"ext_1\",\"kind\":\"external\",\"state\":\"online\",\"path\":\"/x\"}", LibraryJson.Options);
            Assert.False(root.Watch);
            Assert.True(root.Enabled);
            Assert.True(root.Recursive);
            Assert.Equal("parentFolder", root.GameFrom);
            Assert.Equal(5, root.StableSeconds);
        }

        [Fact]
        public void The_settings_of_a_root_survive_a_restart() {
            using var w = new WatchEnv();
            Assert.True(w.Watch(null, s => { s.recursive = false; s.stableSeconds = 9; s.gameFrom = "unassigned"; }).Ok);
            var again = new JsonJournalStore(w.Env.Cfg);
            again.Load();
            var root = again.FindRoot(w.RootId);
            Assert.True(root.Watch);
            Assert.False(root.Recursive);
            Assert.Equal(9, root.StableSeconds);
            Assert.Equal("unassigned", root.GameFrom);
        }
    }

    public class ExternalScannerTests {
        static List<string> Rels(string folder, ScanOptions options, ScanSeams seams = null) {
            Assert.True(LibraryScanner.TryScan(folder, out var scan, null, seams, options));
            return scan.Entries.Select(e => e.Rel).OrderBy(r => r, StringComparer.Ordinal).ToList();
        }

        [Fact]
        public void An_external_folder_lists_videos_whatever_they_are_called() {
            using var w = new WatchEnv();
            w.Put("Replay 2026-12-20 10-00-00.mp4");
            w.Put("gameplay.MKV");
            w.Put("Jogo/clip final (1).mov", 3000, 2);
            w.Put("x-ses.mp4", 3000, 3);
            w.Put("sem extensao", 3000, 4);
            w.Put("notes.txt", 100, 5);
            w.Put("thumb.png", 100, 6);

            var rels = Rels(w.Obs, ScanOptions.External(true));

            Assert.Equal(["Jogo/clip final (1).mov", "Replay 2026-12-20 10-00-00.mp4", "gameplay.MKV", "x-ses.mp4"], rels);
        }

        [Fact]
        public void The_recordings_folder_keeps_listing_only_the_names_the_application_gives() {
            using var w = new WatchEnv();
            string game = Path.Combine(w.Env.Lib, "Valorant");
            foreach (string name in new[] { "2026_01_01_10_00_00-ses.mp4", "2026_01_01_10_00_00-clp.mp4", "2026_01_01_10_00_00-imp.mp4", "2026_01_01_10_00_00-man.mp4", "random name.mp4", "Replay.mkv", "OBS.MP4", "other-ses.MP4" })
                w.Env.Put(game, name, 2000);

            var main = Rels(w.Env.Lib, ScanOptions.Recorded);
            var byDefault = Rels(w.Env.Lib, null);

            Assert.Equal(["Valorant/2026_01_01_10_00_00-clp.mp4", "Valorant/2026_01_01_10_00_00-imp.mp4", "Valorant/2026_01_01_10_00_00-man.mp4", "Valorant/2026_01_01_10_00_00-ses.mp4"], main);
            Assert.Equal(main, byDefault);

            // and the index of the recordings folder, which is what uses it, does not take the other files either
            var result = LibraryIndexer.Reconcile(w.Env.Store, "main", RootKind.Library, w.Env.Lib, w.Env.Now, TimeZoneInfo.Utc);
            Assert.Equal(4, result.Added);
            Assert.DoesNotContain(w.Env.Store.Items, i => i.Rel.Contains("random") || i.Rel.Contains("OBS") || i.Rel.EndsWith("Replay.mkv"));
        }

        [Fact]
        public void Not_recursive_lists_the_top_of_the_folder_and_does_not_vouch_for_the_rest() {
            using var w = new WatchEnv();
            w.Put("top.mp4");
            w.Put("Jogo/deep.mp4", 3000, 2);

            Assert.True(LibraryScanner.TryScan(w.Obs, out var scan, null, null, ScanOptions.External(false)));

            Assert.Equal(["top.mp4"], scan.Entries.Select(e => e.Rel));
            // a file of a subfolder that is not in the list is not gone: it was not looked for
            Assert.False(scan.CoversPath("Jogo/deep.mp4"));
            Assert.True(scan.CoversPath("top.mp4"));
        }

        [Fact]
        public void The_folders_of_the_application_hidden_things_and_names_in_use_are_left_out() {
            using var w = new WatchEnv();
            w.Put("ok.mp4");
            w.Put(".thumbs/x.mp4", 1000, 2);
            w.Put(".staging/x.mp4", 1000, 3);
            w.Put(".trash/x.mp4", 1000, 4);
            w.Put(".oculta/x.mp4", 1000, 5);
            w.Put(".hidden.mp4", 1000, 6);
            w.Put("~lock.mp4", 1000, 7);
            w.Put("clip.part.mp4", 1000, 8);
            w.Put("clip.tmp.mp4", 1000, 9);
            w.Put("clip.mp4.part", 1000, 10);
            w.Put("clip.mp4.crdownload", 1000, 11);
            w.Put("clip.mp4.tmp", 1000, 12);

            Assert.True(LibraryScanner.TryScan(w.Obs, out var scan, null, null, ScanOptions.External(true)));

            Assert.Equal(["ok.mp4"], scan.Entries.Select(e => e.Rel));
            // the ones that are videos by name but are not listed are said, so that they are not taken for gone
            Assert.Contains(".hidden.mp4", scan.SkippedFiles);
            Assert.Contains("~lock.mp4", scan.SkippedFiles);
            Assert.False(scan.CoversPath("clip.part.mp4"));
        }

        [Fact]
        public void A_hidden_attribute_hides_a_file_and_a_folder() {
            if (!OperatingSystem.IsWindows()) return;
            using var w = new WatchEnv();
            string hiddenFile = w.Put("escondido.mp4");
            File.SetAttributes(hiddenFile, FileAttributes.Hidden);
            string hiddenFolder = Path.Combine(w.Obs, "Pasta");
            w.Put("Pasta/dentro.mp4", 1000, 2);
            w.Put("visivel.mp4", 1000, 3);
            File.SetAttributes(hiddenFolder, FileAttributes.Directory | FileAttributes.Hidden);
            try {
                Assert.Equal(["visivel.mp4"], Rels(w.Obs, ScanOptions.External(true)));
            }
            finally {
                File.SetAttributes(hiddenFolder, FileAttributes.Directory);
                File.SetAttributes(hiddenFile, FileAttributes.Normal);
            }
        }

        [Fact]
        public void A_link_to_a_file_or_a_folder_is_not_followed_and_not_taken_for_gone() {
            using var w = new WatchEnv();
            w.Put("real.mp4");
            w.Put("link.mp4", 1000, 2);
            w.Put("Atalho/dentro.mp4", 1000, 3);
            var seams = new ScanSeams { IsLink = info => info.Name == "link.mp4" || info.Name == "Atalho" };

            Assert.True(LibraryScanner.TryScan(w.Obs, out var scan, null, seams, ScanOptions.External(true)));

            Assert.Equal(["real.mp4"], scan.Entries.Select(e => e.Rel));
            Assert.Contains("link.mp4", scan.SkippedFiles);
            Assert.False(scan.CoversPath("link.mp4"));
        }

        [Fact]
        public void A_junction_to_a_folder_is_not_followed_for_real() {
            if (!OperatingSystem.IsWindows()) return;
            using var w = new WatchEnv();
            w.Put("real.mp4");
            string target = Path.Combine(w.Env.Base, "Fora");
            w.Env.Put(target, "away.mp4", 1000, 2);
            string link = Path.Combine(w.Obs, "Juncao");
            var make = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true });
            make.WaitForExit();
            if (!Directory.Exists(link)) return;
            Assert.Equal(["real.mp4"], Rels(w.Obs, ScanOptions.External(true)));
            Assert.True(File.Exists(Path.Combine(target, "away.mp4")));
        }

        [RequiresSymlinkFact]
        public void A_symbolic_link_is_not_followed_for_real() {
            using var w = new WatchEnv();
            w.Put("real.mp4");
            string target = w.Env.Put(Path.Combine(w.Env.Base, "Fora"), "away.mp4", 1000, 2);
            File.CreateSymbolicLink(Path.Combine(w.Obs, "link.mp4"), target);
            Directory.CreateSymbolicLink(Path.Combine(w.Obs, "pasta"), Path.GetDirectoryName(target));
            Assert.Equal(["real.mp4"], Rels(w.Obs, ScanOptions.External(true)));
        }

        [Fact]
        public void A_folder_that_cannot_be_read_makes_the_scan_incomplete_for_what_is_under_it_only() {
            using var w = new WatchEnv();
            w.Put("top.mp4");
            w.Put("Bom/a.mp4", 1000, 2);
            w.Put("Ruim/b.mp4", 1000, 3);
            var seams = new ScanSeams {
                Enumerate = d => d.Name == "Ruim" ? throw new UnauthorizedAccessException("no") : d.EnumerateFileSystemInfos(),
            };

            Assert.True(LibraryScanner.TryScan(w.Obs, out var scan, null, seams, ScanOptions.External(true)));

            Assert.False(scan.Complete);
            Assert.Equal(["Bom/a.mp4", "top.mp4"], scan.Entries.Select(e => e.Rel).OrderBy(r => r, StringComparer.Ordinal));
            Assert.False(scan.CoversPath("Ruim/b.mp4"));
            Assert.True(scan.CoversPath("Bom/gone.mp4"));
        }
    }

    public class FileStabilizerTests {
        sealed class Rig : IDisposable {
            public ImportEnv Env = new();
            public FileStabilizer Stabilizer;
            public int Stats;
            public bool Recording;
            public Rig() {
                Env.Files.OnStat = _ => Stats++;
                Stabilizer = new FileStabilizer(Env.Files, () => Env.Now, p => Recording);
            }
            public WatchCandidate Observe(string path, int seconds = 5) {
                var info = new FileInfo(path);
                var c = new WatchCandidate { Path = path, Rel = Path.GetFileName(path), RootId = "r", Size = info.Length, MtimeUtc = info.LastWriteTimeUtc, StableSeconds = seconds };
                Assert.True(Stabilizer.Observe(c));
                return c;
            }
            public void Advance(double s) => Env.Now = Env.Now.AddSeconds(s);
            public void Dispose() => Env.Dispose();
        }

        [Fact]
        public void A_file_is_stable_after_two_equal_readings_that_are_stableSeconds_apart_and_not_before() {
            using var r = new Rig();
            string path = r.Env.Put(r.Env.Src, "a.mp4", 5000);
            r.Observe(path);

            Assert.Empty(r.Stabilizer.Poll());
            r.Advance(4.9);
            Assert.Empty(r.Stabilizer.Poll());
            // nothing was even looked at while the first reading was young
            Assert.Equal(0, r.Stats);
            r.Advance(0.1);
            var stable = Assert.Single(r.Stabilizer.Poll());
            Assert.Equal(StabilityEvent.Stable, stable.Event);
            Assert.Equal(0, r.Stabilizer.Count);
        }

        [Fact]
        public void A_file_that_grows_starts_again() {
            using var r = new Rig();
            string path = r.Env.Put(r.Env.Src, "a.mp4", 5000);
            r.Observe(path);
            r.Advance(5);
            File.AppendAllText(path, "more bytes");

            Assert.Empty(r.Stabilizer.Poll());
            // the reading was renewed now: five seconds from now, not from the beginning
            r.Advance(4);
            Assert.Empty(r.Stabilizer.Poll());
            r.Advance(1);
            Assert.Equal(StabilityEvent.Stable, Assert.Single(r.Stabilizer.Poll()).Event);
        }

        [Fact]
        public void A_file_with_the_same_size_and_another_date_starts_again() {
            using var r = new Rig();
            string path = r.Env.Put(r.Env.Src, "a.mp4", 5000);
            r.Observe(path);
            r.Advance(5);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));
            Assert.Empty(r.Stabilizer.Poll());
            r.Advance(5);
            Assert.Single(r.Stabilizer.Poll());
        }

        [Fact]
        public void A_scan_that_sees_a_change_restarts_the_wait() {
            using var r = new Rig();
            string path = r.Env.Put(r.Env.Src, "a.mp4", 5000);
            r.Observe(path);
            r.Advance(4);
            File.AppendAllText(path, "x");
            r.Observe(path);
            r.Advance(2);
            Assert.Empty(r.Stabilizer.Poll());
            r.Advance(3);
            Assert.Single(r.Stabilizer.Poll());
        }

        [Fact]
        public void A_file_with_nothing_in_it_is_not_stable_until_it_has_something() {
            using var r = new Rig();
            string path = Path.Combine(r.Env.Src, "a.mp4");
            File.WriteAllBytes(path, []);
            r.Observe(path);
            for (int i = 0; i < 3; i++) {
                r.Advance(6);
                Assert.Empty(r.Stabilizer.Poll());
            }
            File.WriteAllBytes(path, new byte[100]);
            r.Advance(6);
            Assert.Empty(r.Stabilizer.Poll());
            r.Advance(6);
            Assert.Single(r.Stabilizer.Poll());
        }

        [Fact]
        public void A_file_that_cannot_be_opened_is_not_stable_and_after_a_while_is_given_up() {
            using var r = new Rig();
            string path = r.Env.Put(r.Env.Src, "a.mp4", 5000);
            r.Observe(path);
            r.Env.Files.CannotOpen.Add(path);
            StabilityReport last = null;
            for (int i = 0; i < FileStabilizer.MaxUnreadable; i++) {
                r.Advance(5);
                var reports = r.Stabilizer.Poll();
                if (i < FileStabilizer.MaxUnreadable - 1) Assert.Empty(reports);
                else last = Assert.Single(reports);
            }
            Assert.Equal(StabilityEvent.Unreadable, last.Event);
            Assert.Equal(0, r.Stabilizer.Count);
        }

        [Fact]
        public void A_file_that_can_be_opened_again_becomes_stable() {
            using var r = new Rig();
            string path = r.Env.Put(r.Env.Src, "a.mp4", 5000);
            r.Observe(path);
            r.Env.Files.CannotOpen.Add(path);
            r.Advance(5);
            Assert.Empty(r.Stabilizer.Poll());
            r.Env.Files.CannotOpen.Clear();
            r.Advance(5);
            Assert.Equal(StabilityEvent.Stable, Assert.Single(r.Stabilizer.Poll()).Event);
        }

        [Fact]
        public void A_file_that_goes_away_is_dropped_without_a_trace() {
            using var r = new Rig();
            string path = r.Env.Put(r.Env.Src, "a.mp4", 5000);
            r.Observe(path);
            File.Delete(path);
            r.Advance(5);
            Assert.Equal(StabilityEvent.Gone, Assert.Single(r.Stabilizer.Poll()).Event);
            Assert.Equal(0, r.Stabilizer.Count);
            Assert.Empty(r.Env.Store.Items);
            Assert.Empty(r.Env.Store.Ledger);
        }

        [Fact]
        public void The_recording_in_progress_is_never_stable() {
            using var r = new Rig();
            string path = r.Env.Put(r.Env.Src, "a.mp4", 5000);
            r.Observe(path);
            r.Recording = true;
            for (int i = 0; i < 3; i++) {
                r.Advance(10);
                Assert.Empty(r.Stabilizer.Poll());
            }
            r.Recording = false;
            r.Advance(5);
            Assert.Single(r.Stabilizer.Poll());
        }

        [Fact]
        public void A_longer_stableSeconds_waits_longer_and_each_file_has_its_own() {
            using var r = new Rig();
            string slow = r.Env.Put(r.Env.Src, "slow.mp4", 5000, 1);
            string fast = r.Env.Put(r.Env.Src, "fast.mp4", 5000, 2);
            r.Observe(slow, 30);
            r.Observe(fast, 2);
            r.Advance(2);
            Assert.Equal(fast, Assert.Single(r.Stabilizer.Poll()).Candidate.Path);
            r.Advance(27);
            Assert.Empty(r.Stabilizer.Poll());
            r.Advance(1);
            Assert.Equal(slow, Assert.Single(r.Stabilizer.Poll()).Candidate.Path);
        }

        [Fact]
        public void Only_a_bounded_number_of_files_are_waited_for() {
            using var r = new Rig();
            var c = new WatchCandidate { Path = "x", Size = 1, StableSeconds = 5 };
            for (int i = 0; i < FileStabilizer.MaxTracked; i++) Assert.True(r.Stabilizer.Observe(new WatchCandidate { Path = "p" + i, Size = 1, StableSeconds = 5 }));
            Assert.False(r.Stabilizer.Observe(c));
            // one that is already waited for is still updated
            Assert.True(r.Stabilizer.Observe(new WatchCandidate { Path = "p0", Size = 2, StableSeconds = 5 }));
        }
    }
}
