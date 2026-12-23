using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using RePlays.Web;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // the pipeline of WebServer.Start (the gate, then the media, then the socket), on a real Kestrel on a free port, with
    // real clients. What is checked is what a page or a program on the machine can do against it
    public sealed class GateServer : IAsyncDisposable {
        public LocalAccessGate Gate { get; }
        public string Base { get; }
        public string PlaysFolder { get; } = Path.Combine(Path.GetTempPath(), "replays-gate-" + Guid.NewGuid().ToString("N"));
        public int Accepted;
        public string LastMessage;
        readonly WebApplication app;

        // interfaceMissing: the interface build is not there and the server falls back as WebServer.Start does
        public GateServer(bool interfaceMissing = false) {
            Directory.CreateDirectory(Path.Combine(PlaysFolder, "Game"));
            File.WriteAllBytes(Path.Combine(PlaysFolder, "Game", "a-ses.mp4"), Enumerable.Range(0, 1000).Select(i => (byte)(i % 251)).ToArray());
            Gate = new LocalAccessGate(LocalAccessGate.NewToken(), LocalAccessGate.DefaultOrigins(3001));

            string empty = PlaysFolder + "-empty";
            Directory.CreateDirectory(empty);
            var builder = interfaceMissing
                ? WebApplication.CreateBuilder(new WebApplicationOptions { WebRootPath = WebRootPolicy.Choose(Path.Combine(PlaysFolder, "no-build-here"), Directory.Exists, empty) })
                : WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            app = builder.Build();
            app.Use(LocalAccessGate.Middleware(Gate));
            app.UseStaticFiles(new StaticFileOptions {
                ServeUnknownFileTypes = true,
                RequestPath = Gate.MediaRequestPath,
                FileProvider = new PhysicalFileProvider(PlaysFolder),
            });
            if (interfaceMissing) app.UseFileServer();
            app.UseWebSockets();
            app.Use(async (context, next) => {
                if (context.Request.Path == "/ws" && context.WebSockets.IsWebSocketRequest) {
                    var socket = await context.WebSockets.AcceptWebSocketAsync();
                    Interlocked.Increment(ref Accepted);
                    var buffer = new byte[4096];
                    var result = await socket.ReceiveAsync(buffer, CancellationToken.None);
                    LastMessage = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                }
                else await next();
            });
            app.Start();
            Base = app.Urls.First();
        }

        public Uri Ws(string query = "") => new($"ws://127.0.0.1:{new Uri(Base).Port}/ws{query}");

        public async Task<HttpStatusCode> Get(string path, Action<HttpRequestMessage> configure = null) {
            using var client = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, Base + path);
            configure?.Invoke(request);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            return response.StatusCode;
        }

        public async ValueTask DisposeAsync() {
            await app.StopAsync();
            await app.DisposeAsync();
            try { Directory.Delete(PlaysFolder, true); } catch (Exception) { }
        }
    }

    public class LocalAccessGateTests {
        static async Task<WebSocketException> Refused(GateServer server, string query, string origin = null) {
            using var client = new ClientWebSocket();
            if (origin != null) client.Options.SetRequestHeader("Origin", origin);
            return await Assert.ThrowsAsync<WebSocketException>(() => client.ConnectAsync(server.Ws(query), CancellationToken.None));
        }

        static async Task<string> Connected(GateServer server, string query, string origin = null) {
            using var client = new ClientWebSocket();
            if (origin != null) client.Options.SetRequestHeader("Origin", origin);
            await client.ConnectAsync(server.Ws(query), CancellationToken.None);
            await client.SendAsync(Encoding.UTF8.GetBytes("{\"message\":\"Ping\"}"), WebSocketMessageType.Text, true, CancellationToken.None);
            var buffer = new byte[64];
            await client.ReceiveAsync(buffer, CancellationToken.None);
            return client.CloseStatus?.ToString() ?? "open";
        }

        [Fact]
        public async Task A_web_socket_without_a_token_is_refused_before_it_is_accepted() {
            await using var server = new GateServer();
            await Refused(server, "");
            Assert.Equal(0, server.Accepted);
        }

        [Theory]
        [InlineData("?t=")]
        [InlineData("?t=wrong")]
        [InlineData("?token=SECRET")]
        public async Task A_web_socket_with_a_wrong_or_misplaced_token_is_refused(string query) {
            await using var server = new GateServer();
            await Refused(server, query.Replace("SECRET", server.Gate.Token));
            Assert.Equal(0, server.Accepted);
        }

        [Fact]
        public async Task A_web_socket_with_a_prefix_or_extension_of_the_token_is_refused() {
            await using var server = new GateServer();
            await Refused(server, "?t=" + server.Gate.Token[..^1]);
            await Refused(server, "?t=" + server.Gate.Token + "x");
            Assert.Equal(0, server.Accepted);
        }

        [Fact]
        public async Task A_web_socket_with_the_token_and_no_origin_is_accepted() {
            await using var server = new GateServer();
            await Connected(server, "?t=" + Uri.EscapeDataString(server.Gate.Token));
            Assert.Equal(1, server.Accepted);
            Assert.Contains("Ping", server.LastMessage);
        }

        [Theory]
        [InlineData("http://localhost:3000")]
        [InlineData("http://127.0.0.1:3000")]
        [InlineData("null")]
        [InlineData("file://")]
        public async Task A_web_socket_with_the_token_from_a_known_origin_is_accepted(string origin) {
            await using var server = new GateServer();
            await Connected(server, "?t=" + Uri.EscapeDataString(server.Gate.Token), origin);
            Assert.Equal(1, server.Accepted);
        }

        [Theory]
        [InlineData("https://evil.example")]
        [InlineData("http://localhost:3000.evil.example")]
        [InlineData("http://localhost:4000")]
        [InlineData("http://evil.example:3000")]
        public async Task A_web_socket_with_the_token_from_a_foreign_origin_is_refused(string origin) {
            await using var server = new GateServer();
            await Refused(server, "?t=" + Uri.EscapeDataString(server.Gate.Token), origin);
            Assert.Equal(0, server.Accepted);
        }

        [Fact]
        public async Task A_foreign_origin_without_the_token_is_refused() {
            await using var server = new GateServer();
            await Refused(server, "", "https://evil.example");
            Assert.Equal(0, server.Accepted);
        }

        [Fact]
        public async Task The_media_is_served_under_the_token_with_range_support() {
            await using var server = new GateServer();
            string url = server.Gate.MediaRequestPath + "/Game/a-ses.mp4";
            Assert.Equal(HttpStatusCode.OK, await server.Get(url));
            Assert.Equal(HttpStatusCode.PartialContent, await server.Get(url, r => r.Headers.Range = new RangeHeaderValue(100, 199)));
        }

        [Theory]
        [InlineData("/media/wrong/Game/a-ses.mp4")]
        [InlineData("/media//Game/a-ses.mp4")]
        [InlineData("/media/Game/a-ses.mp4")]
        [InlineData("/media")]
        [InlineData("/MEDIA/wrong/Game/a-ses.mp4")]
        public async Task The_media_without_the_token_is_refused(string path) {
            await using var server = new GateServer();
            Assert.Equal(HttpStatusCode.Forbidden, await server.Get(path));
        }

        [Fact]
        public async Task The_recordings_are_no_longer_served_at_the_root() {
            await using var server = new GateServer();
            Assert.NotEqual(HttpStatusCode.OK, await server.Get("/Game/a-ses.mp4"));
        }

        [Fact]
        public async Task The_media_cannot_be_reached_by_walking_up_from_the_token_path() {
            await using var server = new GateServer();
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(server.PlaysFolder), "secret-" + Path.GetFileName(server.PlaysFolder) + ".txt"), "secret");
            string url = server.Gate.MediaRequestPath + "/../secret-" + Path.GetFileName(server.PlaysFolder) + ".txt";
            Assert.NotEqual(HttpStatusCode.OK, await server.Get(url));
            Assert.NotEqual(HttpStatusCode.OK, await server.Get(server.Gate.MediaRequestPath + "/%2e%2e/secret-" + Path.GetFileName(server.PlaysFolder) + ".txt"));
            File.Delete(Path.Combine(Path.GetDirectoryName(server.PlaysFolder), "secret-" + Path.GetFileName(server.PlaysFolder) + ".txt"));
        }

        [Fact]
        public async Task The_media_with_a_foreign_host_header_is_refused_whatever_the_token() {
            // a page on another name that resolves to this machine (DNS rebinding)
            await using var server = new GateServer();
            string url = server.Gate.MediaRequestPath + "/Game/a-ses.mp4";
            Assert.Equal(HttpStatusCode.Forbidden, await server.Get(url, r => r.Headers.Host = "evil.example:3001"));
            Assert.Equal(HttpStatusCode.OK, await server.Get(url, r => r.Headers.Host = "localhost:3001"));
        }

        [Fact]
        public async Task The_media_from_a_foreign_origin_is_refused_whatever_the_token() {
            await using var server = new GateServer();
            string url = server.Gate.MediaRequestPath + "/Game/a-ses.mp4";
            Assert.Equal(HttpStatusCode.Forbidden, await server.Get(url, r => r.Headers.Add("Origin", "https://evil.example")));
        }

        [Fact]
        public async Task With_the_interface_build_missing_the_recordings_are_still_not_served_without_the_token() {
            await using var server = new GateServer(interfaceMissing: true);
            Assert.NotEqual(HttpStatusCode.OK, await server.Get("/Game/a-ses.mp4"));
            Assert.NotEqual(HttpStatusCode.OK, await server.Get("/a-ses.mp4"));
            Assert.Equal(HttpStatusCode.OK, await server.Get(server.Gate.MediaRequestPath + "/Game/a-ses.mp4"));
        }

        [Fact]
        public void The_fallback_web_root_is_an_empty_folder_never_the_recordings() {
            string plays = Path.Combine(Path.GetTempPath(), "replays-wr-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(plays);
            try {
                string empty = WebRootPolicy.EmptyDirectory(plays);
                Assert.Equal(empty, WebRootPolicy.Choose(Path.Combine(plays, "missing"), Directory.Exists, empty));
                Assert.NotEqual(plays, empty);
                Assert.Empty(Directory.GetFileSystemEntries(empty));
                Assert.Equal(plays, WebRootPolicy.Choose(plays, Directory.Exists, empty));
            }
            finally {
                Directory.Delete(plays, true);
            }
        }

        [Fact]
        public async Task The_interface_files_stay_open_without_a_token() {
            // only /ws and /media are protected: the interface itself is what carries the token to them
            await using var server = new GateServer();
            Assert.NotEqual(HttpStatusCode.Forbidden, await server.Get("/index.html"));
        }

        [Fact]
        public void Each_token_is_random_url_safe_and_long() {
            var tokens = Enumerable.Range(0, 50).Select(_ => LocalAccessGate.NewToken()).ToArray();
            Assert.Equal(50, tokens.Distinct().Count());
            Assert.All(tokens, t => {
                Assert.True(t.Length >= 43);
                Assert.Matches("^[A-Za-z0-9_-]+$", t);
            });
        }

        [Fact]
        public void A_gate_cannot_be_made_without_a_token() {
            Assert.Throws<ArgumentException>(() => new LocalAccessGate("", LocalAccessGate.DefaultOrigins(3001)));
            Assert.Throws<ArgumentException>(() => new LocalAccessGate(null, LocalAccessGate.DefaultOrigins(3001)));
        }

        [Theory]
        [InlineData("localhost:3001", true)]
        [InlineData("127.0.0.1:3001", true)]
        [InlineData("[::1]:3001", true)]
        [InlineData("localhost", true)]
        [InlineData("LOCALHOST:3001", true)]
        [InlineData("evil.example:3001", false)]
        [InlineData("localhost.evil.example:3001", false)]
        [InlineData("", false)]
        [InlineData("[::1", false)]
        public void Only_local_host_names_are_accepted(string host, bool allowed) {
            var gate = new LocalAccessGate("t0k3n", LocalAccessGate.DefaultOrigins(3001));
            var context = new DefaultHttpContext();
            context.Request.Path = "/media/t0k3n/x.mp4";
            if (host.Length > 0) context.Request.Headers["Host"] = host;
            Assert.Equal(allowed, gate.IsAllowed(context));
        }

        [Fact]
        public void Paths_that_are_not_protected_need_nothing() {
            var gate = new LocalAccessGate("t0k3n", LocalAccessGate.DefaultOrigins(3001));
            var context = new DefaultHttpContext();
            context.Request.Path = "/static/app.js";
            context.Request.Headers["Origin"] = "https://evil.example";
            Assert.True(gate.IsAllowed(context));
        }
    }
}
