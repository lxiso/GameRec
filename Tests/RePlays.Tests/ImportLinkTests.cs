using RePlays.Library;
using System;
using System.Diagnostics;
using System.IO;
using Xunit;

namespace RePlays.Tests {
    // the folders on the way to a file (E3.5a review): a link in any of them is refused in the preview and in the commit, and
    // the folder of a copy is looked at again right before it is made
    public class ImportLinkAncestorTests {
        static void Junction(string link, string target) {
            var p = Process.Start(new ProcessStartInfo("cmd.exe") {
                ArgumentList = { "/c", "mklink", "/J", link, target },
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }

        sealed class ThrowingImportInspector : IPathInspector {
            public PathEntryKind Inspect(string fullPath) => throw new UnauthorizedAccessException("no");
        }

        [Fact]
        public void A_folder_that_is_a_link_on_the_way_to_a_plain_file_refuses_it_in_the_preview_and_in_the_commit() {
            using var env = new ImportEnv();
            string path = env.Put(Path.Combine(env.Src, "Jogos", "Sub"), "clip.mp4", 1000);
            env.Inspector.Links.Add(Path.Combine(env.Src, "Jogos"));

            var row = Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [path] }).Rows);
            Assert.Equal(ImportRejection.Link, row.Rejection);
            var report = env.Import.Commit(env.Commit(ImportMode.Reference, path));
            Assert.Equal("Link", report.Items[0].Code);
            Assert.Empty(env.Store.Items);
            Assert.Empty(env.Probe.Calls);
        }

        [Fact]
        public void The_root_of_the_volume_is_not_looked_at_and_every_folder_below_it_is() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "clip.mp4", 1000);
            string root = Path.GetPathRoot(path);
            env.Inspector.Links.Add(root);

            var row = Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [path] }).Rows);
            Assert.Equal(ImportRowStatus.Ready, row.Status);
            Assert.DoesNotContain(env.Inspector.Looked, l => string.Equals(l, root, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(env.Inspector.Looked, l => string.Equals(l, env.Src, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(env.Inspector.Looked, l => string.Equals(l, env.Base, StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void A_folder_that_becomes_a_link_between_the_preview_and_the_commit_is_refused() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "clip.mp4", 1000);
            Assert.Equal(ImportRowStatus.Ready, Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [path] }).Rows).Status);
            env.Inspector.Links.Add(env.Src);

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, path));
            Assert.Equal("Link", report.Items[0].Code);
            Assert.Empty(env.Store.Items);
            Assert.Empty(env.Probe.Calls);
            Assert.Empty(env.Spy.Changes);
        }

        [Fact]
        public void An_alias_of_the_recordings_folder_does_not_pass_as_a_file_from_outside() {
            using var env = new ImportEnv();
            string alias = Path.Combine(env.Base, "Alias");
            env.Inspector.Links.Add(alias);
            string viaAlias = Path.Combine(alias, "Valorant", "2026_01_01_10_00_00-ses.mp4");
            env.Put(Path.Combine(env.Lib, "Valorant"), "2026_01_01_10_00_00-ses.mp4", 1000);

            var row = Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [viaAlias] }).Rows);
            Assert.Equal(ImportRejection.Link, row.Rejection);
            var report = env.Import.Commit(env.Commit(ImportMode.Reference, viaAlias));
            Assert.Equal("Link", report.Items[0].Code);
            Assert.Empty(env.Store.Items);
        }

        [Fact]
        public void A_folder_that_cannot_be_looked_at_is_not_trusted() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "clip.mp4", 1000);
            env.Services.Inspector = new ThrowingImportInspector();
            var row = Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [path] }).Rows);
            Assert.Equal(ImportRejection.Unreadable, row.Rejection);
        }

        [RequiresJunctionFact]
        public void A_real_junction_on_the_way_refuses_a_plain_file_and_an_alias_of_the_library() {
            using var env = new ImportEnv();
            string outside = Path.Combine(env.Base, "Elsewhere");
            string plain = env.Put(outside, "away.mp4", 1000);
            string link = Path.Combine(env.Src, "Linked");
            Junction(link, outside);
            string aliasOfLibrary = Path.Combine(env.Base, "LibAlias");
            env.Put(Path.Combine(env.Lib, "Valorant"), "inside.mp4", 1000);
            Junction(aliasOfLibrary, env.Lib);

            string through = Path.Combine(link, "away.mp4");
            string inside = Path.Combine(aliasOfLibrary, "Valorant", "inside.mp4");
            var plan = env.Import.Preview(new ImportPreviewRequest { Paths = [through, inside, plain] });
            Assert.Equal(ImportRejection.Link, plan.Rows[0].Rejection);
            Assert.Equal(ImportRejection.Link, plan.Rows[1].Rejection);
            Assert.Equal(ImportRowStatus.Ready, plan.Rows[2].Status);
            var report = env.Import.Commit(env.Commit(ImportMode.Reference, through, inside));
            Assert.All(report.Items, i => Assert.Equal("Link", i.Code));
            Assert.Empty(env.Store.Items);
        }

        [RequiresSymlinkFact]
        public void A_real_symbolic_link_to_a_folder_on_the_way_refuses_the_file() {
            using var env = new ImportEnv();
            string outside = Path.Combine(env.Base, "Elsewhere");
            env.Put(outside, "away.mp4", 1000);
            string link = Path.Combine(env.Src, "SymLinked");
            Directory.CreateSymbolicLink(link, outside);
            var row = Assert.Single(env.Import.Preview(new ImportPreviewRequest { Paths = [Path.Combine(link, "away.mp4")] }).Rows);
            Assert.Equal(ImportRejection.Link, row.Rejection);
        }

        [Fact]
        public void The_folder_of_a_copy_that_became_a_link_after_it_was_resolved_is_not_made() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "clip.mp4", 1000);
            string game = Path.Combine(env.Lib, "Valorant");
            // the swap happens after the destination was resolved and looked at: at the first look at the new file
            env.Files.OnStat = p => {
                if (p.StartsWith(game + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) env.Inspector.Links.Add(game);
            };
            bool made = false;
            env.Files.OnCreateDirectory = _ => made = true;

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, path));
            Assert.Equal(ImportFailure.DestinationUnavailable, report.Items[0].Code);
            Assert.False(made);
            Assert.False(Directory.Exists(game));
            Assert.Empty(env.Parts());
            Assert.Empty(env.Store.Items);
        }

        [Fact]
        public void A_folder_swapped_for_a_link_while_it_is_made_gets_no_file() {
            using var env = new ImportEnv();
            string path = env.Put(env.Src, "clip.mp4", 1000);
            string game = Path.Combine(env.Lib, "Valorant");
            env.Files.OnCreateDirectory = p => env.Inspector.Links.Add(p);

            var report = env.Import.Commit(env.Commit(ImportMode.Copy, path));
            Assert.Equal(ImportFailure.DestinationUnavailable, report.Items[0].Code);
            Assert.Empty(env.Parts());
            Assert.Empty(Directory.EnumerateFiles(game));
            Assert.Empty(env.Store.Items);
        }
    }
}
