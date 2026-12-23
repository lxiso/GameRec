using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace RePlays.Library {
    public enum OpenTargetKind { Refused, Url, Directory }

    public readonly record struct OpenTarget(OpenTargetKind Kind, string Value);

    // what the interface may ask the system to open for it (a link in the browser, one of the folders the user
    // configured in the file manager). Handing the system a string from the interface to open is handing it the
    // power to run a program, so it is a short list and everything else is refused
    public static class ExternalOpenPolicy {
        // the messages carry a JSON string: "\"https://x\"", with backslashes doubled
        public static string ReadJsonString(string data) {
            if (data == null) return null;
            try {
                return JsonSerializer.Deserialize<string>(data);
            }
            catch (JsonException) {
                return data.Replace("\"", "").Replace("\\\\", "\\");
            }
        }

        public static OpenTarget ClassifyLink(string text) {
            if (string.IsNullOrWhiteSpace(text)) return new(OpenTargetKind.Refused, null);
            text = text.Trim();
            foreach (char c in text) {
                if (c <= ' ' || c == '"') return new(OpenTargetKind.Refused, null);
            }
            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return new(OpenTargetKind.Refused, null);
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return new(OpenTargetKind.Refused, null);
            if (string.IsNullOrEmpty(uri.Host)) return new(OpenTargetKind.Refused, null);
            return new(OpenTargetKind.Url, uri.AbsoluteUri);
        }

        // a link, or exactly one of the folders in allowedDirectories (the ones in the settings), and that folder has
        // to be there
        public static OpenTarget ClassifyFolderOrLink(string text, IEnumerable<string> allowedDirectories, Func<string, bool> directoryExists = null, bool? windows = null) {
            var link = ClassifyLink(text);
            if (link.Kind == OpenTargetKind.Url) return link;
            if (string.IsNullOrWhiteSpace(text)) return new(OpenTargetKind.Refused, null);

            bool win = windows ?? OperatingSystem.IsWindows();
            directoryExists ??= Directory.Exists;
            string wanted;
            try {
                wanted = Normalize(text);
            }
            catch (Exception) {
                return new(OpenTargetKind.Refused, null);
            }
            var cmp = win ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (string allowed in allowedDirectories) {
                if (string.IsNullOrWhiteSpace(allowed)) continue;
                string candidate;
                try {
                    candidate = Normalize(allowed);
                }
                catch (Exception) {
                    continue;
                }
                if (string.Equals(wanted, candidate, cmp) && directoryExists(candidate)) return new(OpenTargetKind.Directory, candidate);
            }
            return new(OpenTargetKind.Refused, null);
        }

        static string Normalize(string path) {
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full);
            return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }
    }
}
