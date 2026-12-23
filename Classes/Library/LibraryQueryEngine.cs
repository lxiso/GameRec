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
        // only these media (what a project of the editor uses)
        public List<string> Ids { get; set; }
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

        // what one record is, worked out once for the whole query: the state it is seen in, its game and its kind
        struct Entry {
            public MediaRecord Record;
            public LibraryRoot Root;
            public ItemState State;
            public string Game;
            public MediaKind Kind;
        }

        static readonly Dictionary<MediaKind, string> KindNames = Enum.GetValues<MediaKind>().ToDictionary(k => k, k => k.ToString());

        // the name the interface knows a kind by (what ToString gives), without asking the enum for it on every record
        static string KindName(MediaKind kind) => KindNames.TryGetValue(kind, out string name) ? name : kind.ToString();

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

            var wantedIds = query.Ids?.ToHashSet(StringComparer.Ordinal);

            var wantedStates = (query.States == null || query.States.Count == 0)
                ? new HashSet<string>(["ok", "offline", "unreadable", "incoming"], StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(query.States, StringComparer.OrdinalIgnoreCase);
            // asked of the set once for each state there is, not once for each record
            var stateWanted = new Dictionary<ItemState, bool>();
            foreach (var known in Enum.GetValues<ItemState>()) stateWanted[known] = wantedStates.Contains(known.ToString());
            bool StateIsWanted(ItemState state) => stateWanted.TryGetValue(state, out bool wanted) ? wanted : wantedStates.Contains(state.ToString());

            // the first root with an id is the root of an item that has it (as searching the list would find)
            var rootById = new Dictionary<string, LibraryRoot>(StringComparer.Ordinal);
            LibraryRoot rootWithoutId = null;
            foreach (var root in rootList) {
                if (root.Id == null) rootWithoutId ??= root;
                else rootById.TryAdd(root.Id, root);
            }
            LibraryRoot RootOf(string id) => id == null ? rootWithoutId : rootById.GetValueOrDefault(id);

            string GameOf(MediaRecord r) => r.Game ?? MediaKinds.GameOf(r.Rel, mainRootName);
            MediaKind KindOf(MediaRecord r) => r.KindOverride ?? r.Kind;
            string Name(string rel) => rel.Substring(rel.LastIndexOf('/') + 1);

            // everything but the dates: the facets of the timeline are counted over this, so that the months that have
            // results are shown while one of them is selected
            bool MatchesExceptDates(MediaRecord r, out Entry entry) {
                entry = default;
                if (wantedIds != null && !wantedIds.Contains(r.Id)) return false;
                var root = RootOf(r.RootId);
                var state = Availability.EffectiveIn(r, root);
                if (!StateIsWanted(state)) return false;
                if (query.Roots is { Count: > 0 } && !query.Roots.Contains(r.RootId)) return false;
                if (query.FavoritesOnly && !r.Favorite) return false;
                if (parsed.Favorite && !r.Favorite) return false;
                string game = GameOf(r);
                if (query.Games is { Count: > 0 } && !query.Games.Contains(game, StringComparer.Ordinal)) return false;
                var kindValue = KindOf(r);
                string kind = KindName(kindValue);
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
                entry = new Entry { Record = r, Root = root, State = state, Game = game, Kind = kindValue };
                return true;
            }

            var matching = new List<Entry>();
            foreach (var r in records) {
                if (MatchesExceptDates(r, out var entry)) matching.Add(entry);
            }

            // counted by number and made into the names the interface knows only at the end: a record costs three
            // dictionary updates, not three formatted strings
            var monthCounts = new Dictionary<int, int>();
            var gameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var kindCounts = new Dictionary<MediaKind, int>();
            foreach (var e in matching) {
                var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(e.Record.CapturedAtUtc, DateTimeKind.Utc), zone);
                int yearMonth = local.Year * 16 + local.Month;
                monthCounts[yearMonth] = monthCounts.GetValueOrDefault(yearMonth) + 1;
                gameCounts[e.Game] = gameCounts.GetValueOrDefault(e.Game) + 1;
                kindCounts[e.Kind] = kindCounts.GetValueOrDefault(e.Kind) + 1;
            }
            var facets = new LibraryFacets();
            foreach (var (yearMonth, count) in monthCounts) {
                string year = (yearMonth >> 4).ToString("D4", CultureInfo.InvariantCulture);
                if (!facets.Years.TryGetValue(year, out var months)) facets.Years[year] = months = new SortedDictionary<string, int>(Comparer<string>.Create((a, b) => int.Parse(a, CultureInfo.InvariantCulture).CompareTo(int.Parse(b, CultureInfo.InvariantCulture))));
                months[(yearMonth & 15).ToString(CultureInfo.InvariantCulture)] = count;
            }
            foreach (var (game, count) in gameCounts) facets.Games[game] = count;
            foreach (var (kind, count) in kindCounts) facets.Kinds[KindName(kind)] = count;

            var inRange = matching;
            if (query.From != null || query.To != null) {
                var fromUtc = query.From?.ToUniversalTime();
                var toUtc = query.To?.ToUniversalTime();
                inRange = matching.Where(e =>
                    (fromUtc == null || e.Record.CapturedAtUtc >= fromUtc.Value) &&
                    (toUtc == null || e.Record.CapturedAtUtc < toUtc.Value)).ToList();
            }

            // the id decides between equal keys, so that the order does not change between two calls (no two records have
            // the same id, so the order is a total one and the sort need not be a stable one)
            bool desc = !string.Equals(query.Sort?.Dir, "asc", StringComparison.OrdinalIgnoreCase);
            int total = inRange.Count;
            var order = new int[total];
            for (int i = 0; i < total; i++) order[i] = i;
            Comparison<int> byKey = (query.Sort?.By ?? "capturedAt") switch {
                "size" => KeyComparison(inRange, e => e.Record.SizeBytes),
                "duration" => KeyComparison(inRange, e => e.Record.DurationSec ?? -1),
                "title" => KeyComparison(inRange, e => (e.Record.Title ?? Name(e.Record.Rel)).ToLowerInvariant()),
                "game" => RankedStringComparison(inRange, e => e.Game.ToLowerInvariant()),
                _ => KeyComparison(inRange, e => e.Record.CapturedAtUtc),
            };
            Comparison<int> inOrder = (a, b) => {
                int c = byKey(a, b);
                if (c != 0) return desc ? -c : c;
                return StringComparer.Ordinal.Compare(inRange[a].Record.Id, inRange[b].Record.Id);
            };

            int limit = query.Unbounded ? int.MaxValue : Math.Clamp(query.Limit <= 0 ? 120 : query.Limit, 1, MaxLimit);
            int offset = Math.Max(0, query.Offset);
            // a page is a few hundred of the records at most: when it is a small part of the library only the records that
            // reach it are put in order (the order is a total one, so they are the same ones, in the same places)
            long needed = Math.Min((long)total, (long)offset + limit);
            if (needed * 4 <= total) order = FirstInOrder(order, (int)needed, inOrder);
            else Array.Sort(order, inOrder);
            long bytes = 0;
            foreach (var e in inRange) bytes += e.Record.SizeBytes;
            var page = new LibraryPage {
                RequestId = query.RequestId,
                Total = total,
                Revision = revision,
                Facets = facets,
                Totals = new LibraryTotals { Count = total, Bytes = bytes },
            };
            long last = Math.Min((long)order.Length, (long)offset + limit);
            for (long position = offset; position < last; position++) {
                var e = inRange[order[position]];
                var r = e.Record;
                var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(r.CapturedAtUtc, DateTimeKind.Utc), zone);
                var effective = e.State;
                var dto = new LibraryItemDto {
                    Id = r.Id,
                    Kind = KindName(e.Kind),
                    Game = e.Game,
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
                    External = e.Root?.Kind == RootKind.External,
                    Origin = r.Origin.ToString().ToLowerInvariant(),
                    ParentId = r.ParentId,
                    InAlbums = albumsOf.TryGetValue(r.Id, out var m) ? m.Count : 0,
                    Group = query.Group switch {
                        "game" => e.Game,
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

        // the first `count` of the records in order, found by keeping the best `count` seen so far: no more than a comparison
        // with the worst of them for each record that does not make it
        static int[] FirstInOrder(int[] order, int count, Comparison<int> inOrder) {
            // the worst of the kept ones on top
            var kept = new PriorityQueue<int, int>(count + 1, Comparer<int>.Create((a, b) => inOrder(b, a)));
            foreach (int candidate in order) {
                if (kept.Count < count) kept.Enqueue(candidate, candidate);
                else if (inOrder(candidate, kept.Peek()) < 0) kept.EnqueueDequeue(candidate, candidate);
            }
            var first = new int[kept.Count];
            for (int i = first.Length - 1; i >= 0; i--) first[i] = kept.Dequeue();
            return first;
        }

        // the key of each record is worked out once, as the sort of the framework did, and compared with the comparison of its
        // own type (what comparing the boxed values gave)
        static Comparison<int> KeyComparison<TKey>(List<Entry> entries, Func<Entry, TKey> key) {
            var keys = new TKey[entries.Count];
            for (int i = 0; i < keys.Length; i++) keys[i] = key(entries[i]);
            var comparer = Comparer<TKey>.Default;
            return (a, b) => comparer.Compare(keys[a], keys[b]);
        }

        // the games of a library are a few dozen names for tens of thousands of records: the names are put in order once
        // (with the comparison a string has) and the records compare by their place
        static Comparison<int> RankedStringComparison(List<Entry> entries, Func<Entry, string> key) {
            var keys = new string[entries.Count];
            for (int i = 0; i < keys.Length; i++) keys[i] = key(entries[i]);
            var distinct = keys.Distinct(StringComparer.Ordinal).ToList();
            distinct.Sort(Comparer<string>.Default);
            var rank = new Dictionary<string, int>(StringComparer.Ordinal);
            int place = 0;
            for (int i = 0; i < distinct.Count; i++) {
                // names that compare as equal share a place, so that the id decides between them as it did
                if (i > 0 && Comparer<string>.Default.Compare(distinct[i - 1], distinct[i]) != 0) place++;
                rank[distinct[i]] = place;
            }
            var places = keys.Select(k => rank[k]).ToArray();
            return (a, b) => places[a].CompareTo(places[b]);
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
