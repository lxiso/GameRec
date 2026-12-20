using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Xunit;

namespace RePlays.Tests {
    sealed class FakeImportProbe : IImportProbe {
        public Func<string, ImportProbeResult> Answer { get; set; } = _ => new ImportProbeResult { Outcome = ProbeOutcome.Ok, DurationSec = 90, Fps = 60, HasVideo = true };
        public List<string> Calls { get; } = new();
        // what the world looked like when it was asked
        public Action<string> OnProbe { get; set; }
        public ImportProbeResult Probe(string fullPath, CancellationToken cancel) {
            Calls.Add(fullPath);
            OnProbe?.Invoke(fullPath);
            return Answer(fullPath);
        }
    }

    sealed class FakeVolume : IVolumeProbe {
        public VolumeInfo Info { get; set; } = new() { Known = true, TotalBytes = 1L << 40, FreeBytes = 1L << 39 };
        public VolumeInfo Of(string path) => Info;
    }

    // the disk, with places to make things happen in the middle of a read or a copy
    class HookFiles : DiskImportFiles {
        public HashSet<string> CannotOpen { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Links { get; } = new(StringComparer.OrdinalIgnoreCase);
        // called after n chunks of a source were read: the source may be touched, the recorder may start, the user may cancel
        public Action<string, int> AfterRead { get; set; }
        // a disk that fills up: the destination fails after this many bytes (for the first copy only when OnlyFirst)
        public long FailWritingAfter { get; set; } = -1;
        public bool OnlyFirst { get; set; } = true;
        int failures;
        public Action<string> OnStat { get; set; }
        public Action<string> OnCreateDirectory { get; set; }

        public override void CreateDirectory(string fullPath) {
            OnCreateDirectory?.Invoke(fullPath);
            base.CreateDirectory(fullPath);
        }

        public override ImportStat Stat(string fullPath) {
            OnStat?.Invoke(fullPath);
            if (Links.Contains(fullPath)) return new ImportStat { Kind = ImportEntryKind.Link };
            return base.Stat(fullPath);
        }

        public override IReadOnlyList<ImportDirEntry> List(string directory) {
            var entries = base.List(directory);
            foreach (var entry in entries) if (Links.Contains(Path.Combine(directory, entry.Name))) entry.Kind = ImportEntryKind.Link;
            return entries;
        }

        public override Stream OpenRead(string fullPath) {
            if (CannotOpen.Contains(fullPath)) throw new UnauthorizedAccessException("access denied: " + fullPath);
            var stream = base.OpenRead(fullPath);
            return AfterRead == null ? stream : new ReadHook(stream, count => AfterRead(fullPath, count));
        }

        public override Stream CreateNew(string fullPath) {
            var stream = base.CreateNew(fullPath);
            if (FailWritingAfter < 0 || (OnlyFirst && failures > 0)) return stream;
            failures++;
            return new FullDisk(stream, FailWritingAfter);
        }

        sealed class ReadHook : Stream {
            readonly Stream inner;
            readonly Action<int> after;
            int reads;
            public ReadHook(Stream inner, Action<int> after) { this.inner = inner; this.after = after; }
            public override int Read(byte[] buffer, int offset, int count) {
                int n = inner.Read(buffer, offset, count);
                if (n > 0) after(++reads);
                return n;
            }
            public override bool CanRead => inner.CanRead;
            public override bool CanSeek => inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => inner.Position = value; }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing) {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }

        sealed class FullDisk : Stream {
            readonly Stream inner;
            readonly long limit;
            long written;
            public FullDisk(Stream inner, long limit) { this.inner = inner; this.limit = limit; }
            public override void Write(byte[] buffer, int offset, int count) {
                if (written + count > limit) throw new IOException("There is not enough space on the disk.");
                inner.Write(buffer, offset, count);
                written += count;
            }
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => written;
            public override long Position { get => written; set => throw new NotSupportedException(); }
            public override void Flush() => inner.Flush();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            protected override void Dispose(bool disposing) {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }

    // the disk as the link rules see it, with folders that can be made links at any moment
    sealed class ImportInspector : IPathInspector {
        public HashSet<string> Links { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Looked { get; } = new();
        public PathEntryKind Inspect(string fullPath) {
            Looked.Add(fullPath);
            return Links.Contains(fullPath) ? PathEntryKind.Link : DiskPathInspector.Instance.Inspect(fullPath);
        }
    }

    // a file layer that says what it was asked to change
    sealed class ImportSpyFs : IFileOps {
        readonly IFileOps disk = DiskFileOps.Instance;
        public List<string> Changes { get; } = new();
        public bool Exists(string path) => disk.Exists(path);
        public string ReadAllText(string path) => disk.ReadAllText(path);
        public void WriteAllText(string path, string content) { Changes.Add("write " + path); disk.WriteAllText(path, content); }
        public void Move(string source, string destination, bool overwrite) { Changes.Add("move " + source + " -> " + destination); disk.Move(source, destination, overwrite); }
        public void Replace(string source, string destination) { Changes.Add("replace " + destination); disk.Replace(source, destination); }
        public void Copy(string source, string destination, bool overwrite) { Changes.Add("copy " + destination); disk.Copy(source, destination, overwrite); }
        public void Delete(string path) { Changes.Add("delete " + path); disk.Delete(path); }
    }

    sealed class ImportEnv : IDisposable {
        public string Base { get; } = Path.Combine(Path.GetTempPath(), "replays-import-" + Guid.NewGuid().ToString("N"));
        public string Lib => Path.Combine(Base, "Plays");
        public string Src => Path.Combine(Base, "Capturas");
        public string Cfg => Path.Combine(Base, "cfg", "library");
        public JsonJournalStore Store { get; }
        public FakeImportProbe Probe { get; } = new();
        public FakeVolume Volume { get; } = new();
        public HookFiles Files { get; } = new();
        public ImportInspector Inspector { get; } = new();
        public ImportSpyFs Spy { get; } = new();
        public ImportServices Services { get; }
        public ImportService Import { get; }
        public ImportSettings Settings { get; } = new();
        public volatile bool Recording;
        public string Recorded;
        public List<string> Log { get; } = new();
        public int Waits;
        public Action<int> OnWait;
        public DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

        public ImportEnv() {
            Directory.CreateDirectory(Lib);
            Directory.CreateDirectory(Src);
            Store = new JsonJournalStore(Cfg);
            Store.Load();
            Store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "main", Kind = RootKind.Library, Path = Lib }));
            Services = new ImportServices {
                Files = Files,
                Inspector = Inspector,
                FileOps = Spy,
                Probe = Probe,
                Volumes = Volume,
                LibraryFolder = () => Lib,
                Settings = () => Settings,
                IsRecording = () => Recording,
                IsBeingRecorded = path => Recorded != null && string.Equals(path, Recorded, StringComparison.OrdinalIgnoreCase),
                Clock = () => Now,
                Zone = TimeZoneInfo.Utc,
                Log = line => { lock (Log) Log.Add(line); },
                Wait = (time, cancel) => {
                    cancel.ThrowIfCancellationRequested();
                    Waits++;
                    OnWait?.Invoke(Waits);
                },
                CopyChunk = 4096,
            };
            Import = new ImportService(Store, Services);
        }

        // bytes that depend on the seed, so that two files are the same only when they are meant to be
        public string Put(string folder, string name, int size, int seed = 1) {
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, name);
            var bytes = new byte[size];
            for (int i = 0; i < size; i++) bytes[i] = (byte)((i * 31 + seed * 7) % 251);
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, new DateTime(2026, 11, 5, 8, 30, 0, DateTimeKind.Utc));
            File.SetCreationTimeUtc(path, new DateTime(2026, 11, 5, 8, 30, 0, DateTimeKind.Utc));
            return path;
        }

        public ImportCommitRequest Commit(ImportMode mode, params string[] paths) => new() {
            Mode = mode,
            Rows = paths.Select(p => new ImportCommitRow { Path = p, Game = "Valorant" }).ToList(),
        };

        // what is in a folder, to the byte and to the date: two of these are equal when nothing there was touched
        public static string Snapshot(string folder) {
            var text = new StringBuilder();
            foreach (string entry in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories).OrderBy(e => e, StringComparer.Ordinal)) {
                string rel = Path.GetRelativePath(folder, entry);
                if (Directory.Exists(entry)) text.Append("D ").Append(rel).Append('\n');
                else {
                    var info = new FileInfo(entry);
                    text.Append("F ").Append(rel).Append(' ').Append(info.Length).Append(' ').Append(info.LastWriteTimeUtc.Ticks).Append(' ')
                        .Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry)))).Append('\n');
                }
            }
            return text.ToString();
        }

        public static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

        // the file the journal is written to becomes a folder: every write to it fails
        public void BreakJournal() {
            string journal = Path.Combine(Cfg, JsonJournalStore.JournalName);
            if (File.Exists(journal)) File.Delete(journal);
            Directory.CreateDirectory(journal);
        }

        public IEnumerable<string> Parts() => Directory.Exists(Lib) ? Directory.EnumerateFiles(Lib, "*.part", SearchOption.AllDirectories) : [];

        public void Dispose() {
            try { Directory.Delete(Base, true); } catch (Exception) { }
        }
    }

    public class ImportPreviewTests {
        [Fact]
        public void The_preview_looks_at_the_extension_the_kind_of_file_and_the_size() {
            using var env = new ImportEnv();
            string good = env.Put(env.Src, "clip one.mp4", 5000);
            string text = env.Put(env.Src, "notes.txt", 100);
            string empty = Path.Combine(env.Src, "empty.mkv");
            File.WriteAllBytes(empty, []);
            string upper = env.Put(env.Src, "Upper.MP4", 300);
            string missing = Path.Combine(env.Src, "gone.mp4");

            var plan = env.Import.Preview(new ImportPreviewRequest { Paths = [good, text, empty, upper, missing] });

            var byName = plan.Rows.ToDictionary(r => r.FileName);
            Assert.Equal(ImportRowStatus.Ready, byName["clip one.mp4"].Status);
            Assert.Equal(ImportRejection.Extension, byName["notes.txt"].Rejection);
            Assert.Equal(ImportRejection.ZeroSize, byName["empty.mkv"].Rejection);
            // the extension is read without regard to the case: the recorders of others write ".MP4"
            Assert.Equal(ImportRowStatus.Ready, byName["Upper.MP4"].Status);
            // a file that is not there is not one
            Assert.Equal(ImportRejection.NotFound, byName["gone.mp4"].Rejection);
            Assert.Equal(2, plan.Ready);
            Assert.Equal(3, plan.Rejected);
        }

        [Fact]
        public void The_preview_suggests_the_game_the_title_and_the_date_and_does_not_touch_the_source() {
            using var env = new ImportEnv();
            string path = env.Put(Path.Combine(env.Src, "Counter-Strike 2"), "2025_03_04_21_10_09-replay.mkv", 2000);
            string before = ImportEnv.Snapshot(env.Src);

            var plan = env.Import.Preview(new ImportPreviewRequest { Paths = [path] });

            var row = Assert.Single(plan.Rows);
            Assert.Equal("Counter-Strike 2", row.SuggestedGame);
            Assert.Equal("2025_03_04_21_10_09-replay", row.SuggestedTitle);
            // the date in the name, read in the zone of the services (UTC here)
            Assert.Equal(new DateTime(2025, 3, 4, 21, 10, 9, DateTimeKind.Utc), row.CapturedAtUtc);
            Assert.Equal(before, ImportEnv.Snapshot(env.Src));

            var fixedGame = env.Import.Preview(new ImportPreviewRequest { Paths = [path], GameFrom = "fixed", FixedGame = "Minecraft" });
            Assert.Equal("Minecraft", fixedGame.Rows[0].SuggestedGame);
            var none = env.Import.Preview(new ImportPreviewRequest { Paths = [path], GameFrom = "unassigned" });
            Assert.Equal(ImportService.NoGame, none.Rows[0].SuggestedGame);
        }

        [Fact]
        public void A_file_without_a_date_in_its_name_gets_the_one_of_the_file() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "match.mp4", 1000);
            var row = Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [path] }).Rows);
            Assert.Equal(new DateTime(2026, 11, 5, 8, 30, 0, DateTimeKind.Utc), row.CapturedAtUtc);
        }

        [Fact]
        public void A_folder_gives_its_videos_and_the_subfolders_only_when_asked_and_never_through_a_link() {
            using var env = new ImportEnv();
            string top = env.Put(env.Src, "top.mp4", 1000, 1);
            env.Put(env.Src, "readme.txt", 10);
            string deep = env.Put(Path.Combine(env.Src, "sub"), "deep.mkv", 1000, 2);
            string hidden = env.Put(Path.Combine(env.Src, ".thumbs"), "x.mp4", 1000, 3);
            string linkedTarget = env.Put(Path.Combine(env.Base, "Elsewhere"), "away.mp4", 1000, 4);
            // a link as a name in the folder: the layer says it is one
            env.Put(env.Src, "shortcut.mp4", 1000, 5);
            env.Files.Links.Add(Path.Combine(env.Src, "shortcut.mp4"));

            var flat = env.Import.Preview(new ImportPreviewRequest { Paths = [env.Src] });
            Assert.Equal([top], flat.Rows.Select(r => r.Path).ToArray());

            var nested = env.Import.Preview(new ImportPreviewRequest { Paths = [env.Src], IncludeSubfolders = true });
            Assert.Equal(new[] { deep, top }.OrderBy(p => p).ToArray(), nested.Rows.Select(r => r.Path).OrderBy(p => p).ToArray());
            Assert.DoesNotContain(nested.Rows, r => r.Path == hidden || r.Path == linkedTarget || r.FileName == "shortcut.mp4");
        }

        [RequiresJunctionFact]
        public void A_junction_in_a_folder_is_not_followed_and_is_refused_as_a_path() {
            using var env = new ImportEnv();
            string outside = Path.Combine(env.Base, "Elsewhere");
            env.Put(outside, "away.mp4", 1000);
            string link = Path.Combine(env.Src, "Linked");
            var p = Process.Start(new ProcessStartInfo("cmd.exe") {
                ArgumentList = { "/c", "mklink", "/J", link, outside },
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);

            var plan = env.Import.Preview(new ImportPreviewRequest { Paths = [env.Src], IncludeSubfolders = true });
            Assert.Empty(plan.Rows);
            // given as the path itself, a link to a folder is refused, not read as a folder
            var direct = env.Import.Preview(new ImportPreviewRequest { Paths = [link], IncludeSubfolders = true });
            Assert.Equal(ImportRejection.Link, Assert.Single(direct.Rows).Rejection);
            Assert.True(File.Exists(Path.Combine(outside, "away.mp4")));
        }

        [RequiresSymlinkFact]
        public void A_symbolic_link_to_a_file_is_refused() {
            using var env = new ImportEnv();
            string target = env.Put(Path.Combine(env.Base, "Elsewhere"), "real.mp4", 1000);
            string link = Path.Combine(env.Src, "link.mp4");
            File.CreateSymbolicLink(link, target);
            var row = Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [link] }).Rows);
            Assert.Equal(ImportRejection.Link, row.Rejection);
            var report = env.Import.Commit(env.Commit(ImportMode.Reference, link));
            Assert.Equal(ImportOutcome.Failed, report.Items[0].Outcome);
            Assert.Equal("Link", report.Items[0].Code);
            Assert.Empty(env.Store.Items);
        }

        [Fact]
        public void A_path_that_the_system_says_is_a_link_is_refused_in_the_preview_and_in_the_commit() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "maybe.mp4", 1000);
            env.Files.Links.Add(path);
            Assert.Equal(ImportRejection.Link, Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [path] }).Rows).Rejection);
            var report = env.Import.Commit(env.Commit(ImportMode.Reference, path));
            Assert.Equal("Link", report.Items[0].Code);
            Assert.Empty(env.Store.Items);
            Assert.Empty(env.Probe.Calls);
        }

        [Fact]
        public void Paths_from_the_interface_are_looked_at_again_by_the_host() {
            using var env = new ImportEnv();
            string inside = env.Put(Path.Combine(env.Lib, "Valorant"), "2026_01_01_10_00_00-ses.mp4", 1000);
            string dir = Path.Combine(env.Src, "a.mp4");
            Directory.CreateDirectory(dir);
            var paths = new List<string> { "", "relative/x.mp4", "..\\x.mp4", "%2e%2e/x.mp4", Path.Combine(env.Src, "..", "Capturas", "x.mp4"), "x\0y.mp4", dir, inside };
            if (OperatingSystem.IsWindows()) {
                paths.Add(Path.Combine(env.Src, "CON.mp4"));
                paths.Add(Path.Combine(env.Src, "a.mp4:hidden"));
                paths.Add(@"\\.\C:\x.mp4");
            }

            var report = env.Import.Commit(env.Commit(ImportMode.Reference, paths.ToArray()));

            Assert.Equal(paths.Count, report.Failed);
            Assert.Equal(0, report.Imported);
            Assert.Contains(report.Items, i => i.Path == inside && i.Code == "InsideLibrary");
            Assert.Empty(env.Store.Items);
            Assert.Empty(env.Store.Ledger);
            Assert.Empty(env.Probe.Calls);
            Assert.DoesNotContain(env.Store.Roots, r => r.Kind == RootKind.External);
        }

        [Fact]
        public void The_recording_in_progress_is_not_taken() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "now.mp4", 1000);
            env.Recorded = path;
            Assert.Equal(ImportRejection.BeingRecorded, Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [path] }).Rows).Rejection);
        }

        [Fact]
        public void A_file_that_cannot_be_read_is_said_in_the_preview_and_the_rest_of_the_list_goes_on() {
            using var env = new ImportEnv();
            string locked = env.Put(env.Src, "locked.mp4", 1000, 1);
            string fine = env.Put(env.Src, "fine.mp4", 1000, 2);
            env.Files.CannotOpen.Add(locked);

            var plan = env.Import.Preview(new ImportPreviewRequest { Paths = [locked, fine] });
            Assert.Equal(ImportRejection.Unreadable, plan.Rows[0].Rejection);
            Assert.Equal(ImportRowStatus.Ready, plan.Rows[1].Status);

            var report = env.Import.Commit(env.Commit(ImportMode.Reference, locked, fine));
            Assert.Equal("Unreadable", report.Items[0].Code);
            Assert.Equal(ImportOutcome.Imported, report.Items[1].Outcome);
            Assert.Single(env.Store.Items);
        }

        [Fact]
        public void A_name_with_quotes_and_shell_words_reaches_the_probe_whole() {
            using var env = new ImportEnv();
            // a quote is not allowed in a name on Windows: everything else a shell would take apart is
            string name = OperatingSystem.IsWindows() ? "a' b ; c & d $(x) %PATH% ^ `id`.mp4" : "a\" -f lavfi -i x ' ; $(touch pwned) `id`.mp4";
            string path = env.Put(env.Src, name, 1500);

            var report = env.Import.Commit(env.Commit(ImportMode.Reference, path));

            Assert.Equal(ImportOutcome.Imported, report.Items[0].Outcome);
            Assert.Equal([path], env.Probe.Calls.ToArray());
            Assert.Equal(name, Path.GetFileName(env.Store.Items.Single().Rel));
        }
    }

    public class ImportDuplicateTests {
        [Fact]
        public void The_same_path_twice_is_a_duplicate_by_path_and_importing_it_anyway_makes_a_new_identity() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "one.mp4", 3000);
            var first = env.Import.Commit(env.Commit(ImportMode.Reference, path));
            string firstId = first.Items[0].MediaId;
            Assert.Equal(ImportOutcome.Imported, first.Items[0].Outcome);

            var plan = env.Import.Preview(new ImportPreviewRequest { Paths = [path] });
            Assert.Equal(DuplicateKind.SamePath, plan.Rows[0].Duplicate);
            Assert.Equal(ImportRowStatus.Duplicate, plan.Rows[0].Status);
            Assert.True(plan.Rows[0].NeedsConfirmation);
            Assert.Equal(firstId, plan.Rows[0].DuplicateOfId);

            var second = env.Import.Commit(env.Commit(ImportMode.Reference, path));
            Assert.Equal(ImportOutcome.SkippedDuplicate, second.Items[0].Outcome);
            Assert.Equal("SamePath", second.Items[0].Code);
            Assert.Single(env.Store.Items);

            var forced = env.Import.Commit(new ImportCommitRequest { Rows = [new ImportCommitRow { Path = path, Game = "Valorant", ImportAnyway = true }] });
            Assert.Equal(ImportOutcome.Imported, forced.Items[0].Outcome);
            Assert.NotEqual(firstId, forced.Items[0].MediaId);
            Assert.Equal(2, env.Store.Items.Count);
            // the ledger knows the path once, and the latest identity is the one it points to
            Assert.Equal(forced.Items[0].MediaId, Assert.Single(env.Store.Ledger).MediaId);
        }

        [Fact]
        public void The_same_content_in_another_place_is_a_duplicate_by_content_and_a_different_byte_is_not() {
            using var env = new ImportEnv();
            // large enough that the fingerprint (the two ends) does not cover the middle
            int size = ImportFingerprint.BlockSize * 3;
            string original = env.Put(Path.Combine(env.Src, "A"), "match.mp4", size, 1);
            env.Import.Commit(env.Commit(ImportMode.Reference, original));

            string copy = Path.Combine(env.Src, "B", "match copy.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(copy));
            File.Copy(original, copy);
            string oneByte = Path.Combine(env.Src, "B", "other.mp4");
            var bytes = File.ReadAllBytes(original);
            bytes[size / 2] ^= 0xFF;
            File.WriteAllBytes(oneByte, bytes);
            string longer = Path.Combine(env.Src, "B", "longer.mp4");
            File.WriteAllBytes(longer, File.ReadAllBytes(original).Concat(new byte[] { 1 }).ToArray());

            var plan = env.Import.Preview(new ImportPreviewRequest { Paths = [copy, oneByte, longer] });

            Assert.Equal(DuplicateKind.ExactContent, plan.Rows[0].Duplicate);
            Assert.Equal(ImportRowStatus.Duplicate, plan.Rows[0].Status);
            // the same size and the same two ends, and the whole file compared: not the same
            Assert.Equal(DuplicateKind.None, plan.Rows[1].Duplicate);
            Assert.Equal(ImportRowStatus.Ready, plan.Rows[1].Status);
            Assert.Equal(DuplicateKind.None, plan.Rows[2].Duplicate);
            Assert.Equal(ImportRowStatus.Ready, plan.Rows[2].Status);
        }

        [Fact]
        public void A_large_file_with_the_same_ends_is_only_a_probable_duplicate() {
            using var env = new ImportEnv();
            env.Services.ExactLimit = 1000;
            string original = env.Put(Path.Combine(env.Src, "A"), "big.mp4", 5000, 1);
            env.Import.Commit(env.Commit(ImportMode.Reference, original));
            string copy = Path.Combine(env.Src, "B", "big.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(copy));
            File.Copy(original, copy);

            var row = Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [copy] }).Rows);

            Assert.Equal(DuplicateKind.ProbableContent, row.Duplicate);
            Assert.True(row.NeedsConfirmation);
            var report = env.Import.Commit(env.Commit(ImportMode.Reference, copy));
            Assert.Equal(ImportOutcome.SkippedDuplicate, report.Items[0].Outcome);
            Assert.Equal("ProbableContent", report.Items[0].Code);
        }

        [Fact]
        public void A_file_that_is_what_a_recording_in_the_library_already_is_is_a_duplicate_of_that_media() {
            using var env = new ImportEnv();
            string session = env.Put(Path.Combine(env.Lib, "Valorant"), "2026_01_01_10_00_00-ses.mp4", 4000, 9);
            var item = new MediaRecord {
                Id = Guid.NewGuid().ToString("N"), RootId = "main", Rel = "Valorant/2026_01_01_10_00_00-ses.mp4", Kind = MediaKind.Session,
                SizeBytes = 4000, MtimeUtc = File.GetLastWriteTimeUtc(session), State = ItemState.Ok,
            };
            env.Store.Apply(JournalOp.Upsert(item));
            string outside = Path.Combine(env.Src, "my copy.mp4");
            File.Copy(session, outside);

            var row = Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [outside] }).Rows);

            Assert.Equal(DuplicateKind.ExactContent, row.Duplicate);
            Assert.Equal(item.Id, row.DuplicateOfId);
            // what was worked out about the media is kept in the index, so that the next time nothing is read again
            Assert.StartsWith("fp1:4000:", env.Store.Find(item.Id).Fp);
        }

        [Fact]
        public void Two_rows_of_the_same_list_are_each_other_s_duplicates() {
            using var env = new ImportEnv();
            string a = env.Put(Path.Combine(env.Src, "A"), "same.mp4", 2000, 3);
            string b = Path.Combine(env.Src, "B", "same too.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(b));
            File.Copy(a, b);

            var plan = env.Import.Preview(new ImportPreviewRequest { Paths = [a, b, a] });

            Assert.Equal(ImportRowStatus.Ready, plan.Rows[0].Status);
            Assert.Equal(DuplicateKind.ExactContent, plan.Rows[1].Duplicate);
            Assert.Equal(a, plan.Rows[1].DuplicateOfPath);
            Assert.Equal(DuplicateKind.SamePath, plan.Rows[2].Duplicate);

            // the same list committed: the second is seen as what the first just made
            var report = env.Import.Commit(env.Commit(ImportMode.Reference, a, b, a));
            Assert.Equal([ImportOutcome.Imported, ImportOutcome.SkippedDuplicate, ImportOutcome.SkippedDuplicate], report.Items.Select(i => i.Outcome).ToArray());
            Assert.Single(env.Store.Items);
        }

        [Fact]
        public void What_the_user_took_out_of_the_library_is_said_and_not_blocked_and_the_ledger_remembers_it() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "gone.mp4", 2500);
            string id = env.Import.Commit(env.Commit(ImportMode.Reference, path)).Items[0].MediaId;
            var album = new LibraryAlbum { Id = "a_1", Name = "best", CreatedUtc = env.Now, MediaIds = [id] };
            env.Store.Apply(JournalOp.ForAlbum(album));
            string before = ImportEnv.Snapshot(env.Src);

            Assert.Null(env.Import.ForgetReference(id));

            Assert.Null(env.Store.Find(id));
            Assert.Equal(LedgerState.Ignored, Assert.Single(env.Store.Ledger).State);
            Assert.DoesNotContain(id, env.Store.Albums.Single().MediaIds);
            // the file was not touched
            Assert.Equal(before, ImportEnv.Snapshot(env.Src));
            Assert.Empty(env.Spy.Changes);

            var row = Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [path] }).Rows);
            Assert.Equal(DuplicateKind.RemovedBefore, row.Duplicate);
            Assert.Equal(ImportRowStatus.Ready, row.Status);
            Assert.False(row.NeedsConfirmation);
            var again = env.Import.Commit(env.Commit(ImportMode.Reference, path));
            Assert.Equal(ImportOutcome.Imported, again.Items[0].Outcome);
            Assert.NotNull(again.Items[0].Warning);
            Assert.Equal(LedgerState.Imported, Assert.Single(env.Store.Ledger).State);
        }

        [Fact]
        public void Only_a_reference_can_be_taken_out_that_way() {
            using var env = new ImportEnv();
            string src = env.Put(env.Src, "mine.mp4", 2500);
            string copyId = env.Import.Commit(env.Commit(ImportMode.Copy, src)).Items[0].MediaId;
            Assert.Equal(ImportFailure.NotAReference, env.Import.ForgetReference(copyId));
            Assert.NotNull(env.Store.Find(copyId));
            Assert.Equal(ImportFailure.NotFound, env.Import.ForgetReference("nothing"));
        }

        [Fact]
        public void The_ledger_survives_a_restart_a_compaction_and_a_snapshot_from_before_it_existed() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "kept.mp4", 2500);
            env.Import.Commit(env.Commit(ImportMode.Reference, path));
            string key = ImportPaths.Key(path);

            var reloaded = new JsonJournalStore(env.Cfg);
            reloaded.Load();
            Assert.Equal(LedgerState.Imported, reloaded.FindLedger(key).State);
            Assert.True(reloaded.Compact());
            var compacted = new JsonJournalStore(env.Cfg);
            compacted.Load();
            Assert.Equal(LedgerState.Imported, compacted.FindLedger(key).State);
            Assert.Contains(compacted.Roots, r => r.Kind == RootKind.External);

            // a snapshot written by the build before this one has no ledger at all
            string snapshot = Path.Combine(env.Cfg, JsonJournalStore.SnapshotName);
            using (var document = JsonDocument.Parse(File.ReadAllText(snapshot))) {
                var map = new Dictionary<string, JsonElement>();
                foreach (var property in document.RootElement.EnumerateObject()) if (property.Name != "ledger") map[property.Name] = property.Value.Clone();
                File.WriteAllText(snapshot, JsonSerializer.Serialize(map));
            }
            var old = new JsonJournalStore(env.Cfg);
            old.Load();
            Assert.Empty(old.Ledger);
            Assert.Single(old.Items);
        }
    }

    public class ImportReferenceTests {
        [Fact]
        public void A_reference_registers_the_file_where_it_is_and_writes_nothing_in_the_source() {
            using var env = new ImportEnv();
            string path = env.Put(Path.Combine(env.Src, "Fortnite"), "2026_02_03_20_00_01-clutch.mp4", 6000);
            string before = ImportEnv.Snapshot(env.Src);
            string libBefore = ImportEnv.Snapshot(env.Lib);

            var report = env.Import.Commit(new ImportCommitRequest {
                Mode = ImportMode.Reference,
                Rows = [new ImportCommitRow { Path = path, Game = "Fortnite", Title = "  The   clutch ", CapturedAtUtc = new DateTime(2026, 2, 3, 20, 0, 1, DateTimeKind.Utc) }],
            });

            var done = Assert.Single(report.Items);
            Assert.Equal(ImportOutcome.Imported, done.Outcome);
            var item = env.Store.Find(done.MediaId);
            Assert.Equal(MediaKind.Import, item.Kind);
            Assert.Equal(MediaOrigin.Imported, item.Origin);
            Assert.Equal("reference", item.ImportMode);
            Assert.Equal("Fortnite", item.Game);
            Assert.Equal("The clutch", item.Title);
            Assert.Equal(6000, item.SizeBytes);
            Assert.Equal(90.0, item.DurationSec.Value);
            Assert.Equal(60.0, item.Fps.Value);
            Assert.Equal(ProbeState.Done, item.Probe);
            Assert.StartsWith("fp1:6000:", item.Fp);
            var root = env.Store.FindRoot(item.RootId);
            Assert.Equal(RootKind.External, root.Kind);
            Assert.Equal(Path.GetDirectoryName(path), root.Path);
            Assert.Equal("2026_02_03_20_00_01-clutch.mp4", item.Rel);
            var ledger = Assert.Single(env.Store.Ledger);
            Assert.Equal((ImportPaths.Key(path), LedgerState.Imported, item.Id), (ledger.PathKey, ledger.State, ledger.MediaId));

            // not a byte, not a date, not a new file in the source, and nothing at all in the recordings folder
            Assert.Equal(before, ImportEnv.Snapshot(env.Src));
            Assert.Equal(libBefore, ImportEnv.Snapshot(env.Lib));
            Assert.Empty(env.Spy.Changes);
            Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(path), ".thumbs")));
            // and the library will not write there either
            var guard = new LibraryFileOps(env.Spy, () => env.Store.Roots);
            Assert.Throws<ExternalRootReadOnlyException>(() => guard.Delete(path));
            Assert.Throws<ExternalRootReadOnlyException>(() => guard.EnsureWritable(Path.Combine(Path.GetDirectoryName(path), "new.part")));
        }

        [Fact]
        public void Files_under_a_root_that_is_already_registered_use_that_root() {
            using var env = new ImportEnv();
            var root = new LibraryRoot { Id = "r_old", Kind = RootKind.External, State = RootState.Online, Path = env.Src };
            env.Store.Apply(JournalOp.ForRoot(root));
            string path = env.Put(Path.Combine(env.Src, "deep", "er"), "x.mp4", 2000);

            var report = env.Import.Commit(env.Commit(ImportMode.Reference, path));

            var item = env.Store.Find(report.Items[0].MediaId);
            Assert.Equal("r_old", item.RootId);
            Assert.Equal("deep/er/x.mp4", item.Rel);
            Assert.Single(env.Store.Roots.Where(r => r.Kind == RootKind.External));
        }

        [Fact]
        public void A_folder_that_holds_the_recordings_folder_cannot_become_a_read_only_root() {
            using var env = new ImportEnv();
            // next to the "Plays" folder: its folder is the parent of the recordings folder
            string path = env.Put(env.Base, "loose.mp4", 2000);
            string snapshot = ImportEnv.Snapshot(env.Lib);

            var report = env.Import.Commit(env.Commit(ImportMode.Reference, path));

            Assert.Equal("OverlapsLibrary", report.Items[0].Code);
            Assert.DoesNotContain(env.Store.Roots, r => r.Kind == RootKind.External);
            Assert.Empty(env.Store.Items);
            // the library can still write in its own folder, which is what the root would have taken away
            var guard = new LibraryFileOps(env.Spy, () => env.Store.Roots);
            guard.EnsureWritable(Path.Combine(env.Lib, "Valorant", "x.part"));
            // and the same file can be copied instead
            var copy = env.Import.Commit(env.Commit(ImportMode.Copy, path));
            Assert.Equal(ImportOutcome.Imported, copy.Items[0].Outcome);
            Assert.NotEqual(snapshot, ImportEnv.Snapshot(env.Lib));
        }

        [Fact]
        public void A_file_that_ffprobe_does_not_take_is_not_imported_and_the_others_are() {
            using var env = new ImportEnv();
            string bad = env.Put(env.Src, "bad.mp4", 1000, 1);
            string slow = env.Put(env.Src, "slow.mp4", 1000, 2);
            string nobinary = env.Put(env.Src, "nobinary.mp4", 1000, 3);
            string fine = env.Put(env.Src, "fine.mp4", 1000, 4);
            env.Probe.Answer = path => Path.GetFileName(path) switch {
                "bad.mp4" => ImportProbeResult.Of(ProbeOutcome.NotMedia, "Invalid data found when processing input"),
                "slow.mp4" => ImportProbeResult.Of(ProbeOutcome.TimedOut),
                "nobinary.mp4" => ImportProbeResult.Of(ProbeOutcome.ToolMissing, "not found"),
                _ => new ImportProbeResult { Outcome = ProbeOutcome.Ok, DurationSec = 5, Fps = 30, HasVideo = true },
            };

            var report = env.Import.Commit(env.Commit(ImportMode.Reference, bad, slow, nobinary, fine));

            Assert.Equal(["NotPlayable", "ProbeTimedOut", "ProbeUnavailable", null], report.Items.Select(i => i.Code).ToArray());
            Assert.Equal((1, 3), (report.Imported, report.Failed));
            Assert.Equal("fine.mp4", Assert.Single(env.Store.Items).Rel);
            Assert.Single(env.Store.Ledger);
        }

        [Fact]
        public void A_source_that_changes_between_the_check_and_the_registration_is_not_registered() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "growing.mp4", 2000);
            env.Probe.OnProbe = p => File.AppendAllText(p, "more");

            var report = env.Import.Commit(env.Commit(ImportMode.Reference, path));

            // the fingerprint is read after the probe and sees the change
            Assert.Equal(ImportOutcome.Failed, report.Items[0].Outcome);
            Assert.Empty(env.Store.Items);
            Assert.Empty(env.Store.Ledger);
        }

        [Fact]
        public void A_journal_that_cannot_be_written_leaves_the_source_alone_and_says_so() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "x.mp4", 2000);
            env.BreakJournal();
            string before = ImportEnv.Snapshot(env.Src);

            var report = env.Import.Commit(env.Commit(ImportMode.Reference, path));

            Assert.Equal(ImportFailure.JournalFailed, report.Items[0].Code);
            Assert.Equal(before, ImportEnv.Snapshot(env.Src));
            Assert.Empty(env.Store.Items);
        }
    }

    public class ImportCopyTests {
        [Fact]
        public void A_copy_lands_in_the_recordings_folder_as_a_new_name_with_the_same_bytes_and_no_part_left() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "2026_03_01_18_00_00-final.mp4", 20000, 5);
            string before = ImportEnv.Snapshot(env.Src);
            var progress = new List<ImportProgress>();

            var report = env.Import.Commit(new ImportCommitRequest {
                Mode = ImportMode.Copy,
                Rows = [new ImportCommitRow { Path = path, Game = "Apex: Legends", Title = "Final" }],
            }, progress.Add);

            var done = Assert.Single(report.Items);
            Assert.Equal(ImportOutcome.Imported, done.Outcome);
            // the game is the folder, as everything in the recordings folder, and a name that a folder cannot have is made one
            Assert.Equal("Apex Legends/2026_03_01_18_00_00-final-imp.mp4", done.Rel);
            string final = Path.Combine(env.Lib, "Apex Legends", "2026_03_01_18_00_00-final-imp.mp4");
            Assert.Equal(ImportEnv.Hash(path), ImportEnv.Hash(final));
            Assert.Empty(env.Parts());
            Assert.Equal(before, ImportEnv.Snapshot(env.Src));

            var item = env.Store.Find(done.MediaId);
            Assert.Equal("main", item.RootId);
            Assert.Equal(MediaKind.Import, item.Kind);
            Assert.Equal(MediaOrigin.Imported, item.Origin);
            Assert.Equal("copy", item.ImportMode);
            Assert.Null(item.Game);
            Assert.Equal(20000, item.SizeBytes);
            Assert.Equal(new DateTime(2026, 3, 1, 18, 0, 0, DateTimeKind.Utc), item.CapturedAtUtc);
            // the queue makes the sidecar and the picture, as for anything in the folder
            Assert.Equal(ProbeState.Pending, item.Probe);
            Assert.Equal(LedgerState.Imported, Assert.Single(env.Store.Ledger).State);

            // the way it went: bytes grow up to the size, in the end it says all of them were done
            var copying = progress.Where(p => p.Phase == ImportPhase.Copying).ToList();
            Assert.True(copying.Count > 2);
            Assert.Equal(copying.Select(p => p.BytesCopied).OrderBy(x => x), copying.Select(p => p.BytesCopied));
            Assert.Equal(20000, copying.Max(p => p.BytesCopied));
            Assert.All(copying, p => Assert.Equal(20000, p.BytesTotal));
            Assert.Equal((1, 1), (progress.Last().Done, progress.Last().Total));
            // the only things written were the .part, its rename into place, and nothing else
            Assert.Equal(1, env.Spy.Changes.Count);
            Assert.StartsWith("move ", env.Spy.Changes[0]);
        }

        [Fact]
        public void A_name_that_is_taken_is_never_overwritten_and_a_part_that_is_there_is_not_used() {
            using var env = new ImportEnv();
            string a = env.Put(Path.Combine(env.Src, "A"), "same name.mp4", 3000, 1);
            string b = env.Put(Path.Combine(env.Src, "B"), "same name.mp4", 3000, 2);
            string c = env.Put(Path.Combine(env.Src, "C"), "same name.mp4", 3000, 3);
            string first = Path.Combine(env.Lib, "Valorant", "same name-imp.mp4");

            env.Import.Commit(env.Commit(ImportMode.Copy, a));
            string hashOfFirst = ImportEnv.Hash(first);
            // somebody else's half-made file under the next name
            File.WriteAllText(Path.Combine(env.Lib, "Valorant", "same name_2-imp.mp4.part"), "not ours");

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, b, c));

            Assert.Equal(hashOfFirst, ImportEnv.Hash(first));
            Assert.Equal(["Valorant/same name_3-imp.mp4", "Valorant/same name_4-imp.mp4"], report.Items.Select(i => i.Rel).ToArray());
            Assert.Equal("not ours", File.ReadAllText(Path.Combine(env.Lib, "Valorant", "same name_2-imp.mp4.part")));
            Assert.Equal(3, env.Store.Items.Count);
        }

        [Fact]
        public void Without_room_nothing_is_made_and_the_reference_is_offered() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "big.mp4", 10000);
            env.Settings.copyReserveGb = 0;
            env.Volume.Info = new VolumeInfo { Known = true, TotalBytes = 100000, FreeBytes = 9999 };
            string libBefore = ImportEnv.Snapshot(env.Lib);

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, path));

            Assert.Equal(ImportFailure.InsufficientSpace, report.Items[0].Code);
            Assert.True(report.Items[0].OfferReference);
            Assert.Equal(libBefore, ImportEnv.Snapshot(env.Lib));
            Assert.Empty(env.Store.Items);
            Assert.Empty(env.Store.Ledger);
            Assert.Empty(env.Spy.Changes);

            // the reserve counts: exactly the size is not enough when a reserve is asked for
            env.Settings.copyReserveGb = 1;
            env.Volume.Info = new VolumeInfo { Known = true, TotalBytes = 1L << 40, FreeBytes = 10000 + (1L << 30) - 1 };
            Assert.Equal(ImportFailure.InsufficientSpace, env.Import.Commit(env.Commit(ImportMode.Copy, path)).Items[0].Code);
            env.Volume.Info = new VolumeInfo { Known = true, TotalBytes = 1L << 40, FreeBytes = 10000 + (1L << 30) };
            Assert.Equal(ImportOutcome.Imported, env.Import.Commit(env.Commit(ImportMode.Copy, path)).Items[0].Outcome);

            // and the same file can be added by reference when there is no room at all
            env.Volume.Info = new VolumeInfo { Known = true, TotalBytes = 100, FreeBytes = 0 };
            var by = env.Import.Commit(new ImportCommitRequest { Mode = ImportMode.Reference, Rows = [new ImportCommitRow { Path = path, Game = "X", ImportAnyway = true }] });
            Assert.Equal(ImportOutcome.Imported, by.Items[0].Outcome);
        }

        [Fact]
        public void A_disk_that_fills_up_in_the_middle_leaves_no_part_and_the_next_file_still_goes() {
            using var env = new ImportEnv();
            string a = env.Put(env.Src, "a.mp4", 20000, 1);
            string b = env.Put(env.Src, "b.mp4", 20000, 2);
            env.Files.FailWritingAfter = 8192;

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, a, b));

            Assert.Equal(ImportFailure.CopyFailed, report.Items[0].Code);
            Assert.True(report.Items[0].OfferReference);
            Assert.Equal(ImportOutcome.Imported, report.Items[1].Outcome);
            Assert.Empty(env.Parts());
            Assert.False(File.Exists(Path.Combine(env.Lib, "Valorant", "a-imp.mp4")));
            Assert.True(File.Exists(Path.Combine(env.Lib, "Valorant", "b-imp.mp4")));
            Assert.Equal("b.mp4", Path.GetFileName(env.Store.Items.Single().Rel).Replace("-imp", ""));
            Assert.Single(env.Store.Ledger);
        }

        [Fact]
        public void Cancelling_in_the_middle_removes_the_part_leaves_no_record_and_stops_the_rest() {
            using var env = new ImportEnv();
            string a = env.Put(env.Src, "a.mp4", 40000, 1);
            string b = env.Put(env.Src, "b.mp4", 5000, 2);
            using var cancel = new CancellationTokenSource();
            bool partExisted = false;
            env.Files.AfterRead = (path, count) => {
                if (count != 3) return;
                // the part is there, being written, when it is cancelled
                partExisted = Directory.GetFiles(Path.Combine(env.Lib, "Valorant"), "*.part").Length == 1;
                cancel.Cancel();
            };
            string before = ImportEnv.Snapshot(env.Src);

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, a, b), cancel: cancel.Token);

            Assert.True(partExisted);
            Assert.Equal([ImportOutcome.Cancelled, ImportOutcome.Cancelled], report.Items.Select(i => i.Outcome).ToArray());
            Assert.Equal(2, report.Cancelled);
            Assert.Empty(env.Parts());
            Assert.Empty(Directory.GetFiles(env.Lib, "*", SearchOption.AllDirectories));
            Assert.Empty(env.Store.Items);
            Assert.Empty(env.Store.Ledger);
            Assert.Equal(before, ImportEnv.Snapshot(env.Src));
        }

        [Fact]
        public void A_source_touched_during_the_copy_makes_the_copy_fail_and_leaves_nothing() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "live.mp4", 20000);
            env.Files.AfterRead = (p, count) => {
                if (count == 3) File.SetLastWriteTimeUtc(p, DateTime.UtcNow);
            };

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, path));

            Assert.Equal(ImportFailure.SourceChanged, report.Items[0].Code);
            Assert.Empty(env.Parts());
            Assert.Empty(Directory.GetFiles(env.Lib, "*", SearchOption.AllDirectories));
            Assert.Empty(env.Store.Items);
        }

        [Fact]
        public void A_journal_that_cannot_be_written_takes_the_copy_back() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "x.mp4", 6000);
            env.BreakJournal();

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, path));

            Assert.Equal(ImportFailure.JournalFailed, report.Items[0].Code);
            Assert.Empty(Directory.GetFiles(env.Lib, "*", SearchOption.AllDirectories));
        }

        [Fact]
        public void A_scan_that_finds_the_copy_before_it_is_registered_gives_one_media_not_two() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "race.mp4", 6000);
            bool scanned = false;
            // when the import looks at the finished copy, a scan of the recordings folder runs
            env.Files.OnStat = p => {
                if (scanned || !p.EndsWith("race-imp.mp4", StringComparison.OrdinalIgnoreCase) || !File.Exists(p)) return;
                scanned = true;
                LibraryIndexer.Reconcile(env.Store, "main", RootKind.Library, env.Lib, env.Now, TimeZoneInfo.Utc);
            };

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, path));

            Assert.True(scanned);
            var items = env.Store.Items.Where(i => i.Rel.EndsWith("race-imp.mp4")).ToList();
            var item = Assert.Single(items);
            Assert.Equal(report.Items[0].MediaId, item.Id);
            Assert.Equal(MediaOrigin.Imported, item.Origin);
            Assert.Equal("copy", item.ImportMode);
        }

        [Fact]
        public void Nothing_the_import_does_in_any_mode_writes_or_deletes_under_a_read_only_root() {
            using var env = new ImportEnv();
            // a root of the library that is only read, with a file in it and a registered reference
            string refSource = env.Put(Path.Combine(env.Src, "ro"), "ref.mp4", 4000, 1);
            string copySource = env.Put(Path.Combine(env.Src, "ro"), "copy.mp4", 4000, 2);
            string failing = env.Put(Path.Combine(env.Src, "ro"), "fails.mp4", 20000, 3);
            string cancelled = env.Put(Path.Combine(env.Src, "ro"), "cancelled.mp4", 20000, 4);
            string before = ImportEnv.Snapshot(env.Src);

            env.Import.Commit(env.Commit(ImportMode.Reference, refSource));
            env.Import.Commit(env.Commit(ImportMode.Copy, copySource));
            env.Files.FailWritingAfter = 4096;
            env.Import.Commit(env.Commit(ImportMode.Copy, failing));
            env.Files.FailWritingAfter = -1;
            using var cancel = new CancellationTokenSource();
            env.Files.AfterRead = (p, n) => { if (n == 3) cancel.Cancel(); };
            env.Import.Commit(env.Commit(ImportMode.Copy, cancelled), cancel: cancel.Token);
            env.Import.ForgetReference(env.Store.Items.First(i => i.ImportMode == "reference").Id);

            Assert.Equal(before, ImportEnv.Snapshot(env.Src));
            string roRoot = Path.GetDirectoryName(refSource);
            Assert.DoesNotContain(env.Spy.Changes, c => c.Contains(roRoot, StringComparison.OrdinalIgnoreCase));
            Assert.All(env.Spy.Changes, c => Assert.Contains(env.Lib, c));
        }

        [Fact]
        public void The_library_layer_refuses_a_part_under_a_read_only_root_even_if_the_import_asked() {
            using var env = new ImportEnv();
            // the recordings folder is, by mistake, registered inside a read only root
            env.Store.Apply(JournalOp.ForRoot(new LibraryRoot { Id = "mistake", Kind = RootKind.External, State = RootState.Online, Path = env.Base }));
            string path = env.Put(env.Src, "x.mp4", 4000);

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, path));

            Assert.Equal(ImportOutcome.Failed, report.Items[0].Outcome);
            Assert.Equal(ImportFailure.DestinationUnavailable, report.Items[0].Code);
            Assert.Empty(Directory.GetFiles(env.Lib, "*", SearchOption.AllDirectories));
        }
    }

    public class ImportPauseTests {
        [Fact]
        public void The_probe_waits_for_the_recording_to_end_and_the_progress_says_it_is_paused() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "later.mp4", 3000);
            env.Recording = true;
            env.OnWait = n => { if (n == 3) env.Recording = false; };
            var recordingWhenProbed = new List<bool>();
            env.Probe.OnProbe = _ => recordingWhenProbed.Add(env.Recording);
            var progress = new List<ImportProgress>();

            var report = env.Import.Commit(env.Commit(ImportMode.Reference, path), progress.Add);

            Assert.Equal(ImportOutcome.Imported, report.Items[0].Outcome);
            Assert.Equal(3, env.Waits);
            Assert.Equal([false], recordingWhenProbed);
            Assert.Contains(progress, p => p.Paused && p.Phase == ImportPhase.Waiting);
            Assert.False(progress.Last().Paused);
        }

        [Fact]
        public void With_the_setting_off_nothing_waits() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "now.mp4", 3000);
            env.Settings.pauseWhileRecording = false;
            env.Recording = true;

            var report = env.Import.Commit(env.Commit(ImportMode.Reference, path));

            Assert.Equal(ImportOutcome.Imported, report.Items[0].Outcome);
            Assert.Equal(0, env.Waits);
        }

        [Fact]
        public void The_preview_does_not_wait_for_a_recording() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "now.mp4", 3000);
            env.Recording = true;
            var plan = env.Import.Preview(new ImportPreviewRequest { Paths = [path] });
            Assert.Equal(ImportRowStatus.Ready, plan.Rows[0].Status);
            Assert.Equal(0, env.Waits);
        }

        [Fact]
        public void A_copy_stops_between_two_chunks_when_a_recording_starts_and_goes_on_when_it_ends() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "long.mp4", 40960, 4);
            env.Files.AfterRead = (p, count) => { if (count == 3) env.Recording = true; };
            var written = new List<long>();
            env.OnWait = n => {
                string part = Directory.GetFiles(Path.Combine(env.Lib, "Valorant"), "*.part").Single();
                written.Add(new FileInfo(part).Length);
                if (n == 4) env.Recording = false;
            };
            var progress = new List<ImportProgress>();

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, path), progress.Add);

            Assert.Equal(ImportOutcome.Imported, report.Items[0].Outcome);
            Assert.Equal(4, env.Waits);
            // while it waited, not one byte more was written: what the file had was what it had when the recording started
            Assert.Single(written.Distinct());
            Assert.Equal(3 * 4096, written[0]);
            Assert.Equal(ImportEnv.Hash(path), ImportEnv.Hash(Path.Combine(env.Lib, "Valorant", "long-imp.mp4")));
            Assert.Contains(progress, p => p.Paused);
        }

        [Fact]
        public void Cancelling_while_paused_ends_the_wait_and_leaves_nothing() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "paused.mp4", 40960);
            using var cancel = new CancellationTokenSource();
            env.Files.AfterRead = (p, count) => { if (count == 3) env.Recording = true; };
            env.OnWait = n => { if (n == 2) cancel.Cancel(); };

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, path), cancel: cancel.Token);

            Assert.Equal(ImportOutcome.Cancelled, report.Items[0].Outcome);
            Assert.Empty(env.Parts());
            Assert.Empty(Directory.GetFiles(env.Lib, "*", SearchOption.AllDirectories));
            Assert.Empty(env.Store.Items);
        }

        [Fact]
        public void Only_one_commit_runs_at_a_time() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "a.mp4", 3000);
            string other = env.Put(env.Src, "b.mp4", 3000, 2);
            ImportReport inner = null;
            env.Probe.OnProbe = p => {
                if (inner == null) inner = env.Import.Commit(env.Commit(ImportMode.Reference, other));
            };

            var outer = env.Import.Commit(env.Commit(ImportMode.Reference, path));

            Assert.Equal(ImportFailure.Busy, inner.Refused);
            Assert.Equal(ImportOutcome.Imported, outer.Items[0].Outcome);
            Assert.Single(env.Store.Items);
        }
    }

    public class ImportProbeTests {
        sealed class FakeRunner : IToolRunner {
            public List<(string exe, string[] args, TimeSpan timeout)> Calls { get; } = new();
            public Func<ToolResult> Result { get; set; } = () => new ToolResult { ExitCode = 0, StdOut = Json(90.5, "60/1") };
            public ToolResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancel) {
                Calls.Add((executable, arguments.ToArray(), timeout));
                return Result();
            }
        }

        static string Json(double duration, string rate, string type = "video") =>
            "{\"streams\":[{\"codec_type\":\"audio\"},{\"codec_type\":\"" + type + "\",\"avg_frame_rate\":\"" + rate + "\"}],\"format\":{\"duration\":\"" + duration.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\"}}";

        [Fact]
        public void The_probe_gives_the_name_as_one_argument_and_a_time_limit() {
            var runner = new FakeRunner();
            var probe = new FfprobeImportProbe(runner, () => "C:\\tools\\ffprobe", TimeSpan.FromSeconds(7));
            string name = "C:\\x\\a\" -f lavfi -i y \"b; $(rm -rf x) `id`.mp4";

            var result = probe.Probe(name, default);

            var call = Assert.Single(runner.Calls);
            Assert.Equal("C:\\tools\\ffprobe", call.exe);
            Assert.Equal(TimeSpan.FromSeconds(7), call.timeout);
            Assert.Equal(1, call.args.Count(a => a == name));
            Assert.Equal(name, call.args[^1]);
            Assert.Equal("-i", call.args[^2]);
            Assert.Equal(ProbeOutcome.Ok, result.Outcome);
            Assert.Equal(90.5, result.DurationSec);
            Assert.Equal(60.0, result.Fps.Value);
            Assert.True(result.HasVideo);
        }

        [Theory]
        [InlineData("30000/1001", 29.97)]
        [InlineData("60/1", 60)]
        public void The_frame_rate_is_read_as_a_fraction(string rate, double expected) {
            var result = FfprobeImportProbe.Parse(Json(10, rate));
            Assert.Equal(expected, result.Fps.Value, 2);
        }

        [Fact]
        public void What_is_not_a_video_is_not_media() {
            Assert.Equal(ProbeOutcome.NotMedia, FfprobeImportProbe.Parse(Json(10, "0/0", "audio")).Outcome);
            Assert.Equal(ProbeOutcome.NotMedia, FfprobeImportProbe.Parse(Json(0, "60/1")).Outcome);
            Assert.Equal(ProbeOutcome.NotMedia, FfprobeImportProbe.Parse("{}").Outcome);
            Assert.Equal(ProbeOutcome.Failed, FfprobeImportProbe.Parse("not json at all").Outcome);
            Assert.Null(FfprobeImportProbe.Parse(Json(10, "0/0")).Fps);
        }

        [Fact]
        public void A_failure_a_time_out_and_a_missing_program_are_told_apart() {
            var runner = new FakeRunner();
            var probe = new FfprobeImportProbe(runner, () => "ffprobe");
            runner.Result = () => new ToolResult { ExitCode = 1, StdErr = "Invalid data found when processing input" };
            Assert.Equal(ProbeOutcome.NotMedia, probe.Probe("x.mp4", default).Outcome);
            runner.Result = () => new ToolResult { TimedOut = true, ExitCode = -1 };
            Assert.Equal(ProbeOutcome.TimedOut, probe.Probe("x.mp4", default).Outcome);
            runner.Result = () => throw new System.ComponentModel.Win32Exception("The system cannot find the file specified");
            Assert.Equal(ProbeOutcome.ToolMissing, probe.Probe("x.mp4", default).Outcome);
            runner.Result = () => throw new OperationCanceledException();
            Assert.Throws<OperationCanceledException>(() => probe.Probe("x.mp4", default));
        }

        // a real child process: the shell of the system reports each argument it gets on a line
        [Fact]
        public void The_real_runner_hands_a_hostile_name_to_the_program_as_one_argument() {
            string name = OperatingSystem.IsWindows() ? "a' b ; c & d $(x) %PATH% ^.mp4" : "a\" b ; c & d $(x) `id`.mp4";
            string dir = Path.Combine(Path.GetTempPath(), "replays-runner-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                string exe;
                var args = new List<string>();
                if (OperatingSystem.IsWindows()) {
                    string script = Path.Combine(dir, "echo.ps1");
                    File.WriteAllText(script, "foreach ($a in $args) { [Console]::Out.WriteLine('<' + $a + '>') }");
                    exe = "powershell.exe";
                    args.AddRange(["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script]);
                }
                else {
                    exe = "/bin/sh";
                    args.AddRange(["-c", "for a in \"$@\"; do printf '<%s>\n' \"$a\"; done", "sh"]);
                }
                args.Add(name);
                args.Add("second one");

                var result = new ProcessToolRunner().Run(exe, args, TimeSpan.FromSeconds(60), default);

                Assert.False(result.TimedOut);
                Assert.Equal(["<" + name + ">", "<second one>"], result.StdOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
            }
            finally {
                Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void The_real_runner_stops_a_program_that_takes_too_long() {
            var (exe, args) = OperatingSystem.IsWindows() ? ("powershell.exe", new List<string> { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 60" }) : ("/bin/sh", new List<string> { "-c", "sleep 60" });
            var clock = Stopwatch.StartNew();

            var result = new ProcessToolRunner().Run(exe, args, TimeSpan.FromSeconds(2), default);

            Assert.True(result.TimedOut);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "it waited for the whole minute");
        }

        [Fact]
        public void The_real_runner_stops_when_it_is_cancelled_and_says_so() {
            var (exe, args) = OperatingSystem.IsWindows() ? ("powershell.exe", new List<string> { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 60" }) : ("/bin/sh", new List<string> { "-c", "sleep 60" });
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var clock = Stopwatch.StartNew();

            Assert.ThrowsAny<OperationCanceledException>(() => new ProcessToolRunner().Run(exe, args, TimeSpan.FromSeconds(60), cancel.Token));

            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
        }

        [Fact]
        public void A_program_that_is_not_there_throws_what_the_system_throws_and_the_probe_reports_it() {
            var probe = new FfprobeImportProbe(new ProcessToolRunner(), () => Path.Combine(Path.GetTempPath(), "no-such-ffprobe-" + Guid.NewGuid().ToString("N")));
            Assert.Equal(ProbeOutcome.ToolMissing, probe.Probe("x.mp4", default).Outcome);
        }

        [Fact]
        public void The_import_probe_arguments_have_the_file_last_after_dash_i() {
            var args = FfmpegArgs.ProbeForImport("/p/--weird name.mp4");
            Assert.Equal(["-v", "error", "-show_entries", "format=duration:stream=codec_type,avg_frame_rate", "-of", "json", "-i", "/p/--weird name.mp4"], args);
        }
    }
}
