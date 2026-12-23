using RePlays.Editing;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // a real directory per test; everything the tests create is under it
    sealed class ExportEnv : IDisposable {
        public string Base { get; } = Path.Combine(Path.GetTempPath(), "gr-e41-" + Guid.NewGuid().ToString("N"));
        public string Library => Path.Combine(Base, "library");
        public string External => Path.Combine(Base, "external");
        public string Other => Path.Combine(Base, "other");
        public List<RegisteredDestination> Registered { get; } = [];
        public List<LibraryRoot> Roots { get; } = [];

        public ExportEnv() {
            Directory.CreateDirectory(Library);
            Directory.CreateDirectory(External);
            Directory.CreateDirectory(Other);
            Roots.Add(new LibraryRoot { Id = "main", Kind = RootKind.Library, Path = Library });
            Roots.Add(new LibraryRoot { Id = "ext", Kind = RootKind.External, Path = External });
        }

        public ExportDestinations Policy(IPathInspector inspector = null) =>
            new(Library, () => Registered, () => Roots, inspector);

        public ResolvedDestination Dest(string id = null, string source = null) {
            var r = Policy().Resolve(id, source);
            Assert.True(r.Ok, r.Failure + " " + r.Detail);
            return r.Destination;
        }

        public ResolvedDestination Register(string id, string path) {
            Directory.CreateDirectory(path);
            Registered.Add(new RegisteredDestination(id, id, path));
            return Dest(id);
        }

        public static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

        public string Temp(ExportWorkspace ws, string name, string content) {
            string path = ws.NewTempPath(name);
            File.WriteAllText(path, content);
            return path;
        }

        // true when the platform let a link be made (a symlink needs a privilege on Windows: a junction does not)
        public static bool TryLink(string link, string target) {
            try {
                Directory.CreateSymbolicLink(link, target);
                return true;
            }
            catch (Exception) {
                // fall through to a junction
            }
            if (!OperatingSystem.IsWindows()) return false;
            var p = Process.Start(new ProcessStartInfo("cmd.exe") {
                ArgumentList = { "/c", "mklink", "/J", link, target },
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }

        public static void RemoveLink(string link) {
            try {
                if (Directory.Exists(link)) Directory.Delete(link, false); // a link: the target stays
                else if (File.Exists(link)) File.Delete(link);
            }
            catch (Exception) {
                // best effort
            }
        }

        // every path under a folder with what can change: kind, size, mtime, attributes, hash
        public static List<string> Snapshot(string root) {
            var lines = new List<string>();
            foreach (string path in Directory.EnumerateFileSystemEntries(root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false }).OrderBy(p => p, StringComparer.Ordinal)) {
                string rel = Path.GetRelativePath(root, path);
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.Directory) != 0) {
                    lines.Add($"D {rel} {attributes} {Directory.GetLastWriteTimeUtc(path).Ticks}");
                }
                else {
                    var info = new FileInfo(path);
                    lines.Add($"F {rel} {info.Length} {info.LastWriteTimeUtc.Ticks} {attributes} {Sha(path)}");
                }
            }
            return lines;
        }

        public void Dispose() {
            try {
                // links first: a recursive delete must not follow one out of the test folder
                foreach (string path in Directory.EnumerateFileSystemEntries(Base, "*", SearchOption.AllDirectories).ToList()) {
                    try {
                        if (new FileInfo(path).LinkTarget != null) RemoveLink(path);
                        else if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, FileAttributes.Normal);
                    }
                    catch (Exception) {
                        // best effort
                    }
                }
                Directory.Delete(Base, true);
            }
            catch (Exception) {
                // a temp folder left behind is not a failure
            }
        }
    }

    static class Threads {
        // n dedicated threads released together: the thread pool grows slowly, and a Barrier of n would wait for it
        public static void Race(int n, Action<int> body) {
            using var barrier = new Barrier(n);
            Exception failure = null;
            var threads = Enumerable.Range(0, n).Select(i => new Thread(() => {
                try {
                    barrier.SignalAndWait();
                    body(i);
                }
                catch (Exception e) {
                    failure ??= e;
                }
            })).ToList();
            threads.ForEach(t => t.Start());
            threads.ForEach(t => t.Join());
            if (failure != null) throw new AggregateException(failure);
        }
    }

    sealed class SequenceIds(params string[] ids) : IIdSource {
        int next;
        public int Calls => next;
        public string Next() => ids[Math.Min(next++, ids.Length - 1)];
    }

    // a mover that records what it is asked and answers from a script
    sealed class ScriptedMover(Func<string, string, int, MoveOutcome> answer) : INoReplaceMover {
        public List<(string Src, string Dst)> Calls { get; } = [];
        public MoveOutcome TryMove(string source, string destination) {
            lock (Calls) Calls.Add((source, destination));
            return answer(source, destination, Calls.Count);
        }
    }

    // the real mover, with a hook that runs right before the real call (a competitor that takes the name in the window)
    sealed class HookedMover(Action<string> before) : INoReplaceMover {
        public MoveOutcome TryMove(string source, string destination) {
            before(destination);
            return NoReplaceMover.Default.TryMove(source, destination);
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    public class NoReplaceMoverTests {
        [Fact]
        public void The_real_mover_moves_to_a_free_name_and_leaves_no_source() {
            using var env = new ExportEnv();
            string src = Path.Combine(env.Other, "a.tmp"), dst = Path.Combine(env.Other, "b.mp4");
            File.WriteAllText(src, "payload");
            Assert.Equal(MoveOutcome.Moved, NoReplaceMover.Default.TryMove(src, dst));
            Assert.False(File.Exists(src));
            Assert.Equal("payload", File.ReadAllText(dst));
        }

        [Fact]
        public void A_taken_name_is_Exists_and_what_was_there_is_untouched() {
            using var env = new ExportEnv();
            string src = Path.Combine(env.Other, "a.tmp"), dst = Path.Combine(env.Other, "b.mp4");
            File.WriteAllText(src, "new");
            File.WriteAllText(dst, "old");
            File.SetAttributes(dst, FileAttributes.ReadOnly);
            var before = new FileInfo(dst).LastWriteTimeUtc;
            Assert.Equal(MoveOutcome.Exists, NoReplaceMover.Default.TryMove(src, dst));
            Assert.Equal("old", File.ReadAllText(dst));
            Assert.Equal(before, new FileInfo(dst).LastWriteTimeUtc);
            Assert.Equal("new", File.ReadAllText(src));
        }

        [Fact]
        public void A_directory_with_the_name_is_Exists_too() {
            using var env = new ExportEnv();
            string src = Path.Combine(env.Other, "a.tmp"), dst = Path.Combine(env.Other, "b.mp4");
            File.WriteAllText(src, "new");
            Directory.CreateDirectory(dst);
            File.WriteAllText(Path.Combine(dst, "inner"), "x");
            Assert.Equal(MoveOutcome.Exists, NoReplaceMover.Default.TryMove(src, dst));
            Assert.Equal("x", File.ReadAllText(Path.Combine(dst, "inner")));
            Assert.True(File.Exists(src));
        }

        [Fact]
        public void A_missing_source_is_a_failure_that_is_not_Exists() {
            using var env = new ExportEnv();
            var outcome = NoReplaceMover.Default.TryMove(Path.Combine(env.Other, "nope"), Path.Combine(env.Other, "dst"));
            Assert.Equal(MoveStatus.Failed, outcome.Result);
            Assert.Equal(MoveFailure.SourceMissing, outcome.Failure);
        }

        [Fact]
        public void A_name_that_differs_only_in_case_is_taken_on_Windows() {
            if (!OperatingSystem.IsWindows()) return;
            using var env = new ExportEnv();
            string src = Path.Combine(env.Other, "a.tmp");
            File.WriteAllText(src, "new");
            File.WriteAllText(Path.Combine(env.Other, "A.mp4"), "old");
            Assert.Equal(MoveOutcome.Exists, NoReplaceMover.Default.TryMove(src, Path.Combine(env.Other, "a.mp4")));
            Assert.Equal("old", File.ReadAllText(Path.Combine(env.Other, "A.mp4")));
        }

        [Fact]
        public void The_real_mover_gives_the_name_to_exactly_one_of_a_creator_and_a_move_in_a_race() {
            using var env = new ExportEnv();
            int moves = 0, exists = 0;
            for (int i = 0; i < 300; i++) {
                string src = Path.Combine(env.Other, $"s{i}.tmp"), dst = Path.Combine(env.Other, $"d{i}.mp4");
                File.WriteAllText(src, "mover");
                bool created = false;
                MoveOutcome outcome = default;
                Threads.Race(2, who => {
                    if (who == 0) {
                        try {
                            using var f = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                            f.Write("creator"u8);
                            created = true;
                        }
                        catch (IOException) {
                            // the move got there first
                        }
                    }
                    else {
                        outcome = NoReplaceMover.Default.TryMove(src, dst);
                    }
                });
                if (outcome.Result == MoveStatus.Moved) {
                    moves++;
                    Assert.False(created);
                    Assert.Equal("mover", File.ReadAllText(dst));
                }
                else {
                    // the sharing violation of a file that is still open is a failure of its own kind, never a replacement
                    Assert.True(outcome.Result == MoveStatus.Exists || outcome.Failure == MoveFailure.Sharing, outcome.ToString());
                    exists++;
                    Assert.True(created);
                    Assert.Equal("creator", File.ReadAllText(dst));
                }
            }
            Assert.Equal(300, moves + exists);
        }

        // characterization (design §6): File.Move(overwrite: false) in a race with a creator. Nothing is asserted about the
        // number of losses: the point is that the answer for the platform is recorded in the test and that the app does not
        // depend on it (on Windows it is a MoveFileEx without replace, on Unix the app uses link(2))
        [Fact]
        public void Characterization_of_File_Move_without_overwrite_in_a_race_is_recorded_not_assumed() {
            using var env = new ExportEnv();
            int lost = 0;
            for (int i = 0; i < 300; i++) {
                string src = Path.Combine(env.Other, $"s{i}.tmp"), dst = Path.Combine(env.Other, $"d{i}.mp4");
                File.WriteAllText(src, "mover");
                bool created = false;
                Threads.Race(2, who => {
                    if (who == 0) {
                        try {
                            using var f = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                            f.Write("creator"u8);
                            created = true;
                        }
                        catch (IOException) { }
                    }
                    else {
                        try {
                            File.Move(src, dst, overwrite: false);
                        }
                        catch (IOException) { }
                    }
                });
                if (created && File.Exists(dst) && File.ReadAllText(dst) != "creator") lost++;
            }
            if (OperatingSystem.IsWindows()) Assert.Equal(0, lost); // MoveFile never replaces
            // elsewhere: lost may be above zero, and that is why UnixNoReplaceMover does not use File.Move
        }

        // ---- the decision table of the Unix mover, with a fake libc (runs everywhere) ----
        sealed class FakeLibc(int link, int unlink = 0, int renameNoReplace = UnixNoReplaceMover.ENOSYS) : IUnixLinkApi {
            public List<string> Calls { get; } = [];
            public int Link(string s, string d) { Calls.Add("link"); return link; }
            public int Unlink(string p) { Calls.Add("unlink"); return unlink; }
            public int RenameNoReplace(string s, string d) { Calls.Add("renameat2"); return renameNoReplace; }
        }

        [Fact]
        public void Unix_link_success_unlinks_the_source() {
            var libc = new FakeLibc(0);
            Assert.Equal(MoveOutcome.Moved, new UnixNoReplaceMover(libc).TryMove("a", "b"));
            Assert.Equal(["link", "unlink"], libc.Calls);
        }

        [Fact]
        public void Unix_unlink_failure_is_still_a_published_file() {
            var libc = new FakeLibc(0, unlink: UnixNoReplaceMover.EACCES);
            Assert.Equal(MoveOutcome.Moved, new UnixNoReplaceMover(libc).TryMove("a", "b"));
        }

        [Fact]
        public void Unix_EEXIST_is_Exists_and_nothing_else_is_tried() {
            var libc = new FakeLibc(UnixNoReplaceMover.EEXIST);
            Assert.Equal(MoveOutcome.Exists, new UnixNoReplaceMover(libc).TryMove("a", "b"));
            Assert.Equal(["link"], libc.Calls);
        }

        [Fact]
        public void Unix_without_hard_links_falls_to_RENAME_NOREPLACE_and_to_nothing_after_that() {
            var viaRename = new FakeLibc(UnixNoReplaceMover.EPERM, renameNoReplace: 0);
            Assert.Equal(MoveOutcome.Moved, new UnixNoReplaceMover(viaRename).TryMove("a", "b"));
            Assert.Equal(["link", "renameat2"], viaRename.Calls);

            var taken = new FakeLibc(UnixNoReplaceMover.ENOTSUP, renameNoReplace: UnixNoReplaceMover.EEXIST);
            Assert.Equal(MoveOutcome.Exists, new UnixNoReplaceMover(taken).TryMove("a", "b"));

            var neither = new FakeLibc(UnixNoReplaceMover.EPERM, renameNoReplace: UnixNoReplaceMover.EINVAL);
            var outcome = new UnixNoReplaceMover(neither).TryMove("a", "b");
            Assert.Equal(MoveFailure.NotSupported, outcome.Failure);
            Assert.DoesNotContain("unlink", neither.Calls);
        }

        [Fact]
        public void Unix_other_errors_are_failures_and_cross_device_is_its_own()
        {
            Assert.Equal(MoveFailure.CrossDevice, new UnixNoReplaceMover(new FakeLibc(UnixNoReplaceMover.EXDEV)).TryMove("a", "b").Failure);
            Assert.Equal(MoveFailure.SourceMissing, new UnixNoReplaceMover(new FakeLibc(UnixNoReplaceMover.ENOENT)).TryMove("a", "b").Failure);
            Assert.Equal(MoveFailure.Other, new UnixNoReplaceMover(new FakeLibc(UnixNoReplaceMover.EACCES)).TryMove("a", "b").Failure);
        }

        [Fact]
        public void Windows_errors_are_classified_by_code_and_never_by_message() {
            Assert.Equal(MoveOutcome.Exists, WindowsNoReplaceMover.Classify(80));
            Assert.Equal(MoveOutcome.Exists, WindowsNoReplaceMover.Classify(183));
            Assert.True(WindowsNoReplaceMover.Classify(32).Transient);
            Assert.Equal(MoveFailure.CrossDevice, WindowsNoReplaceMover.Classify(17).Failure);
            Assert.Equal(MoveFailure.Other, WindowsNoReplaceMover.Classify(1234).Failure);
        }

        [Fact]
        public void The_real_Unix_mover_is_atomic_without_loss_when_run_on_Unix() {
            if (OperatingSystem.IsWindows()) return;
            using var env = new ExportEnv();
            var mover = new UnixNoReplaceMover();
            string src = Path.Combine(env.Other, "a.tmp"), dst = Path.Combine(env.Other, "b.mp4");
            File.WriteAllText(src, "new");
            Assert.Equal(MoveOutcome.Moved, mover.TryMove(src, dst));
            Assert.False(File.Exists(src));
            File.WriteAllText(src, "again");
            Assert.Equal(MoveOutcome.Exists, mover.TryMove(src, dst));
            Assert.Equal("new", File.ReadAllText(dst));
            // a dangling link with the name is taken as well
            string dangling = Path.Combine(env.Other, "c.mp4");
            File.CreateSymbolicLink(dangling, Path.Combine(env.Other, "nowhere"));
            Assert.Equal(MoveOutcome.Exists, mover.TryMove(src, dangling));
            Assert.True(new FileInfo(dangling).LinkTarget != null);
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    public class ExportDestinationTests {
        sealed class LinkInspector(params string[] links) : IPathInspector {
            public PathEntryKind Inspect(string fullPath) {
                var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (links.Any(l => string.Equals(l, fullPath, cmp))) return PathEntryKind.Link;
                return DiskPathInspector.Instance.Inspect(fullPath);
            }
        }

        [Fact]
        public void The_default_is_the_Exports_folder_of_the_library_and_it_is_made_once() {
            using var env = new ExportEnv();
            var r = env.Policy().Resolve(null);
            Assert.True(r.Ok);
            Assert.Equal(Path.Combine(env.Library, "Exports"), r.Destination.Path);
            Assert.True(Directory.Exists(r.Destination.Path));
            Assert.Equal("library", r.Destination.Id);
            Assert.True(env.Policy().Resolve("library").Ok);
        }

        [Fact]
        public void A_library_folder_inside_an_external_root_gets_no_Exports_folder() {
            using var env = new ExportEnv();
            string library = Path.Combine(env.External, "lib");
            Directory.CreateDirectory(library);
            File.WriteAllText(Path.Combine(env.External, "keep.txt"), "x");
            var before = ExportEnv.Snapshot(env.External);
            var policy = new ExportDestinations(library, () => env.Registered, () => env.Roots);
            var r = policy.Resolve("library");
            Assert.Equal(DestinationFailure.DestinationInsideExternalRoot, r.Failure);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            Assert.False(Directory.Exists(Path.Combine(library, "Exports")));
            Assert.Equal(DestinationFailure.DestinationInsideExternalRoot, policy.Resolve(null).Failure);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
        }

        [Fact]
        public void A_library_folder_in_a_system_folder_or_holding_the_media_gets_no_Exports_folder() {
            using var env = new ExportEnv();
            var system = new ExportDestinations(env.Library, () => env.Registered, () => env.Roots, systemFolders: [env.Library]);
            Assert.Equal(DestinationFailure.SystemFolder, system.Resolve("library").Failure);
            Assert.False(Directory.Exists(Path.Combine(env.Library, "Exports")));
            // the media is the Exports folder that is not there yet
            var plain = env.Policy();
            Assert.Equal(DestinationFailure.DestinationIsSource, plain.Resolve("library", Path.Combine(env.Library, "Exports")).Failure);
            Assert.False(Directory.Exists(Path.Combine(env.Library, "Exports")));
            // and a normal library still gets it
            Assert.True(plain.Resolve("library").Ok);
            Assert.True(Directory.Exists(Path.Combine(env.Library, "Exports")));
        }

        [Fact]
        public void Revalidation_does_not_create_the_library_folder() {
            using var env = new ExportEnv();
            var d = env.Dest();
            Directory.Delete(d.Path);
            Assert.Equal(DestinationFailure.DestinationChanged, d.Revalidate());
            Assert.False(Directory.Exists(d.Path));
        }

        [Fact]
        public void An_unknown_id_is_refused_and_a_path_is_not_an_id() {
            using var env = new ExportEnv();
            Assert.Equal(DestinationFailure.UnknownDestination, env.Policy().Resolve("nope").Failure);
            Assert.Equal(DestinationFailure.UnknownDestination, env.Policy().Resolve(env.Other).Failure);
            Assert.Equal(DestinationFailure.UnknownDestination, env.Policy().Resolve("../x").Failure);
        }

        [Fact]
        public void A_registered_folder_is_accepted_and_the_media_folder_is_not() {
            using var env = new ExportEnv();
            var d = env.Register("d1", Path.Combine(env.Other, "out"));
            Assert.Equal(Path.Combine(env.Other, "out"), d.Path);
            string source = Path.Combine(env.Other, "media.mp4");
            Assert.Equal(DestinationFailure.DestinationIsSource, env.Policy().Resolve("d1", Path.Combine(env.Other, "out", "media.mp4")).Failure);
            env.Registered.Add(new RegisteredDestination("beside", "b", env.Other));
            Assert.Equal(DestinationFailure.DestinationIsSource, env.Policy().Resolve("beside", source).Failure);
            // a sub folder of the folder of the media is another folder
            Assert.True(env.Policy().Resolve("d1", source).Ok);
        }

        [Fact]
        public void A_destination_in_an_external_root_is_refused_with_its_own_code_and_nothing_is_created() {
            using var env = new ExportEnv();
            string inside = Path.Combine(env.External, "sub");
            Directory.CreateDirectory(inside);
            env.Registered.Add(new RegisteredDestination("root", "r", env.External));
            env.Registered.Add(new RegisteredDestination("sub", "s", inside));
            var before = ExportEnv.Snapshot(env.External);
            Assert.Equal(DestinationFailure.DestinationInsideExternalRoot, env.Policy().Resolve("root").Failure);
            Assert.Equal(DestinationFailure.DestinationInsideExternalRoot, env.Policy().Resolve("sub").Failure);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            // the parent of the root is not inside it
            env.Registered.Add(new RegisteredDestination("parent", "p", env.Base));
            Assert.True(env.Policy().Resolve("parent").Ok);
        }

        [Fact]
        public void A_library_that_is_the_only_external_root_neighbour_is_not_confused_with_it() {
            // "external2" starts with "external" but is not under it
            using var env = new ExportEnv();
            string near = Path.Combine(env.Base, "external2");
            env.Register("near", near);
            Assert.True(env.Policy().Resolve("near").Ok);
        }

        [Fact]
        public void A_link_or_junction_anywhere_in_the_path_is_refused() {
            using var env = new ExportEnv();
            string real = Path.Combine(env.Other, "real");
            Directory.CreateDirectory(Path.Combine(real, "inner"));
            string link = Path.Combine(env.Other, "link");
            if (!ExportEnv.TryLink(link, real)) return;
            env.Registered.Add(new RegisteredDestination("direct", "d", link));
            env.Registered.Add(new RegisteredDestination("viaparent", "v", Path.Combine(link, "inner")));
            Assert.Equal(DestinationFailure.Link, env.Policy().Resolve("direct").Failure);
            Assert.Equal(DestinationFailure.Link, env.Policy().Resolve("viaparent").Failure);
        }

        [Fact]
        public void A_link_into_an_external_root_is_refused_and_nothing_is_written_there() {
            using var env = new ExportEnv();
            string link = Path.Combine(env.Other, "to-external");
            if (!ExportEnv.TryLink(link, env.External)) return;
            File.WriteAllText(Path.Combine(env.External, "keep.txt"), "x");
            var before = ExportEnv.Snapshot(env.External);
            env.Registered.Add(new RegisteredDestination("l", "l", link));
            Assert.Equal(DestinationFailure.Link, env.Policy().Resolve("l").Failure);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
        }

        [Fact]
        public void An_external_root_that_is_itself_reached_through_a_link_still_protects_its_real_folder() {
            using var env = new ExportEnv();
            string link = Path.Combine(env.Other, "root-link");
            if (!ExportEnv.TryLink(link, env.External)) return;
            env.Roots.RemoveAll(r => r.Kind == RootKind.External);
            env.Roots.Add(new LibraryRoot { Id = "ext", Kind = RootKind.External, Path = link });
            Directory.CreateDirectory(Path.Combine(env.External, "deep"));
            env.Registered.Add(new RegisteredDestination("real", "r", Path.Combine(env.External, "deep")));
            Assert.Equal(DestinationFailure.DestinationInsideExternalRoot, env.Policy().Resolve("real").Failure);
        }

        [Fact]
        public void The_library_Exports_folder_as_a_link_is_refused() {
            using var env = new ExportEnv();
            string link = Path.Combine(env.Library, "Exports");
            if (!ExportEnv.TryLink(link, env.External)) return;
            var r = env.Policy().Resolve(null);
            Assert.Equal(DestinationFailure.Link, r.Failure);
            Assert.Empty(Directory.GetFileSystemEntries(env.External));
        }

        [Fact]
        public void A_link_is_refused_with_a_fake_inspector_on_any_platform() {
            using var env = new ExportEnv();
            string folder = Path.Combine(env.Other, "out");
            env.Register("d", folder);
            var policy = new ExportDestinations(env.Library, () => env.Registered, () => env.Roots, new LinkInspector(env.Other));
            Assert.Equal(DestinationFailure.Link, policy.Resolve("d").Failure);
        }

        [Fact]
        public void A_missing_folder_a_relative_path_a_file_a_volume_root_and_a_system_folder_are_refused() {
            using var env = new ExportEnv();
            env.Registered.Add(new RegisteredDestination("missing", "m", Path.Combine(env.Other, "nope")));
            env.Registered.Add(new RegisteredDestination("rel", "r", "out/folder"));
            string file = Path.Combine(env.Other, "afile");
            File.WriteAllText(file, "x");
            env.Registered.Add(new RegisteredDestination("file", "f", file));
            env.Registered.Add(new RegisteredDestination("root", "r", Path.GetPathRoot(env.Other)));
            env.Registered.Add(new RegisteredDestination("empty", "e", " "));
            Assert.Equal(DestinationFailure.NotFound, env.Policy().Resolve("missing").Failure);
            Assert.Equal(DestinationFailure.InvalidPath, env.Policy().Resolve("rel").Failure);
            Assert.Equal(DestinationFailure.InvalidPath, env.Policy().Resolve("file").Failure);
            Assert.Equal(DestinationFailure.SystemFolder, env.Policy().Resolve("root").Failure);
            Assert.Equal(DestinationFailure.InvalidPath, env.Policy().Resolve("empty").Failure);
            // the system folders are a list the policy is given
            string guarded = Path.Combine(env.Other, "sys");
            Directory.CreateDirectory(Path.Combine(guarded, "child"));
            env.Registered.Add(new RegisteredDestination("sys", "s", Path.Combine(guarded, "child")));
            var policy = new ExportDestinations(env.Library, () => env.Registered, () => env.Roots, systemFolders: [guarded]);
            Assert.Equal(DestinationFailure.SystemFolder, policy.Resolve("sys").Failure);
        }

        [Fact]
        public void A_folder_swapped_for_a_link_or_removed_after_the_first_check_is_DestinationChanged() {
            using var env = new ExportEnv();
            string folder = Path.Combine(env.Other, "out");
            var d = env.Register("d", folder);
            Assert.Equal(DestinationFailure.None, d.Revalidate());
            Directory.Delete(folder);
            Assert.Equal(DestinationFailure.DestinationChanged, d.Revalidate());
            if (!ExportEnv.TryLink(folder, env.External)) return;
            Assert.Equal(DestinationFailure.DestinationChanged, d.Revalidate());
        }

        [Fact]
        public void A_registered_folder_that_becomes_an_external_root_is_refused_at_revalidation() {
            using var env = new ExportEnv();
            var d = env.Register("d", Path.Combine(env.Other, "out"));
            env.Roots.Add(new LibraryRoot { Id = "ext2", Kind = RootKind.External, Path = env.Other });
            Assert.Equal(DestinationFailure.DestinationChanged, d.Revalidate());
        }

        [Fact]
        public void A_registration_that_is_removed_makes_the_destination_changed() {
            using var env = new ExportEnv();
            var d = env.Register("d", Path.Combine(env.Other, "out"));
            env.Registered.Clear();
            Assert.Equal(DestinationFailure.DestinationChanged, d.Revalidate());
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    public class ExportWorkspaceAcquireTests {
        static string HexId(int n) => n.ToString("x32");

        [Fact]
        public void A_workspace_is_a_folder_in_the_destination_with_only_its_marker_held_open() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var acquisition = ExportWorkspace.Acquire(dest);
            Assert.True(acquisition.Ok);
            using var ws = acquisition.Workspace;
            Assert.Equal(dest.Path, Path.GetDirectoryName(ws.Directory));
            Assert.StartsWith(".gamerec-export-", Path.GetFileName(ws.Directory));
            Assert.Equal(32, ws.JobId.Length);
            Assert.Equal([ExportWorkspace.MarkerName], Directory.GetFileSystemEntries(ws.Directory).Select(Path.GetFileName));
            // alive: nobody else can open the marker
            Assert.ThrowsAny<IOException>(() => new FileStream(ws.MarkerPath, FileMode.Open, FileAccess.Read, FileShare.None).Dispose());
            Assert.Empty(Directory.GetFileSystemEntries(env.Other));
        }

        [Fact]
        public void A_failed_marker_write_takes_back_the_marker_and_the_folder_it_made() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var a = ExportWorkspace.Acquire(dest, new ExportWorkspaceOptions {
                Fault = (point, _) => { if (point == FaultPoint.WriteMarker) throw new IOException("disk full"); },
            });
            Assert.Equal(WorkspaceFailure.WorkspaceUnavailable, a.Failure);
            Assert.Null(a.Workspace);
            Assert.Empty(a.Leftovers);
            Assert.Empty(Directory.GetFileSystemEntries(dest.Path));
        }

        [Fact]
        public void A_failed_enumeration_takes_back_only_the_marker_and_reports_the_folder_it_could_not_prove() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var a = ExportWorkspace.Acquire(dest, new ExportWorkspaceOptions {
                Ids = new SequenceIds(HexId(1)),
                MaxAcquireAttempts = 1,
                Fault = (point, _) => { if (point == FaultPoint.Enumerate) throw new UnauthorizedAccessException("denied"); },
            });
            Assert.Equal(WorkspaceFailure.WorkspaceUnavailable, a.Failure);
            string folder = Path.Combine(dest.Path, ExportWorkspace.FolderPrefix + HexId(1));
            // no marker is left; the empty folder is not removed because nothing showed it to be ours, and it is said so
            Assert.True(Directory.Exists(folder));
            Assert.Empty(Directory.GetFileSystemEntries(folder));
            Assert.Contains(a.Leftovers, l => l.StartsWith(folder));
        }

        [Fact]
        public void A_folder_that_was_there_before_is_never_removed_when_the_attempt_gives_up() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            string stranger = Path.Combine(dest.Path, ExportWorkspace.FolderPrefix + HexId(2));
            // created between the look and the CreateDirectory of the attempt
            var a = ExportWorkspace.Acquire(dest, new ExportWorkspaceOptions {
                Ids = new SequenceIds(HexId(2)),
                MaxAcquireAttempts = 1,
                Inspector = new PrecreatingInspector(stranger),
            });
            Assert.Equal(WorkspaceFailure.WorkspaceUnavailable, a.Failure);
            Assert.Equal(["theirs.txt"], Directory.GetFileSystemEntries(stranger).Select(Path.GetFileName));
            Assert.Empty(a.Leftovers);
        }

        // reports the folder missing and fills it right after: the race the marker exists for
        sealed class PrecreatingInspector(string folder) : IPathInspector {
            public PathEntryKind Inspect(string path) {
                var kind = DiskPathInspector.Instance.Inspect(path);
                if (path == folder && kind == PathEntryKind.Missing) {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, "theirs.txt"), "x");
                    return PathEntryKind.Missing;
                }
                return kind;
            }
        }

        [Fact]
        public void The_marker_says_who_the_job_is_and_is_readable_once_released() {
            using var env = new ExportEnv();
            var ws = ExportWorkspace.Acquire(env.Dest(), new ExportWorkspaceOptions { UtcNow = () => new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) }).Workspace;
            // a stranger in the folder keeps it (and the released marker) after the cleanup
            File.WriteAllText(Path.Combine(ws.Directory, "stranger"), "x");
            Assert.True(ws.Cleanup().Leftover);
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(ws.MarkerPath));
            Assert.Equal(1, doc.RootElement.GetProperty("version").GetInt32());
            Assert.Equal(ws.JobId, doc.RootElement.GetProperty("jobId").GetString());
            Assert.Equal(Environment.ProcessId, doc.RootElement.GetProperty("pid").GetInt32());
            Assert.StartsWith("2026-01-02T03:04:05", doc.RootElement.GetProperty("createdUtc").GetString());
        }

        [Fact]
        public void Sixty_four_parallel_acquisitions_are_sixty_four_distinct_folders_each_with_only_its_marker() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var results = new ExportWorkspace[64];
            Threads.Race(64, i => {
                var a = ExportWorkspace.Acquire(dest);
                Assert.True(a.Ok);
                results[i] = a.Workspace;
            });
            try {
                Assert.Equal(64, results.Select(r => r.Directory).Distinct(StringComparer.OrdinalIgnoreCase).Count());
                foreach (var ws in results)
                    Assert.Equal([ExportWorkspace.MarkerName], Directory.GetFileSystemEntries(ws.Directory).Select(Path.GetFileName));
            }
            finally {
                foreach (var ws in results) ws?.Cleanup();
            }
            Assert.Empty(Directory.GetFileSystemEntries(dest.Path));
        }

        [Fact]
        public void A_taken_id_with_a_live_foreign_marker_leaves_the_folder_marker_and_content_intact() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            string foreign = Path.Combine(dest.Path, ".gamerec-export-" + HexId(1));
            Directory.CreateDirectory(foreign);
            string marker = Path.Combine(foreign, ExportWorkspace.MarkerName);
            using var held = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            held.Write("{\"version\":1}"u8);
            held.Flush();
            File.WriteAllText(Path.Combine(foreign, "partial.mp4"), "other job");

            var ids = new SequenceIds(HexId(1), HexId(2));
            var a = ExportWorkspace.Acquire(dest, new ExportWorkspaceOptions { Ids = ids });
            Assert.True(a.Ok);
            using var ws = a.Workspace;
            Assert.Equal(HexId(2), ws.JobId);
            Assert.Equal(2, ids.Calls);
            Assert.Equal("other job", File.ReadAllText(Path.Combine(foreign, "partial.mp4")));
            Assert.True(File.Exists(marker));
            Assert.Equal(2, Directory.GetFileSystemEntries(foreign).Length);
        }

        [Fact]
        public void A_taken_id_without_a_marker_loses_only_the_marker_we_made_and_the_foreign_files_stay() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            string foreign = Path.Combine(dest.Path, ".gamerec-export-" + HexId(1));
            Directory.CreateDirectory(Path.Combine(foreign, "subdir"));
            File.WriteAllText(Path.Combine(foreign, "a.mp4"), "alpha");
            File.WriteAllText(Path.Combine(foreign, "subdir", "b.bin"), "beta");
            string hashA = ExportEnv.Sha(Path.Combine(foreign, "a.mp4"));
            var before = ExportEnv.Snapshot(foreign);

            var a = ExportWorkspace.Acquire(dest, new ExportWorkspaceOptions { Ids = new SequenceIds(HexId(1), HexId(2)) });
            Assert.True(a.Ok);
            using var ws = a.Workspace;
            Assert.Equal(HexId(2), ws.JobId);
            Assert.Equal(before, ExportEnv.Snapshot(foreign));
            Assert.Equal(hashA, ExportEnv.Sha(Path.Combine(foreign, "a.mp4")));
            Assert.False(File.Exists(Path.Combine(foreign, ExportWorkspace.MarkerName)));
        }

        [Fact]
        public void A_plain_file_with_the_name_of_the_workspace_is_a_collision_and_stays_as_it_is() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            string file = Path.Combine(dest.Path, ".gamerec-export-" + HexId(1));
            File.WriteAllText(file, "not a folder");
            var a = ExportWorkspace.Acquire(dest, new ExportWorkspaceOptions { Ids = new SequenceIds(HexId(1), HexId(2)) });
            Assert.True(a.Ok);
            a.Workspace.Cleanup();
            Assert.Equal("not a folder", File.ReadAllText(file));
        }

        [Fact]
        public void A_link_or_junction_with_the_name_of_the_workspace_is_refused_and_its_target_and_sentinel_stay() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            string target = Path.Combine(env.Other, "target");
            Directory.CreateDirectory(target);
            File.WriteAllText(Path.Combine(target, "sentinel.txt"), "keep");
            string link = Path.Combine(dest.Path, ".gamerec-export-" + HexId(1));
            if (!ExportEnv.TryLink(link, target)) return;
            var a = ExportWorkspace.Acquire(dest, new ExportWorkspaceOptions { Ids = new SequenceIds(HexId(1), HexId(2)) });
            Assert.True(a.Ok);
            a.Workspace.Cleanup();
            Assert.Equal(["sentinel.txt"], Directory.GetFileSystemEntries(target).Select(Path.GetFileName));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(target, "sentinel.txt")));
            Assert.NotNull(new DirectoryInfo(link).LinkTarget);
        }

        [Fact]
        public void A_dangling_link_with_the_name_of_the_workspace_is_a_collision_on_Unix() {
            if (OperatingSystem.IsWindows()) return;
            using var env = new ExportEnv();
            var dest = env.Dest();
            string link = Path.Combine(dest.Path, ".gamerec-export-" + HexId(1));
            File.CreateSymbolicLink(link, Path.Combine(env.Other, "gone"));
            var a = ExportWorkspace.Acquire(dest, new ExportWorkspaceOptions { Ids = new SequenceIds(HexId(1), HexId(2)) });
            Assert.True(a.Ok);
            a.Workspace.Cleanup();
            Assert.False(Directory.Exists(Path.Combine(env.Other, "gone")));
            Assert.NotNull(new FileInfo(link).LinkTarget);
        }

        [Fact]
        public void Eight_collisions_in_a_row_are_WorkspaceUnavailable_and_nothing_is_deleted() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            string foreign = Path.Combine(dest.Path, ".gamerec-export-" + HexId(7));
            Directory.CreateDirectory(foreign);
            File.WriteAllText(Path.Combine(foreign, "x.mp4"), "x");
            var before = ExportEnv.Snapshot(dest.Path);
            var ids = new SequenceIds(HexId(7));
            var a = ExportWorkspace.Acquire(dest, new ExportWorkspaceOptions { Ids = ids });
            Assert.Equal(WorkspaceFailure.WorkspaceUnavailable, a.Failure);
            Assert.Null(a.Workspace);
            Assert.Equal(8, ids.Calls);
            Assert.Equal(before, ExportEnv.Snapshot(dest.Path));
        }

        [Fact]
        public void The_destination_is_revalidated_before_anything_is_created() {
            using var env = new ExportEnv();
            string folder = Path.Combine(env.Other, "out");
            var dest = env.Register("d", folder);
            Directory.Delete(folder);
            var a = ExportWorkspace.Acquire(dest);
            Assert.Equal(WorkspaceFailure.DestinationChanged, a.Failure);
            // CreateDirectory would have made the destination again, with its ancestors
            Assert.False(Directory.Exists(folder));
        }

        [Fact]
        public void A_destination_that_became_external_gets_no_workspace() {
            using var env = new ExportEnv();
            var dest = env.Register("d", Path.Combine(env.Other, "out"));
            env.Roots.Add(new LibraryRoot { Id = "x", Kind = RootKind.External, Path = Path.Combine(env.Other, "out") });
            Assert.Equal(WorkspaceFailure.DestinationChanged, ExportWorkspace.Acquire(dest).Failure);
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(env.Other, "out")));
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    public class ExportWorkspaceCleanupTests {
        [Fact]
        public void Cleanup_removes_what_was_registered_the_marker_and_the_folder() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var ws = ExportWorkspace.Acquire(dest).Workspace;
            env.Temp(ws, "seg000.mp4", "a");
            env.Temp(ws, "out.mp4", "b");
            var result = ws.Cleanup();
            Assert.True(result.Clean);
            Assert.False(Directory.Exists(ws.Directory));
            Assert.Empty(Directory.GetFileSystemEntries(dest.Path));
            Assert.True(ws.Cleanup().Clean); // twice is fine
        }

        [Fact]
        public void A_registered_name_that_was_never_created_is_not_an_error() {
            using var env = new ExportEnv();
            var ws = ExportWorkspace.Acquire(env.Dest()).Workspace;
            ws.NewTempPath("never.mp4");
            Assert.True(ws.Cleanup().Clean);
        }

        [Fact]
        public void A_foreign_file_that_shows_up_stays_with_the_folder_and_the_marker_and_is_reported() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var ws = ExportWorkspace.Acquire(dest).Workspace;
            string mine = env.Temp(ws, "out.mp4", "mine");
            string foreign = Path.Combine(ws.Directory, "stranger.bin");
            File.WriteAllText(foreign, "not registered");
            var result = ws.Cleanup();
            Assert.True(result.Leftover);
            Assert.False(File.Exists(mine));
            Assert.Equal("not registered", File.ReadAllText(foreign));
            Assert.True(File.Exists(ws.MarkerPath));
            // and the marker is released, so that the sweep of orphans can look at it
            using var open = new FileStream(ws.MarkerPath, FileMode.Open, FileAccess.Read, FileShare.None);
        }

        [Fact]
        public void A_registered_name_is_not_a_license_to_delete_a_folder() {
            using var env = new ExportEnv();
            var ws = ExportWorkspace.Acquire(env.Dest()).Workspace;
            string path = ws.NewTempPath("weird");
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "inner"), "x");
            Assert.True(ws.Cleanup().Leftover);
            Assert.Equal("x", File.ReadAllText(Path.Combine(path, "inner")));
        }

        [Fact]
        public void A_registered_link_is_removed_without_touching_its_target() {
            using var env = new ExportEnv();
            var ws = ExportWorkspace.Acquire(env.Dest()).Workspace;
            string target = Path.Combine(env.Other, "t.mp4");
            File.WriteAllText(target, "target");
            string path = ws.NewTempPath("out.mp4");
            try {
                File.CreateSymbolicLink(path, target);
            }
            catch (Exception) {
                ws.Cleanup();
                return; // no privilege for a file symlink on this machine
            }
            Assert.True(ws.Cleanup().Clean);
            Assert.Equal("target", File.ReadAllText(target));
        }

        [Fact]
        public void Temp_names_are_one_safe_component_never_the_marker_and_not_used_twice() {
            using var env = new ExportEnv();
            using var ws = ExportWorkspace.Acquire(env.Dest()).Workspace;
            foreach (string bad in new[] { "../x", "a/b", "a\\b", "..", "", "CON", ExportWorkspace.MarkerName, "a:b" })
                Assert.ThrowsAny<ArgumentException>(() => ws.NewTempPath(bad));
            ws.NewTempPath("ok.mp4");
            Assert.Throws<IOException>(() => ws.NewTempPath("ok.mp4"));
            File.WriteAllText(Path.Combine(ws.Directory, "exists.mp4"), "x");
            Assert.Throws<IOException>(() => ws.NewTempPath("exists.mp4"));
        }

        [Fact]
        public void CreateTempFile_is_exclusive() {
            using var env = new ExportEnv();
            using var ws = ExportWorkspace.Acquire(env.Dest()).Workspace;
            using (var f = ws.CreateTempFile("list.txt")) f.Write("x"u8);
            Assert.Throws<IOException>(() => ws.CreateTempFile("list.txt"));
        }

        [Fact]
        public void An_exception_in_the_job_still_leaves_nothing_behind_through_Dispose() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            try {
                using var ws = ExportWorkspace.Acquire(dest).Workspace;
                env.Temp(ws, "out.mp4", "x");
                throw new InvalidOperationException("the runner broke");
            }
            catch (InvalidOperationException) { }
            Assert.Empty(Directory.GetFileSystemEntries(dest.Path));
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    public class ExportPublishTests {
        static ExportWorkspace Open(ExportEnv env, ResolvedDestination dest, ExportWorkspaceOptions options = null) {
            var a = ExportWorkspace.Acquire(dest, options);
            Assert.True(a.Ok);
            return a.Workspace;
        }

        [Fact]
        public void A_free_name_is_published_and_the_workspace_is_clean_afterwards() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var ws = Open(env, dest);
            string temp = env.Temp(ws, "out.mp4", "video");
            var result = ws.Publish(temp, "Clip.mp4");
            Assert.True(result.Ok);
            Assert.Equal(Path.Combine(dest.Path, "Clip.mp4"), result.FinalPath);
            Assert.Equal("video", File.ReadAllText(result.FinalPath));
            Assert.True(ws.Cleanup().Clean);
            Assert.Equal(["Clip.mp4"], Directory.GetFileSystemEntries(dest.Path).Select(Path.GetFileName));
        }

        [Fact]
        public void A_preexisting_name_goes_to_a_suffix_and_the_old_file_is_identical_even_read_only() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            string old = Path.Combine(dest.Path, "Clip.mp4");
            File.WriteAllText(old, "precious");
            File.SetAttributes(old, FileAttributes.ReadOnly);
            string hash = ExportEnv.Sha(old);
            var mtime = new FileInfo(old).LastWriteTimeUtc;
            var ws = Open(env, dest);
            var result = ws.Publish(env.Temp(ws, "out.mp4", "new"), "Clip.mp4");
            Assert.True(result.Ok);
            Assert.Equal(Path.Combine(dest.Path, "Clip (2).mp4"), result.FinalPath);
            Assert.Equal(hash, ExportEnv.Sha(old));
            Assert.Equal(mtime, new FileInfo(old).LastWriteTimeUtc);
            Assert.True(new FileInfo(old).IsReadOnly);
            Assert.Equal("new", File.ReadAllText(result.FinalPath));
            ws.Cleanup();
        }

        [Fact]
        public void A_directory_with_the_name_is_not_replaced_either() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            Directory.CreateDirectory(Path.Combine(dest.Path, "Clip.mp4"));
            File.WriteAllText(Path.Combine(dest.Path, "Clip.mp4", "inner"), "x");
            var ws = Open(env, dest);
            var result = ws.Publish(env.Temp(ws, "out.mp4", "new"), "Clip.mp4");
            Assert.Equal(Path.Combine(dest.Path, "Clip (2).mp4"), result.FinalPath);
            Assert.Equal("x", File.ReadAllText(Path.Combine(dest.Path, "Clip.mp4", "inner")));
            ws.Cleanup();
        }

        [Fact]
        public void A_dangling_link_with_the_name_is_not_written_through_on_Unix() {
            if (OperatingSystem.IsWindows()) return;
            using var env = new ExportEnv();
            var dest = env.Dest();
            string gone = Path.Combine(env.Other, "gone.mp4");
            File.CreateSymbolicLink(Path.Combine(dest.Path, "Clip.mp4"), gone);
            var ws = Open(env, dest);
            var result = ws.Publish(env.Temp(ws, "out.mp4", "new"), "Clip.mp4");
            Assert.Equal(Path.Combine(dest.Path, "Clip (2).mp4"), result.FinalPath);
            Assert.False(File.Exists(gone));
            ws.Cleanup();
        }

        [Fact]
        public void A_file_link_with_the_name_is_not_replaced_and_its_target_is_not_written() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            string target = Path.Combine(env.Other, "target.mp4");
            File.WriteAllText(target, "target");
            try {
                File.CreateSymbolicLink(Path.Combine(dest.Path, "Clip.mp4"), target);
            }
            catch (Exception) {
                return;
            }
            var ws = Open(env, dest);
            var result = ws.Publish(env.Temp(ws, "out.mp4", "new"), "Clip.mp4");
            Assert.Equal(Path.Combine(dest.Path, "Clip (2).mp4"), result.FinalPath);
            Assert.Equal("target", File.ReadAllText(target));
            ws.Cleanup();
        }

        [Fact]
        public void On_Windows_a_name_that_differs_only_in_case_collides() {
            if (!OperatingSystem.IsWindows()) return;
            using var env = new ExportEnv();
            var dest = env.Dest();
            File.WriteAllText(Path.Combine(dest.Path, "A.mp4"), "old");
            var ws = Open(env, dest);
            var result = ws.Publish(env.Temp(ws, "out.mp4", "new"), "a.mp4");
            Assert.Equal(Path.Combine(dest.Path, "a (2).mp4"), result.FinalPath);
            Assert.Equal("old", File.ReadAllText(Path.Combine(dest.Path, "A.mp4")));
            ws.Cleanup();
        }

        [Fact]
        public void Ninety_nine_taken_names_are_NameExhausted_nothing_is_published_and_the_temporary_is_cleaned() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            File.WriteAllText(Path.Combine(dest.Path, "Clip.mp4"), "1");
            for (int i = 2; i <= 99; i++) File.WriteAllText(Path.Combine(dest.Path, $"Clip ({i}).mp4"), i.ToString());
            var before = ExportEnv.Snapshot(dest.Path);
            var ws = Open(env, dest);
            string temp = env.Temp(ws, "out.mp4", "new");
            var result = ws.Publish(temp, "Clip.mp4");
            Assert.Equal(PublishFailure.NameExhausted, result.Failure);
            Assert.True(File.Exists(temp));
            Assert.True(ws.Cleanup().Clean);
            Assert.Equal(before, ExportEnv.Snapshot(dest.Path));
        }

        [Fact]
        public void A_competitor_that_takes_the_name_in_the_window_is_Exists_and_is_left_alone() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            string clip = Path.Combine(dest.Path, "Clip.mp4");
            var mover = new HookedMover(target => {
                // the check said "free"; this runs right before the real move
                if (string.Equals(target, clip, StringComparison.OrdinalIgnoreCase) && !File.Exists(clip)) File.WriteAllText(clip, "competitor");
            });
            var ws = Open(env, dest, new ExportWorkspaceOptions { Mover = mover });
            var result = ws.Publish(env.Temp(ws, "out.mp4", "mine"), "Clip.mp4");
            Assert.Equal(Path.Combine(dest.Path, "Clip (2).mp4"), result.FinalPath);
            Assert.Equal("competitor", File.ReadAllText(clip));
            Assert.Equal("mine", File.ReadAllText(result.FinalPath));
            ws.Cleanup();
        }

        [Fact]
        public void A_failure_of_the_mover_is_PublishFailed_without_trying_another_name() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var mover = new ScriptedMover((_, _, _) => MoveOutcome.Failed(MoveFailure.Other, 5));
            var ws = Open(env, dest, new ExportWorkspaceOptions { Mover = mover });
            var result = ws.Publish(env.Temp(ws, "out.mp4", "x"), "Clip.mp4");
            Assert.Equal(PublishFailure.PublishFailed, result.Failure);
            Assert.Single(mover.Calls);
            ws.Cleanup();
            Assert.Empty(Directory.GetFileSystemEntries(dest.Path));
        }

        [Fact]
        public void Cross_device_is_PublishFailed_with_no_copy_fallback() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var mover = new ScriptedMover((_, _, _) => MoveOutcome.Failed(MoveFailure.CrossDevice, 17));
            var ws = Open(env, dest, new ExportWorkspaceOptions { Mover = mover });
            Assert.Equal(PublishFailure.PublishFailed, ws.Publish(env.Temp(ws, "out.mp4", "x"), "Clip.mp4").Failure);
            Assert.Single(mover.Calls);
            ws.Cleanup();
            Assert.Empty(Directory.GetFileSystemEntries(dest.Path));
        }

        [Fact]
        public void Without_atomic_support_the_answer_is_PublishNotSupported_and_never_a_check_then_move() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var mover = new ScriptedMover((_, _, _) => MoveOutcome.Failed(MoveFailure.NotSupported, 1));
            var ws = Open(env, dest, new ExportWorkspaceOptions { Mover = mover });
            Assert.Equal(PublishFailure.PublishNotSupported, ws.Publish(env.Temp(ws, "out.mp4", "x"), "Clip.mp4").Failure);
            Assert.Single(mover.Calls);
            ws.Cleanup();
            Assert.Empty(Directory.GetFileSystemEntries(dest.Path));
        }

        [Fact]
        public void A_sharing_violation_is_retried_on_the_same_name_at_most_five_times_then_it_fails() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var waits = new List<int>();
            var mover = new ScriptedMover((_, _, _) => MoveOutcome.Failed(MoveFailure.Sharing, 32));
            var ws = Open(env, dest, new ExportWorkspaceOptions { Mover = mover, Wait = waits.Add });
            var result = ws.Publish(env.Temp(ws, "out.mp4", "x"), "Clip.mp4");
            Assert.Equal(PublishFailure.PublishFailed, result.Failure);
            Assert.Equal(6, mover.Calls.Count); // the first try and five more
            Assert.All(mover.Calls, c => Assert.EndsWith("Clip.mp4", c.Dst));
            Assert.Equal([1, 2, 3, 4, 5], waits);
            ws.Cleanup();
        }

        [Fact]
        public void A_sharing_violation_that_clears_publishes_under_the_same_name() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var real = NoReplaceMover.Default;
            var mover = new ScriptedMover((s, d, n) => n < 3 ? MoveOutcome.Failed(MoveFailure.Sharing, 32) : real.TryMove(s, d));
            var ws = Open(env, dest, new ExportWorkspaceOptions { Mover = mover, Wait = _ => { } });
            var result = ws.Publish(env.Temp(ws, "out.mp4", "x"), "Clip.mp4");
            Assert.Equal(Path.Combine(dest.Path, "Clip.mp4"), result.FinalPath);
            Assert.Equal(3, mover.Calls.Count);
            ws.Cleanup();
        }

        [Fact]
        public void A_destination_swapped_for_a_link_or_removed_before_the_publish_is_DestinationChanged_and_nothing_is_published() {
            using var env = new ExportEnv();
            string folder = Path.Combine(env.Other, "out");
            var dest = env.Register("d", folder);
            var ws = Open(env, dest);
            string temp = env.Temp(ws, "out.mp4", "x");
            var mover = new ScriptedMover((_, _, _) => throw new InvalidOperationException("must not be called"));
            // the folder cannot be removed while the workspace is in it: an external root appearing over it is the swap that can be made here
            env.Roots.Add(new LibraryRoot { Id = "x", Kind = RootKind.External, Path = folder });
            var result = ws.Publish(temp, "Clip.mp4");
            Assert.Equal(PublishFailure.DestinationChanged, result.Failure);
            Assert.False(File.Exists(Path.Combine(folder, "Clip.mp4")));
            Assert.Empty(mover.Calls);
            ws.Cleanup();
            Assert.Empty(Directory.GetFileSystemEntries(folder));
        }

        [Fact]
        public void Names_that_are_not_a_single_safe_component_are_refused() {
            using var env = new ExportEnv();
            var ws = Open(env, env.Dest());
            string temp = env.Temp(ws, "out.mp4", "x");
            foreach (string bad in new[] { "", "  ", "../Clip.mp4", "a/b.mp4", "a\\b.mp4", "CON.mp4", "Clip.mp4.", ExportWorkspace.MarkerName, ".gamerec-export-1", "x:y.mp4", new string('a', 200) + ".mp4" })
                Assert.Equal(PublishFailure.InvalidName, ws.Publish(temp, bad).Failure);
            Assert.True(File.Exists(temp));
            ws.Cleanup();
        }

        [Fact]
        public void Only_a_registered_temporary_is_published() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            string stranger = Path.Combine(env.Other, "stranger.mp4");
            File.WriteAllText(stranger, "not ours");
            var ws = Open(env, dest);
            Assert.Equal(PublishFailure.TemporaryMissing, ws.Publish(stranger, "Clip.mp4").Failure);
            Assert.True(File.Exists(stranger));
            string never = ws.NewTempPath("never.mp4");
            Assert.Equal(PublishFailure.TemporaryMissing, ws.Publish(never, "Clip.mp4").Failure);
            ws.Cleanup();
        }

        [Fact]
        public void A_cancelled_token_stops_the_publish_before_the_move() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var ws = Open(env, dest);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Equal(PublishFailure.Cancelled, ws.Publish(env.Temp(ws, "out.mp4", "x"), "Clip.mp4", cts.Token).Failure);
            ws.Cleanup();
            Assert.Empty(Directory.GetFileSystemEntries(dest.Path));
        }

        [Fact]
        public void Once_moved_the_publish_does_not_look_at_the_token_again() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            using var cts = new CancellationTokenSource();
            var real = NoReplaceMover.Default;
            var mover = new ScriptedMover((s, d, _) => {
                var outcome = real.TryMove(s, d);
                cts.Cancel(); // too late: it is published
                return outcome;
            });
            var ws = Open(env, dest, new ExportWorkspaceOptions { Mover = mover });
            var result = ws.Publish(env.Temp(ws, "out.mp4", "x"), "Clip.mp4", cts.Token);
            Assert.True(result.Ok);
            Assert.True(File.Exists(result.FinalPath));
            ws.Cleanup();
        }

        [Fact]
        public void Thirty_two_jobs_publish_the_same_name_to_the_same_destination_with_no_loss_duplicate_or_overwrite() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            int iterations = 40;
            for (int round = 0; round < iterations; round++) {
                foreach (string f in Directory.GetFileSystemEntries(dest.Path)) File.Delete(f);
                var expected = Enumerable.Range(0, 32).Select(i => $"payload-{round}-{i}-" + new string('x', 64 + i)).ToList();
                var results = new PublishResult[32];
                var workspaces = new ExportWorkspace[32];
                var temps = new string[32];
                for (int i = 0; i < 32; i++) {
                    workspaces[i] = Open(env, dest);
                    temps[i] = env.Temp(workspaces[i], "out.mp4", expected[i]);
                }
                Threads.Race(32, i => results[i] = workspaces[i].Publish(temps[i], "Clip.mp4"));
                Assert.All(results, r => Assert.True(r.Ok, r.Failure + " " + r.Detail));
                foreach (var ws in workspaces) Assert.True(ws.Cleanup().Clean);

                var files = Directory.GetFileSystemEntries(dest.Path).Select(Path.GetFileName).OrderBy(n => n).ToList();
                var wanted = new List<string> { "Clip.mp4" };
                wanted.AddRange(Enumerable.Range(2, 31).Select(n => $"Clip ({n}).mp4"));
                Assert.Equal(wanted.OrderBy(n => n).ToList(), files);
                var contents = files.Select(n => File.ReadAllText(Path.Combine(dest.Path, n))).OrderBy(c => c, StringComparer.Ordinal).ToList();
                Assert.Equal(expected.OrderBy(c => c, StringComparer.Ordinal).ToList(), contents);
            }
        }

        [Fact]
        public void The_published_file_is_not_a_partial_one_and_no_temporary_name_is_left_in_the_destination() {
            using var env = new ExportEnv();
            var dest = env.Dest();
            var ws = Open(env, dest);
            string temp = ws.NewTempPath("out.mp4");
            byte[] big = new byte[3 * 1024 * 1024];
            new Random(1).NextBytes(big);
            File.WriteAllBytes(temp, big);
            var result = ws.Publish(temp, "Big.mp4");
            Assert.Equal(big.Length, new FileInfo(result.FinalPath).Length);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(big)), ExportEnv.Sha(result.FinalPath));
            ws.Cleanup();
            Assert.Equal(["Big.mp4"], Directory.GetFileSystemEntries(dest.Path).Select(Path.GetFileName));
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    public class ExportExternalSourceTests {
        // a referenced root with the media, siblings, a hidden file, a read-only file, a sub folder and an empty folder
        internal static string BuildExternal(ExportEnv env) {
            string media = Path.Combine(env.External, "Games", "match.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(media));
            File.WriteAllText(media, "the media");
            File.WriteAllText(Path.Combine(env.External, "Games", "match.mp4.metadata"), "{}");
            File.WriteAllText(Path.Combine(env.External, "notes.txt"), "n");
            string readOnly = Path.Combine(env.External, "locked.mp4");
            File.WriteAllText(readOnly, "ro");
            File.SetAttributes(readOnly, FileAttributes.ReadOnly);
            string hidden = Path.Combine(env.External, ".hidden");
            File.WriteAllText(hidden, "h");
            File.SetAttributes(hidden, FileAttributes.Hidden);
            Directory.CreateDirectory(Path.Combine(env.External, "empty"));
            return media;
        }

        public static IEnumerable<object[]> Destinations() {
            yield return ["library"];
            yield return ["registered"];
        }

        static ResolvedDestination Pick(ExportEnv env, string which, string media) {
            if (which == "library") return env.Policy().Resolve(null, media).Destination;
            env.Registered.Add(new RegisteredDestination("registered", "r", Path.Combine(env.Other, "out")));
            Directory.CreateDirectory(Path.Combine(env.Other, "out"));
            return env.Policy().Resolve("registered", media).Destination;
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public void Success_from_an_external_source_changes_nothing_in_the_external_root_and_publishes_only_to_the_destination(string which) {
            using var env = new ExportEnv();
            string media = BuildExternal(env);
            var before = ExportEnv.Snapshot(env.External);
            var dest = Pick(env, which, media);
            var ws = ExportWorkspace.Acquire(dest).Workspace;
            string temp = ws.NewTempPath("out.mp4");
            File.WriteAllText(temp, "cut of " + File.ReadAllText(media));
            var result = ws.Publish(temp, "match.mp4");
            Assert.True(result.Ok);
            Assert.True(ws.Cleanup().Clean);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            Assert.Equal(["match.mp4"], Directory.GetFileSystemEntries(dest.Path).Select(Path.GetFileName));
            Assert.Empty(Directory.EnumerateFileSystemEntries(env.External, ExportWorkspace.FolderPrefix + "*", SearchOption.AllDirectories));
        }

        [Theory]
        [MemberData(nameof(Destinations))]
        public void Failure_cancellation_and_a_swapped_destination_leave_the_external_root_and_the_destination_clean(string which) {
            using var env = new ExportEnv();
            string media = BuildExternal(env);
            var before = ExportEnv.Snapshot(env.External);
            var dest = Pick(env, which, media);
            var destBefore = ExportEnv.Snapshot(dest.Path);

            // the job fails after the temporary was made
            using (var ws = ExportWorkspace.Acquire(dest).Workspace) {
                File.WriteAllText(ws.NewTempPath("out.mp4"), "half");
            }
            // cancelled before the publish
            using (var ws = ExportWorkspace.Acquire(dest).Workspace) {
                string temp = ws.NewTempPath("out.mp4");
                File.WriteAllText(temp, "x");
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                Assert.Equal(PublishFailure.Cancelled, ws.Publish(temp, "match.mp4", cts.Token).Failure);
            }
            // the destination becomes an external root before the publish
            using (var ws = ExportWorkspace.Acquire(dest).Workspace) {
                string temp = ws.NewTempPath("out.mp4");
                File.WriteAllText(temp, "x");
                var root = new LibraryRoot { Id = "late", Kind = RootKind.External, Path = dest.Path };
                env.Roots.Add(root);
                Assert.Equal(PublishFailure.DestinationChanged, ws.Publish(temp, "match.mp4").Failure);
                env.Roots.Remove(root);
            }
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
            Assert.Equal(destBefore, ExportEnv.Snapshot(dest.Path));
        }

        [Fact]
        public void A_destination_in_the_external_root_creates_no_workspace_and_changes_nothing() {
            using var env = new ExportEnv();
            string media = BuildExternal(env);
            var before = ExportEnv.Snapshot(env.External);
            env.Registered.Add(new RegisteredDestination("beside", "b", Path.GetDirectoryName(media)));
            env.Registered.Add(new RegisteredDestination("inside", "i", Path.Combine(env.External, "empty")));
            Assert.Equal(DestinationFailure.DestinationInsideExternalRoot, env.Policy().Resolve("beside", media).Failure);
            Assert.Equal(DestinationFailure.DestinationInsideExternalRoot, env.Policy().Resolve("inside", media).Failure);
            Assert.Equal(before, ExportEnv.Snapshot(env.External));
        }

        [Fact]
        public void An_export_with_the_name_of_a_file_in_the_destination_does_not_overwrite_it() {
            using var env = new ExportEnv();
            string media = BuildExternal(env);
            var dest = env.Policy().Resolve(null, media).Destination;
            string old = Path.Combine(dest.Path, "match.mp4");
            File.WriteAllText(old, "already there");
            string hash = ExportEnv.Sha(old);
            var ws = ExportWorkspace.Acquire(dest).Workspace;
            string temp = ws.NewTempPath("out.mp4");
            File.WriteAllText(temp, "new");
            Assert.Equal(Path.Combine(dest.Path, "match (2).mp4"), ws.Publish(temp, "match.mp4").FinalPath);
            ws.Cleanup();
            Assert.Equal(hash, ExportEnv.Sha(old));
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    public class ExportWorkspaceTransientTests {
        [Fact]
        public void The_workspace_folder_is_not_listed_by_the_scan_and_not_a_watch_hint() {
            using var env = new ExportEnv();
            string workspace = Path.Combine(env.Library, "Exports", ".gamerec-export-" + new string('a', 32));
            Directory.CreateDirectory(workspace);
            File.WriteAllText(Path.Combine(workspace, "x-clp.mp4"), "partial");
            File.WriteAllText(Path.Combine(env.Library, "Exports", "done-clp.mp4"), "done");
            Assert.True(LibraryScanner.TryScan(env.Library, out var scan));
            Assert.Equal(["Exports/done-clp.mp4"], scan.Entries.Select(e => e.Rel));
            Assert.True(MediaKinds.IsExportWorkspaceName(".gamerec-export-abc"));
            Assert.False(MediaKinds.IsExportWorkspaceName("my-gamerec-export-abc"));
            Assert.True(MediaKinds.IsInsideExportWorkspace("Exports/.gamerec-export-abc/out.mp4"));
            Assert.True(MediaKinds.IsInsideExportWorkspace(@"Exports\.gamerec-export-abc"));
            Assert.False(MediaKinds.IsInsideExportWorkspace("Exports/clip.mp4"));
            Assert.False(WatchHints.IsRelevant("Exports/.gamerec-export-abc/out.mp4"));
            Assert.False(WatchHints.IsRelevant(".gamerec-export-abc"));
            Assert.True(WatchHints.IsRelevant("Exports/clip.mp4"));
        }

        [Fact]
        public void The_scan_with_arbitrary_names_skips_it_too() {
            using var env = new ExportEnv();
            string workspace = Path.Combine(env.External, ".gamerec-export-" + new string('b', 32));
            Directory.CreateDirectory(workspace);
            File.WriteAllText(Path.Combine(workspace, "out.mp4"), "partial");
            File.WriteAllText(Path.Combine(env.External, "real.mp4"), "real");
            Assert.True(LibraryScanner.TryScan(env.External, out var scan, options: ScanOptions.External(true)));
            Assert.Equal(["real.mp4"], scan.Entries.Select(e => e.Rel));
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    public class ExportArchitectureTests {
        static string EditingFolder() {
            string dir = AppContext.BaseDirectory;
            while (dir != null && !Directory.Exists(Path.Combine(dir, "Classes", "Editing"))) dir = Path.GetDirectoryName(dir);
            Assert.NotNull(dir);
            return Path.Combine(dir, "Classes", "Editing");
        }

        [Fact]
        public void Nothing_in_the_export_path_overwrites_replaces_or_passes_dash_y() {
            var forbidden = new[] {
                new Regex(@"overwrite\s*:\s*true"),
                new Regex(@"""-y"""),
                new Regex(@"File\.Copy\([^;]*,\s*true\s*\)"),
                new Regex(@"File\.Replace\("),
                new Regex(@"FileMode\.(Create|Truncate|OpenOrCreate)\b"),
                new Regex(@"recursive\s*:\s*true"),
                new Regex(@"MOVEFILE_REPLACE_EXISTING"),
            };
            var offences = new List<string>();
            foreach (string file in Directory.GetFiles(EditingFolder(), "*.cs")) {
                string[] lines = File.ReadAllLines(file);
                for (int i = 0; i < lines.Length; i++) {
                    string line = lines[i];
                    if (line.TrimStart().StartsWith("//")) continue;
                    foreach (var rx in forbidden) if (rx.IsMatch(line)) offences.Add($"{Path.GetFileName(file)}:{i + 1}: {line.Trim()}");
                }
            }
            Assert.Empty(offences);
        }

        [Fact]
        public void The_mover_contract_has_no_overwrite_parameter() {
            var method = typeof(INoReplaceMover).GetMethod(nameof(INoReplaceMover.TryMove));
            Assert.Equal([typeof(string), typeof(string)], method.GetParameters().Select(p => p.ParameterType));
        }
    }
}
