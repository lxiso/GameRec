using RePlays.Capture;
using RePlays.Editing;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace RePlays.Library {
    // The music files the user picked for the montages, by id: a project holds the id, and only this file (in the settings folder)
    // knows where it is. The files stay where the user has them, and are only ever read
    public sealed class MontageMusicFiles {
        public static readonly IReadOnlyList<string> Extensions = [".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma"];

        readonly Func<string> file;
        readonly IFileOps files;
        readonly Action<string> log;
        readonly object gate = new();
        Dictionary<string, string> paths;

        public MontageMusicFiles(Func<string> file, IFileOps files = null, Action<string> log = null) {
            this.file = file ?? throw new ArgumentNullException(nameof(file));
            this.files = files ?? DiskFileOps.Instance;
            this.log = log ?? (_ => { });
        }

        // throws when the file is there and could not be reached: what it holds is not to be written over
        Dictionary<string, string> Load() {
            if (paths != null) return paths;
            string path = file();
            if (!files.Exists(path)) return paths = [];
            string text = files.ReadAllText(path);
            try {
                return paths = JsonSerializer.Deserialize<Dictionary<string, string>>(text) ?? [];
            }
            catch (JsonException) {
                log("The list of the music of the projects is damaged: it is set aside, and the music has to be picked again");
                SettingsFiles.SetAside(files, path, path + ".damaged-" + RandomIdSource.Instance.Next()[..8], log);
                return paths = [];
            }
        }

        // the id of a file the user picked, the same one each time. Null: not a music file, or it could not be written down
        public string Add(string path) {
            if (!ExportArgs.SafePath(path) || !Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) return null;
            lock (gate) {
                var known = Load();
                string id = known.FirstOrDefault(p => string.Equals(p.Value, path, StringComparison.OrdinalIgnoreCase)).Key;
                if (id != null) return id;
                id = RandomIdSource.Instance.Next();
                var next = new Dictionary<string, string>(known) { [id] = path };
                Directory.CreateDirectory(Path.GetDirectoryName(file())!);
                if (!SettingsFiles.WriteAtomic(files, file(), JsonSerializer.Serialize(next), log)) return null;
                paths = next;
                return id;
            }
        }

        // where the file is; null when the id is not known
        public string PathOf(string id) {
            if (id == null) return null;
            lock (gate) return Load().GetValueOrDefault(id);
        }
    }

    public sealed class MontageMusicMessage {
        public string requestId { get; set; }
        public string musicId { get; set; }
    }

    //   interface -> host   ProjectMusicPick {requestId?}            -> ProjectMusic, once the user chose a file (code "cancelled": none)
    //                       ProjectMusicGet {requestId?, musicId}    -> ProjectMusic
    //
    // ProjectMusic is {requestId?, ok, code?, music?: {id, name, state, url?}}; state is ok or missing. The url is for the preview
    public sealed class MontageMusicMessages(MontageMusicFiles music, Func<string> pick, Func<string, string> urlOf, Action<string, string> send, Action<string> log = null, Func<string, bool> exists = null) {
        public static readonly IReadOnlyList<string> Names = ["ProjectMusicPick", "ProjectMusicGet"];

        static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

        public void Handle(string message, string data) {
            string requestId = null, id = null, path = null, code = null;
            try {
                var m = string.IsNullOrWhiteSpace(data) || data.Length > 4096 ? null : JsonSerializer.Deserialize<MontageMusicMessage>(data, ReadOptions);
                if (m != null && VideoList.IsValidRequestId(m.requestId)) requestId = m.requestId;
                if (message == "ProjectMusicPick") {
                    path = pick();
                    if (path == null) code = "cancelled";
                    else if ((id = music.Add(path)) == null) code = "invalid_music";
                }
                else {
                    id = m?.musicId;
                    path = music.PathOf(id);
                    if (path == null) code = "unknown_music";
                }
            }
            catch (Exception e) {
                log?.Invoke($"{message}: {e.GetType().Name}: {e.Message}");
                code = MontageCodes.Unexpected;
            }
            bool there = code == null && (exists ?? File.Exists)(path);
            object info = code != null ? null : new { id, name = Path.GetFileName(path), state = there ? "ok" : "missing", url = there ? urlOf(path) : null };
            send("ProjectMusic", JsonSerializer.Serialize(new { requestId, ok = code == null, code, music = info }, LibraryJson.Options));
        }
    }
}
