using RePlays.Library;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Text;
using System.Text.Json;

namespace RePlays.LibraryBench {
    [System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    [System.Text.Json.Serialization.JsonSerializable(typeof(LibraryState))]
    [System.Text.Json.Serialization.JsonSerializable(typeof(JournalOp))]
    partial class BenchJsonContext : System.Text.Json.Serialization.JsonSerializerContext { }

    // Spike S3 of the design (section 16): how long the real JsonJournalStore takes to load a large library and how long the
    // real LibraryQueryEngine takes to answer the filters, sorts and pages of the interface. Everything here is synthetic and
    // runs on the local disk with the file cache warm: see docs for what that does and does not say
    static class Program {
        const double LoadGoalMs = 150;
        const double QueryGoalMs = 50;
        static readonly DateTime Epoch = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        sealed class Options {
            public int[] Sizes = [20000];
            public int Runs = 30;
            public int LoadRuns = 15;
            public string Dir;
            public string Json;
            public int Seed = 42;
            public bool Keep;
            public bool UtcZone;
            public string Prepare;
            public string Cold;
            public bool ColdJournal;
            public string ColdDeser;
        }

        sealed class Row {
            public string Name { get; set; }
            public int Items { get; set; }
            public double FirstMs { get; set; }
            public double MedianMs { get; set; }
            public double P95Ms { get; set; }
            public double MaxMs { get; set; }
            public long AllocBytes { get; set; }
            public double GcMs { get; set; }
            public int Gen0 { get; set; }
            public int Gen1 { get; set; }
            public int Gen2 { get; set; }
            public int Result { get; set; }
            public double Goal { get; set; }
        }

        static int Main(string[] args) {
            var o = new Options();
            for (int i = 0; i < args.Length; i++) {
                switch (args[i]) {
                    case "--items": o.Sizes = args[++i].Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray(); break;
                    case "--runs": o.Runs = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--load-runs": o.LoadRuns = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--dir": o.Dir = args[++i]; break;
                    case "--json": o.Json = args[++i]; break;
                    case "--seed": o.Seed = int.Parse(args[++i], CultureInfo.InvariantCulture); break;
                    case "--keep": o.Keep = true; break;
                    case "--utc": o.UtcZone = true; break;
                    case "--prepare": o.Prepare = args[++i]; break;
                    case "--cold": o.Cold = args[++i]; break;
                    case "--cold-journal": o.ColdJournal = true; break;
                    case "--cold-deser": o.ColdDeser = args[++i]; break;
                    default:
                        Console.WriteLine("Uso: --items 5000,20000,100000  --runs 30  --load-runs 15  --dir <pasta>  --json <arquivo>  --seed 42  --keep  --prepare <pasta> (only writes the data)  --cold <pasta> [--cold-journal] (one first load and first queries of a new process)  --utc (default: the zone of this machine, as the app uses)");
                        return args[i] is "--help" or "-h" ? 0 : 2;
                }
            }
            if (o.Cold != null) return o.ColdDeser != null ? ColdDeser(o) : Cold(o);
            string baseDir = o.Prepare ?? o.Dir ?? Path.Combine(Path.GetTempPath(), "gamerec-bench-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(baseDir);
            Console.WriteLine($"# Ambiente");
            Console.WriteLine($"- runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");
            Console.WriteLine($"- processadores: {Environment.ProcessorCount}, GC: {(GCSettings.IsServerGC ? "server" : "workstation")}, concorrente: {System.Runtime.GCSettings.LatencyMode}");
            Console.WriteLine($"- pasta dos dados: {baseDir} (unidade {Path.GetPathRoot(baseDir)})");
            Console.WriteLine($"- fuso das consultas: {(o.UtcZone ? "UTC" : TimeZoneInfo.Local.Id)}");
            Console.WriteLine($"- itens: {string.Join(", ", o.Sizes)}; consultas: 1 primeira + {o.Runs} medidas; cargas: 1 primeira + {o.LoadRuns} medidas; semente {o.Seed}");
            var all = new List<Row>();
            if (o.Prepare != null) {
                Prepare(o.Sizes[0], o, baseDir);
                return 0;
            }
            foreach (int n in o.Sizes) all.AddRange(RunSize(n, o, baseDir));
            if (o.Json != null) File.WriteAllText(o.Json, JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));
            using (var p = Process.GetCurrentProcess()) Console.WriteLine($"\npico de memoria do processo (working set): {p.PeakWorkingSet64 / 1048576.0:F0} MiB");
            if (!o.Keep && o.Dir == null) {
                try { Directory.Delete(baseDir, true); } catch (Exception) { }
            }
            return 0;
        }

        // the data of a cold measurement, made by a process of its own so that the one that measures has done nothing yet
        static void Prepare(int n, Options o, string baseDir) {
            var data = Generate(n, o.Seed);
            string dirSnap = Path.Combine(baseDir, "snap");
            string dirJournal = Path.Combine(baseDir, "journal");
            foreach (string d in new[] { dirSnap, dirJournal }) {
                if (Directory.Exists(d)) Directory.Delete(d, true);
            }
            var builder = new JsonJournalStore(dirSnap);
            builder.Load();
            builder.ApplyBatch(data.Roots.Select(JournalOp.ForRoot));
            for (int i = 0; i < data.Items.Count; i += 1000) builder.ApplyBatch(data.Items.Skip(i).Take(1000).Select(JournalOp.Upsert));
            foreach (var a in data.Albums) builder.Apply(JournalOp.ForAlbum(a));
            builder.Compact();
            CopyDir(dirSnap, dirJournal);
            var withJournal = new JsonJournalStore(dirJournal);
            withJournal.Load();
            var rng = new Random(o.Seed + 1);
            for (int i = 0; i < JsonJournalStore.CompactAtLines - 1; i++) {
                var id = data.Items[rng.Next(data.Items.Count)].Id;
                withJournal.Update(id, r => { r.Favorite = !r.Favorite; return true; });
            }
            Console.WriteLine($"prepared {n} items in {baseDir}");
        }

        // experiment: the first parse of the snapshot in a new process, by reflection or by generated code
        static int ColdDeser(Options o) {
            string path = Path.Combine(o.Cold, "snap", JsonJournalStore.SnapshotName);
            byte[] bytes = File.ReadAllBytes(path);
            if (o.ColdDeser == "phases") {
                double Time(string label, Action a) {
                    long t = Stopwatch.GetTimestamp();
                    a();
                    double ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                    Console.WriteLine($"  {label}: {ms:F1} ms");
                    return ms;
                }
                Time("empty state", () => JsonSerializer.Deserialize<LibraryState>("{\"items\":[]}", LibraryJson.Options));
                var one = JsonSerializer.Serialize(new LibraryState { Items = [new MediaRecord { Id = "x", RootId = "main", Rel = "a/b.mp4", CapturedAtUtc = Epoch, Tags = ["a"], DurationSec = 3 }] }, LibraryJson.Options);
                Time("one item", () => JsonSerializer.Deserialize<LibraryState>(one, LibraryJson.Options));
                Time("one item again", () => JsonSerializer.Deserialize<LibraryState>(one, LibraryJson.Options));
                var st = JsonSerializer.Deserialize<LibraryState>(File.ReadAllBytes(path), LibraryJson.Options);
                Time("20000 (second pass over the data)", () => JsonSerializer.Deserialize<LibraryState>(bytes, LibraryJson.Options));
                Time("20000 (third pass)", () => JsonSerializer.Deserialize<LibraryState>(bytes, LibraryJson.Options));
                return 0;
            }
            long t0 = Stopwatch.GetTimestamp();
            LibraryState state;
            if (o.ColdDeser == "gen") {
                var options = new JsonSerializerOptions {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
                };
                options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
                var ctx = new BenchJsonContext(options);
                state = JsonSerializer.Deserialize(bytes, ctx.LibraryState);
            }
            else {
                state = JsonSerializer.Deserialize<LibraryState>(bytes, LibraryJson.Options);
            }
            double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            Console.WriteLine($"{state.Items.Count};{ms:F1};gc0={GC.CollectionCount(0)};gc1={GC.CollectionCount(1)};gc2={GC.CollectionCount(2)};pause={GC.GetTotalPauseDuration().TotalMilliseconds:F0}ms;alloc={GC.GetTotalAllocatedBytes() / 1048576}MiB");
            return 0;
        }

        // what a new process pays the first time: nothing is compiled yet, nothing is cached by the serializer
        static int Cold(Options o) {
            string dir = Path.Combine(o.Cold, o.ColdJournal ? "journal" : "snap");
            var zone = o.UtcZone ? TimeZoneInfo.Utc : TimeZoneInfo.Local;
            long t0 = Stopwatch.GetTimestamp();
            var store = new JsonJournalStore(dir);
            store.Load();
            double load = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            var roots = store.Roots;
            var albums = store.Albums;
            double Query(LibraryQuery q) {
                long t = Stopwatch.GetTimestamp();
                LibraryQueryEngine.Run(store.ReadOnlyItems(), roots, albums, q, "Replays", store.Revision, zone);
                return Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            }
            double first = Query(new LibraryQuery());
            double second = Query(new LibraryQuery());
            double text = Query(new LibraryQuery { Text = "final boss" });
            double title = Query(new LibraryQuery { Sort = new LibrarySort { By = "title", Dir = "asc" } });
            Console.WriteLine($"{store.Count};{load:F1};{first:F1};{second:F1};{text:F1};{title:F1};gc0={GC.CollectionCount(0)};gc1={GC.CollectionCount(1)};gc2={GC.CollectionCount(2)};pause={GC.GetTotalPauseDuration().TotalMilliseconds:F0}ms");
            return 0;
        }

        static List<Row> RunSize(int n, Options o, string baseDir) {
            var rows = new List<Row>();
            var data = Generate(n, o.Seed);
            string dirSnap = Path.Combine(baseDir, $"snap-{n}");
            string dirJournal = Path.Combine(baseDir, $"journal-{n}");
            if (Directory.Exists(dirSnap)) Directory.Delete(dirSnap, true);
            if (Directory.Exists(dirJournal)) Directory.Delete(dirJournal, true);

            // building the library goes through the real store: the journal first, then the compaction that makes the snapshot
            var builder = new JsonJournalStore(dirSnap);
            builder.Load();
            var sw = Stopwatch.StartNew();
            builder.ApplyBatch(data.Roots.Select(JournalOp.ForRoot));
            for (int i = 0; i < data.Items.Count; i += 1000) builder.ApplyBatch(data.Items.Skip(i).Take(1000).Select(JournalOp.Upsert));
            foreach (var a in data.Albums) builder.Apply(JournalOp.ForAlbum(a));
            double buildMs = sw.Elapsed.TotalMilliseconds;
            long journalOnlyBytes = new FileInfo(Path.Combine(dirSnap, JsonJournalStore.JournalName)).Length;
            sw.Restart();
            builder.Compact();
            double compactMs = sw.Elapsed.TotalMilliseconds;
            long snapBytes = new FileInfo(Path.Combine(dirSnap, JsonJournalStore.SnapshotName)).Length;
            Console.WriteLine($"\n# {n} itens (sinteticos)");
            Console.WriteLine($"- gravar {data.Items.Count} upserts no journal em lotes de 1000: {buildMs:F0} ms ({journalOnlyBytes / 1048576.0:F1} MiB); Compact (snapshot atomico): {compactMs:F0} ms; library.json = {snapBytes / 1048576.0:F1} MiB ({snapBytes / (double)n:F0} B/item)");

            // a journal that is just under the compaction threshold, on top of a snapshot: the worst state a Load can find
            CopyDir(dirSnap, dirJournal);
            var withJournal = new JsonJournalStore(dirJournal);
            withJournal.Load();
            var rng = new Random(o.Seed + 1);
            int ops = JsonJournalStore.CompactAtLines - 1;
            sw.Restart();
            for (int i = 0; i < ops; i++) {
                var id = data.Items[rng.Next(data.Items.Count)].Id;
                withJournal.Update(id, r => { r.Favorite = !r.Favorite; return true; });
            }
            double perOp = sw.Elapsed.TotalMilliseconds / ops;
            long journalBytes = new FileInfo(Path.Combine(dirJournal, JsonJournalStore.JournalName)).Length;
            Console.WriteLine($"- {ops} Update() no store (uma gravacao com flush por operacao): {perOp:F2} ms/op, journal resultante {journalBytes / 1048576.0:F2} MiB");

            rows.Add(MeasureLoad("Load: snapshot, sem journal", n, dirSnap, o.LoadRuns, LoadGoalMs));
            rows.Add(MeasureLoad($"Load: snapshot + journal de {ops} linhas", n, dirJournal, o.LoadRuns, LoadGoalMs));

            // where the time of a load goes: the read, the parse, the index by id
            string snapPath = Path.Combine(dirSnap, JsonJournalStore.SnapshotName);
            string snapText = File.ReadAllText(snapPath);
            rows.Add(Measure("fase da carga: File.ReadAllText do snapshot", n, o.LoadRuns, 0, () => File.ReadAllText(snapPath).Length));
            rows.Add(Measure("fase da carga: File.ReadAllBytes do snapshot", n, o.LoadRuns, 0, () => File.ReadAllBytes(snapPath).Length));
            rows.Add(Measure("fase da carga: Deserialize<LibraryState>(texto)", n, o.LoadRuns, 0, () => JsonSerializer.Deserialize<LibraryState>(snapText, LibraryJson.Options).Items.Count));
            byte[] snapBytes8 = File.ReadAllBytes(snapPath);
            rows.Add(Measure("fase da carga: Deserialize<LibraryState>(bytes utf8)", n, o.LoadRuns, 0, () => JsonSerializer.Deserialize<LibraryState>(snapBytes8, LibraryJson.Options).Items.Count));
            var parsedItems = JsonSerializer.Deserialize<LibraryState>(snapText, LibraryJson.Options).Items;
            rows.Add(Measure("fase da carga: indice por id (GroupBy+ToDictionary, o de antes)", n, o.LoadRuns, 0, () => parsedItems.Where(i => !string.IsNullOrEmpty(i.Id)).GroupBy(i => i.Id).ToDictionary(g => g.Key, g => g.Last()).Count));
            rows.Add(Measure("fase da carga: indice por id (laco, o de agora)", n, o.LoadRuns, 0, () => {
                var map = new Dictionary<string, MediaRecord>(parsedItems.Count);
                foreach (var item in parsedItems) {
                    if (!string.IsNullOrEmpty(item.Id)) map[item.Id] = item;
                }
                return map.Count;
            }));

            // retained memory of a loaded store
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long before = GC.GetTotalMemory(true);
            var store = new JsonJournalStore(dirSnap);
            store.Load();
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            long after = GC.GetTotalMemory(true);
            Console.WriteLine($"- memoria retida por um store carregado: {(after - before) / 1048576.0:F1} MiB ({(after - before) / (double)n:F0} B/item)");

            var roots = store.Roots;
            var albums = store.Albums;
            var zone = o.UtcZone ? TimeZoneInfo.Utc : TimeZoneInfo.Local;
            string mainName = "Replays";
            long revision = store.Revision;
            DateTime from = Epoch.AddDays(-120), to = Epoch.AddDays(-60);
            string someGame = data.Games[3];
            string rareGame = data.Games[^1];
            string someTag = data.Tags[2];
            var album = albums.OrderByDescending(a => a.MediaIds.Count).First();

            LibraryQuery Q(Action<LibraryQuery> f = null) {
                var q = new LibraryQuery();
                f?.Invoke(q);
                return q;
            }
            var scenarios = new List<(string Name, LibraryQuery Query)> {
                ("consulta: padrao (pagina 1, 120, mais novos)", Q()),
                ("consulta: jogo", Q(q => q.Games = [someGame])),
                ("consulta: jogo raro", Q(q => q.Games = [rareGame])),
                ("consulta: tipo clip", Q(q => q.Kinds = ["Clip"])),
                ("consulta: favoritos", Q(q => q.FavoritesOnly = true)),
                ("consulta: raiz externa", Q(q => q.Roots = ["ext1"])),
                ("consulta: estado missing", Q(q => q.States = ["missing"])),
                ("consulta: tag (filtro)", Q(q => q.Tags = [someTag])),
                ("consulta: periodo (60 dias)", Q(q => { q.From = from; q.To = to; })),
                ("consulta: album", Q(q => q.AlbumId = album.Id)),
                ("consulta: texto 1 palavra", Q(q => q.Text = "boss")),
                ("consulta: texto 2 palavras", Q(q => q.Text = "final boss")),
                ("consulta: texto sem resultado", Q(q => q.Text = "zzzxqj")),
                ("consulta: texto tag:x game:y", Q(q => q.Text = $"tag:{someTag} game:\"{someGame}\"")),
                ("consulta: combinada jogo+tipo+periodo+texto", Q(q => { q.Games = [someGame]; q.Kinds = ["Clip"]; q.From = from; q.To = to; q.Text = "boss"; })),
                ("consulta: ordenar por titulo", Q(q => q.Sort = new LibrarySort { By = "title", Dir = "asc" })),
                ("consulta: ordenar por tamanho", Q(q => q.Sort = new LibrarySort { By = "size", Dir = "desc" })),
                ("consulta: ordenar por jogo", Q(q => q.Sort = new LibrarySort { By = "game", Dir = "asc" })),
                ("consulta: ordenar por duracao", Q(q => q.Sort = new LibrarySort { By = "duration", Dir = "desc" })),
                ("consulta: pagina profunda (offset n-100)", Q(q => { q.Offset = Math.Max(0, n - 100); q.Limit = 100; })),
                ("consulta: agrupar por dia", Q(q => q.Group = "day")),
            };

            foreach (var (name, q) in scenarios) {
                // what LibraryService.Query does before decorating the page: the copy of every record and the query
                rows.Add(Measure(name, n, o.Runs, QueryGoalMs, () => LibraryQueryEngine.Run(store.ReadOnlyItems(), roots, albums, q, mainName, revision, zone).Total));
            }

            // where the time goes, for the default query and for the heaviest text one
            rows.Add(Measure("parte: store.ReadOnlyItems() (so as referencias)", n, o.Runs, 0, () => store.ReadOnlyItems().Count));
            rows.Add(Measure("parte: store.Items (copia dos n registros, o de antes)", n, o.Runs, 0, () => store.Items.Count));
            var snapshot = store.Items;
            rows.Add(Measure("parte: Run sobre lista ja copiada (padrao)", n, o.Runs, QueryGoalMs, () => LibraryQueryEngine.Run(snapshot, roots, albums, Q(), mainName, revision, zone).Total));
            rows.Add(Measure("parte: Run sobre lista ja copiada (texto 2 palavras)", n, o.Runs, QueryGoalMs, () => LibraryQueryEngine.Run(snapshot, roots, albums, Q(q => q.Text = "final boss"), mainName, revision, zone).Total));
            rows.Add(Measure("parte: store.Albums + store.Roots", n, o.Runs, 0, () => store.Albums.Count + store.Roots.Count));
            rows.Add(Measure("parte: store.Find x 120 (Decorate da pagina)", n, o.Runs, 0, () => {
                int found = 0;
                for (int i = 0; i < 120; i++) found += store.Find(data.Items[i * 7 % data.Items.Count].Id) != null ? 1 : 0;
                return found;
            }));
            rows.Add(Measure("listagem legada: LibraryListing.Build (Todos, Latest)", n, o.Runs, 0, () => LibraryListing.Build(store.Items, roots, mainName, "All Games", "Latest", _ => false)?.Ordered.Count ?? -1));

            Print(rows.Where(r => r.Items == n));
            return rows;
        }

        static Row MeasureLoad(string name, int n, string dir, int runs, double goal) {
            return Measure(name, n, runs, goal, () => {
                // the log would only be a callback; no clock needed. Every run reads the same files, cached by the system
                var s = new JsonJournalStore(dir);
                var r = s.Load();
                if (r.NeedsRebuild || r.JournalDamaged) throw new InvalidOperationException("the store was repaired: the measurement is not of a clean load");
                return s.Count;
            });
        }

        static Row Measure(string name, int n, int runs, double goal, Func<int> work) {
            var times = new List<double>();
            long alloc = 0;
            double gcMs = 0;
            int g0 = 0, g1 = 0, g2 = 0;
            int result = 0;
            double first = 0;
            for (int i = 0; i <= runs; i++) {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                long a0 = GC.GetAllocatedBytesForCurrentThread();
                var p0 = GC.GetTotalPauseDuration();
                int c0 = GC.CollectionCount(0), c1 = GC.CollectionCount(1), c2 = GC.CollectionCount(2);
                long t0 = Stopwatch.GetTimestamp();
                result = work();
                double ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                long a1 = GC.GetAllocatedBytesForCurrentThread();
                if (i == 0) first = ms;
                else {
                    times.Add(ms);
                    alloc = a1 - a0;
                    gcMs = (GC.GetTotalPauseDuration() - p0).TotalMilliseconds;
                    g0 = GC.CollectionCount(0) - c0; g1 = GC.CollectionCount(1) - c1; g2 = GC.CollectionCount(2) - c2;
                }
            }
            times.Sort();
            return new Row {
                Name = name,
                Items = n,
                FirstMs = first,
                MedianMs = times[times.Count / 2],
                P95Ms = times[Math.Min(times.Count - 1, (int)Math.Ceiling(times.Count * 0.95) - 1)],
                MaxMs = times[^1],
                AllocBytes = alloc,
                GcMs = gcMs,
                Gen0 = g0,
                Gen1 = g1,
                Gen2 = g2,
                Result = result,
                Goal = goal,
            };
        }

        static void Print(IEnumerable<Row> rows) {
            var sb = new StringBuilder();
            sb.AppendLine();
            sb.AppendLine($"| {"cenario",-62} | {"1a (ms)",8} | {"mediana",8} | {"p95",8} | {"max",8} | {"alocado",9} | {"gc ms",6} | {"g0/g1/g2",8} | {"resultado",9} | meta |");
            sb.AppendLine($"|{new string('-', 64)}|{new string('-', 10)}|{new string('-', 10)}|{new string('-', 10)}|{new string('-', 10)}|{new string('-', 11)}|{new string('-', 8)}|{new string('-', 10)}|{new string('-', 11)}|------|");
            foreach (var r in rows) {
                string goal = r.Goal <= 0 ? "-" : (r.P95Ms <= r.Goal ? "ok" : "ACIMA") + $" ({r.Goal:F0})";
                sb.AppendLine($"| {r.Name,-62} | {r.FirstMs,8:F1} | {r.MedianMs,8:F2} | {r.P95Ms,8:F2} | {r.MaxMs,8:F2} | {r.AllocBytes / 1048576.0,6:F1} MiB | {r.GcMs,6:F1} | {r.Gen0 + "/" + r.Gen1 + "/" + r.Gen2,8} | {r.Result,9} | {goal} |");
            }
            Console.Write(sb);
        }

        static void CopyDir(string from, string to) {
            Directory.CreateDirectory(to);
            foreach (string f in Directory.GetFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        }

        sealed class Data {
            public List<LibraryRoot> Roots = new();
            public List<MediaRecord> Items = new();
            public List<LibraryAlbum> Albums = new();
            public List<string> Games = new();
            public List<string> Tags = new();
        }

        // what a library of this size looks like: a few dozen games, many more clips than sessions, a tenth of it brought from
        // other folders, a little offline, missing or unreadable, tags and favorites on a minority, three years of dates
        static Data Generate(int n, int seed) {
            var rng = new Random(seed);
            var d = new Data();
            d.Roots.Add(new LibraryRoot { Id = LibraryIndexer.MainRootId, Kind = RootKind.Library, State = RootState.Online, Path = @"C:\Videos\Replays", LastScanUtc = Epoch });
            d.Roots.Add(new LibraryRoot { Id = "ext1", Kind = RootKind.External, State = RootState.Online, Path = @"D:\Captures", Label = "Captures", Watch = true, Configured = true, LastScanUtc = Epoch });
            d.Roots.Add(new LibraryRoot { Id = "ext2", Kind = RootKind.External, State = RootState.Offline, Path = @"E:\Old", LastScanUtc = Epoch });
            for (int g = 0; g < 80; g++) d.Games.Add($"Game {g:D2} {(g % 3 == 0 ? "Online" : g % 3 == 1 ? "Legends" : "Arena")}");
            for (int t = 0; t < 40; t++) d.Tags.Add($"tag{t:D2}");
            string[] words = ["boss", "final", "ace", "clutch", "win", "fail", "funny", "speedrun", "raid", "lobby", "match", "highlight", "epic", "noob", "stream"];
            var kinds = new[] { MediaKind.Session, MediaKind.Clip, MediaKind.AutoClip, MediaKind.Screenshot, MediaKind.Import };
            var kindWeights = new[] { 25, 40, 20, 10, 5 };
            for (int i = 0; i < n; i++) {
                // skewed: a few games hold most of the library
                int gi = (int)(d.Games.Count * Math.Pow(rng.NextDouble(), 2.2));
                string game = d.Games[gi];
                int roll = rng.Next(100);
                string rootId = roll < 88 ? LibraryIndexer.MainRootId : roll < 98 ? "ext1" : "ext2";
                var kind = kinds[PickIndex(rng, kindWeights)];
                var captured = Epoch.AddSeconds(-rng.NextDouble() * 3 * 365 * 86400);
                string stamp = captured.ToString("yyyy_MM_dd_HH_mm_ss", CultureInfo.InvariantCulture);
                string suffix = kind switch { MediaKind.Session => "ses", MediaKind.Screenshot => "shot", MediaKind.Clip or MediaKind.AutoClip => "clp", _ => "man" };
                string ext = kind == MediaKind.Screenshot ? "png" : "mp4";
                var r = new MediaRecord {
                    Id = Guid.NewGuid().ToString("N").Substring(0, 16) + i.ToString("x", CultureInfo.InvariantCulture),
                    RootId = rootId,
                    Rel = $"{game}/{stamp}-{suffix}.{ext}",
                    Kind = kind,
                    Game = rootId == LibraryIndexer.MainRootId ? null : game,
                    Title = rng.Next(100) < 30 ? $"{words[rng.Next(words.Length)]} {words[rng.Next(words.Length)]} {i}" : null,
                    Favorite = rng.Next(100) < 3,
                    CapturedAtUtc = captured,
                    SizeBytes = (long)(Math.Exp(rng.NextDouble() * 6 + 14)),
                    MtimeUtc = captured.AddMinutes(rng.Next(1, 90)),
                    Fp = Guid.NewGuid().ToString("N"),
                    DurationSec = kind == MediaKind.Screenshot ? null : 5 + rng.NextDouble() * 3600,
                    Fps = kind == MediaKind.Screenshot ? null : (rng.Next(2) == 0 ? 60 : 30),
                    Origin = rootId == LibraryIndexer.MainRootId ? MediaOrigin.Recorded : (rng.Next(3) == 0 ? MediaOrigin.Watched : MediaOrigin.Imported),
                    ImportMode = rootId == LibraryIndexer.MainRootId ? null : "reference",
                    AddedAtUtc = captured.AddMinutes(100),
                    StateSinceUtc = captured.AddMinutes(100),
                    Probe = kind == MediaKind.Screenshot || rng.Next(100) < 97 ? ProbeState.Done : ProbeState.Pending,
                };
                int tagCount = rng.Next(100) switch { < 70 => 0, < 90 => 1, < 98 => 2, _ => 3 };
                for (int t = 0; t < tagCount; t++) {
                    string tag = d.Tags[(int)(d.Tags.Count * Math.Pow(rng.NextDouble(), 1.8))];
                    if (!r.Tags.Contains(tag)) r.Tags.Add(tag);
                }
                int st = rng.Next(1000);
                if (st < 10) r.State = ItemState.Missing;
                else if (st < 15) r.State = ItemState.Unreadable;
                d.Items.Add(r);
            }
            // a few albums of different sizes
            for (int a = 0; a < 30; a++) {
                var album = new LibraryAlbum { Id = "album" + a, Name = $"Album {a} {words[a % words.Length]}", CreatedUtc = Epoch };
                int size = 20 + rng.Next(Math.Max(21, n / 50));
                for (int k = 0; k < size; k++) album.MediaIds.Add(d.Items[rng.Next(d.Items.Count)].Id);
                album.MediaIds = album.MediaIds.Distinct().ToList();
                d.Albums.Add(album);
            }
            return d;
        }

        static int PickIndex(Random rng, int[] weights) {
            int total = weights.Sum();
            int roll = rng.Next(total);
            for (int i = 0; i < weights.Length; i++) {
                if (roll < weights[i]) return i;
                roll -= weights[i];
            }
            return weights.Length - 1;
        }
    }
}
