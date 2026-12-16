using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Xunit;
using Xunit.Abstractions;

namespace RePlays.Tests {
    // a recording folder with a game and a session, and a second folder next to it that stands for "the rest of the
    // user's disk": whatever happens, nothing in outside may change
    public sealed class GuardSandbox : IDisposable {
        public string Base { get; } = Path.Combine(Path.GetTempPath(), "replays-guard-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(Base, "Plays");
        public string Outside => Path.Combine(Base, "Outside");

        public GuardSandbox() {
            Directory.CreateDirectory(Path.Combine(Root, "Game", ".thumbs"));
            Directory.CreateDirectory(Path.Combine(Outside, ".thumbs"));
            File.WriteAllText(Path.Combine(Root, "Game", "2026_01_01_10_00_00-ses.mp4"), "video");
            File.WriteAllText(Path.Combine(Root, "Game", ".thumbs", "2026_01_01_10_00_00-ses.jpg"), "thumb");
            File.WriteAllText(Path.Combine(Root, "Game", ".thumbs", "2026_01_01_10_00_00-ses.metadata"), "{}");
            File.WriteAllText(Path.Combine(Outside, "precious-ses.mp4"), "do not touch");
            File.WriteAllText(Path.Combine(Outside, ".thumbs", "precious-ses.metadata"), "{\"keep\":1}");
            File.WriteAllText(Path.Combine(Outside, ".thumbs", "2026_01_01_10_00_00-ses.jpg"), "outside thumb");
            File.WriteAllText(Path.Combine(Base, "secret.txt"), "secret");
        }

        // name, size and hash of everything outside the recording folder
        public string[] Snapshot() {
            var files = new List<string>();
            foreach (string dir in new[] { Outside, Base }) {
                foreach (string f in Directory.EnumerateFiles(dir, "*", dir == Base ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories)) {
                    using var sha = SHA256.Create();
                    files.Add(f + "|" + Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(f))));
                }
            }
            files.Sort(StringComparer.Ordinal);
            return files.ToArray();
        }

        public bool TryJunction(string link, string target) {
            if (!OperatingSystem.IsWindows()) return false;
            var p = Process.Start(new ProcessStartInfo("cmd.exe") {
                ArgumentList = { "/c", "mklink", "/J", link, target },
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 && Directory.Exists(link);
        }

        public bool TrySymlink(string link, string target, bool directory) {
            try {
                if (directory) Directory.CreateSymbolicLink(link, target);
                else File.CreateSymbolicLink(link, target);
                return true;
            }
            catch (Exception) {
                // needs a privilege on Windows (developer mode or administrator)
                return false;
            }
        }

        public void Dispose() {
            try {
                // junctions first: deleting the folder with them in it must not recurse into their targets
                foreach (var dir in Directory.EnumerateDirectories(Base, "*", SearchOption.AllDirectories).ToArray()) {
                    var info = new DirectoryInfo(dir);
                    if (info.Exists && info.LinkTarget != null) info.Delete();
                }
                Directory.Delete(Base, true);
            }
            catch (Exception) {
                // a temporary folder that stays is only clutter
            }
        }
    }

    // these tests need what not every machine allows. They are reported as skipped, never as passed, when it is not there
    public sealed class RequiresSymlinkFactAttribute : FactAttribute {
        static readonly string Reason = Probe();
        public RequiresSymlinkFactAttribute() {
            if (Reason != null) Skip = Reason;
        }
        static string Probe() {
            string dir = Path.Combine(Path.GetTempPath(), "replays-symprobe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                Directory.CreateSymbolicLink(Path.Combine(dir, "l"), dir);
                return null;
            }
            catch (Exception e) {
                return "this machine cannot create symbolic links (Windows needs developer mode or administrator): " + e.GetType().Name;
            }
            finally {
                try { Directory.Delete(dir, true); } catch (Exception) { }
            }
        }
    }

    public sealed class RequiresJunctionFactAttribute : FactAttribute {
        public RequiresJunctionFactAttribute() {
            if (!OperatingSystem.IsWindows()) Skip = "junctions exist on Windows only";
        }
    }

    // a fake disk for the link rules: the paths listed are links, the rest is a plain directory or file
    sealed class FakeInspector : IPathInspector {
        public HashSet<string> Links { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Missing { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Calls;
        public PathEntryKind Inspect(string fullPath) {
            Calls++;
            if (Links.Contains(fullPath)) return PathEntryKind.Link;
            if (Missing.Contains(fullPath)) return PathEntryKind.Missing;
            return PathEntryKind.File;
        }
    }

    public class MediaPathGuardTests {
        readonly ITestOutputHelper output;
        public MediaPathGuardTests(ITestOutputHelper output) {
            this.output = output;
        }

        static string Root => Path.Combine(Path.GetTempPath(), "replays-guard-root");

        // ---- what a relative path may be

        [Theory]
        [InlineData("Game/2026_01_01_10_00_00-ses.mp4")]
        [InlineData("Game/.thumbs/x.jpg")]
        [InlineData("Jogo com espaço/vídeo (1)-ses.mp4")]
        [InlineData("Game/a.b.c-ses.mp4")]
        [InlineData("Game/100% real-ses.mp4")]
        public void An_ordinary_relative_path_is_resolved_inside_the_root(string relative) {
            var inspector = new FakeInspector();
            var guarded = MediaPathGuard.ResolveOrThrow(Root, relative, inspector);
            Assert.StartsWith(Path.GetFullPath(Root) + Path.DirectorySeparatorChar, guarded.FullPath);
            Assert.Equal(relative, guarded.Relative);
        }

        [Theory]
        [InlineData("..\\x.mp4")]
        [InlineData("../x.mp4")]
        [InlineData("Game/../../x.mp4")]
        [InlineData("Game\\..\\..\\x.mp4")]
        [InlineData("Game/./x.mp4")]
        [InlineData("..")]
        [InlineData("Game/..")]
        public void Parent_components_are_refused(string relative) {
            var inspector = new FakeInspector();
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveUiPath(Root, relative, inspector));
            Assert.Equal(PathRejection.Traversal, ex.Reason);
            Assert.Equal(0, inspector.Calls);
        }

        [Theory]
        [InlineData("%2e%2e/x.mp4")]
        [InlineData("%2E%2E%5Cx.mp4")]
        [InlineData("Game/%2e%2e/%2e%2e/x.mp4")]
        [InlineData("..%2fx.mp4")]
        [InlineData("%2e%2e%2f%2e%2e%2fx.mp4")]
        public void Url_encoded_traversal_is_refused_after_the_one_decoding(string encoded) {
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveUiPath(Root, encoded, new FakeInspector()));
            Assert.Equal(PathRejection.Traversal, ex.Reason);
        }

        [Fact]
        public void Double_encoding_is_a_file_name_and_stays_inside_the_root() {
            // decoded once it is the text "%2e%2e", a name like any other: the root is not left
            var guarded = MediaPathGuard.ResolveUiPath(Root, "%252e%252e/x-ses.mp4", new FakeInspector());
            Assert.StartsWith(Path.GetFullPath(Root) + Path.DirectorySeparatorChar, guarded.FullPath);
            Assert.Equal("%2e%2e/x-ses.mp4", guarded.Relative);
        }

        [Theory]
        [InlineData("/etc/passwd")]
        [InlineData("\\Windows\\win.ini")]
        [InlineData("\\\\server\\share\\x.mp4")]
        [InlineData("//server/share/x.mp4")]
        [InlineData("%2fetc%2fpasswd")]
        [InlineData("%5cWindows%5cwin.ini")]
        public void Absolute_paths_are_refused(string path) {
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveUiPath(Root, path, new FakeInspector()));
            Assert.Equal(PathRejection.Absolute, ex.Reason);
        }

        [Theory]
        [InlineData("C:\\Windows\\win.ini")]
        [InlineData("C:/Windows/win.ini")]
        [InlineData("c:x.mp4")]
        public void Drive_paths_are_refused_with_the_windows_rules(string path) {
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveUiPath(Root, path, new FakeInspector(), windows: true));
            Assert.Equal(PathRejection.Absolute, ex.Reason);
        }

        [Theory]
        [InlineData("Game/x-ses.mp4:stream")]
        [InlineData("Game/x-ses.mp4:hidden:$DATA")]
        [InlineData("Game:ads/x-ses.mp4")]
        [InlineData("Game/x-ses.mp4::$DATA")]
        public void Alternate_data_streams_are_refused_with_the_windows_rules(string path) {
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveUiPath(Root, path, new FakeInspector(), windows: true));
            Assert.Equal(PathRejection.AlternateStream, ex.Reason);
        }

        [Theory]
        [InlineData("CON")]
        [InlineData("Game/con")]
        [InlineData("Game/NUL.txt")]
        [InlineData("Game/aux.mp4")]
        [InlineData("Game/COM1")]
        [InlineData("Game/lpt9.tar.gz")]
        [InlineData("Game/COM\u00B9.mp4")]
        [InlineData("Game/CON .mp4")]
        [InlineData("Game/CONOUT$")]
        [InlineData("PRN/x-ses.mp4")]
        public void Reserved_device_names_are_refused_with_the_windows_rules(string path) {
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveUiPath(Root, path, new FakeInspector(), windows: true));
            Assert.Equal(PathRejection.ReservedName, ex.Reason);
        }

        [Theory]
        [InlineData("Game/x-ses.mp4.")]
        [InlineData("Game/x-ses.mp4 ")]
        [InlineData("Game./x-ses.mp4")]
        [InlineData("Game/...")]
        [InlineData("Game/a?b.mp4")]
        [InlineData("Game/a*b.mp4")]
        [InlineData("Game/a|b.mp4")]
        [InlineData("Game/a\"b.mp4")]
        [InlineData("Game/a<b.mp4")]
        public void Names_windows_would_rewrite_or_cannot_hold_are_refused_with_the_windows_rules(string path) {
            Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveUiPath(Root, path, new FakeInspector(), windows: true));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("Game//x.mp4")]
        [InlineData("Game/")]
        [InlineData("Game/x\0.mp4")]
        [InlineData("Game/x\n.mp4")]
        public void Empty_and_malformed_paths_are_refused(string path) {
            Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveOrThrow(Root, path, new FakeInspector()));
        }

        // ---- links

        [Fact]
        public void A_link_in_the_file_itself_is_refused() {
            var inspector = new FakeInspector();
            inspector.Links.Add(Path.GetFullPath(Path.Combine(Root, "Game", "x-ses.mp4")));
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveOrThrow(Root, "Game/x-ses.mp4", inspector));
            Assert.Equal(PathRejection.Link, ex.Reason);
        }

        [Fact]
        public void A_link_in_an_ancestor_directory_is_refused_even_when_the_file_is_plain() {
            var inspector = new FakeInspector();
            inspector.Links.Add(Path.GetFullPath(Path.Combine(Root, "Game")));
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveOrThrow(Root, "Game/Season/x-ses.mp4", inspector));
            Assert.Equal(PathRejection.Link, ex.Reason);
        }

        [Fact]
        public void A_link_in_a_middle_directory_is_refused() {
            var inspector = new FakeInspector();
            inspector.Links.Add(Path.GetFullPath(Path.Combine(Root, "Game", "Season")));
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveOrThrow(Root, "Game/Season/Part/x-ses.mp4", inspector));
            Assert.Equal(PathRejection.Link, ex.Reason);
        }

        [Fact]
        public void The_thumbs_directory_as_a_link_is_refused() {
            var inspector = new FakeInspector();
            inspector.Links.Add(Path.GetFullPath(Path.Combine(Root, "Game", ".thumbs")));
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveOrThrow(Root, "Game/.thumbs/x-ses.jpg", inspector));
            Assert.Equal(PathRejection.Link, ex.Reason);
        }

        [Fact]
        public void The_root_itself_may_be_a_link_the_user_chose_it() {
            var inspector = new FakeInspector();
            inspector.Links.Add(Path.GetFullPath(Root));
            var guarded = MediaPathGuard.ResolveOrThrow(Root, "Game/x-ses.mp4", inspector);
            Assert.EndsWith("x-ses.mp4", guarded.FullPath);
        }

        [Fact]
        public void A_component_that_cannot_be_inspected_is_not_trusted() {
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveOrThrow(Root, "Game/x-ses.mp4", new ThrowingInspector()));
            Assert.Equal(PathRejection.Unreadable, ex.Reason);
        }

        sealed class ThrowingInspector : IPathInspector {
            public PathEntryKind Inspect(string fullPath) => throw new UnauthorizedAccessException("denied");
        }

        [Fact]
        public void Revalidate_catches_a_link_put_in_the_way_after_the_path_was_resolved() {
            var inspector = new FakeInspector();
            var guarded = MediaPathGuard.ResolveOrThrow(Root, "Game/x-ses.mp4", inspector);
            inspector.Links.Add(Path.GetFullPath(Path.Combine(Root, "Game")));
            var ex = Assert.Throws<MediaPathException>(() => guarded.Revalidate());
            Assert.Equal(PathRejection.Link, ex.Reason);
        }

        [Fact]
        public void A_full_path_outside_the_root_is_refused() {
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveFull(Root, Path.Combine(Path.GetTempPath(), "elsewhere", "x-ses.mp4"), new FakeInspector()));
            Assert.Equal(PathRejection.OutsideRoot, ex.Reason);
            // a sibling whose name starts with the name of the root is not inside it
            ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveFull(Root, Root + "-other" + Path.DirectorySeparatorChar + "x-ses.mp4", new FakeInspector()));
            Assert.Equal(PathRejection.OutsideRoot, ex.Reason);
        }

        [Fact]
        public void A_full_path_with_parent_components_that_leaves_the_root_is_refused() {
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveFull(Root, Path.Combine(Root, "Game", "..", "..", "x-ses.mp4"), new FakeInspector()));
            Assert.Equal(PathRejection.OutsideRoot, ex.Reason);
        }

        // ---- the real disk: nothing outside the root changes

        string[] TryToDelete(GuardSandbox box, string relativeFromUi) {
            var before = box.Snapshot();
            try {
                var media = MediaPathGuard.ResolveUiPath(box.Root, relativeFromUi);
                MediaDeleter.Delete(media, DiskFileOps.Instance);
            }
            catch (MediaPathException) {
                // expected for the hostile paths
            }
            return before;
        }

        [Theory]
        [InlineData("..\\Outside\\precious-ses.mp4")]
        [InlineData("../Outside/precious-ses.mp4")]
        [InlineData("Game/../../Outside/precious-ses.mp4")]
        [InlineData("%2e%2e/Outside/precious-ses.mp4")]
        [InlineData("%2e%2e%5cOutside%5cprecious-ses.mp4")]
        [InlineData("..\\secret.txt")]
        public void Deleting_with_a_traversal_path_changes_nothing_outside_the_root(string hostile) {
            using var box = new GuardSandbox();
            var before = TryToDelete(box, hostile);
            Assert.Equal(before, box.Snapshot());
            Assert.True(File.Exists(Path.Combine(box.Root, "Game", "2026_01_01_10_00_00-ses.mp4")));
        }

        [Fact]
        public void Deleting_with_an_absolute_path_changes_nothing() {
            using var box = new GuardSandbox();
            var before = TryToDelete(box, Path.Combine(box.Outside, "precious-ses.mp4"));
            Assert.Equal(before, box.Snapshot());
            before = TryToDelete(box, Path.Combine(box.Base, "secret.txt"));
            Assert.Equal(before, box.Snapshot());
        }

        [Fact]
        public void Deleting_a_normal_session_removes_it_and_its_sidecars_and_nothing_else() {
            using var box = new GuardSandbox();
            var before = box.Snapshot();
            var media = MediaPathGuard.ResolveUiPath(box.Root, "Game\\2026_01_01_10_00_00-ses.mp4");
            MediaDeleter.Delete(media, DiskFileOps.Instance);
            Assert.False(File.Exists(Path.Combine(box.Root, "Game", "2026_01_01_10_00_00-ses.mp4")));
            Assert.False(File.Exists(Path.Combine(box.Root, "Game", ".thumbs", "2026_01_01_10_00_00-ses.jpg")));
            Assert.False(File.Exists(Path.Combine(box.Root, "Game", ".thumbs", "2026_01_01_10_00_00-ses.metadata")));
            Assert.Equal(before, box.Snapshot());
        }

        [Fact]
        public void A_name_with_wildcards_does_not_delete_its_neighbours() {
            // the old code looked the sidecars up with a search pattern built from the name
            if (OperatingSystem.IsWindows()) return; // '*' and '?' cannot be in a name on Windows; the rule above covers it
            using var box = new GuardSandbox();
            string star = Path.Combine(box.Root, "Game", "*-ses.mp4");
            File.WriteAllText(star, "video");
            string neighbour = Path.Combine(box.Root, "Game", ".thumbs", "other-ses.jpg");
            File.WriteAllText(neighbour, "keep");
            MediaDeleter.Delete(MediaPathGuard.ResolveOrThrow(box.Root, "Game/*-ses.mp4"), DiskFileOps.Instance);
            Assert.True(File.Exists(neighbour));
        }

        [RequiresJunctionFact]
public void A_junction_as_the_game_folder_is_refused_and_the_target_is_untouched() {
            using var box = new GuardSandbox();
            string link = Path.Combine(box.Root, "Linked");
            Assert.True(box.TryJunction(link, box.Outside), "the link could not be created");
            var before = box.Snapshot();
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveOrThrow(box.Root, "Linked/precious-ses.mp4"));
            Assert.Equal(PathRejection.Link, ex.Reason);
            TryToDelete(box, "Linked/precious-ses.mp4");
            Assert.Equal(before, box.Snapshot());
        }

        [RequiresJunctionFact]
public void A_junction_in_an_ancestor_of_a_deeper_file_is_refused() {
            using var box = new GuardSandbox();
            Directory.CreateDirectory(Path.Combine(box.Outside, "Deep"));
            File.WriteAllText(Path.Combine(box.Outside, "Deep", "deep-ses.mp4"), "outside");
            string link = Path.Combine(box.Root, "Game", "Season");
            Assert.True(box.TryJunction(link, box.Outside), "the link could not be created");
            var before = box.Snapshot();
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveOrThrow(box.Root, "Game/Season/Deep/deep-ses.mp4"));
            Assert.Equal(PathRejection.Link, ex.Reason);
            TryToDelete(box, "Game/Season/Deep/deep-ses.mp4");
            Assert.Equal(before, box.Snapshot());
        }

        [RequiresJunctionFact]
public void A_junction_as_the_thumbs_folder_keeps_the_sidecars_outside_but_deletes_the_video_inside() {
            using var box = new GuardSandbox();
            string game = Path.Combine(box.Root, "Linked");
            Directory.CreateDirectory(game);
            File.WriteAllText(Path.Combine(game, "2026_01_01_10_00_00-ses.mp4"), "video");
            Assert.True(box.TryJunction(Path.Combine(game, ".thumbs"), Path.Combine(box.Outside, ".thumbs")), "the link could not be created");
            var before = box.Snapshot();
            MediaDeleter.Delete(MediaPathGuard.ResolveOrThrow(box.Root, "Linked/2026_01_01_10_00_00-ses.mp4"), DiskFileOps.Instance);
            Assert.False(File.Exists(Path.Combine(game, "2026_01_01_10_00_00-ses.mp4")));
            // the thumbnail in the folder the junction points to has the same name as the session's: it must still be there
            Assert.Equal(before, box.Snapshot());
        }

        [RequiresSymlinkFact]
public void A_symbolic_link_to_a_file_is_refused_and_the_target_is_untouched() {
            using var box = new GuardSandbox();
            string link = Path.Combine(box.Root, "Game", "linked-ses.mp4");
            Assert.True(box.TrySymlink(link, Path.Combine(box.Outside, "precious-ses.mp4"), directory: false), "the link could not be created");
            var before = box.Snapshot();
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveOrThrow(box.Root, "Game/linked-ses.mp4"));
            Assert.Equal(PathRejection.Link, ex.Reason);
            TryToDelete(box, "Game/linked-ses.mp4");
            Assert.Equal(before, box.Snapshot());
            Assert.True(File.Exists(link) || new FileInfo(link).LinkTarget != null);
        }

        [RequiresSymlinkFact]
public void A_symbolic_link_to_a_directory_is_refused_and_the_target_is_untouched() {
            using var box = new GuardSandbox();
            string link = Path.Combine(box.Root, "SymLinked");
            Assert.True(box.TrySymlink(link, box.Outside, directory: true), "the link could not be created");
            var before = box.Snapshot();
            var ex = Assert.Throws<MediaPathException>(() => MediaPathGuard.ResolveOrThrow(box.Root, "SymLinked/precious-ses.mp4"));
            Assert.Equal(PathRejection.Link, ex.Reason);
            TryToDelete(box, "SymLinked/precious-ses.mp4");
            Assert.Equal(before, box.Snapshot());
        }

        [RequiresSymlinkFact]
public void A_dangling_symbolic_link_is_a_link_not_a_missing_file() {
            using var box = new GuardSandbox();
            string link = Path.Combine(box.Root, "Game", "dangling-ses.mp4");
            Assert.True(box.TrySymlink(link, Path.Combine(box.Outside, "not-there.mp4"), directory: false), "the link could not be created");
            Assert.Equal(PathEntryKind.Link, DiskPathInspector.Instance.Inspect(link));
        }

        [Fact]
        public void The_disk_inspector_tells_files_directories_and_missing_apart() {
            using var box = new GuardSandbox();
            Assert.Equal(PathEntryKind.File, DiskPathInspector.Instance.Inspect(Path.Combine(box.Root, "Game", "2026_01_01_10_00_00-ses.mp4")));
            Assert.Equal(PathEntryKind.Directory, DiskPathInspector.Instance.Inspect(Path.Combine(box.Root, "Game")));
            Assert.Equal(PathEntryKind.Missing, DiskPathInspector.Instance.Inspect(Path.Combine(box.Root, "Game", "nope.mp4")));
            Assert.Equal(PathEntryKind.Missing, DiskPathInspector.Instance.Inspect(Path.Combine(box.Root, "NoGame", "nope.mp4")));
        }

        [RequiresJunctionFact]
public void The_disk_inspector_sees_a_junction() {
            using var box = new GuardSandbox();
            string link = Path.Combine(box.Root, "Junction");
            Assert.True(box.TryJunction(link, box.Outside), "the link could not be created");
            Assert.Equal(PathEntryKind.Link, DiskPathInspector.Instance.Inspect(link));
        }

        // ---- the check is repeated right before the file is removed

        sealed class RecordingFs : IFileOps {
            public List<string> Deleted = new();
            public Action BeforeDelete;
            public bool Real = true;
            public bool Exists(string path) => File.Exists(path);
            public string ReadAllText(string path) => File.ReadAllText(path);
            public void WriteAllText(string path, string content) => File.WriteAllText(path, content);
            public void Move(string source, string destination, bool overwrite) => File.Move(source, destination, overwrite);
            public void Replace(string source, string destination) => File.Replace(source, destination, null);
            public void Copy(string source, string destination, bool overwrite) => File.Copy(source, destination, overwrite);
            public void Delete(string path) {
                BeforeDelete?.Invoke();
                Deleted.Add(path);
                if (Real) File.Delete(path);
            }
        }

        [RequiresJunctionFact]
public void A_junction_swapped_in_after_resolving_stops_the_deletion_before_anything_is_removed() {
            using var box = new GuardSandbox();
            var media = MediaPathGuard.ResolveOrThrow(box.Root, "Game/2026_01_01_10_00_00-ses.mp4");
            // between the resolution and the deletion the game folder is replaced by a junction to the outside folder
            string moved = Path.Combine(box.Root, "Game-moved");
            Directory.Move(Path.Combine(box.Root, "Game"), moved);
            Assert.True(box.TryJunction(Path.Combine(box.Root, "Game"), box.Outside), "the link could not be created");
            File.WriteAllText(Path.Combine(box.Outside, "2026_01_01_10_00_00-ses.mp4"), "outside video with the same name");
            var before = box.Snapshot();
            var fs = new RecordingFs();
            var ex = Assert.Throws<MediaPathException>(() => MediaDeleter.Delete(media, fs));
            Assert.Equal(PathRejection.Link, ex.Reason);
            Assert.Empty(fs.Deleted);
            Assert.Equal(before, box.Snapshot());
        }

        [Fact]
        public void The_deletion_goes_through_the_guard_again_for_every_file_with_a_fake_disk() {
            var inspector = new FakeInspector();
            var media = MediaPathGuard.ResolveOrThrow(Root, "Game/x-ses.mp4", inspector);
            int callsAfterResolve = inspector.Calls;
            var fs = new RecordingFs { Real = false };
            // the files are not there (nothing to delete) but the video is revalidated all the same
            MediaDeleter.Delete(media, fs);
            Assert.True(inspector.Calls > callsAfterResolve);
            Assert.Single(fs.Deleted);
        }
    }
}
