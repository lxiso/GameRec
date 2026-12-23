using RePlays.Capture;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RePlays.Library {
    // everything the listing needs from the outside, in one place: the folder, what is being recorded, the metadata, the
    // pictures and how the interface is told where to fetch the files. The application gives the real ones; the tests give
    // a temporary folder and fakes
    public sealed class ListingServices {
        public Func<string> PlaysFolder { get; set; }
        public Func<string, bool> IsBeingRecorded { get; set; } = _ => false;
        // is anything being recorded at all: the background work waits while it is
        public Func<bool> IsRecording { get; set; } = () => false;
        public MediaMetadataService Metadata { get; set; }
        public IThumbnailMaker Thumbnails { get; set; }
        // the "folder" of a Video: where the interface builds the address of the file from
        public Func<string, bool, string> FolderUrl { get; set; }
        public Action<string> Log { get; set; } = _ => { };
        // the files the library keeps outside the recordings folder (references): how the interface is told where to fetch
        // them, and the pictures made for them. Without them an external media is listed with no address and no picture
        public ExternalMediaLinks ExternalLinks { get; set; }
        public IExternalFileInspector ExternalInspector { get; set; }
        public IExternalThumbnailMaker ExternalThumbnails { get; set; }
        public TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;
    }

    // the listing as it was before the library had an index: every file is looked for on the disk on every call.
    // Kept as it was (GetAllVideosLegacy) so that the index can be held against it, and as the way back
    public static class LegacyListing {
        public static VideoList Build(ListingServices services, string game, string sortBy, bool isRePlaysWebView) {
            // .png is only there for the screenshots (-shot): a png that is not one is skipped below
            var videoExtensions = new[] { ".mp4", ".mkv", ".mov", ".flv", ".png" };
            string playsFolder = services.PlaysFolder();
            List<FileInfo> allfiles = [];
            switch (sortBy) {
                case "Latest":
                    allfiles = new DirectoryInfo(playsFolder)
                        .EnumerateFiles("*.*", SearchOption.AllDirectories)
                        .Where(file => videoExtensions.Any(file.Extension.Equals))
                        .OrderByDescending(file => file.CreationTime)
                        .ToList();
                    break;
                case "Oldest":
                    allfiles = new DirectoryInfo(playsFolder)
                        .EnumerateFiles("*.*", SearchOption.AllDirectories)
                        .Where(file => videoExtensions.Any(file.Extension.Equals))
                        .OrderBy(file => file.CreationTime)
                        .ToList();
                    break;
                case "Smallest":
                    allfiles = new DirectoryInfo(playsFolder)
                        .EnumerateFiles("*.*", SearchOption.AllDirectories)
                        .Where(file => videoExtensions.Any(file.Extension.Equals))
                        .OrderBy(file => file.Length)
                        .ToList();
                    break;
                case "Largest":
                    allfiles = new DirectoryInfo(playsFolder)
                        .EnumerateFiles("*.*", SearchOption.AllDirectories)
                        .Where(file => videoExtensions.Any(file.Extension.Equals))
                        .OrderByDescending(file => file.Length)
                        .ToList();
                    break;
                default:
                    return null;
            }

            VideoList videoList = new() {
                game = game,
                games = [],
                sortBy = sortBy,
                sessions = [],
                clips = [],
                screenshots = [],
                corrupted = []
            };

            services.Log($"Found '{allfiles.Count}' video files in {playsFolder}");

            foreach (FileInfo file in allfiles) {
                var fileWithoutExt = Path.GetFileNameWithoutExtension(file.FullName);

                // a screenshot: a png named -shot, in the folder of its game. It has no duration and nothing to
                // probe, so it is listed without ffprobe and apart from the videos
                if (file.Extension.Equals(".png")) {
                    if (!fileWithoutExt.EndsWith("-shot") || !file.Exists) continue;
                    string shotGame = Path.GetFileName(Path.GetDirectoryName(file.FullName));
                    if (shotGame == ".thumbs" || shotGame == ".staging") continue;
                    if (!videoList.games.Contains(shotGame)) videoList.games.Add(shotGame);
                    if (!game.Equals(shotGame) && !game.Equals("All Games")) continue;
                    var shotThumb = services.Thumbnails.ScreenshotThumbnail(file.FullName);
                    if (!File.Exists(shotThumb)) continue;
                    Video shot = new() {
                        size = file.Length,
                        metadata = services.Metadata.GetOrCreateScreenshot(file.FullName),
                        date = file.CreationTime,
                        fileName = Path.GetFileName(file.FullName),
                        game = shotGame,
                        thumbnail = Path.GetFileName(shotThumb),
                        folder = services.FolderUrl(file.FullName, isRePlaysWebView),
                    };
                    videoList.screenshots.Add(shot);
                    videoList.screenshotsSize += shot.size;
                    continue;
                }

                if (!(fileWithoutExt.EndsWith("-ses") || fileWithoutExt.EndsWith("-man") || fileWithoutExt.EndsWith("-clp")) || !file.Exists) continue;
                if (services.IsBeingRecorded(file.FullName)) continue;

                Video video = new() {
                    size = file.Length,
                    metadata = services.Metadata.GetOrCreate(file.FullName),
                    date = file.CreationTime,
                    fileName = Path.GetFileName(file.FullName),
                    game = Path.GetFileName(Path.GetDirectoryName(file.FullName)),
                    folder = services.FolderUrl(file.FullName, isRePlaysWebView),
                };

                if (!videoList.games.Contains(video.game)) videoList.games.Add(video.game);

                if (!game.Equals(Path.GetFileName(Path.GetDirectoryName(file.FullName))) && !game.Equals("All Games")) continue;

                var thumb = services.Thumbnails.VideoThumbnail(file.FullName, video.metadata.duration);
                if (!File.Exists(thumb)) continue;
                video.thumbnail = Path.GetFileName(thumb);

                if (fileWithoutExt.EndsWith("-ses") || fileWithoutExt.EndsWith("-man")) {
                    videoList.sessions.Add(video);
                    videoList.sessionsSize += video.size;
                }
                else {
                    videoList.clips.Add(video);
                    videoList.clipsSize += video.size;
                }

                if (video.metadata.duration == 0) {
                    videoList.corrupted.Add(video);
                }
            }
            services.Log($"Parsed '{videoList.sessions.Count + videoList.clips.Count}' video files. Sessions: {videoList.sessions.Count}, Clips: {videoList.clips.Count}, Corrupted: {videoList.corrupted.Count}.");

            videoList.games.Sort();

            return videoList;
        }
    }

    // the listing read from the library index. The index is brought in line with the disk first (a scan of names, sizes and
    // dates), then the lists are made from it; what is read from a file (its metadata, a probe, a picture) is read only for
    // what ends up in the list, and only when the index does not already know it
    public sealed class LibraryFacade {
        readonly JsonJournalStore store;
        readonly ListingServices services;
        readonly Func<DateTime> utcNow;
        readonly object gate = new();
        bool loaded;

        public LibraryFacade(JsonJournalStore store, ListingServices services, Func<DateTime> utcNow = null, TimeSpan? probePoll = null, TimeSpan? probeNotifyEvery = null) {
            this.store = store;
            this.services = services;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            Probes = new ProbeQueue(Process, () => services.IsRecording(), null, probePoll, probeNotifyEvery, services.Log);
        }

        public JsonJournalStore Store => store;

        ExternalMediaResolver externalResolver;

        // the checks of a reference before it is read or its file is named to the interface (the same ones the server makes)
        public ExternalMediaResolver ExternalResolver => externalResolver ??= new ExternalMediaResolver(store, () => null, services.ExternalInspector);

        // the file address of a reference, or null. The address of the server needs none, and the listing does not ask the disk about
        // a file it only names by id; a file address (an opt-in) is given only for a file that was checked whole
        public string VerifiedFileAddress(string mediaId, bool isRePlaysWebView) =>
            services.ExternalLinks != null && services.ExternalLinks.WantsFileUri(isRePlaysWebView) ? ExternalResolver.ResolveVideo(mediaId) : null;

        // the probes and the pictures, made one at a time behind the listing (see ProbeQueue). Listing does not wait for them
        public ProbeQueue Probes { get; }

        void EnsureLoaded() {
            if (loaded) return;
            var report = store.Load();
            if (report.NeedsRebuild || report.JournalDamaged) services.Log("The library index was repaired from the disk: " + (report.CorruptSnapshotKeptAs ?? report.JournalKeptAs ?? "journal"));
            loaded = true;
        }

        // reads the index from its files if that was not done yet (no scan of the disk): what only looks records up needs this
        public void EnsureStoreLoaded() {
            lock (gate) EnsureLoaded();
        }

        // brings the index to the state of the disk. The first time it is the migration (which only reads)
        public ReconcileResult Refresh() {
            lock (gate) {
                EnsureLoaded();
                string root = services.PlaysFolder();
                var now = utcNow();
                // the recordings folder was changed by the user: what was in the old one is kept, as an external root
                LibraryIndexer.DemoteMainRootIfMoved(store, root, now, services.Log);
                LibraryIndexer.ReclaimFormerMain(store, root, null, services.Log);
                var result = LibraryIndexer.V0ToV1(store, root, now, services.Zone, null, services.Log);
                if (result.AlreadyDone) result = LibraryIndexer.Reconcile(store, LibraryIndexer.MainRootId, RootKind.Library, root, now, services.Zone, null, services.Log);
                if (store.Report.NeedsRebuild && !result.RootOffline) {
                    store.Compact();
                    store.Report.NeedsRebuild = false;
                }
                return result;
            }
        }

        public VideoList Build(string game, string sortBy, bool isRePlaysWebView) {
            lock (gate) {
                Refresh();
                // numbered after the index is brought up to date: a higher number is a list read later
                long revision = VideoList.NextRevision();
                string playsFolder = services.PlaysFolder();
                string rootName = Path.GetFileName(Path.GetFullPath(playsFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string rootFull = Path.GetFullPath(playsFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                var listed = LibraryListing.Build(store.Items, store.Roots, rootName, game, sortBy, r => services.IsBeingRecorded(FullPath(rootFull, r.Rel)));
                if (listed == null) return null;

                var videoList = new VideoList {
                    game = game,
                    games = listed.Games,
                    sortBy = sortBy,
                    revision = revision,
                    sessions = [],
                    clips = [],
                    screenshots = [],
                    corrupted = [],
                };

                var visible = new List<string>();
                foreach (var media in listed.Ordered) {
                    if (media.External) {
                        AddExternal(media, videoList, visible, isRePlaysWebView);
                        continue;
                    }
                    string full = FullPath(rootFull, media.Rel);
                    if (!File.Exists(full)) continue;
                    string fileName = media.FileName;
                    DateTime date = media.CapturedAtUtc.ToLocalTime();
                    // only what is there already is looked at: what is not is asked of the queue, and the media is listed
                    // without its picture (the interface shows a placeholder) until the queue has made it
                    string thumb = ThumbnailFiles.Find(full);
                    bool pending = media.Probe == ProbeState.Pending;
                    if (thumb == null || (media.Kind != MediaKind.Screenshot && media.Probe != ProbeState.Done)) visible.Add(media.Id);

                    string folderUrl = services.FolderUrl(full, isRePlaysWebView);
                    var own = OwnAddresses(folderUrl, full, media.Game, thumb == null ? null : Path.GetFileName(thumb));
                    if (media.Kind == MediaKind.Screenshot) {
                        var shot = new Video {
                            size = media.Size,
                            metadata = services.Metadata.GetOrCreateScreenshot(full),
                            date = date,
                            fileName = fileName,
                            game = media.Game,
                            thumbnail = thumb == null ? "" : Path.GetFileName(thumb),
                            thumbnailPending = thumb == null,
                            folder = folderUrl,
                            mediaUrl = own.Media,
                            thumbUrl = own.Thumb,
                            id = media.Id,
                            favorite = media.Favorite,
                            tags = media.Tags,
                        };
                        videoList.screenshots.Add(shot);
                        videoList.screenshotsSize += shot.size;
                        continue;
                    }

                    // the sidecar is read when it is there, never made here: the duration the index knows stands in for the
                    // one a probe has not found yet
                    var metadata = services.Metadata.Get(full) ?? new VideoMetadata { filePath = MediaMetadataService.SidecarPath(full) };
                    if (metadata.duration == 0 && media.DurationSec > 0) {
                        metadata.duration = media.DurationSec.Value;
                        if (metadata.fps == 0 && media.Fps > 0) metadata.fps = media.Fps.Value;
                    }
                    var video = new Video {
                        size = media.Size,
                        metadata = metadata,
                        date = date,
                        fileName = fileName,
                        game = media.Game,
                        thumbnail = thumb == null ? "" : Path.GetFileName(thumb),
                        thumbnailPending = thumb == null,
                        folder = folderUrl,
                        mediaUrl = own.Media,
                        thumbUrl = own.Thumb,
                        id = media.Id,
                        favorite = media.Favorite,
                        tags = media.Tags,
                        imported = media.Origin != MediaOrigin.Recorded,
                    };

                    if (media.Kind == MediaKind.Session) {
                        videoList.sessions.Add(video);
                        videoList.sessionsSize += video.size;
                    }
                    else {
                        videoList.clips.Add(video);
                        videoList.clipsSize += video.size;
                    }
                    // a video whose length is not known yet is not a damaged one: it is said to be damaged only once it was probed
                    if (video.metadata.duration == 0 && !pending) videoList.corrupted.Add(video);
                }
                QueueWork(visible, listed.Ordered.Select(m => m.Id).ToHashSet(StringComparer.Ordinal));
                services.Log($"Parsed '{videoList.sessions.Count + videoList.clips.Count}' video files from the index. Sessions: {videoList.sessions.Count}, Clips: {videoList.clips.Count}, Corrupted: {videoList.corrupted.Count}.");
                return videoList;
            }
        }

        // a reference: a file that stays where it is, in a folder the library only reads. It is listed from what the index knows
        // of it (the size and the length were read when it was imported), without looking at the disk: a folder on a slow or
        // gone volume must not hold the listing, and the state of the root says whether the file can be reached. No sidecar is
        // read or made (that would be a file next to the user's), and the picture is the application's own
        void AddExternal(ListedMedia media, VideoList videoList, List<string> visible, bool isRePlaysWebView) {
            var root = store.FindRoot(media.RootId);
            if (root == null || string.IsNullOrEmpty(root.Path) || media.Kind == MediaKind.Screenshot) return;
            string verified = VerifiedFileAddress(media.Id, isRePlaysWebView);
            string thumb = services.ExternalThumbnails?.Find(media.Id);
            if (thumb == null && services.ExternalThumbnails != null) visible.Add(media.Id);
            var video = new Video {
                size = media.Size,
                metadata = new VideoMetadata { duration = media.DurationSec ?? 0, fps = media.Fps ?? 0, mediaId = media.Id },
                date = media.CapturedAtUtc.ToLocalTime(),
                fileName = media.FileName,
                game = media.Game,
                thumbnail = "",
                thumbnailPending = thumb == null,
                folder = "",
                id = media.Id,
                favorite = media.Favorite,
                tags = media.Tags,
                imported = true,
                external = true,
                mediaUrl = services.ExternalLinks?.MediaUrl(media.Id, media.FileName, verified, isRePlaysWebView),
                thumbUrl = thumb == null ? null : services.ExternalLinks?.ThumbnailUrl(media.Id),
            };
            // a reference weighs nothing on the disk of the library: it is shown with its size but not counted in the sizes of the lists
            if (media.Kind == MediaKind.Session) videoList.sessions.Add(video);
            else videoList.clips.Add(video);
        }

        // the addresses of a file of the recordings folder that is not in the folder named after its game: an exported clip (in Exports,
        // with the game it was cut from) or a media whose game the user changed. The interface makes the others itself, as
        // folder/game/file, and that would be a file that does not exist here. (null, null) when the folder is the game's
        public static (string Media, string Thumb) OwnAddresses(string folderUrl, string full, string game, string thumbName) {
            string directory = Path.GetFileName(Path.GetDirectoryName(full));
            if (string.IsNullOrEmpty(directory) || string.Equals(directory, game, StringComparison.Ordinal)) return (null, null);
            string at = $"{folderUrl}/{Uri.EscapeDataString(directory)}";
            return ($"{at}/{Uri.EscapeDataString(Path.GetFileName(full))}", string.IsNullOrEmpty(thumbName) ? null : $"{at}/.thumbs/{Uri.EscapeDataString(thumbName)}");
        }

        // the file "game/name" is, as the interface calls the media it does not name by id: the path in the recordings folder. What is
        // at that very path comes first; else the one media with that game and that name (see OwnAddresses). More than one is
        // none: the name is given back as it came, and nothing is guessed
        public string RelOf(string key) {
            if (string.IsNullOrEmpty(key)) return key;
            string wanted = key.Replace('\\', '/').TrimStart('/');
            int slash = wanted.IndexOf('/');
            if (slash <= 0) return key;
            string game = wanted.Substring(0, slash), name = wanted.Substring(slash + 1);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string found = null;
            foreach (var item in store.Items) {
                if (item.RootId != LibraryIndexer.MainRootId || string.IsNullOrEmpty(item.Rel)) continue;
                if (string.Equals(item.Rel, wanted, comparison)) return key;
                if (item.State != ItemState.Ok || !string.Equals(item.Game, game, StringComparison.Ordinal)) continue;
                if (!string.Equals(item.Rel.Substring(item.Rel.LastIndexOf('/') + 1), name, comparison)) continue;
                // the exact path may still come: two media of one name are seen to the end
                found = found == null ? item.Rel : "";
            }
            return string.IsNullOrEmpty(found) ? key : found;
        }

        static string FullPath(string rootFull, string rel) => Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar));

        // what the listing found missing goes to the queue, the visible first (in the order they are listed), then the rest of
        // the library that was never probed. Nothing here touches the disk
        void QueueWork(List<string> visible, HashSet<string> listedIds) {
            Probes.EnqueueRange(visible, ProbePriority.Visible);
            var background = store.Items
                .Where(i => i.RootId == LibraryIndexer.MainRootId && i.State == ItemState.Ok && i.Probe != ProbeState.Done && i.Kind != MediaKind.Screenshot && !listedIds.Contains(i.Id))
                .OrderByDescending(i => i.CapturedAtUtc)
                .Select(i => i.Id);
            Probes.EnqueueRange(background, ProbePriority.Background);
        }

        // the picture of a reference, in the folder of the application. What the import read (the length) is in the index; nothing
        // is written next to the file. The root being offline is not the file being gone: the job is left for the next listing
        ProbeJobResult ProcessExternal(MediaRecord record, LibraryRoot root, CancellationToken cancel) {
            if (services.ExternalThumbnails == null || string.IsNullOrEmpty(root.Path)) return ProbeJobResult.Failed;
            if (record.State == ItemState.Missing) return ProbeJobResult.Missing;
            if (root.State == RootState.Offline) return ProbeJobResult.Skipped;
            if (services.ExternalThumbnails.Find(record.Id) != null) return ProbeJobResult.Done;
            // the checks the server makes before it opens the file: the index may be damaged, and something on the way may have
            // become a link since the import. A process is never given a path that was not checked
            var resolution = ExternalResolver.Resolve(record, root, out string full);
            if (resolution == ExternalResolution.Gone) return ProbeJobResult.Missing;
            if (resolution != ExternalResolution.Ok) return ProbeJobResult.Failed;
            if (record.DurationSec is not > 0) return ProbeJobResult.Failed;
            cancel.ThrowIfCancellationRequested();
            return services.ExternalThumbnails.Make(full, record.DurationSec.Value, record.Id, cancel) != null ? ProbeJobResult.Done : ProbeJobResult.Failed;
        }

        // the work on one media, on the thread of the queue: the probe, the picture, and what was found put in the index.
        // Nothing here holds the lock of the listing, so a listing is never held up behind a process
        ProbeJobResult Process(string id, CancellationToken cancel) {
            var record = store.Find(id);
            if (record == null) return ProbeJobResult.Missing;
            var recordRoot = store.FindRoot(record.RootId);
            if (recordRoot != null && recordRoot.Kind == RootKind.External) return ProcessExternal(record, recordRoot, cancel);
            if (record.RootId != LibraryIndexer.MainRootId) return ProbeJobResult.Missing;
            string root = Path.GetFullPath(services.PlaysFolder()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full = FullPath(root, record.Rel);
            if (!File.Exists(full)) return ProbeJobResult.Missing;
            // still being written: probing it now would give a duration of 0 or a part of it
            if (services.IsBeingRecorded(full)) return ProbeJobResult.Skipped;
            cancel.ThrowIfCancellationRequested();

            if (record.Kind == MediaKind.Screenshot) {
                services.Metadata.GetOrCreateScreenshot(full);
                string shot = services.Thumbnails.ScreenshotThumbnail(full);
                return File.Exists(shot) ? ProbeJobResult.Done : ProbeJobResult.Failed;
            }

            var metadata = services.Metadata.GetOrCreate(full);
            cancel.ThrowIfCancellationRequested();
            bool probed = metadata.duration > 0 && metadata.fps > 0;
            store.Update(id, r => {
                var state = probed ? ProbeState.Done : ProbeState.Failed;
                if (r.DurationSec == metadata.duration && r.Fps == metadata.fps && r.Probe == state) return false;
                r.DurationSec = metadata.duration;
                r.Fps = metadata.fps;
                r.Probe = state;
                return true;
            });
            cancel.ThrowIfCancellationRequested();
            string thumb = services.Thumbnails.VideoThumbnail(full, metadata.duration);
            return probed && File.Exists(thumb) ? ProbeJobResult.Done : ProbeJobResult.Failed;
        }
    }
}
