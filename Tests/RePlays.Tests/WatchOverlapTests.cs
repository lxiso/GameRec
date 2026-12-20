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

    // what the user turned off explicitly wins over a watched folder that holds it, whatever the order of the settings or of what
    // was persisted: the watched one is suspended (kept, refused with the reason), never the other way round
    public class ExplicitOffWinsTests {
        static readonly string[] InKept = ["antigo.mp4", "velho.mp4", "novo.mp4", "outro.mkv", "fundo.mp4", "depois.mp4"];

        static string Inner(HostEnv h) {
            string inner = Path.Combine(h.Obs, "Jogos");
            Directory.CreateDirectory(inner);
            return inner;
        }

        static void AssertSuspended(HostEnv h, string inner) {
            // the outer folder is either suspended (it was in the store) or never registered
            Assert.DoesNotContain(h.Env.Store.Roots, r => r.Path == h.Obs && r.Watch);
            var kept = h.Env.Store.Roots.Single(r => r.Path == inner);
            Assert.False(kept.Watch);
            Assert.True(kept.Configured);
            var refused = h.Scheduler.Status().Roots.Single(r => r.State == "rejected");
            Assert.Equal(nameof(RootRejection.OverlapsRoot), refused.Rejection);
            Assert.Equal("watched", refused.Kind);
            Assert.Equal(h.Obs, refused.Path);
            Assert.Contains("kept with watching off", refused.Detail);
            Assert.Empty(h.Watchers.Live);
        }

        // many ticks with new files in the kept subtree: nothing of it is brought in
        static void AssertQuiet(HostEnv h, string inner) {
            h.Put("novo.mp4", 4100, 5, inner);
            h.Put("sub/outro.mkv", 4200, 6, inner);
            for (int n = 0; n < 6; n++) h.Pass(400);
            Assert.DoesNotContain(h.Env.Store.Items, i => InKept.Contains(i.Rel));
            Assert.DoesNotContain(h.Env.Store.Roots, r => r.Watch);
            Assert.Empty(h.Watchers.Made);
            Assert.Equal(0, h.Importer().Waiting);
            Assert.Equal(0, h.Importer().Ready);
            Assert.True(File.Exists(Path.Combine(inner, "novo.mp4")));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Both_in_the_settings_in_either_order_the_off_folder_wins_and_nothing_comes_from_it(bool outerFirst) {
            using var h = new HostEnv();
            string inner = Inner(h);
            h.Put("antigo.mp4", 4000, 1, inner);
            if (outerFirst) { h.AddRoot(); h.AddRoot(inner, s => s.watch = false); }
            else { h.AddRoot(inner, s => s.watch = false); h.AddRoot(); }
            h.Drive();

            AssertSuspended(h, inner);
            AssertQuiet(h, inner);
            Assert.Empty(h.Env.Store.Items);
        }

        [Fact]
        public void An_outer_folder_already_watched_in_the_store_is_suspended_when_the_off_one_is_applied() {
            using var h = new HostEnv();
            string inner = Inner(h);
            h.AddRoot();
            h.Put("antes.mp4", 4000, 1);
            h.Drive();
            h.Pass(310);
            h.Pass(6);
            Assert.True(h.Env.Store.Roots.Single(r => r.Path == h.Obs).Watch);
            Assert.Single(h.Env.Store.Items);
            Assert.NotEmpty(h.Watchers.Live);
            h.Put("velho.mp4", 4300, 7, inner);

            h.AddRoot(inner, s => s.watch = false);
            h.Drive();

            AssertSuspended(h, inner);
            // what was brought in before stays: no item is removed
            Assert.Single(h.Env.Store.Items, i => i.Rel == "antes.mp4");
            h.Put("novo.mp4", 4100, 5, inner);
            for (int n = 0; n < 6; n++) h.Pass(400);
            Assert.DoesNotContain(h.Env.Store.Items, i => InKept.Contains(i.Rel));
            Assert.Single(h.Env.Store.Items);
            Assert.True(File.Exists(Path.Combine(inner, "velho.mp4")));
            Assert.True(File.Exists(Path.Combine(inner, "novo.mp4")));
        }

        [Fact]
        public void The_outer_folder_comes_back_when_the_conflict_is_removed() {
            using var h = new HostEnv();
            string inner = Inner(h);
            h.AddRoot();
            var off = h.AddRoot(inner, s => s.watch = false);
            h.Drive();
            AssertSuspended(h, inner);

            lock (h.Settings) h.Settings.roots.Remove(off);
            h.Service.Reconfigure();
            h.Drive();
            h.Put("depois.mp4", 4400, 8, inner);
            h.Drive();
            h.Pass(310);
            h.Pass(6);

            Assert.True(h.Env.Store.Roots.Single(r => r.Path == h.Obs).Watch);
            Assert.DoesNotContain(h.Scheduler.Status().Roots, r => r.State == "rejected");
            Assert.Equal(["depois.mp4"], h.Env.Store.Items.Select(i => i.Rel).ToArray());
            Assert.NotEmpty(h.Watchers.Live);
        }

        [Fact]
        public void The_outer_folder_comes_back_when_its_scan_no_longer_reaches_the_off_one() {
            using var h = new HostEnv();
            string inner = Inner(h);
            var outer = h.AddRoot();
            h.AddRoot(inner, s => s.watch = false);
            h.Drive();
            AssertSuspended(h, inner);

            outer.recursive = false;
            h.Service.Reconfigure();
            h.Drive();
            h.Put("raiz.mp4", 4500, 9);
            h.Put("fundo.mp4", 4600, 10, inner);
            h.Drive();
            h.Pass(310);
            h.Pass(6);

            Assert.True(h.Env.Store.Roots.Single(r => r.Path == h.Obs).Watch);
            Assert.Contains(h.Env.Store.Items, i => i.Rel == "raiz.mp4");
            Assert.DoesNotContain(h.Env.Store.Items, i => InKept.Contains(i.Rel));
        }

        [Fact]
        public void An_unrelated_off_folder_does_not_suspend_anything() {
            using var h = new HostEnv();
            string other = Path.Combine(h.Env.Base, "Fora");
            Directory.CreateDirectory(other);
            h.AddRoot(other, s => s.watch = false);
            h.AddRoot();
            h.Drive();

            Assert.True(h.Env.Store.Roots.Single(r => r.Path == h.Obs).Watch);
            Assert.False(h.Env.Store.Roots.Single(r => r.Path == other).Watch);
            Assert.DoesNotContain(h.Scheduler.Status().Roots, r => r.State == "rejected");
        }

        [Fact]
        public void A_reference_folder_inside_a_watched_one_is_still_promoted_by_the_registry_and_never_suspended() {
            using var w = new WatchEnv();
            string inner = Inner(w);
            var implicitRoot = w.Registry.Register(new LibraryRootSetting { path = inner, watch = true, recursive = true });
            Assert.True(implicitRoot.Ok, implicitRoot.Detail);
            Assert.True(w.Registry.Unwatch(implicitRoot.RootId));

            // a reference folder is not asked to be off, so the watched folder over it is not in conflict
            var outer = w.Registry.Register(new LibraryRootSetting { path = w.Obs, watch = true, recursive = true }, suspendConflicting: true);
            Assert.True(outer.Ok, outer.Detail);
            Assert.Null(outer.Suspended?.FirstOrDefault());
        }

        static string Inner(WatchEnv w) {
            string inner = Path.Combine(w.Obs, "Jogos");
            Directory.CreateDirectory(inner);
            return inner;
        }
    }
}
