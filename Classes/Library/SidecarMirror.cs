using RePlays.Capture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RePlays.Library {
    // a copy of what the user said about a video (id, favorite, title, tags) in the metadata next to it, so that the library
    // can be built again if its own state is lost. It is a copy: the state of the library is the one that counts, and a
    // copy that cannot be written is logged and nothing else. The other fields of the metadata are kept as they are
    public static class SidecarMirror {
        public static bool Write(string root, string mediaFullPath, MediaRecord record, IFileOps fs = null, Action<string> log = null) {
            fs ??= DiskFileOps.Instance;
            try {
                string sidecar = MediaMetadataService.SidecarPath(mediaFullPath);
                JsonObject node = new();
                if (fs.Exists(sidecar)) {
                    // one that cannot be read is not touched: it is kept for the user, not rewritten for a copy
                    node = JsonNode.Parse(fs.ReadAllText(sidecar)) as JsonObject;
                    if (node == null) return false;
                }
                node["mediaId"] = record.Id;
                SetOrRemove(node, "favorite", record.Favorite ? JsonValue.Create(true) : null);
                SetOrRemove(node, "title", record.Title == null ? null : JsonValue.Create(record.Title));
                SetOrRemove(node, "tags", record.Tags is { Count: > 0 } ? new JsonArray(record.Tags.ConvertAll(t => (JsonNode)JsonValue.Create(t)).ToArray()) : null);
                return GuardedSidecar.Write(root, sidecar, node.ToJsonString(), IsObject, fs, log);
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) {
                log?.Invoke($"Could not keep a copy of the library data next to '{Path.GetFileName(mediaFullPath)}': {e.Message}");
                return false;
            }
        }

        static void SetOrRemove(JsonObject node, string name, JsonNode value) {
            if (value == null) node.Remove(name);
            else node[name] = value;
        }

        static bool IsObject(string text) {
            try {
                return JsonNode.Parse(text) is JsonObject;
            }
            catch (JsonException) {
                return false;
            }
        }
    }
}
