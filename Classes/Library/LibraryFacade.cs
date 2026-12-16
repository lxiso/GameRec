using RePlays.Capture;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RePlays.Library {
    // everything the listing needs from the outside, in one place: the folder, what is being recorded, the metadata, the
    // pictures and how the interface is told where to fetch the files. The application gives the real ones; the tests give
    // a temporary folder and fakes
    public sealed class ListingServices {
        public Func<string> PlaysFolder { get; set; }
        public Func<string, bool> IsBeingRecorded { get; set; } = _ => false;
        public MediaMetadataService Metadata { get; set; }
        public IThumbnailMaker Thumbnails { get; set; }
        // the "folder" of a Video: where the interface builds the address of the file from
        public Func<string, bool, string> FolderUrl { get; set; }
        public Action<string> Log { get; set; } = _ => { };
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

        public LibraryFacade(JsonJournalStore store, ListingServices services, Func<DateTime> utcNow = null) {
            this.store = store;
            this.services = services;
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        public JsonJournalStore Store => store;

        void EnsureLoaded() {
            if (loaded) return;
            var report = store.Load();
            if (report.NeedsRebuild || report.JournalDamaged) services.Log("The library index was repaired from the disk: " + (report.CorruptSnapshotKeptAs ?? report.JournalKeptAs ?? "journal"));
            loaded = true;
        }

        // brings the index to the state of the disk. The first time it is the migration (which only reads)
        public ReconcileResult Refresh() {
            lock (gate) {
                EnsureLoaded();
                string root = services.PlaysFolder();
                var now = utcNow();
                // the recordings folder was changed by the user: what was in the old one is kept, as an external root
                LibraryIndexer.DemoteMainRootIfMoved(store, root, now, services.Log);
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
                string playsFolder = services.PlaysFolder();
                string rootName = Path.GetFileName(Path.GetFullPath(playsFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string rootFull = Path.GetFullPath(playsFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                var listed = LibraryListing.Build(store.Items, store.Roots, rootName, game, sortBy, r => services.IsBeingRecorded(FullPath(rootFull, r.Rel)));
                if (listed == null) return null;

                var videoList = new VideoList {
                    game = game,
                    games = listed.Games,
                    sortBy = sortBy,
                    sessions = [],
                    clips = [],
                    screenshots = [],
                    corrupted = [],
                };

                foreach (var media in listed.Ordered) {
                    string full = FullPath(rootFull, media.Rel);
                    if (!File.Exists(full)) continue;
                    string fileName = media.FileName;
                    DateTime date = media.CapturedAtUtc.ToLocalTime();

                    if (media.Kind == MediaKind.Screenshot) {
                        var shotThumb = services.Thumbnails.ScreenshotThumbnail(full);
                        if (!File.Exists(shotThumb)) continue;
                        var shot = new Video {
                            size = media.Size,
                            metadata = services.Metadata.GetOrCreateScreenshot(full),
                            date = date,
                            fileName = fileName,
                            game = media.Game,
                            thumbnail = Path.GetFileName(shotThumb),
                            folder = services.FolderUrl(full, isRePlaysWebView),
                            id = media.Id,
                            favorite = media.Favorite,
                            tags = media.Tags,
                        };
                        videoList.screenshots.Add(shot);
                        videoList.screenshotsSize += shot.size;
                        continue;
                    }

                    // the metadata is the one thing read from the file system here, and the probe is made once: what it
                    // finds is put in the index, so the next listing does not ask again
                    var metadata = services.Metadata.GetOrCreate(full);
                    RememberProbe(media.Id, metadata);
                    var video = new Video {
                        size = media.Size,
                        metadata = metadata,
                        date = date,
                        fileName = fileName,
                        game = media.Game,
                        folder = services.FolderUrl(full, isRePlaysWebView),
                        id = media.Id,
                        favorite = media.Favorite,
                        tags = media.Tags,
                    };
                    var thumb = services.Thumbnails.VideoThumbnail(full, metadata.duration);
                    if (!File.Exists(thumb)) continue;
                    video.thumbnail = Path.GetFileName(thumb);

                    if (media.Kind == MediaKind.Session) {
                        videoList.sessions.Add(video);
                        videoList.sessionsSize += video.size;
                    }
                    else {
                        videoList.clips.Add(video);
                        videoList.clipsSize += video.size;
                    }
                    if (video.metadata.duration == 0) videoList.corrupted.Add(video);
                }
                services.Log($"Parsed '{videoList.sessions.Count + videoList.clips.Count}' video files from the index. Sessions: {videoList.sessions.Count}, Clips: {videoList.clips.Count}, Corrupted: {videoList.corrupted.Count}.");
                return videoList;
            }
        }

        static string FullPath(string rootFull, string rel) => Path.Combine(rootFull, rel.Replace('/', Path.DirectorySeparatorChar));

        void RememberProbe(string id, VideoMetadata metadata) {
            var record = store.Find(id);
            if (record == null) return;
            bool probed = metadata.duration > 0 && metadata.fps > 0;
            if (record.DurationSec == metadata.duration && record.Fps == metadata.fps && (record.Probe == ProbeState.Done) == probed) return;
            record.DurationSec = metadata.duration;
            record.Fps = metadata.fps;
            // a file the recorder is still writing, or one that gave no duration: asked again next time
            record.Probe = probed ? ProbeState.Done : ProbeState.Pending;
            store.Apply(JournalOp.Upsert(record));
        }
    }
}
