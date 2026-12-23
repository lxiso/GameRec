using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using RePlays.Library;
using RePlays.Utils;
using RePlays.Web;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // E3.5b1: what is served of a file that stays where it is (an import by reference), how the interface is told where to
    // fetch it, the pictures made for it, and taking it out of the library
    sealed class ReferenceRig : IDisposable {
        public ImportEnv Env { get; } = new();
        public string Thumbs => Path.Combine(Env.Base, "cfg", "library", "thumbs");

        public MediaRecord Reference(string name, int size = 5000, int seed = 1) {
            string path = Env.Put(Env.Src, name, size, seed);
            var report = Env.Import.Commit(Env.Commit(ImportMode.Reference, path));
            var item = Assert.Single(report.Items);
            Assert.Equal(ImportOutcome.Imported, item.Outcome);
            return Env.Store.Find(item.MediaId);
        }

        public ExternalMediaResolver Resolver() => new(Env.Store, () => Thumbs);

        public string PutThumbnail(string mediaId, byte[] bytes = null) {
            Directory.CreateDirectory(Thumbs);
            string path = Path.Combine(Thumbs, mediaId + ".jpg");
            File.WriteAllBytes(path, bytes ?? [0xFF, 0xD8, 1, 2, 3]);
            return path;
        }

        public void Dispose() => Env.Dispose();
    }

    public class ExternalMediaResolverTests {
        [Fact]
        public void A_reference_is_found_by_its_id_and_the_file_is_the_one_that_was_imported() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("my clip.mp4");

            Assert.Equal(Path.Combine(rig.Env.Src, "my clip.mp4"), rig.Resolver().ResolveVideo(record.Id));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("..")]
        [InlineData("../x")]
        [InlineData("a/b")]
        [InlineData("a\\b")]
        [InlineData("C:\\Windows\\win.ini")]
        [InlineData("id with space")]
        [InlineData("nope")]
        public void Something_that_is_not_the_id_of_a_media_finds_nothing(string id) {
            using var rig = new ReferenceRig();
            rig.Reference("a.mp4");
            Assert.Null(rig.Resolver().ResolveVideo(id));
            Assert.Null(rig.Resolver().ResolveThumbnail(id));
        }

        [Fact]
        public void A_media_of_the_recordings_folder_is_not_served_this_way() {
            using var rig = new ReferenceRig();
            string game = Path.Combine(rig.Env.Lib, "Game");
            string file = rig.Env.Put(game, "a-ses.mp4", 400);
            var inLibrary = new MediaRecord { Id = "lib1", RootId = "main", Rel = "Game/a-ses.mp4", Kind = MediaKind.Session, SizeBytes = 400 };
            rig.Env.Store.Apply(JournalOp.Upsert(inLibrary));
            Assert.True(File.Exists(file));

            Assert.Null(rig.Resolver().ResolveVideo("lib1"));
            rig.PutThumbnail("lib1");
            Assert.Null(rig.Resolver().ResolveThumbnail("lib1"));
        }

        [Fact]
        public void An_offline_root_a_missing_item_a_missing_file_and_a_name_that_is_not_a_video_are_refused() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("a.mp4");
            var resolver = rig.Resolver();
            Assert.NotNull(resolver.ResolveVideo(record.Id));

            var root = rig.Env.Store.FindRoot(record.RootId);
            root.State = RootState.Offline;
            rig.Env.Store.Apply(JournalOp.ForRoot(root));
            Assert.Null(resolver.ResolveVideo(record.Id));
            root.State = RootState.Online;
            rig.Env.Store.Apply(JournalOp.ForRoot(root));
            Assert.NotNull(resolver.ResolveVideo(record.Id));

            record.State = ItemState.Missing;
            rig.Env.Store.Apply(JournalOp.Upsert(record));
            Assert.Null(resolver.ResolveVideo(record.Id));
            record.State = ItemState.Ok;
            rig.Env.Store.Apply(JournalOp.Upsert(record));

            File.Delete(Path.Combine(rig.Env.Src, "a.mp4"));
            Assert.Null(resolver.ResolveVideo(record.Id));

            string text = rig.Env.Put(rig.Env.Src, "notes.txt", 100);
            var notVideo = new MediaRecord { Id = "txt1", RootId = record.RootId, Rel = "notes.txt", Kind = MediaKind.Import, Origin = MediaOrigin.Imported, ImportMode = "reference" };
            rig.Env.Store.Apply(JournalOp.Upsert(notVideo));
            Assert.True(File.Exists(text));
            Assert.Null(resolver.ResolveVideo("txt1"));
        }

        [Theory]
        [InlineData("../secret.mp4")]
        [InlineData("sub/../../secret.mp4")]
        [InlineData("/secret.mp4")]
        [InlineData("a//b.mp4")]
        [InlineData("..")]
        public void A_path_in_the_index_that_leaves_its_root_is_never_followed(string rel) {
            using var rig = new ReferenceRig();
            var good = rig.Reference("a.mp4");
            rig.Env.Put(rig.Env.Base, "secret.mp4", 100);
            var tampered = new MediaRecord { Id = "bad1", RootId = good.RootId, Rel = rel, Kind = MediaKind.Import, Origin = MediaOrigin.Imported, ImportMode = "reference" };
            rig.Env.Store.Apply(JournalOp.Upsert(tampered));

            Assert.Null(rig.Resolver().ResolveVideo("bad1"));
        }

        [Fact]
        public void A_reference_without_a_relative_path_is_not_served() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("a.mp4");
            record.Rel = null;
            rig.Env.Store.Apply(JournalOp.Upsert(record));

            Assert.Null(rig.Resolver().ResolveVideo(record.Id));
        }

        [RequiresJunctionFact]
        public void A_folder_that_became_a_link_on_the_way_to_the_file_is_refused() {
            using var rig = new ReferenceRig();
            var good = rig.Reference("a.mp4");
            string outside = Path.Combine(rig.Env.Base, "outside");
            rig.Env.Put(outside, "stolen.mp4", 100);
            var link = Path.Combine(rig.Env.Src, "sub");
            var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") {
                ArgumentList = { "/c", "mklink", "/J", link, outside },
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
            var viaLink = new MediaRecord { Id = "lnk1", RootId = good.RootId, Rel = "sub/stolen.mp4", Kind = MediaKind.Import, Origin = MediaOrigin.Imported, ImportMode = "reference" };
            rig.Env.Store.Apply(JournalOp.Upsert(viaLink));

            Assert.Null(rig.Resolver().ResolveVideo("lnk1"));
            Directory.Delete(link); // the junction, not what it points at
        }

        [Fact]
        public void The_picture_is_the_one_in_the_folder_of_the_application_and_only_for_a_reference() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("a.mp4");
            var resolver = rig.Resolver();
            Assert.Null(resolver.ResolveThumbnail(record.Id));

            string made = rig.PutThumbnail(record.Id);

            Assert.Equal(made, resolver.ResolveThumbnail(record.Id));
            Assert.StartsWith(rig.Thumbs, made);
        }
    }

    public class ExternalMediaAddressTests {
        [Theory]
        [InlineData("/m/abc123/clip.mp4", ExternalMediaPaths.Kind.Video, "abc123", "clip.mp4")]
        [InlineData("m/abc123/clip.mp4", ExternalMediaPaths.Kind.Video, "abc123", "clip.mp4")]
        [InlineData("/t/abc123.jpg", ExternalMediaPaths.Kind.Thumbnail, "abc123", "abc123.jpg")]
        [InlineData("/m/abc123/..", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData("/m/abc123/a\\b.mp4", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData("/m/abc123/C:x.mp4", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData("/m/../x/clip.mp4", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData("/m/abc123/sub/clip.mp4", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData("/m/abc123", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData("/t/abc123.png", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData("/t/../abc.jpg", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData("/x/abc123/clip.mp4", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData("/m/C:\\Windows\\win.ini/clip.mp4", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData("", ExternalMediaPaths.Kind.None, null, null)]
        [InlineData(null, ExternalMediaPaths.Kind.None, null, null)]
        public void Only_an_id_and_a_plain_name_make_an_address(string subpath, ExternalMediaPaths.Kind kind, string id, string name) {
            Assert.Equal(kind, ExternalMediaPaths.Parse(subpath, out string gotId, out string gotName));
            Assert.Equal(id, gotId);
            Assert.Equal(name, gotName);
        }

        [Fact]
        public void The_server_address_has_the_id_the_escaped_name_and_no_path() {
            var links = new ExternalMediaLinks(() => "http://localhost:3001/media/TOKEN");
            string full = Path.Combine("D:\\", "Capturas", "My Clip #1 é.mp4");

            string url = links.MediaUrl("abc123", "My Clip #1 é.mp4", full, false);

            Assert.Equal("http://localhost:3001/media/TOKEN/.ext/m/abc123/My%20Clip%20%231%20%C3%A9.mp4", url);
            Assert.DoesNotContain("Capturas", url);
            Assert.Equal("http://localhost:3001/media/TOKEN/.ext/t/abc123.jpg", links.ThumbnailUrl("abc123"));
        }

        [Theory]
        [InlineData(true, true, "file", true)]
        [InlineData(true, true, "FILE", true)]
        [InlineData(true, true, "server", false)]
        [InlineData(true, true, null, false)]
        [InlineData(true, true, "", false)]
        [InlineData(true, false, "file", false)] // a debug build: the interface is the dev server
        [InlineData(false, true, "file", false)] // not Windows
        public void A_file_address_is_allowed_only_on_windows_release_and_when_chosen(bool windows, bool release, string setting, bool allowed) {
            Assert.Equal(allowed, ExternalMediaPolicy.FileUriAllowed(windows, release, setting));
        }

        [Fact]
        public void The_file_address_is_given_only_to_the_webview_of_the_application_and_the_server_is_the_fallback() {
            bool allowed = true;
            var links = new ExternalMediaLinks(() => "http://localhost:3001/media/TOKEN", () => allowed);
            string full = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Cap turas", "a b.mp4"));

            string asFile = links.MediaUrl("abc123", "a b.mp4", full, true);
            Assert.StartsWith("file:///", asFile);
            Assert.Contains("a%20b.mp4", asFile);
            Assert.DoesNotContain("TOKEN", asFile);

            // a browser (not the webview of the application) is given the server whatever the setting says
            Assert.StartsWith("http://localhost:3001/media/TOKEN/.ext/m/abc123/", links.MediaUrl("abc123", "a b.mp4", full, false));
            allowed = false;
            Assert.StartsWith("http://localhost:3001/media/TOKEN/.ext/m/abc123/", links.MediaUrl("abc123", "a b.mp4", full, true));
        }
    }

    // the pipeline of WebServer.Start for the media, on a real Kestrel on a free port
    sealed class MediaServer : IAsyncDisposable {
        public LocalAccessGate Gate { get; } = new(LocalAccessGate.NewToken(), LocalAccessGate.DefaultOrigins(3001));
        public string Base { get; }
        public int Port { get; }
        public string Plays { get; } = Path.Combine(Path.GetTempPath(), "replays-media-" + Guid.NewGuid().ToString("N"));
        readonly WebApplication app;

        public MediaServer(ExternalMediaResolver resolver) {
            Directory.CreateDirectory(Path.Combine(Plays, "Game"));
            File.WriteAllBytes(Path.Combine(Plays, "Game", "a-ses.mp4"), [1, 2, 3, 4, 5]);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            app = builder.Build();
            app.Use(LocalAccessGate.Middleware(Gate));
            MediaPipeline.UseLibraryMedia(app, Gate, () => resolver, new PhysicalFileProvider(Plays));
            app.Start();
            Base = app.Urls.First();
            Port = new Uri(Base).Port;
        }

        public string Under(string rest) => Base + Gate.MediaRequestPath + rest;

        public async Task<HttpResponseMessage> Get(string url, Action<HttpRequestMessage> configure = null) {
            using var client = new HttpClient();
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            configure?.Invoke(request);
            return await client.SendAsync(request);
        }

        // the request line as it is written, with nothing in between that tidies the address (HttpClient removes "..")
        public async Task<(int status, byte[] body)> Raw(string target, string host = null) {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", Port);
            var stream = tcp.GetStream();
            string request = $"GET {target} HTTP/1.1\r\nHost: {host ?? "localhost:" + Port}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
            using var all = new MemoryStream();
            await stream.CopyToAsync(all);
            byte[] bytes = all.ToArray();
            string head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 64));
            int status = int.Parse(head.Split(' ')[1]);
            int split = Encoding.ASCII.GetString(bytes).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            return (status, split < 0 ? [] : bytes.Skip(split + 4).ToArray());
        }

        public async ValueTask DisposeAsync() {
            await app.StopAsync();
            await app.DisposeAsync();
            try { Directory.Delete(Plays, true); } catch (Exception) { }
        }
    }

    public class ExternalMediaServerTests {
        static byte[] Bytes(int n) => Enumerable.Range(0, n).Select(i => (byte)((i * 7) % 253)).ToArray();

        [Fact]
        public async Task A_reference_is_served_by_its_id_with_the_token() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("my clip.mp4", 3000);
            await using var server = new MediaServer(rig.Resolver());

            using var response = await server.Get(server.Under("/.ext/m/" + record.Id + "/my%20clip.mp4"));

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(File.ReadAllBytes(Path.Combine(rig.Env.Src, "my clip.mp4")), await response.Content.ReadAsByteArrayAsync());
            Assert.Equal("video/mp4", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("bytes", response.Headers.AcceptRanges);
        }

        [Fact]
        public async Task The_video_can_be_sought_with_ranges() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("seek.mp4", 4000);
            byte[] all = File.ReadAllBytes(Path.Combine(rig.Env.Src, "seek.mp4"));
            await using var server = new MediaServer(rig.Resolver());
            string url = server.Under("/.ext/m/" + record.Id + "/seek.mp4");

            using var middle = await server.Get(url, r => r.Headers.Range = new RangeHeaderValue(1000, 1999));
            Assert.Equal(HttpStatusCode.PartialContent, middle.StatusCode);
            Assert.Equal(all.Skip(1000).Take(1000).ToArray(), await middle.Content.ReadAsByteArrayAsync());
            Assert.Equal(new ContentRangeHeaderValue(1000, 1999, 4000), middle.Content.Headers.ContentRange);

            using var tail = await server.Get(url, r => r.Headers.Range = new RangeHeaderValue(3500, null));
            Assert.Equal(HttpStatusCode.PartialContent, tail.StatusCode);
            Assert.Equal(all.Skip(3500).ToArray(), await tail.Content.ReadAsByteArrayAsync());

            using var last = await server.Get(url, r => r.Headers.Range = new RangeHeaderValue(null, 100));
            Assert.Equal(HttpStatusCode.PartialContent, last.StatusCode);
            Assert.Equal(all.Skip(3900).ToArray(), await last.Content.ReadAsByteArrayAsync());

            using var beyond = await server.Get(url, r => r.Headers.Range = new RangeHeaderValue(9000, 9999));
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, beyond.StatusCode);
        }

        [Fact]
        public async Task Without_the_token_or_with_another_nothing_is_served_and_nothing_is_looked_up() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("a.mp4");
            rig.PutThumbnail(record.Id);
            await using var server = new MediaServer(rig.Resolver());
            string tail = "/.ext/m/" + record.Id + "/a.mp4";

            foreach (string url in new[] {
                server.Base + "/media" + tail,
                server.Base + "/media/" + tail.TrimStart('/'),
                server.Base + "/media/wrong" + tail,
                server.Base + "/media/" + server.Gate.Token + "x" + tail,
                server.Base + "/media/" + server.Gate.Token[..^1] + tail,
                server.Base + "/media/.ext/t/" + record.Id + ".jpg",
                server.Base + "/media/wrong/.ext/t/" + record.Id + ".jpg",
            }) {
                using var response = await server.Get(url);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            }
            // the token in a query or a header is not the token
            using var inQuery = await server.Get(server.Base + "/media" + tail + "?t=" + server.Gate.Token);
            Assert.Equal(HttpStatusCode.Forbidden, inQuery.StatusCode);
        }

        [Fact]
        public async Task A_page_from_another_origin_or_a_request_for_another_host_is_refused() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("a.mp4");
            await using var server = new MediaServer(rig.Resolver());
            string url = server.Under("/.ext/m/" + record.Id + "/a.mp4");

            using var evil = await server.Get(url, r => r.Headers.Add("Origin", "https://evil.example"));
            Assert.Equal(HttpStatusCode.Forbidden, evil.StatusCode);
            using var known = await server.Get(url, r => r.Headers.Add("Origin", "http://localhost:3000"));
            Assert.Equal(HttpStatusCode.OK, known.StatusCode);

            var (rebinding, _) = await server.Raw(new Uri(url).PathAndQuery, host: "evil.example");
            Assert.Equal(403, rebinding);
        }

        [Fact]
        public async Task An_address_cannot_name_a_path_only_an_id() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("a.mp4");
            string secret = rig.Env.Put(rig.Env.Base, "secret.mp4", 100);
            byte[] secretBytes = File.ReadAllBytes(secret);
            await using var server = new MediaServer(rig.Resolver());
            string root = Gate(server);

            string[] targets = [
                $"{root}/.ext/m/{Uri.EscapeDataString(secret)}/secret.mp4",
                $"{root}/.ext/m/{Uri.EscapeDataString(rig.Env.Src)}/a.mp4",
                $"{root}/.ext/m/{record.Id}/../../../secret.mp4",
                $"{root}/.ext/m/../../secret.mp4",
                $"{root}/.ext/m/%2e%2e/%2e%2e/secret.mp4",
                $"{root}/.ext/m/{record.Id}/..%5c..%5csecret.mp4",
                $"{root}/.ext/m/{record.Id}/%5c%5c.%5cC%3a%5cWindows%5cwin.ini",
                $"{root}/.ext/m/{record.Id}%2f..%2f..%2fsecret.mp4/a.mp4",
                $"{root}/.ext/t/..%2f..%2fsecret.jpg",
                $"{root}/.ext/t/{Uri.EscapeDataString(Path.Combine(rig.Thumbs, "x"))}.jpg",
                $"{root}/.ext/m/{record.Id}/a.mp4/../../../secret.mp4",
                $"{root}/.ext/m//{record.Id}/a.mp4",
                $"{root}/.ext/{record.Id}/a.mp4",
                $"{root}/.ext/",
                $"{root}/.ext",
            ];
            foreach (string target in targets) {
                var (status, body) = await server.Raw(target);
                Assert.True(status != 200, "served: " + target);
                Assert.NotEqual(206, status);
                Assert.False(body.Length >= secretBytes.Length && body.AsSpan().IndexOf(secretBytes) >= 0, "the secret was served for " + target);
            }
        }

        [Fact]
        public async Task The_name_in_an_address_is_not_a_path_an_encoded_slash_in_it_still_serves_only_the_file_of_the_id() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("a.mp4", 700);
            rig.Env.Put(rig.Env.Base, "secret.mp4", 100, 9);
            await using var server = new MediaServer(rig.Resolver());

            // the name is only there for the type: whatever it says, the file is the one of the id
            var (status, body) = await server.Raw($"{Gate(server)}/.ext/m/{record.Id}/%2e%2e%2f%2e%2e%2fsecret.mp4");

            Assert.Equal(200, status);
            Assert.Equal(File.ReadAllBytes(Path.Combine(rig.Env.Src, "a.mp4")), body);
        }

        static string Gate(MediaServer server) => server.Gate.MediaRequestPath;

        [Fact]
        public async Task The_type_the_address_says_must_be_the_type_of_the_file() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("a.mp4");
            await using var server = new MediaServer(rig.Resolver());

            using var asPage = await server.Get(server.Under("/.ext/m/" + record.Id + "/a.html"));
            Assert.Equal(HttpStatusCode.NotFound, asPage.StatusCode);
            using var asMkv = await server.Get(server.Under("/.ext/m/" + record.Id + "/a.mkv"));
            Assert.Equal(HttpStatusCode.NotFound, asMkv.StatusCode);
            using var upper = await server.Get(server.Under("/.ext/m/" + record.Id + "/A.MP4"));
            Assert.Equal(HttpStatusCode.OK, upper.StatusCode);
        }

        [Fact]
        public async Task A_reference_taken_out_of_the_library_or_whose_file_went_is_not_served_any_more() {
            using var rig = new ReferenceRig();
            var kept = rig.Reference("kept.mp4", 1000, 1);
            var out1 = rig.Reference("out.mp4", 1100, 2);
            var gone = rig.Reference("gone.mp4", 1200, 3);
            await using var server = new MediaServer(rig.Resolver());
            using (var before = await server.Get(server.Under("/.ext/m/" + out1.Id + "/out.mp4"))) Assert.Equal(HttpStatusCode.OK, before.StatusCode);

            Assert.Null(rig.Env.Import.ForgetReference(out1.Id));
            File.Delete(Path.Combine(rig.Env.Src, "gone.mp4"));

            using var forgotten = await server.Get(server.Under("/.ext/m/" + out1.Id + "/out.mp4"));
            Assert.Equal(HttpStatusCode.NotFound, forgotten.StatusCode);
            using var deleted = await server.Get(server.Under("/.ext/m/" + gone.Id + "/gone.mp4"));
            Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
            using var stillThere = await server.Get(server.Under("/.ext/m/" + kept.Id + "/kept.mp4"));
            Assert.Equal(HttpStatusCode.OK, stillThere.StatusCode);
            // what is served is read: the file that was taken out of the library is where it was
            Assert.True(File.Exists(Path.Combine(rig.Env.Src, "out.mp4")));
        }

        [Fact]
        public async Task The_picture_is_served_by_id_and_only_when_it_exists_and_the_recordings_folder_is_served_as_before() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("a.mp4");
            await using var server = new MediaServer(rig.Resolver());

            using var none = await server.Get(server.Under("/.ext/t/" + record.Id + ".jpg"));
            Assert.Equal(HttpStatusCode.NotFound, none.StatusCode);

            rig.PutThumbnail(record.Id, [9, 8, 7]);
            using var picture = await server.Get(server.Under("/.ext/t/" + record.Id + ".jpg"));
            Assert.Equal(HttpStatusCode.OK, picture.StatusCode);
            Assert.Equal([9, 8, 7], await picture.Content.ReadAsByteArrayAsync());
            Assert.Equal("image/jpeg", picture.Content.Headers.ContentType?.MediaType);
            using var unknown = await server.Get(server.Under("/.ext/t/nosuchid.jpg"));
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

            using var recording = await server.Get(server.Under("/Game/a-ses.mp4"));
            Assert.Equal(HttpStatusCode.OK, recording.StatusCode);
            Assert.Equal([1, 2, 3, 4, 5], await recording.Content.ReadAsByteArrayAsync());
        }

        [Fact]
        public async Task Without_a_library_to_ask_the_answer_is_not_found_and_not_a_crash() {
            await using var server = new MediaServer(null);
            using var response = await server.Get(server.Under("/.ext/m/abc/a.mp4"));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    public class ExternalThumbnailTests {
        sealed class FakeFfmpeg : IToolRunner {
            public List<(string exe, string[] args, TimeSpan timeout)> Calls { get; } = new();
            public Func<string[], ToolResult> Behave { get; set; }
            public ToolResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancel) {
                var args = arguments.ToArray();
                Calls.Add((executable, args, timeout));
                if (Behave != null) return Behave(args);
                File.WriteAllBytes(args[^1], [0xFF, 0xD8, 0xFF]);
                return new ToolResult();
            }
        }

        static (ExternalThumbnails maker, FakeFfmpeg runner, string folder, List<string> log) Make(string baseFolder) {
            var runner = new FakeFfmpeg();
            var log = new List<string>();
            string folder = Path.Combine(baseFolder, "cfg", "library", "thumbs");
            return (new ExternalThumbnails(() => folder, runner, () => "ffmpeg-here", log.Add, TimeSpan.FromSeconds(9)), runner, folder, log);
        }

        [Fact]
        public void The_picture_is_made_in_the_folder_of_the_application_and_the_source_folder_is_not_touched() {
            using var rig = new ReferenceRig();
            var record = rig.Reference("a.mp4");
            string source = Path.Combine(rig.Env.Src, "a.mp4");
            string before = ImportEnv.Snapshot(rig.Env.Src);
            var (maker, runner, folder, _) = Make(rig.Env.Base);

            string made = maker.Make(source, 90, record.Id, default);

            Assert.Equal(Path.Combine(folder, record.Id + ".jpg"), made);
            Assert.True(File.Exists(made));
            Assert.Equal(before, ImportEnv.Snapshot(rig.Env.Src));
            Assert.Equal(made, maker.Find(record.Id));
            // a frame from the middle, the name as one argument, a time limit; the writing is to a name of its own first
            var call = Assert.Single(runner.Calls);
            Assert.Equal("ffmpeg-here", call.exe);
            Assert.Equal(TimeSpan.FromSeconds(9), call.timeout);
            Assert.Equal("45", call.args[Array.IndexOf(call.args, "-ss") + 1]);
            Assert.Equal(1, call.args.Count(a => a == source));
            Assert.EndsWith(record.Id + ".part.jpg", call.args[^1]);
            Assert.Equal([record.Id + ".jpg"], Directory.GetFiles(folder).Select(Path.GetFileName).ToArray());
        }

        [Fact]
        public void A_name_with_quotes_and_spaces_is_one_argument() {
            using var rig = new ReferenceRig();
            var (maker, runner, _, _) = Make(rig.Env.Base);
            string hostile = Path.Combine(rig.Env.Src, "a' -i x \"; echo y.mp4");

            maker.Make(hostile, 10, "abc", default);

            Assert.Equal(1, runner.Calls[0].args.Count(a => a == hostile));
        }

        [Fact]
        public void A_picture_already_there_is_not_made_again() {
            using var rig = new ReferenceRig();
            var (maker, runner, folder, _) = Make(rig.Env.Base);
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "abc.jpg"), [1]);

            Assert.Equal(Path.Combine(folder, "abc.jpg"), maker.Make("x.mp4", 10, "abc", default));
            Assert.Empty(runner.Calls);
        }

        [Fact]
        public void A_tool_that_fails_times_out_or_is_missing_leaves_no_picture_and_no_leftover() {
            using var rig = new ReferenceRig();
            var (maker, runner, folder, log) = Make(rig.Env.Base);

            // it writes half a file and fails
            runner.Behave = args => {
                File.WriteAllBytes(args[^1], [1]);
                throw new IOException("the pipe broke");
            };
            Assert.Null(maker.Make("x.mp4", 10, "one", default));
            // it hangs and is killed
            runner.Behave = args => {
                File.WriteAllBytes(args[^1], [1, 2]);
                return new ToolResult { TimedOut = true, ExitCode = -1 };
            };
            Assert.Null(maker.Make("x.mp4", 10, "two", default));
            // it ends and leaves nothing
            runner.Behave = _ => new ToolResult { ExitCode = 1, StdErr = "Invalid data found when processing input" };
            Assert.Null(maker.Make("x.mp4", 10, "three", default));
            // it leaves an empty file
            runner.Behave = args => {
                File.WriteAllBytes(args[^1], []);
                return new ToolResult();
            };
            Assert.Null(maker.Make("x.mp4", 10, "four", default));
            // the program is not there
            runner.Behave = _ => throw new System.ComponentModel.Win32Exception("not found");
            Assert.Null(maker.Make("x.mp4", 10, "five", default));

            Assert.Empty(Directory.GetFiles(folder));
            Assert.Equal(5, log.Count);
            Assert.Contains(log, l => l.Contains("Invalid data"));
        }

        [Fact]
        public void A_cancelled_job_leaves_nothing_behind_and_is_not_swallowed() {
            using var rig = new ReferenceRig();
            var (maker, runner, folder, _) = Make(rig.Env.Base);
            runner.Behave = args => {
                File.WriteAllBytes(args[^1], [1]);
                throw new OperationCanceledException();
            };

            Assert.Throws<OperationCanceledException>(() => maker.Make("x.mp4", 10, "abc", default));
            Assert.Empty(Directory.GetFiles(folder));
        }

        [Theory]
        [InlineData("../x")]
        [InlineData("a/b")]
        [InlineData("")]
        [InlineData(null)]
        public void An_id_that_is_not_one_makes_nothing_and_leaves_nothing_to_delete(string id) {
            using var rig = new ReferenceRig();
            var (maker, runner, folder, _) = Make(rig.Env.Base);
            Assert.Null(maker.Make("x.mp4", 10, id, default));
            Assert.Null(maker.Find(id));
            maker.Delete(id);
            Assert.Empty(runner.Calls);
            Assert.False(Directory.Exists(folder));
        }

        [Fact]
        public void Deleting_takes_only_the_picture_of_that_media() {
            using var rig = new ReferenceRig();
            var (maker, _, folder, _) = Make(rig.Env.Base);
            maker.Make("x.mp4", 10, "one", default);
            maker.Make("x.mp4", 10, "two", default);

            maker.Delete("one");

            Assert.Null(maker.Find("one"));
            Assert.NotNull(maker.Find("two"));
        }
    }
}
