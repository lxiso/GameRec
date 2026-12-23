using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace RePlays.Web {
    // what lets a page talk to the local web server. Anything on the machine can open a socket to localhost, and a
    // web page the user visits can do it too, so the server asks for a secret that only the app and the interface it
    // loads know: a random token made on every run, never written to disk. The Origin and the Host are checked as well,
    // but they are an extra: a missing Origin or "null" does not tell who is asking
    public sealed class LocalAccessGate {
        public const string WebSocketPath = "/ws";
        public const string MediaPrefix = "/media/";
        public const string TokenQuery = "t";

        readonly string token;
        readonly byte[] tokenBytes;
        readonly HashSet<string> allowedOrigins;
        readonly HashSet<string> allowedHosts = new(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "[::1]" };

        public LocalAccessGate(string token, IEnumerable<string> allowedOrigins) {
            if (string.IsNullOrEmpty(token)) throw new ArgumentException("a token is required", nameof(token));
            this.token = token;
            tokenBytes = Encoding.UTF8.GetBytes(token);
            this.allowedOrigins = new HashSet<string>(allowedOrigins, StringComparer.OrdinalIgnoreCase);
        }

        public string Token => token;

        // 256 bits, url safe, no padding
        public static string NewToken() {
            return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        // the origins of the interface: the dev server and the built interface served by this server, and "null" /
        // file for the interface loaded from a file (the browser engines say "null" for it)
        public static IEnumerable<string> DefaultOrigins(int port) {
            return [
                "null", "file://",
                "http://localhost:3000", "http://127.0.0.1:3000",
                $"http://localhost:{port}", $"http://127.0.0.1:{port}",
            ];
        }

        public bool TokenMatches(string candidate) {
            if (string.IsNullOrEmpty(candidate)) return false;
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), tokenBytes);
        }

        public bool IsProtected(PathString path) {
            return path.Equals(WebSocketPath, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWithSegments("/media", StringComparison.OrdinalIgnoreCase);
        }

        // the path under which the media is served, which holds the token
        public string MediaRequestPath => MediaPrefix + token;

        public bool IsAllowed(HttpContext context) {
            if (!IsProtected(context.Request.Path)) return true;

            string hostHeader = context.Request.Headers["Host"].ToString();
            if (!HostAllowed(hostHeader)) return false;

            string origin = context.Request.Headers["Origin"].ToString();
            if (!string.IsNullOrEmpty(origin) && !allowedOrigins.Contains(origin)) return false;

            if (context.Request.Path.Equals(WebSocketPath, StringComparison.OrdinalIgnoreCase))
                return TokenMatches(context.Request.Query[TokenQuery].ToString());

            // /media/<token>/...: the segment right after the prefix is the token
            string rest = context.Request.Path.Value.Substring(MediaPrefix.Length - 1).TrimStart('/');
            int slash = rest.IndexOf('/');
            string given = slash < 0 ? rest : rest.Substring(0, slash);
            return TokenMatches(given);
        }

        bool HostAllowed(string hostHeader) {
            if (string.IsNullOrEmpty(hostHeader)) return false;
            string host = hostHeader;
            if (host.StartsWith('[')) {
                int end = host.IndexOf(']');
                if (end < 0) return false;
                host = host.Substring(0, end + 1);
            }
            else {
                int colon = host.IndexOf(':');
                if (colon >= 0) host = host.Substring(0, colon);
            }
            return allowedHosts.Contains(host);
        }

        // for Use(): refuses before anything is accepted or served
        public static Func<HttpContext, Func<System.Threading.Tasks.Task>, System.Threading.Tasks.Task> Middleware(LocalAccessGate gate) {
            return async (context, next) => {
                if (!gate.IsAllowed(context)) {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                await next();
            };
        }
    }
}
