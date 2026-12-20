using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Library {
    public sealed class ListedMedia {
        public string Id { get; set; }
        public string Rel { get; set; }
        public string Game { get; set; }
        public string FileName { get; set; }
        public long Size { get; set; }
        public DateTime CapturedAtUtc { get; set; }
        public MediaKind Kind { get; set; }
        public string RootId { get; set; }
        // the file is in a folder the library only reads (a reference)
        public bool External { get; set; }
        public MediaOrigin Origin { get; set; }
        public double? DurationSec { get; set; }
        public double? Fps { get; set; }
        public ProbeState Probe { get; set; }
        public ItemState State { get; set; }
        public bool Favorite { get; set; }
        public List<string> Tags { get; set; } = new();
    }

    // the three lists the interface has always had (sessions, clips, screenshots), the ones that look corrupted, the
    // games and the sizes, now read from the index instead of from the disk
    public sealed class ListedLibrary {
        public List<string> Games { get; set; } = new();
        public List<ListedMedia> Sessions { get; set; } = new();
        public List<ListedMedia> Clips { get; set; } = new();
        public List<ListedMedia> Screenshots { get; set; } = new();
        public List<ListedMedia> Corrupted { get; set; } = new();
        // every media of the three lists, in the order asked for
        public List<ListedMedia> Ordered { get; set; } = new();
        public long SessionsSize { get; set; }
        public long ClipsSize { get; set; }
        public long ScreenshotsSize { get; set; }
    }

    public static class LibraryListing {
        public const string AllGames = "All Games";

        static bool IsKeptFromAMovedFolder(MediaRecord record, List<LibraryRoot> roots) =>
            record.Kind == MediaKind.Import && record.ImportMode == null && roots.FirstOrDefault(x => x.Id == record.RootId)?.Kind == RootKind.External;

        // null for a sort the listing does not know, as it has always been
        public static ListedLibrary Build(IEnumerable<MediaRecord> records, IEnumerable<LibraryRoot> roots, string rootFolderName, string game, string sortBy, Func<MediaRecord, bool> isBeingRecorded = null) {
            if (sortBy != "Latest" && sortBy != "Oldest" && sortBy != "Smallest" && sortBy != "Largest") return null;

            // missing and offline items are not listed (they will have their own filter); the order has a tie-break on the
            // id, so two files with the same date do not swap places between two calls
            var rootList = roots.ToList();
            // what was brought in by the import (a copy in the recordings folder, a reference) is listed with the clips. What was
            // kept from a recordings folder the user moved away from (an import with no mode, in a root that is only read) is not:
            // it is a whole library, found by the query and by the root, and listing it here would make a picture of every video
            var visible = records.Where(r => Availability.Effective(r, rootList) == ItemState.Ok && !IsKeptFromAMovedFolder(r, rootList)).ToList();
            IEnumerable<MediaRecord> ordered = sortBy switch {
                "Latest" => visible.OrderByDescending(r => r.CapturedAtUtc).ThenBy(r => r.Id, StringComparer.Ordinal),
                "Oldest" => visible.OrderBy(r => r.CapturedAtUtc).ThenBy(r => r.Id, StringComparer.Ordinal),
                "Smallest" => visible.OrderBy(r => r.SizeBytes).ThenBy(r => r.Id, StringComparer.Ordinal),
                _ => visible.OrderByDescending(r => r.SizeBytes).ThenBy(r => r.Id, StringComparer.Ordinal),
            };

            var list = new ListedLibrary();
            foreach (var record in ordered) {
                // the recording in progress is not a video yet
                if (isBeingRecorded != null && isBeingRecorded(record)) continue;
                string recordGame = record.Game ?? MediaKinds.GameOf(record.Rel, rootFolderName);
                if (!list.Games.Contains(recordGame)) list.Games.Add(recordGame);
                if (game != AllGames && game != recordGame) continue;

                var media = new ListedMedia {
                    Id = record.Id,
                    Rel = record.Rel,
                    Game = recordGame,
                    FileName = record.Rel.Substring(record.Rel.LastIndexOf('/') + 1),
                    Size = record.SizeBytes,
                    CapturedAtUtc = record.CapturedAtUtc,
                    Kind = record.KindOverride ?? record.Kind,
                    RootId = record.RootId,
                    External = rootList.FirstOrDefault(x => x.Id == record.RootId)?.Kind == RootKind.External,
                    Origin = record.Origin,
                    DurationSec = record.DurationSec,
                    Fps = record.Fps,
                    Probe = record.Probe,
                    State = record.State,
                    Favorite = record.Favorite,
                    Tags = record.Tags.ToList(),
                };
                list.Ordered.Add(media);
                switch (media.Kind) {
                    case MediaKind.Screenshot:
                        list.Screenshots.Add(media);
                        list.ScreenshotsSize += media.Size;
                        continue;
                    case MediaKind.Session:
                        list.Sessions.Add(media);
                        list.SessionsSize += media.Size;
                        break;
                    default:
                        list.Clips.Add(media);
                        list.ClipsSize += media.Size;
                        break;
                }
                // a duration of zero that was read from the file: a video that did not finish. One that was not read
                // yet (probe pending) is not known to be corrupted
                if (record.Probe != ProbeState.Pending && record.DurationSec is null or 0) list.Corrupted.Add(media);
            }
            list.Games.Sort();
            return list;
        }
    }
}
