using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace RePlays.Tests {
    // an in-memory disk that can be made to fail where the real one fails
    sealed class MemoryFs : IFileOps {
        public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FailCopyTo { get; } = new();
        public bool FailWrites;
        public bool FailReplaceAndMove;
        public List<string> Deleted { get; } = new();

        public bool Exists(string path) => Files.ContainsKey(path);
        public string ReadAllText(string path) => Files.TryGetValue(path, out var v) ? v : throw new FileNotFoundException(path);
        public void WriteAllText(string path, string content) {
            if (FailWrites) throw new IOException("disk full");
            Files[path] = content;
        }
        public void Move(string source, string destination, bool overwrite) {
            if (FailReplaceAndMove) throw new IOException("cannot rename");
            if (!overwrite && Files.ContainsKey(destination)) throw new IOException("exists");
            Files[destination] = Files[source];
            Files.Remove(source);
        }
        public void Replace(string source, string destination) {
            if (FailReplaceAndMove) throw new IOException("cannot replace");
            Files[destination] = Files[source];
            Files.Remove(source);
        }
        public void Copy(string source, string destination, bool overwrite) {
            if (FailCopyTo.Contains(destination)) throw new IOException("cannot copy");
            if (!overwrite && Files.ContainsKey(destination)) throw new IOException("exists");
            Files[destination] = Files[source];
        }
        public void Delete(string path) {
            Deleted.Add(path);
            Files.Remove(path);
        }
    }

    public class SidecarFilesTests {
        const string Path1 = "/plays/Game/.thumbs/x-ses.metadata";
        const string Good = "{\"duration\":12.5}";

        static bool IsValid(string text) {
            try {
                return JsonSerializer.Deserialize<Dictionary<string, object>>(text) != null;
            }
            catch (JsonException) {
                return false;
            }
        }

        // ---- reading never deletes

        [Theory]
        [InlineData("{not json")]
        [InlineData("")]
        [InlineData("null")]
        [InlineData("[1,2")]
        public void Reading_an_invalid_sidecar_returns_nothing_and_leaves_the_file_exactly_as_it_was(string content) {
            var fs = new MemoryFs();
            fs.Files[Path1] = content;
            var logs = new List<string>();
            var value = SidecarFiles.Read(fs, Path1, text => JsonSerializer.Deserialize<Dictionary<string, object>>(text), logs.Add);
            Assert.Null(value);
            Assert.Equal(content, fs.Files[Path1]);
            Assert.Empty(fs.Deleted);
            Assert.Single(fs.Files);
        }

        [Fact]
        public void Reading_a_valid_sidecar_returns_it() {
            var fs = new MemoryFs();
            fs.Files[Path1] = Good;
            var value = SidecarFiles.Read(fs, Path1, text => JsonSerializer.Deserialize<Dictionary<string, object>>(text));
            Assert.NotNull(value);
            Assert.Equal(Good, fs.Files[Path1]);
        }

        [Fact]
        public void Reading_a_missing_sidecar_returns_nothing_and_creates_nothing() {
            var fs = new MemoryFs();
            Assert.Null(SidecarFiles.Read(fs, Path1, text => JsonSerializer.Deserialize<Dictionary<string, object>>(text)));
            Assert.Empty(fs.Files);
        }

        // ---- replacing keeps the bytes first

        [Fact]
        public void An_invalid_sidecar_is_copied_aside_and_then_replaced() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{broken";
            Assert.True(SidecarFiles.Write(fs, Path1, Good, IsValid));
            Assert.Equal(Good, fs.Files[Path1]);
            Assert.Equal("{broken", fs.Files[Path1 + ".corrupt"]);
            Assert.Empty(fs.Deleted.Where(d => d == Path1 + ".corrupt"));
        }

        [Fact]
        public void When_the_copy_fails_the_invalid_sidecar_is_not_replaced() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{broken";
            fs.FailCopyTo.Add(Path1 + ".corrupt");
            var logs = new List<string>();
            Assert.False(SidecarFiles.Write(fs, Path1, Good, IsValid, logs.Add));
            Assert.Equal("{broken", fs.Files[Path1]);
            Assert.DoesNotContain(fs.Files.Keys, k => k.EndsWith(".tmp"));
            Assert.NotEmpty(logs);
        }

        [Fact]
        public void A_second_invalid_content_does_not_overwrite_the_first_preserved_copy() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{first";
            Assert.True(SidecarFiles.Write(fs, Path1, Good, IsValid));
            fs.Files[Path1] = "{second";
            Assert.True(SidecarFiles.Write(fs, Path1, Good, IsValid));
            Assert.Equal("{first", fs.Files[Path1 + ".corrupt"]);
            Assert.Equal("{second", fs.Files[Path1 + ".corrupt.1"]);
        }

        [Fact]
        public void The_same_invalid_content_is_not_copied_twice() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{same";
            Assert.True(SidecarFiles.Write(fs, Path1, Good, IsValid));
            fs.Files[Path1] = "{same";
            Assert.True(SidecarFiles.Write(fs, Path1, Good, IsValid));
            Assert.Equal("{same", fs.Files[Path1 + ".corrupt"]);
            Assert.False(fs.Files.ContainsKey(Path1 + ".corrupt.1"));
        }

        [Fact]
        public void A_valid_sidecar_is_replaced_without_a_copy() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{\"duration\":1}";
            Assert.True(SidecarFiles.Write(fs, Path1, Good, IsValid));
            Assert.Equal(Good, fs.Files[Path1]);
            Assert.False(fs.Files.ContainsKey(Path1 + ".corrupt"));
        }

        [Fact]
        public void A_missing_sidecar_is_written_without_a_copy() {
            var fs = new MemoryFs();
            Assert.True(SidecarFiles.Write(fs, Path1, Good, IsValid));
            Assert.Equal(Good, fs.Files[Path1]);
            Assert.Single(fs.Files);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void An_empty_sidecar_is_kept_too_before_it_is_replaced(string content) {
            var fs = new MemoryFs();
            fs.Files[Path1] = content;
            Assert.True(SidecarFiles.Write(fs, Path1, Good, IsValid));
            Assert.Equal(Good, fs.Files[Path1]);
            Assert.Equal(content, fs.Files[Path1 + ".corrupt"]);
        }

        [Fact]
        public void An_empty_sidecar_that_cannot_be_kept_is_not_replaced() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "";
            fs.FailCopyTo.Add(Path1 + ".corrupt");
            Assert.False(SidecarFiles.Write(fs, Path1, Good, IsValid));
            Assert.Equal("", fs.Files[Path1]);
        }

        // ---- the write is atomic

        [Fact]
        public void A_failed_write_leaves_the_previous_sidecar_whole_and_no_temporary_file() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{\"duration\":1}";
            fs.FailWrites = true;
            Assert.False(SidecarFiles.Write(fs, Path1, Good, IsValid));
            Assert.Equal("{\"duration\":1}", fs.Files[Path1]);
            Assert.Single(fs.Files);
        }

        [Fact]
        public void A_failed_swap_leaves_the_previous_sidecar_whole_and_cleans_the_temporary_file() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{\"duration\":1}";
            fs.FailReplaceAndMove = true;
            Assert.False(SidecarFiles.Write(fs, Path1, Good, IsValid));
            Assert.Equal("{\"duration\":1}", fs.Files[Path1]);
            Assert.Single(fs.Files);
        }

        [Fact]
        public void A_failed_swap_of_an_invalid_sidecar_leaves_it_and_its_copy() {
            var fs = new MemoryFs();
            fs.Files[Path1] = "{broken";
            fs.FailReplaceAndMove = true;
            Assert.False(SidecarFiles.Write(fs, Path1, Good, IsValid));
            Assert.Equal("{broken", fs.Files[Path1]);
            Assert.Equal("{broken", fs.Files[Path1 + ".corrupt"]);
        }

        // ---- on the real disk

        [Fact]
        public void On_the_real_disk_the_bytes_of_an_unreadable_sidecar_survive_the_replacement() {
            string dir = Path.Combine(Path.GetTempPath(), "replays-sidecar-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                string path = Path.Combine(dir, "x-ses.metadata");
                // bytes that are not text at all
                byte[] garbage = [0xFF, 0xFE, 0x00, 0x7B, 0x80, 0x81];
                File.WriteAllBytes(path, garbage);
                Assert.True(SidecarFiles.Write(DiskFileOps.Instance, path, Good, IsValid));
                Assert.Equal(Good, File.ReadAllText(path));
                Assert.Equal(garbage, File.ReadAllBytes(path + ".corrupt"));
                Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            }
            finally {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void On_the_real_disk_reading_an_invalid_sidecar_keeps_its_bytes_and_its_timestamps_untouched() {
            string dir = Path.Combine(Path.GetTempPath(), "replays-sidecar-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                string path = Path.Combine(dir, "x-ses.metadata");
                File.WriteAllText(path, "{oops", new UTF8Encoding(false));
                var before = File.GetLastWriteTimeUtc(path);
                Assert.Null(SidecarFiles.Read(DiskFileOps.Instance, path, text => JsonSerializer.Deserialize<Dictionary<string, object>>(text)));
                Assert.Equal("{oops", File.ReadAllText(path));
                Assert.Equal(before, File.GetLastWriteTimeUtc(path));
                Assert.Single(Directory.GetFiles(dir));
            }
            finally {
                Directory.Delete(dir, true);
            }
        }
    }
}
