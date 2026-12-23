using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RePlays.Library {
    // what the interface asks of the library: queries now, and the operations of the next steps. It is the one object the
    // messages talk to, so that no logic sits in the switch of the messages
    public sealed partial class LibraryService {
        readonly LibraryFacade facade;
        readonly ListingServices services;
        readonly Func<DateTime> clock;
        DateTime lastRefreshUtc = DateTime.MinValue;
        readonly object refreshGate = new();

        // how old the index may be for a query to be answered from it: typing in the search box must not scan the disk on
        // every key, and anything that changes the library says so (see Changed)
        public static readonly TimeSpan RefreshAfter = TimeSpan.FromSeconds(10);

        // everything that changes a file of the library goes through this: it refuses the folders the library only reads
        readonly IFileOps files;
        readonly TrashService trash;
        bool trashReconciled;

        public LibraryService(LibraryFacade facade, ListingServices services, Func<DateTime> clock = null, IFileOps fileOps = null) {
            this.facade = facade;
            this.services = services;
            this.clock = clock ?? (() => DateTime.UtcNow);
            files = new LibraryFileOps(fileOps ?? DiskFileOps.Instance, () => facade.Store.Roots);
            trash = new TrashService(facade.Store, files, () => this.clock(), services.Log);
        }

        public JsonJournalStore Store => facade.Store;

        // bringing in files from elsewhere (preview, copy or reference, the ledger). Set by whoever has the real ffprobe and the
        // volume; there is no screen for it yet
        public ImportService Import { get; set; }

        // something changed on the disk or in the index: the next query reads the disk again
        public void Changed() {
            lock (refreshGate) lastRefreshUtc = DateTime.MinValue;
        }

        void RefreshIfStale() {
            lock (refreshGate) {
                if (clock() - lastRefreshUtc < RefreshAfter) return;
                facade.Refresh();
                ReconcileTrashOnce();
                lastRefreshUtc = clock();
            }
        }

        IReadOnlyList<LibraryAlbum> Albums() => facade.Store.Albums;

        string RootFull => Path.GetFullPath(services.PlaysFolder()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        public LibraryPage Query(LibraryQuery query, bool isRePlaysWebView) {
            RefreshIfStale();
            string rootFull = RootFull;
            var store = facade.Store;
            var page = LibraryQueryEngine.Run(store.ReadOnlyItems(), store.Roots, Albums(), query, Path.GetFileName(rootFull), store.Revision, services.Zone);
            var withoutPicture = new List<string>();
            foreach (var item in page.Items) Decorate(item, rootFull, isRePlaysWebView, withoutPicture);
            // the pictures of the references on the page that are not made yet: the visible first, behind the listing
            if (withoutPicture.Count > 0) facade.Probes.EnqueueRange(withoutPicture, ProbePriority.Visible);
            return page;
        }

        // only the items of the page are looked at on the disk: the name of their picture and what their sidecar says
        void Decorate(LibraryItemDto item, string rootFull, bool isRePlaysWebView, List<string> withoutPicture) {
            var record = facade.Store.Find(item.Id);
            if (record == null) return;
            var root = facade.Store.FindRoot(record.RootId);
            if (string.IsNullOrEmpty(record.Rel)) return;
            string full = Path.Combine(rootFull, record.Rel.Replace('/', Path.DirectorySeparatorChar));
            // a file of an external root is not served by the recordings folder: it is fetched by its id (see ExternalMediaFileProvider),
            // from the address the host makes, and its picture is the application's own. The sidecar is not read: there is none
            if (root != null && root.Kind == RootKind.External) {
                item.MediaUrl = services.ExternalLinks?.MediaUrl(record.Id, item.FileName, facade.VerifiedFileAddress(record.Id, isRePlaysWebView), isRePlaysWebView);
                if (services.ExternalThumbnails != null) {
                    if (services.ExternalThumbnails.Find(record.Id) != null) item.ThumbUrl = services.ExternalLinks?.ThumbnailUrl(record.Id);
                    else if (record.State == ItemState.Ok) withoutPicture.Add(record.Id);
                }
            }
            else if (root == null || root.Kind == RootKind.Library) {
                item.Folder = services.FolderUrl(full, isRePlaysWebView);
                string thumbs = Path.Combine(Path.GetDirectoryName(full), ".thumbs");
                string stem = Path.GetFileNameWithoutExtension(full);
                foreach (string ext in new[] { ".jpg", ".webp", ".png" }) {
                    if (File.Exists(Path.Combine(thumbs, stem + ext))) {
                        item.Thumbnail = stem + ext;
                        break;
                    }
                }
                (item.MediaUrl, item.ThumbUrl) = LibraryFacade.OwnAddresses(item.Folder, full, item.Game, item.Thumbnail);
                if (record.State == ItemState.Ok) item.Metadata = services.Metadata.Get(full);
            }
        }

        // where a media is on the disk, for what only needs to show it to the user (open its folder). By id: the interface does not say
        // which file. A reference is found through the same checks that serve it; a recording must be under the recordings folder
        public string PathOf(string mediaId) {
            if (string.IsNullOrEmpty(mediaId)) return null;
            var record = facade.Store.Find(mediaId);
            if (record == null) return null;
            var root = facade.Store.FindRoot(record.RootId);
            if (root != null && root.Kind == RootKind.External) return facade.ExternalResolver.ResolveVideo(mediaId);
            if (string.IsNullOrEmpty(record.Rel)) return null;
            string full = Path.GetFullPath(Path.Combine(RootFull, record.Rel.Replace('/', Path.DirectorySeparatorChar)));
            return ImportPaths.IsUnder(full, RootFull) && File.Exists(full) ? full : null;
        }

        public static string Serialize(object value) => JsonSerializer.Serialize(value, LibraryJson.Options);
    }
}
