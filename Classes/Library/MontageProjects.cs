using RePlays.Capture;
using RePlays.Editing;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace RePlays.Library {
    // one excerpt of a montage: a piece of a media of the library, in seconds. The order of the list is the order of the video,
    // and the same piece may be there more than once
    //
    // Tracks: the audio streams that are heard and how loud (1 is as recorded). None at all is silence; null is the first stream,
    // as it is. Fade: how long it dissolves into the excerpt after it, in seconds; 0 is a plain cut
    // Crop: the picture fills the whole frame, and this is the part of it that stays: 0 is its left (or top) end, 1 the other one.
    // Null is the whole picture, with bars where it does not reach
    public sealed record MontageClip(string MediaId, double Start, double End, IReadOnlyList<MontageTrack> Tracks = null, double Fade = 0, double? Crop = null);

    // Index is the position among the audio streams of the media
    public sealed record MontageTrack(int Index, double Volume);

    // a music under the whole montage, from the beginning and again when it ends. Id is of MontageMusicFiles
    public sealed record MontageMusic(string Id, double Volume);

    // a text over the video from its beginning, for so many seconds (0: all of it). Place: top | middle | bottom. The interface draws it
    public sealed record MontageTitle(string Text, string Place, double Seconds);

    // what the application keeps of a montage. The media are ids, never paths: a file that is moved keeps its place in the
    // project, and one that is gone leaves its excerpt there, shown as missing
    public sealed record MontageProject {
        public int Version { get; init; } = MontageProjectStore.CurrentVersion;
        public string Id { get; init; }
        // goes up by one on every save: who saves says which one was read
        public long Revision { get; init; }
        public string Name { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }
        // the shorter side of the video that comes out: its height, or its width when it is a vertical one (9:16)
        public int Height { get; init; } = MontageProjectStore.DefaultHeight;
        public IReadOnlyList<MontageClip> Clips { get; init; } = [];
        public MontageMusic Music { get; init; }
        public bool Vertical { get; init; }
        public MontageTitle Title { get; init; }
    }

    // State: ok | recovered (the file is damaged and this is the copy of the save before) | unreadable | newer (made by a later
    // version of the application)
    public sealed record MontageProjectRow(string Id, string Name, DateTime? UpdatedAt, int Clips, double TotalSec, string State);

    // Project = what the host holds after the call (on a conflict, the one that won)
    public sealed record MontageOutcome(bool Ok, string Code, MontageProject Project = null, bool Recovered = false);

    public static class MontageCodes {
        public const string InvalidRequest = "invalid_request";
        public const string InvalidName = "invalid_name";
        public const string InvalidClips = "invalid_clips";
        public const string TooManyClips = "too_many_clips";
        public const string TooLong = "too_long";
        public const string TooManyProjects = "too_many_projects";
        public const string UnknownProject = "unknown_project";
        public const string Unreadable = "unreadable";
        public const string NewerVersion = "newer_version";
        public const string RevisionConflict = "revision_conflict";
        public const string WriteFailed = "write_failed";
        public const string Unexpected = "unexpected";
    }

    // The projects of the editor, one file each in a folder of the settings ({id}.json, and {id}.json.bak with the save before).
    // They are read once and kept in memory: only the application writes them. Everything runs under one lock, so of two saves
    // that started from the same revision the second is told of the first.
    //
    // It also says which media the projects use, so that the cleanup leaves them alone. While a project cannot be read, nobody
    // knows what it uses, and every media counts as used
    public sealed class MontageProjectStore : IMediaReferenceProvider {
        public const int CurrentVersion = 3;
        public const int MaxProjects = 500;
        public const int MaxNameLength = 100;
        public const int MaxClips = ExportCoordinator.MaxSegments;
        public const int DefaultHeight = 1080;
        public const double MaxVolume = 2;
        public const double MaxFadeSec = 2;
        public const int MaxTitleLength = 120;
        public static readonly IReadOnlyList<string> Places = ["top", "middle", "bottom"];
        public static readonly IReadOnlyList<int> Heights = [720, 1080, 1440, 2160];
        public static readonly double MaxTotalSec = EditLimits.Default.MaxTotalSec;
        const string Extension = ".json";
        const string BackupSuffix = ".bak";

        sealed class Entry {
            public string Id;
            public MontageProject Project;
            public string State = "ok";
        }

        readonly Func<string> folder;
        readonly IFileOps files;
        readonly Func<DateTime> clock;
        readonly Action<string> log;
        readonly Func<string, IEnumerable<string>> list;
        readonly object gate = new();
        // null: not read yet, or the last reading did not get to the end
        Dictionary<string, Entry> entries;
        HashSet<string> used = [];

        // list: the names of the files in the folder (it throws when the folder is there and cannot be read)
        public MontageProjectStore(Func<string> folder, IFileOps files = null, Func<DateTime> clock = null, Action<string> log = null, Func<string, IEnumerable<string>> list = null) {
            this.folder = folder ?? throw new ArgumentNullException(nameof(folder));
            this.files = files ?? DiskFileOps.Instance;
            this.clock = clock ?? (() => DateTime.UtcNow);
            this.log = log ?? (_ => { });
            this.list = list ?? (path => Directory.Exists(path) ? Directory.GetFiles(path).Select(Path.GetFileName) : []);
        }

        string PathOf(string id) => Path.Combine(folder(), id + Extension);

        // ---- reading

        // throws when the folder or a file could not be reached (in use, no permission): that is asked again the next time, and
        // is not the same as a file that is damaged
        Dictionary<string, Entry> Load() {
            if (entries != null) return entries;
            var ids = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string name in list(folder())) {
                string stem = name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? name[..^Extension.Length]
                    : name.EndsWith(Extension + BackupSuffix, StringComparison.OrdinalIgnoreCase) ? name[..^(Extension.Length + BackupSuffix.Length)] : null;
                if (IdOk(stem)) ids.Add(stem);
            }
            var found = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach (string id in ids) found[id] = Read(id);
            entries = found;
            Count();
            return entries;
        }

        Entry Read(string id) {
            string path = PathOf(id);
            var project = Parse(path, id, out bool newer);
            if (project != null) return new Entry { Id = id, Project = project };
            if (newer) return new Entry { Id = id, State = "newer" };
            project = Parse(path + BackupSuffix, id, out _);
            log($"Project {id}: the file is damaged, " + (project == null ? "and so is its copy" : "the copy of the save before is used"));
            return new Entry { Id = id, Project = project, State = project == null ? "unreadable" : "recovered" };
        }

        // null when the file is not there or is not a project
        MontageProject Parse(string path, string id, out bool newer) {
            newer = false;
            if (!files.Exists(path)) return null;
            string text = files.ReadAllText(path);
            try {
                using (var document = JsonDocument.Parse(text)) {
                    if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
                    if (!document.RootElement.TryGetProperty("version", out var version) || !version.TryGetInt32(out int number) || number < 1) return null;
                    if (number > CurrentVersion) {
                        newer = true;
                        return null;
                    }
                }
                var project = JsonSerializer.Deserialize<MontageProject>(text, LibraryJson.Options);
                if (project.Id != id || project.Revision < 1 || Check(project.Name, project.Height, project.Clips, project.Music, project.Title, out _, out _) != null) return null;
                return project;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) {
                return null;
            }
        }

        void Count() => used = entries.Values.Where(e => e.Project != null).SelectMany(e => e.Project.Clips).Select(c => c.MediaId).ToHashSet(StringComparer.Ordinal);

        // throws when it cannot be said; the cleanup takes that as "used"
        public bool IsReferenced(string mediaId) {
            lock (gate) return Load().Values.Any(e => e.State != "ok") || used.Contains(mediaId);
        }

        public IReadOnlyList<MontageProjectRow> List() {
            lock (gate) {
                return Load().Values
                    .OrderByDescending(e => e.Project?.UpdatedAt ?? DateTime.MinValue).ThenBy(e => e.Id, StringComparer.Ordinal)
                    .Select(e => new MontageProjectRow(e.Id, e.Project?.Name, e.Project?.UpdatedAt, e.Project?.Clips.Count ?? 0, EditPlanner.Round(e.Project == null ? 0 : TotalSec(e.Project.Clips)), e.State))
                    .ToList();
            }
        }

        public MontageOutcome Get(string id) {
            lock (gate) {
                var refusal = Find(id, out var entry);
                return refusal ?? new MontageOutcome(true, null, entry.Project, entry.State == "recovered");
            }
        }

        MontageOutcome Find(string id, out Entry entry) {
            entry = null;
            if (!IdOk(id)) return new MontageOutcome(false, MontageCodes.InvalidRequest);
            if (!Load().TryGetValue(id, out entry)) return new MontageOutcome(false, MontageCodes.UnknownProject);
            if (entry.Project == null) return new MontageOutcome(false, entry.State == "newer" ? MontageCodes.NewerVersion : MontageCodes.Unreadable);
            return null;
        }

        // ---- writing

        public MontageOutcome Create(string name, int? height = null, IReadOnlyList<MontageClip> clips = null) {
            lock (gate) {
                string bad = Check(name, height ?? DefaultHeight, clips ?? [], null, null, out string cleanName, out var cleanClips);
                if (bad != null) return new MontageOutcome(false, bad);
                if (Load().Count >= MaxProjects) return new MontageOutcome(false, MontageCodes.TooManyProjects);
                var now = clock();
                var project = new MontageProject { Id = RandomIdSource.Instance.Next(), Revision = 1, Name = cleanName, CreatedAt = now, UpdatedAt = now, Height = height ?? DefaultHeight, Clips = cleanClips };
                return Write(project, null);
            }
        }

        // the whole project is replaced. baseRevision is the revision the writer read; another one is a conflict that carries what
        // the host holds, and nothing is written
        public MontageOutcome Save(string id, long baseRevision, string name, int? height, IReadOnlyList<MontageClip> clips, MontageMusic music = null, bool vertical = false, MontageTitle title = null) {
            lock (gate) {
                var refusal = Find(id, out var entry);
                if (refusal != null) return refusal;
                if (clips == null) return new MontageOutcome(false, MontageCodes.InvalidRequest);
                if (baseRevision != entry.Project.Revision) return new MontageOutcome(false, MontageCodes.RevisionConflict, entry.Project, entry.State == "recovered");
                string bad = Check(name, height ?? entry.Project.Height, clips, music, title, out string cleanName, out var cleanClips);
                if (bad != null) return new MontageOutcome(false, bad);
                return Write(entry.Project with { Version = CurrentVersion, Music = music, Vertical = vertical, Title = title, Revision = entry.Project.Revision + 1, Name = cleanName, UpdatedAt = clock(), Height = height ?? entry.Project.Height, Clips = cleanClips }, entry);
            }
        }

        MontageOutcome Write(MontageProject project, Entry before) {
            string path = PathOf(project.Id);
            try {
                Directory.CreateDirectory(folder());
                if (files.Exists(path)) {
                    if (before?.State == "recovered") {
                        // the damaged file is kept, and never takes the place of the good copy
                        if (SettingsFiles.SetAside(files, path, path + ".damaged-" + RandomIdSource.Instance.Next()[..8], log) == AsideResult.Failed) return new MontageOutcome(false, MontageCodes.WriteFailed);
                    }
                    else files.Copy(path, path + BackupSuffix, overwrite: true);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                log($"Project {project.Id}: could not prepare the save: {e.Message}");
                return new MontageOutcome(false, MontageCodes.WriteFailed);
            }
            if (!SettingsFiles.WriteAtomic(files, path, JsonSerializer.Serialize(project, LibraryJson.Options), log)) return new MontageOutcome(false, MontageCodes.WriteFailed);
            entries[project.Id] = new Entry { Id = project.Id, Project = project };
            Count();
            return new MontageOutcome(true, null, project);
        }

        // the project leaves the list; its file stays under another name. The videos are not touched. One that cannot be read can
        // be taken out too: it is how the user gets the cleanup going again
        public MontageOutcome Delete(string id) {
            lock (gate) {
                if (!IdOk(id)) return new MontageOutcome(false, MontageCodes.InvalidRequest);
                if (!Load().TryGetValue(id, out var entry)) return new MontageOutcome(false, MontageCodes.UnknownProject);
                string path = PathOf(id);
                try {
                    // the copy first: were the file the first to go, the copy would bring the project back
                    foreach (string file in new[] { path + BackupSuffix, path }) {
                        if (files.Exists(file)) files.Move(file, file + ".removed-" + RandomIdSource.Instance.Next()[..8], overwrite: false);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    log($"Project {id}: could not be removed: {e.Message}");
                    entries = null;
                    return new MontageOutcome(false, MontageCodes.WriteFailed);
                }
                entries.Remove(id);
                Count();
                return new MontageOutcome(true, null, entry.Project);
            }
        }

        // ---- rules

        static bool IdOk(string id) => id != null && id.Length == 32 && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

        // null when it is a project the host accepts, or the code of what is wrong. A media that is not in the library is not
        // wrong: the excerpt stays, and the rest can still be edited
        static string Check(string name, int height, IReadOnlyList<MontageClip> clips, MontageMusic music, MontageTitle title, out string cleanName, out IReadOnlyList<MontageClip> cleanClips) {
            cleanClips = null;
            cleanName = CleanName(name);
            if (cleanName == null) return MontageCodes.InvalidName;
            if (!Heights.Contains(height) || clips == null) return MontageCodes.InvalidRequest;
            if (music != null && (!IdOk(music.Id) || !(music.Volume is >= 0 and <= MaxVolume))) return MontageCodes.InvalidRequest;
            if (title != null && (string.IsNullOrWhiteSpace(title.Text) || title.Text.Length > MaxTitleLength || title.Text.Any(char.IsControl) || !Places.Contains(title.Place) || !(title.Seconds is >= 0 && title.Seconds <= MaxTotalSec))) return MontageCodes.InvalidRequest;
            if (clips.Count > MaxClips) return MontageCodes.TooManyClips;
            var clean = new List<MontageClip>(clips.Count);
            double total = 0;
            foreach (var clip in clips) {
                if (clip == null || !LibraryExportMediaResolver.ShapeOk(clip.MediaId) || !EditPlanner.IsFinite(clip.Start) || !EditPlanner.IsFinite(clip.End)) return MontageCodes.InvalidClips;
                double start = EditPlanner.Round(clip.Start), end = EditPlanner.Round(clip.End);
                if (start < 0 || end <= start) return MontageCodes.InvalidClips;
                total += end - start;
                if (!(clip.Fade is >= 0 and <= MaxFadeSec) || !(clip.Crop is null or >= 0 and <= 1)) return MontageCodes.InvalidClips;
                if (clip.Tracks != null && (clip.Tracks.Count > ExportCoordinator.MaxTracks || clip.Tracks.Any(t => t == null || t.Index < 0 || t.Index >= ExportCoordinator.MaxTracks || !(t.Volume is >= 0 and <= MaxVolume))
                    || clip.Tracks.Select(t => t.Index).Distinct().Count() != clip.Tracks.Count)) return MontageCodes.InvalidClips;
                clean.Add(new MontageClip(clip.MediaId, start, end, clip.Tracks, EditPlanner.Round(clip.Fade), clip.Crop));
            }
            if (total > MaxTotalSec) return MontageCodes.TooLong;
            cleanClips = clean;
            return null;
        }

        // how long the video is: a dissolve shows the end of one excerpt over the beginning of the next. It never takes more than
        // half of either, so that an excerpt can be trimmed without touching the dissolves around it
        public static double TotalSec(IReadOnlyList<MontageClip> clips) {
            double total = 0;
            for (int i = 0; i < clips.Count; i++) {
                double length = clips[i].End - clips[i].Start;
                total += length;
                if (i + 1 < clips.Count) total -= Math.Min(clips[i].Fade, Math.Min(length, clips[i + 1].End - clips[i + 1].Start) / 2);
            }
            return total;
        }

        static string CleanName(string name) {
            if (name == null || name.Length > MaxNameLength * 4) return null;
            var text = new StringBuilder();
            foreach (char c in name) text.Append(char.IsControl(c) ? ' ' : c);
            string clean = text.ToString().Trim();
            return clean.Length is 0 or > MaxNameLength ? null : clean;
        }
    }

    public sealed class MontageProjectMessage {
        public string requestId { get; set; }
        public string projectId { get; set; }
        public long? baseRevision { get; set; }
        public string name { get; set; }
        public int? height { get; set; }
        public List<MontageClip> clips { get; set; }
        public MontageMusic music { get; set; }
        public bool? vertical { get; set; }
        public MontageTitle title { get; set; }
        public string titleImage { get; set; }
    }

    // The messages of the projects, without the switch of the host or its socket:
    //
    //   interface -> host   ProjectList {requestId?}                       -> Projects {requestId?, ok, code?, projects:[row]}
    //                       ProjectGet {requestId?, projectId}             -> Project
    //                       ProjectCreate {requestId?, name, height?, clips?}                             -> ProjectSaved
    //                       ProjectSave {requestId?, projectId, baseRevision, name, height?, clips, music?, vertical?, title?}  -> ProjectSaved
    //                       ProjectDelete {requestId?, projectId}          -> ProjectDeleted {requestId?, projectId, ok, code?}
    //
    //                       ProjectExport {requestId?, projectId, baseRevision, titleImage?}
    //                         -> ExportStarted {requestId?, ok, jobId?, code?, missing?}, then the ExportProgress and ExportResult of
    //                            the job, with the id of the project as mediaId. What is exported is the project the host holds,
    //                            and only when it is the revision the user is looking at. titleImage: the title as the interface
    //                            shows it, a PNG (base64) of the size of the video, transparent around the text
    //
    // Project and ProjectSaved are {requestId?, projectId, ok, code?, recovered, project?}; a clip is {mediaId, start, end,
    // tracks?: [{index, volume}], fade?, crop?} in seconds, music is {id, volume} (see MontageMusic.cs), and title is
    // {text, place, seconds}. On a revision_conflict the project is the one the host holds. Nothing the interface sends names a file
    public sealed class MontageProjectMessages {
        public const int MaxDataLength = 128 * 1024;
        // with the picture of the title
        public const int MaxExportLength = 12 * 1024 * 1024;
        public static readonly IReadOnlyList<string> Names = ["ProjectList", "ProjectGet", "ProjectCreate", "ProjectSave", "ProjectDelete", "ProjectExport"];

        static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

        readonly MontageProjectStore store;
        readonly Action<string, string> send;
        readonly Action<string> log;
        readonly Action<MontageProject, byte[], Action<ExportStartOutcome>> export;

        // export: starts the export of a project and answers once (ExportCoordinator.StartMontage)
        public MontageProjectMessages(MontageProjectStore store, Action<string, string> send, Action<string> log = null, Action<MontageProject, byte[], Action<ExportStartOutcome>> export = null) {
            this.export = export;
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            this.send = send ?? throw new ArgumentNullException(nameof(send));
            this.log = log ?? (_ => { });
        }

        public static bool Handles(string message) => Names.Contains(message);

        public void Handle(string message, string data) {
            if (!Handles(message)) return;
            var m = Parse(data, message == "ProjectExport" ? MaxExportLength : MaxDataLength);
            string requestId = m != null && VideoList.IsValidRequestId(m.requestId) ? m.requestId : null;
            if (message == "ProjectList") {
                IReadOnlyList<MontageProjectRow> rows = null;
                var listed = Run(message, () => {
                    rows = store.List();
                    return new MontageOutcome(true, null);
                });
                Send("Projects", new { requestId, ok = listed.Ok, code = listed.Code, projects = rows ?? [] });
                return;
            }
            if (message == "ProjectExport") {
                var held = m == null ? new MontageOutcome(false, MontageCodes.InvalidRequest) : Run(message, () => store.Get(m.projectId));
                string refused = !held.Ok ? held.Code : held.Project.Revision != m.baseRevision ? MontageCodes.RevisionConflict : export == null ? MontageCodes.Unexpected : null;
                void Answer(ExportStartOutcome o) => Send("ExportStarted", new { requestId, ok = o.Ok, jobId = o.JobId, code = o.Code, missing = o.Missing });
                if (refused != null) Answer(new ExportStartOutcome(false, null, refused));
                else export(held.Project, Picture(m.titleImage), Answer);
                return;
            }
            var outcome = m == null ? new MontageOutcome(false, MontageCodes.InvalidRequest) : Run(message, () => message switch {
                "ProjectGet" => store.Get(m.projectId),
                "ProjectCreate" => store.Create(m.name, m.height, m.clips),
                "ProjectSave" => store.Save(m.projectId, m.baseRevision ?? 0, m.name, m.height, m.clips, m.music, m.vertical ?? false, m.title),
                _ => store.Delete(m.projectId),
            });
            string projectId = m?.projectId is { Length: <= 64 } asked ? asked : outcome.Project?.Id;
            if (message == "ProjectDelete") Send("ProjectDeleted", new { requestId, projectId, ok = outcome.Ok, code = outcome.Code });
            else Send(message == "ProjectGet" ? "Project" : "ProjectSaved", new { requestId, projectId, ok = outcome.Ok, code = outcome.Code, recovered = outcome.Recovered, project = outcome.Project });
        }

        MontageOutcome Run(string message, Func<MontageOutcome> action) {
            try {
                return action();
            }
            catch (Exception e) {
                log($"{message}: {e.GetType().Name}: {e.Message}");
                return new MontageOutcome(false, MontageCodes.Unexpected);
            }
        }

        void Send(string name, object payload) {
            try {
                send(name, JsonSerializer.Serialize(payload, LibraryJson.Options));
            }
            catch (Exception e) {
                log($"{name}: could not be sent: {e.GetType().Name}: {e.Message}");
            }
        }

        static byte[] Picture(string base64) {
            try {
                return string.IsNullOrEmpty(base64) ? null : Convert.FromBase64String(base64);
            }
            catch (FormatException) {
                return null;
            }
        }

        static MontageProjectMessage Parse(string data, int max) {
            if (string.IsNullOrWhiteSpace(data) || data.Length > max) return null;
            try {
                return JsonSerializer.Deserialize<MontageProjectMessage>(data, ReadOptions);
            }
            catch (JsonException) {
                return null;
            }
        }
    }
}
