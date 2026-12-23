using RePlays.Capture;
using RePlays.Library;
using System;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    // the points of the review of E3.0
    public class Review30Tests {
        static bool IsValid(string text) => text.StartsWith("{") && text.EndsWith("}");

        // ---- sidecar writes through a .thumbs that is a link

        [RequiresJunctionFact]
        public void A_thumbs_junction_to_outside_stops_the_sidecar_write_and_touches_nothing_outside() {
            using var box = new GuardSandbox();
            string game = Path.Combine(box.Root, "Game2");
            Directory.CreateDirectory(game);
            Assert.True(box.TryJunction(Path.Combine(game, ".thumbs"), Path.Combine(box.Outside, ".thumbs")));
            // an unreadable sidecar already there outside: it must not be copied, replaced or touched
            File.WriteAllText(Path.Combine(box.Outside, ".thumbs", "v-ses.metadata"), "{broken");
            var before = box.Snapshot();

            bool written = GuardedSidecar.Write(box.Root, Path.Combine(game, ".thumbs", "v-ses.metadata"), "{\"duration\":1}", IsValid);
            Assert.False(written);
            Assert.Equal(before, box.Snapshot());
            Assert.Empty(Directory.GetFiles(Path.Combine(box.Outside, ".thumbs"), "*.corrupt*"));
            Assert.Empty(Directory.GetFiles(Path.Combine(box.Outside, ".thumbs"), "*.tmp"));
        }

        [RequiresJunctionFact]
        public void Creating_the_thumbs_folder_is_refused_when_the_game_folder_is_a_junction() {
            using var box = new GuardSandbox();
            Assert.True(box.TryJunction(Path.Combine(box.Root, "Linked"), box.Outside));
            Directory.Delete(Path.Combine(box.Outside, ".thumbs"), true);
            var before = box.Snapshot();
            Assert.False(GuardedSidecar.EnsureDirectory(box.Root, Path.Combine(box.Root, "Linked", ".thumbs")));
            Assert.False(Directory.Exists(Path.Combine(box.Outside, ".thumbs")));
            Assert.Equal(before, box.Snapshot());
        }

        [Fact]
        public void A_normal_sidecar_is_written_and_the_folder_is_made() {
            using var box = new GuardSandbox();
            string path = Path.Combine(box.Root, "NewGame", ".thumbs", "v-ses.metadata");
            Assert.True(GuardedSidecar.Write(box.Root, path, "{\"duration\":1}", IsValid));
            Assert.Equal("{\"duration\":1}", File.ReadAllText(path));
        }

        [Fact]
        public void A_sidecar_outside_the_root_is_not_written() {
            using var box = new GuardSandbox();
            string path = Path.Combine(box.Outside, ".thumbs", "new.metadata");
            Assert.False(GuardedSidecar.Write(box.Root, path, "{}", IsValid));
            Assert.False(File.Exists(path));
        }

        [Fact]
        public void A_link_that_appears_after_the_sidecar_was_resolved_is_caught_by_the_second_check() {
            var inspector = new FakeInspector();
            string root = Path.Combine(Path.GetTempPath(), "replays-fake-root");
            string sidecar = Path.Combine(root, "Game", ".thumbs", "v.metadata");
            Assert.True(GuardedSidecar.TryResolve(root, sidecar, out var guarded, null, inspector));
            inspector.Links.Add(Path.GetFullPath(Path.Combine(root, "Game", ".thumbs")));
            Assert.Throws<MediaPathException>(() => guarded.Revalidate());
        }

        // ---- every reparse point is refused

        [Theory]
        [InlineData(FileAttributes.Normal, false, PathEntryKind.File)]
        [InlineData(FileAttributes.Directory, false, PathEntryKind.Directory)]
        [InlineData(FileAttributes.Archive | FileAttributes.ReparsePoint, false, PathEntryKind.Link)] // a file reparse point with no link target
        [InlineData(FileAttributes.Directory | FileAttributes.ReparsePoint, false, PathEntryKind.Link)]
        [InlineData(FileAttributes.Normal, true, PathEntryKind.Link)]
        [InlineData(FileAttributes.Directory, true, PathEntryKind.Link)]
        public void The_disk_inspector_classifies_by_target_and_by_any_reparse_point(FileAttributes attributes, bool target, PathEntryKind expected) {
            Assert.Equal(expected, DiskPathInspector.Classify(attributes, target));
        }

        // ---- the swap after a compression

        [RequiresJunctionFact]
        public void A_link_put_in_an_ancestor_after_the_paths_were_captured_stops_the_replacement() {
            using var box = new GuardSandbox();
            var original = MediaPathGuard.ResolveOrThrow(box.Root, "Game/2026_01_01_10_00_00-ses.mp4");
            File.WriteAllText(Path.Combine(box.Root, "Game", "2026_01_01_10_00_00-ses-compressed.mp4"), "small");
            var compressed = MediaPathGuard.ResolveOrThrow(box.Root, "Game/2026_01_01_10_00_00-ses-compressed.mp4");
            // the game folder is replaced by a junction to the outside folder, which has files of the same names
            Directory.Move(Path.Combine(box.Root, "Game"), Path.Combine(box.Root, "Game-moved"));
            Assert.True(box.TryJunction(Path.Combine(box.Root, "Game"), box.Outside));
            File.WriteAllText(Path.Combine(box.Outside, "2026_01_01_10_00_00-ses.mp4"), "outside original");
            File.WriteAllText(Path.Combine(box.Outside, "2026_01_01_10_00_00-ses-compressed.mp4"), "outside compressed");
            var before = box.Snapshot();

            Assert.Throws<MediaPathException>(() => MediaReplacer.Replace(original, compressed, DiskFileOps.Instance));
            Assert.Equal(before, box.Snapshot());
        }

        [Fact]
        public void The_destination_is_checked_not_only_the_source() {
            var destinationInspector = new FakeInspector();
            string root = Path.Combine(Path.GetTempPath(), "replays-fake-root2");
            var original = MediaPathGuard.ResolveOrThrow(root, "A/x-ses.mp4", destinationInspector);
            var compressed = MediaPathGuard.ResolveOrThrow(root, "B/x-ses-compressed.mp4", new FakeInspector());
            // a link appears only on the way to the destination
            destinationInspector.Links.Add(Path.GetFullPath(Path.Combine(root, "A")));
            var fs = new MemoryFs();
            Assert.Throws<MediaPathException>(() => MediaReplacer.Replace(original, compressed, fs));
            Assert.Empty(fs.Files);
        }

        [Fact]
        public void When_the_move_fails_the_original_is_still_there() {
            using var box = new GuardSandbox();
            string originalPath = Path.Combine(box.Root, "Game", "2026_01_01_10_00_00-ses.mp4");
            File.WriteAllText(Path.Combine(box.Root, "Game", "2026_01_01_10_00_00-ses-compressed.mp4"), "small");
            var original = MediaPathGuard.ResolveOrThrow(box.Root, "Game/2026_01_01_10_00_00-ses.mp4");
            var compressed = MediaPathGuard.ResolveOrThrow(box.Root, "Game/2026_01_01_10_00_00-ses-compressed.mp4");
            Assert.Throws<IOException>(() => MediaReplacer.Replace(original, compressed, new MoveFails()));
            Assert.Equal("video", File.ReadAllText(originalPath));
        }

        [Fact]
        public void A_replacement_replaces() {
            using var box = new GuardSandbox();
            string originalPath = Path.Combine(box.Root, "Game", "2026_01_01_10_00_00-ses.mp4");
            string compressedPath = Path.Combine(box.Root, "Game", "2026_01_01_10_00_00-ses-compressed.mp4");
            File.WriteAllText(compressedPath, "small");
            MediaReplacer.Replace(MediaPathGuard.ResolveOrThrow(box.Root, "Game/2026_01_01_10_00_00-ses.mp4"),
                MediaPathGuard.ResolveOrThrow(box.Root, "Game/2026_01_01_10_00_00-ses-compressed.mp4"), DiskFileOps.Instance);
            Assert.Equal("small", File.ReadAllText(originalPath));
            Assert.False(File.Exists(compressedPath));
        }

        sealed class MoveFails : IFileOps {
            public bool Exists(string path) => File.Exists(path);
            public string ReadAllText(string path) => File.ReadAllText(path);
            public void WriteAllText(string path, string content) => throw new IOException();
            public void Move(string source, string destination, bool overwrite) => throw new IOException("in use");
            public void Replace(string source, string destination) => throw new IOException();
            public void Copy(string source, string destination, bool overwrite) => throw new IOException();
            public void Delete(string path) => throw new IOException();
        }
    }
}
