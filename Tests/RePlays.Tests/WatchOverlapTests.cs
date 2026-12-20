using RePlays.Library;
using System.IO;
using System.Linq;
using Xunit;

namespace RePlays.Tests {
    // a folder kept on purpose with watching off promises that nothing new is brought from it: no watched folder may scan its files,
    // whichever of the two is registered first. The folder a reference import made on its own is not one of these
    public class KeptFolderOverlapTests {
        static RootValidation Keep(WatchEnv w, string path, bool recursive = true) =>
            w.Registry.Register(new LibraryRootSetting { path = path, watch = false, recursive = recursive });

        static RootValidation Watched(WatchEnv w, string path, bool recursive = true) =>
            w.Registry.Register(new LibraryRootSetting { path = path, watch = true, recursive = recursive });

        static string Inner(WatchEnv w) {
            string inner = Path.Combine(w.Obs, "Jogos");
            Directory.CreateDirectory(inner);
            return inner;
        }

        [Fact]
        public void A_kept_folder_inside_a_recursive_watched_one_is_refused() {
            using var w = new WatchEnv();
            string inner = Inner(w);
            var outer = Watched(w, w.Obs);
            Assert.True(outer.Ok, outer.Detail);

            var kept = Keep(w, inner);
            Assert.Equal(RootRejection.OverlapsRoot, kept.Rejection);
            Assert.Equal(outer.RootId, kept.ConflictRootId);
            Assert.DoesNotContain(w.Env.Store.Roots, r => r.Configured && !r.Watch);
        }

        [Fact]
        public void A_recursive_watched_folder_over_a_kept_one_is_refused_in_the_other_order() {
            using var w = new WatchEnv();
            string inner = Inner(w);
            var kept = Keep(w, inner);
            Assert.True(kept.Ok, kept.Detail);
            Assert.True(w.Env.Store.FindRoot(kept.RootId).Configured);

            var outer = Watched(w, w.Obs);
            Assert.Equal(RootRejection.OverlapsRoot, outer.Rejection);
            Assert.Equal(kept.RootId, outer.ConflictRootId);
            Assert.DoesNotContain(w.Env.Store.Roots, r => r.Watch);
        }

        [Fact]
        public void A_watched_folder_inside_or_equal_to_a_recursive_kept_one_is_refused() {
            using var w = new WatchEnv();
            string inner = Inner(w);
            Assert.True(Keep(w, w.Obs).Ok);
            Assert.Equal(RootRejection.OverlapsRoot, Watched(w, inner).Rejection);
            Assert.DoesNotContain(w.Env.Store.Roots, r => r.Watch);

            // the same folder is the same root: asking to watch it is turning watching on for it, not a second owner
            var same = Watched(w, w.Obs);
            Assert.True(same.Ok, same.Detail);
            Assert.True(same.Promoted);
            Assert.Single(w.Env.Store.Roots.Where(r => r.Watch));
        }

        [Fact]
        public void A_scan_that_is_not_recursive_does_not_reach_a_subfolder_so_it_can_sit_with_a_kept_one_in_both_orders() {
            using var w = new WatchEnv();
            string inner = Inner(w);
            Assert.True(Keep(w, inner).Ok);
            var flat = Watched(w, w.Obs, recursive: false);
            Assert.True(flat.Ok, flat.Detail);

            using var v = new WatchEnv();
            string inner2 = Inner(v);
            Assert.True(Watched(v, v.Obs, recursive: false).Ok);
            Assert.True(Keep(v, inner2).Ok);
        }

        [Fact]
        public void A_kept_folder_that_is_not_recursive_speaks_only_for_its_own_files() {
            using var w = new WatchEnv();
            string inner = Inner(w);
            Assert.True(Keep(w, w.Obs, recursive: false).Ok);
            Assert.True(Watched(w, inner).Ok);
        }

        [Fact]
        public void Making_a_scan_recursive_later_meets_the_kept_folder() {
            using var w = new WatchEnv();
            string inner = Inner(w);
            Assert.True(Keep(w, inner).Ok);
            var flat = Watched(w, w.Obs, recursive: false);
            Assert.True(flat.Ok, flat.Detail);

            var again = w.Registry.Register(new LibraryRootSetting { id = flat.RootId, path = w.Obs, watch = true, recursive = true });
            Assert.Equal(RootRejection.OverlapsRoot, again.Rejection);
            Assert.False(w.Env.Store.FindRoot(flat.RootId).Recursive);
        }

        [Fact]
        public void A_watched_folder_made_a_kept_one_cannot_stay_under_another_watched_one() {
            using var w = new WatchEnv();
            string parent = Path.Combine(w.Env.Base, "Pai");
            string child = Path.Combine(parent, "Filho");
            string grandchild = Path.Combine(child, "Neto");
            Directory.CreateDirectory(grandchild);
            // a kept folder inside a watched one that does not look in subfolders; the watched one is then turned off too
            // (two kept folders overlap freely), and a watched folder over both is refused
            Assert.True(Keep(w, grandchild).Ok);
            var middle = Watched(w, child, recursive: false);
            Assert.True(middle.Ok, middle.Detail);
            Assert.True(w.Registry.Register(new LibraryRootSetting { id = middle.RootId, path = child, watch = false, recursive = false }).Ok);
            Assert.Equal(RootRejection.OverlapsRoot, Watched(w, parent).Rejection);
        }

        [Fact]
        public void A_watched_folder_over_a_kept_one_is_refused_when_turning_it_on_after_both_were_kept() {
            using var w = new WatchEnv();
            string inner = Inner(w);
            var outer = Keep(w, w.Obs);
            Assert.True(Keep(w, inner).Ok);
            // the outer one cannot be watched with the inner one kept: the scan would take its files
            var on = w.Registry.Register(new LibraryRootSetting { id = outer.RootId, path = w.Obs, watch = true });
            Assert.Equal(RootRejection.OverlapsRoot, on.Rejection);
            Assert.False(w.Env.Store.FindRoot(outer.RootId).Watch);
        }

        [Fact]
        public void The_folder_of_a_reference_import_is_not_a_kept_folder_so_a_watched_one_can_hold_it() {
            using var w = new WatchEnv();
            string file = w.Put("Jogo/a.mp4");
            Assert.Equal(1, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, file)).Imported);
            var item = Assert.Single(w.Env.Store.Items);
            var implicitRoot = w.Env.Store.FindRoot(item.RootId);
            Assert.False(implicitRoot.Watch);
            Assert.False(implicitRoot.Configured);

            var outer = Watched(w, w.Obs);
            Assert.True(outer.Ok, outer.Detail);
            Assert.NotEqual(item.RootId, outer.RootId);
            Assert.False(w.Env.Store.FindRoot(item.RootId).Configured);
        }

        [Fact]
        public void The_folder_of_a_reference_import_is_promoted_to_watched_as_before() {
            using var w = new WatchEnv();
            string file = w.Put("Jogo/a.mp4");
            Assert.Equal(1, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, file)).Imported);
            var item = Assert.Single(w.Env.Store.Items);

            var promoted = Watched(w, Path.Combine(w.Obs, "Jogo"));
            Assert.True(promoted.Ok, promoted.Detail);
            Assert.True(promoted.Promoted);
            Assert.Equal(item.RootId, promoted.RootId);
            Assert.True(w.Env.Store.FindRoot(item.RootId).Configured);
        }

        [Fact]
        public void The_folder_of_a_reference_import_can_be_kept_on_purpose_and_then_it_is_protected() {
            using var w = new WatchEnv();
            string file = w.Put("Jogo/a.mp4");
            Assert.Equal(1, w.Env.Import.Commit(w.Env.Commit(ImportMode.Reference, file)).Imported);
            var item = Assert.Single(w.Env.Store.Items);

            var kept = Keep(w, Path.Combine(w.Obs, "Jogo"));
            Assert.True(kept.Ok, kept.Detail);
            Assert.Equal(item.RootId, kept.RootId);
            Assert.True(w.Env.Store.FindRoot(item.RootId).Configured);
            Assert.Equal(RootRejection.OverlapsRoot, Watched(w, w.Obs).Rejection);
        }

        [Fact]
        public void Taking_a_kept_folder_out_of_the_settings_makes_it_an_ordinary_reference_folder() {
            using var w = new WatchEnv();
            string inner = Inner(w);
            var kept = Keep(w, inner);
            Assert.True(kept.Ok);
            Assert.Equal(RootRejection.OverlapsRoot, Watched(w, w.Obs).Rejection);

            Assert.True(w.Registry.Unwatch(kept.RootId));
            Assert.False(w.Env.Store.FindRoot(kept.RootId).Configured);
            Assert.False(w.Registry.Unwatch(kept.RootId));
            Assert.True(Watched(w, w.Obs).Ok);
        }
    }
}
