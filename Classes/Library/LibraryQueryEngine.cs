using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RePlays.Library {
    public sealed class LibrarySort {
        // capturedAt | size | duration | title | game
        public string By { get; set; } = "capturedAt";
        // asc | desc
        public string Dir { get; set; } = "desc";
    }

    public sealed class LibraryQuery {
        public string RequestId { get; set; }
        public string Text { get; set; }
        public List<string> Games { get; set; }
        public List<string> Kinds { get; set; }
        public List<string> Roots { get; set; }
        public bool FavoritesOnly { get; set; }
        public string AlbumId { get; set; }
        public List<string> Tags { get; set; }
        // ok | offline | missing | unreadable. Default: everything but missing
        public List<string> States { get; set; }
        public DateTime? From { get; set; }
        public DateTime? To { get; set; }
        public LibrarySort Sort { get; set; } = new();
        // none | game | day | month
        public string Group { get; set; } = "none";
        public int Offset { get; set; }
        public int Limit { get; set; } = 120;
        // for the host's own use (a batch over "all the results"): no page size
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Unbounded { get; set; }
    }

    public sealed class LibraryItemDto {
        public string Id { get; set; }
        public string Kind { get; set; }
        public string Game { get; set; }
        public string Title { get; set; }
        public string FileName { get; set; }
        public DateTime CapturedAt { get; set; }
        public long Size { get; set; }
        public double? DurationSec { get; set; }
        public double? Fps { get; set; }
        public bool Favorite { get; set; }
        public List<string> Tags { get; set; } = new();
        public string State { get; set; }
        public string RootId { get; set; }
        public bool External { get; set; }
        public string Origin { get; set; }
        public string ParentId { get; set; }
        public int InAlbums { get; set; }
        public List<string> Badges { get; set; } = new();
        public string Group { get; set; }
        // the same names the interface has always used to fetch the files of a video; filled for the items of a page
        public string Thumbnail { get; set; }
        public string Folder { get; set; }
        public object Metadata { get; set; }
        // a media that is not in the recordings folder is fetched from these (the media by its id, never by a path); the
        // interface uses them when they are there
        public string MediaUrl { get; set; }
        public string ThumbUrl { get; set; }
    }

    public sealed class LibraryFacets {
        // year -> month (1-12) -> how many, over what matches everything but the dates
        public SortedDictionary<string, SortedDictionary<string, int>> Years { get; set; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, int> Games { get; set; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, int> Kinds { get; set; } = new(StringComparer.Ordinal);
    }

    public sealed class LibraryTotals {
        public int Count { get; set; }
        public long Bytes { get; set; }
    }

    public sealed class LibraryPage {
        public string RequestId { get; set; }
        public List<LibraryItemDto> Items { get; set; } = new();
        public int Total { get; set; }
        public long Revision { get; set; }
        public LibraryFacets Facets { get; set; } = new();
        public LibraryTotals Totals { get; set; } = new();
    }

    // the query of the library, over what the index holds. A pure function of the records, the roots and the albums: nothing
    // is read from the disk, so it answers in the same time whatever the disk is doing
    public static class LibraryQueryEngine {
        public const int MaxLimit = 500;
        static readonly CompareInfo Compare = CultureInfo.InvariantCulture.CompareInfo;
        const CompareOptions Loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth;

        public sealed class ParsedText {
            public List<string> Words { get; } = new();
            public List<string> Tags { get; } = new();
            public List<string> Games { get; } = new();
            public List<string> Kinds { get; } = new();
            public bool Favorite { get; set; }
        }

        // tokens separated by spaces, all of them must match. tag:x game:"Name with spaces" kind:clip is:fav are the only
        // operators; anything else, a colon included, is a word
        public static ParsedText ParseText(string text) {
            var parsed = new ParsedText();
            if (string.IsNullOrWhiteSpace(text)) return parsed;
            foreach (string token in Tokenize(text)) {
                int colon = token.IndexOf(':');
                string key = colon > 0 ? token.Substring(0, colon).ToLowerInvariant() : null;
                string value = colon > 0 ? token.Substring(colon + 1) : null;
                if (key == "tag" && value.Length > 0) parsed.Tags.Add(value);
                else if (key == "game" && value.Length > 0) parsed.Games.Add(value);
                else if (key == "kind" && value.Length > 0) parsed.Kinds.Add(value);
                else if (key == "is" && value.Equals("fav", StringComparison.OrdinalIgnoreCase)) parsed.Favorite = true;
                else parsed.Words.Add(token);
            }
            return parsed;
        }

        static IEnumerable<string> Tokenize(string text) {
            var current = new System.Text.StringBuilder();
            bool quoted = false;
            foreach (char c in text) {
                if (c == '"') {
                    quoted = !quoted;
                }
                else if (char.IsWhiteSpace(c) && !quoted) {
                    if (current.Length > 0) yield return current.ToString();
                    current.Clear();
                }
                else {
                    current.Append(c);
                }
            }
            if (current.Length > 0) yield return current.ToString();
        }

        public static bool Contains(string haystack, string needle) =>
            !string.IsNullOrEmpty(haystack) && Compare.IndexOf(haystack, needle, Loose) >= 0;

        public static LibraryPage Run(IEnumerable<MediaRecord> records, IEnumerable<LibraryRoot> roots, IEnumerable<LibraryAlbum> albums,
            LibraryQuery query, string mainRootName, long revision, TimeZoneInfo zone) {
            query ??= new LibraryQuery();
            var rootList = roots.ToList();
            var albumList = albums?.ToList() ?? new List<LibraryAlbum>();
            var parsed = ParseText(query.Text);
            var albumsOf = new Dictionary<string, List<LibraryAlbum>>();
            foreach (var album in albumList) {
                foreach (string id in album.MediaIds) {
                    if (!albumsOf.TryGetValue(id, out var list)) albumsOf[id] = list = new List<LibraryAlbum>();
                    list.Add(album);
                }
            }
            HashSet<string> inAlbum = null;
            if (!string.IsNullOrEmpty(query.AlbumId)) inAlbum = albumList.FirstOrDefault(a => a.Id == query.AlbumId)?.MediaIds.ToHashSet() ?? new HashSet<string>();

            var wantedStates = (query.States == null || query.States.Count == 0)
                ? new HashSet<string>(["ok", "offline", "unreadable", "incoming"], StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(query.States, StringComparer.OrdinalIgnoreCase);

            string GameOf(MediaRecord r) => r.Game ?? MediaKinds.GameOf(r.Rel, mainRootName);
            MediaKind KindOf(MediaRecord r) => r.KindOverride ?? r.Kind;
            string Name(string rel) => rel.Substring(rel.LastIndexOf('/') + 1);

            // everything but the dates: the facets of the timeline are counted over this, so that the months that have
            // results are shown while one of them is selected
            bool MatchesExceptDates(MediaRecord r) {
                string state = Availability.Effective(r, rootList).ToString();
                if (!wantedStates.Contains(state)) return false;
                if (query.Roots is { Count: > 0 } && !query.Roots.Contains(r.RootId)) return false;
                if (query.FavoritesOnly && !r.Favorite) return false;
                if (parsed.Favorite && !r.Favorite) return false;
                string game = GameOf(r);
                if (query.Games is { Count: > 0 } && !query.Games.Contains(game, StringComparer.Ordinal)) return false;
                string kind = KindOf(r).ToString();
                if (query.Kinds is { Count: > 0 } && !query.Kinds.Contains(kind, StringComparer.OrdinalIgnoreCase)) return false;
                if (inAlbum != null && !inAlbum.Contains(r.Id)) return false;
                if (query.Tags is { Count: > 0 } && !query.Tags.All(t => r.Tags.Contains(t, StringComparer.OrdinalIgnoreCase))) return false;
                foreach (string tag in parsed.Tags) {
                    if (!r.Tags.Any(t => Contains(t, tag))) return false;
                }
                foreach (string g in parsed.Games) {
                    if (!Contains(game, g)) return false;
                }
                // several kind: operators are alternatives, as the filter of the same name is
                if (parsed.Kinds.Count > 0 && !parsed.Kinds.Any(k => string.Equals(kind, k, StringComparison.OrdinalIgnoreCase))) return false;
                foreach (string word in parsed.Words) {
                    bool found = Contains(r.Title, word) || Contains(game, word) || Contains(Name(r.Rel), word) || r.Tags.Any(t => Contains(t, word))
                        || (albumsOf.TryGetValue(r.Id, out var memberOf) && memberOf.Any(a => Contains(a.Name, word)));
                    if (!found) return false;
                }
                return true;
            }

            var matching = records.Where(MatchesExceptDates).ToList();

            var facets = new LibraryFacets();
            foreach (var r in matching) {
                var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r.CapturedAtUtc, DateTimeKind.Utc), zone);
                string year = local.Year.ToString("D4", CultureInfo.InvariantCulture);
                string month = local.Month.ToString(CultureInfo.InvariantCulture);
                if (!facets.Years.TryGetValue(year, out var months)) facets.Years[year] = months = new SortedDictionary<string, int>(Comparer<string>.Create((a, b) => int.Parse(a, CultureInfo.InvariantCulture).CompareTo(int.Parse(b, CultureInfo.InvariantCulture))));
                months[month] = months.GetValueOrDefault(month) + 1;
                string game = GameOf(r);
                facets.Games[game] = facets.Games.GetValueOrDefault(game) + 1;
                string kind = KindOf(r).ToString();
                facets.Kinds[kind] = facets.Kinds.GetValueOrDefault(kind) + 1;
            }

            var inRange = matching.Where(r =>
                (query.From == null || r.CapturedAtUtc >= query.From.Value.ToUniversalTime()) &&
                (query.To == null || r.CapturedAtUtc < query.To.Value.ToUniversalTime())).ToList();

            bool desc = !string.Equals(query.Sort?.Dir, "asc", StringComparison.OrdinalIgnoreCase);
            Func<MediaRecord, IComparable> key = (query.Sort?.By ?? "capturedAt") switch {
                "size" => r => r.SizeBytes,
                "duration" => r => r.DurationSec ?? -1,
                "title" => r => (r.Title ?? Name(r.Rel)).ToLowerInvariant(),
                "game" => r => GameOf(r).ToLowerInvariant(),
                _ => r => r.CapturedAtUtc,
            };
            // the id decides between equal keys, so that the order does not change between two calls
            var ordered = (desc ? inRange.OrderByDescending(key) : inRange.OrderBy(key)).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();

            int limit = query.Unbounded ? int.MaxValue : Math.Clamp(query.Limit <= 0 ? 120 : query.Limit, 1, MaxLimit);
            int offset = Math.Max(0, query.Offset);
            var page = new LibraryPage {
                RequestId = query.RequestId,
                Total = ordered.Count,
                Revision = revision,
                Facets = facets,
                Totals = new LibraryTotals { Count = ordered.Count, Bytes = ordered.Sum(r => r.SizeBytes) },
            };
            foreach (var r in ordered.Skip(offset).Take(limit)) {
                var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r.CapturedAtUtc, DateTimeKind.Utc), zone);
                var rootOf = rootList.FirstOrDefault(x => x.Id == r.RootId);
                var effective = Availability.Effective(r, rootList);
                var dto = new LibraryItemDto {
                    Id = r.Id,
                    Kind = KindOf(r).ToString(),
                    Game = GameOf(r),
                    Title = r.Title,
                    FileName = Name(r.Rel),
                    CapturedAt = DateTime.SpecifyKind(r.CapturedAtUtc, DateTimeKind.Utc),
                    Size = r.SizeBytes,
                    DurationSec = r.DurationSec,
                    Fps = r.Fps,
                    Favorite = r.Favorite,
                    Tags = r.Tags.ToList(),
                    State = effective.ToString().ToLowerInvariant(),
                    RootId = r.RootId,
                    External = rootOf?.Kind == RootKind.External,
                    Origin = r.Origin.ToString().ToLowerInvariant(),
                    ParentId = r.ParentId,
                    InAlbums = albumsOf.TryGetValue(r.Id, out var m) ? m.Count : 0,
                    Group = query.Group switch {
                        "game" => GameOf(r),
                        "day" => local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        "month" => local.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                        _ => null,
                    },
                };
                if (r.Favorite) dto.Badges.Add("favorite");
                if (dto.External) dto.Badges.Add("external");
                if (effective == ItemState.Offline) dto.Badges.Add("offline");
                if (effective == ItemState.Missing) dto.Badges.Add("missing");
                if (effective == ItemState.Unreadable || r.SidecarIssue != null) dto.Badges.Add("unreadable");
                page.Items.Add(dto);
            }
            return page;
        }
    }

    public sealed class LibraryAlbum {
        public string Id { get; set; }
        public string Name { get; set; }
        public DateTime CreatedUtc { get; set; }
        public List<string> MediaIds { get; set; } = new();

        public LibraryAlbum Clone() => new() { Id = Id, Name = Name, CreatedUtc = CreatedUtc, MediaIds = new List<string>(MediaIds ?? new List<string>()) };
    }
}
