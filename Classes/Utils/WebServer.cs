using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using RePlays.Utils;
using RePlays.Web;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Classes.Utils {
    public static class WebServer {
        static IWebHost server;
        static bool isRunning;
        static List<WebSocket> activeSockets = [];
        const int Port = RePlays.Identity.AppIdentity.WebServerPort;

        // made on every run and kept in memory only. The interface gets it when it is loaded (GetRePlaysURI), the web
        // socket and the media need it to be served (see LocalAccessGate)
        static readonly LocalAccessGate gate = new(LocalAccessGate.NewToken(), LocalAccessGate.DefaultOrigins(Port));

        public static string Token => gate.Token;

        // where the video files and thumbnails are served from. The interface puts the game and the file name after it
        public static string MediaBaseUrl => $"http://localhost:{Port}{gate.MediaRequestPath}";

        // for a host that works without the server: a failure is written down and nothing else happens
        public static void TryStart() {
            try {
                Start();
            }
            catch (Exception e) {
                Logger.WriteLine($"Local web server could not start: {e.GetType().Name}: {e.Message}");
            }
        }

        // the recordings folder, made when it does not exist yet (a new install). One that cannot be reached serves nothing, and what
        // does not live in it is still served
        static IFileProvider PlaysFolderProvider() {
            string folder = Functions.GetPlaysFolder();
            try {
                return new PhysicalFileProvider(Directory.CreateDirectory(folder).FullName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
                Logger.WriteLine($"The recordings folder is not served: {e.GetType().Name}: {e.Message}");
                return new NullFileProvider();
            }
        }

        public static void Start() {
            if (isRunning) {
                return;
            }
#if RELEASE
            string webRootDir = Path.Join(Functions.GetStartupPath(), "/ClientApp/build/");
#else
            string webRootDir = Path.Join(Functions.GetSolutionPath(), "/ClientApp/build/");
#endif
            webRootDir = WebRootPolicy.Choose(webRootDir, Path.Exists, WebRootPolicy.EmptyDirectory(Functions.GetCfgFolder()));

            server = WebHost.CreateDefaultBuilder([$"--urls=http://localhost:{Port}/"])
                .Configure(app => {
                    // nothing under /ws or /media is served to a request that does not have the token
                    app.Use(LocalAccessGate.Middleware(gate));

                    // Serve videos, under a path that holds the token: the files the library keeps elsewhere by media id (.ext/),
                    // then the recordings folder
                    MediaPipeline.UseLibraryMedia(app, gate, Functions.GetExternalMediaResolver, PlaysFolderProvider(), Functions.GetAudioPreviewService);

                    app.UseFileServer();

                    // Enable WebSocket support
                    app.UseWebSockets();

                    // Map WebSocket endpoint
                    app.Use(async (context, next) => {
                        if (context.Request.Path == "/ws" && context.WebSockets.IsWebSocketRequest) {
                            var webSocket = await context.WebSockets.AcceptWebSocketAsync();
                            activeSockets.Add(webSocket);
                            await HandleWebSocket(context, webSocket);
                        }
                        else await next();
                    });
                })
                .UseWebRoot(webRootDir).Build();
            server.RunAsync().ContinueWith(run => Logger.WriteLine($"Local web server stopped: {run.Exception.GetBaseException().Message}"), TaskContinuationOptions.OnlyOnFaulted);
            isRunning = true;
            Logger.WriteLine("Local web server started with WebRoot dir: " + webRootDir);
        }

        public static void Stop() {
            server?.StopAsync();
            isRunning = false;
        }

        public static List<WebSocket> GetActiveSockets() {
            return [.. activeSockets];
        }

        private static async Task HandleWebSocket(HttpContext _, WebSocket webSocket) {
            var buffer = new byte[1024 * 4];

            while (webSocket.State == WebSocketState.Open) {
                var result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);

                if (result.MessageType == WebSocketMessageType.Text) {
                    var receivedMessage = Encoding.UTF8.GetString(buffer, 0, result.Count);
#if !WINDOWS
                    await WebMessage.ReceiveMessage(receivedMessage);
#endif
                }
                else if (result.MessageType == WebSocketMessageType.Close) {
                    await webSocket.CloseAsync(result.CloseStatus.Value, result.CloseStatusDescription, CancellationToken.None);
                    activeSockets.Remove(webSocket);
                }
            }
        }
    }
}