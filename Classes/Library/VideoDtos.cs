using RePlays.Highlights;
using RePlays.Services;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RePlays.Utils {
    // what the interface is given of the library and of each video. They live here, away from the settings and the
    // services, so that the listing can be built and tested without the rest of the application
    public class VideoList {
        public string game { get; set; }
        public List<string> games { get; set; }
        public string sortBy { get; set; }
        public List<Video> sessions { get; set; }
        public long sessionsSize { get; set; }
        public List<Video> clips { get; set; }
        public long clipsSize { get; set; }
        public List<Video> screenshots { get; set; }
        public long screenshotsSize { get; set; }
        public List<Video> corrupted { get; set; }

        // The order the lists were read from the library in: a list with a higher number was read after one with a lower number,
        // so the interface can drop a push that arrives after a newer list. 0 (not sent) is a list that was not numbered
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long revision { get; set; }

        static long lastRevision;

        // taken when the library is read (inside the lock of the listing), never later
        public static long NextRevision() => System.Threading.Interlocked.Increment(ref lastRevision);

        static readonly System.Text.RegularExpressions.Regex RequestIdPattern =
            new("\\A[A-Za-z0-9_-]{1,64}\\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // The id of a request is optional (an older page sends none) but, as it is repeated in the answer, never unbounded
        public static bool IsValidRequestId(string requestId) => requestId == null || RequestIdPattern.IsMatch(requestId);

        // What is sent to the interface. When it asked, the id of its request goes along (an old answer is told from the latest by
        // it); the lists the host pushes by itself carry none
        public string ToJson(string requestId = null) {
            if (string.IsNullOrEmpty(requestId)) return JsonSerializer.Serialize(this);
            var node = JsonSerializer.SerializeToNode(this).AsObject();
            node["requestId"] = requestId;
            return node.ToJsonString();
        }
    }

    public class Video {
        public DateTime date { get; set; }
        public long size { get; set; }
        public string game { get; set; }
        public string fileName { get; set; }
        public string thumbnail { get; set; }
        // the picture has not been made yet: it is being made behind the listing, and the interface shows a placeholder
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool thumbnailPending { get; set; }
        public string folder { get; set; }
        public VideoMetadata metadata { get; set; }
        // the identity of the video in the library, and what the user said about it there
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string id { get; set; }
        public bool favorite { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string> tags { get; set; }
        // brought in from elsewhere (a copy in the recordings folder, or a reference to a file that stays where it is)
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool imported { get; set; }
        // a reference: the file is not in the recordings folder, the library only reads it and it is never deleted from here
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool external { get; set; }
        // where the interface fetches the video and its picture from, when they are not under "folder" (a reference). The
        // interface uses them when they are there and builds the address from "folder" when they are not
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string mediaUrl { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string thumbUrl { get; set; }
    }

    public class VideoMetadata {
        // where this metadata was loaded from; set by GetMetadata/GetOrCreateMetadata,
        // not persisted into the file itself
        [JsonIgnore]
        public string filePath { get; set; }
        public double duration { get; set; }
        public double fps { get; set; }
        // what the library keeps in the sidecar as well, so that it can be built again when its own state is lost (the
        // library's state is the one that counts; these are a copy)
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string mediaId { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool favorite { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string title { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string> tags { get; set; }
        // the file name of the session a clip was made from, written by whatever made the clip
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string parentFile { get; set; }
        // the source game's label for a clip published under Exports rather than under the game's recording folder
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string game { get; set; }
        // what made the file, when it was not a recording: "edit" for what the editor or CreateClips exported
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string source { get; set; }
        public int kills { get; set; }
        public int assists { get; set; }
        public int deaths { get; set; }
        public string champion { get; set; }
        public bool? win { get; set; }
        // the game's own id for the match this video holds (e.g. a Deadlock match id),
        // so stats can be (re)fetched for the video long after it was recorded
        public long? matchId { get; set; }
        // bookmark times are in seconds from the start of the video
        public List<Bookmark> bookmarks { get; set; } = new();
        // only present on clips made by the auto highlights; older files simply do not have it
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AutoClipInfo autoClip { get; set; }
        // the clips cut by a shortcut (stage 2): what was asked for and what the file measures
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ClipInfo clip { get; set; }
        // who was being captured while this video was recorded, when it changed during the recording
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<RePlays.Capture.SourceSegment> sourceSegments { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public CaptureInfo capture { get; set; }
        // only on screenshots
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ScreenshotInfo screenshot { get; set; }
        // the cuts the user is preparing in the player, kept by the host (see EditDraftService); older files do not have it
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public EditDraftInfo editDraft { get; set; }
        // which source each audio track of a recording holds; older files, and files not made by the recorder, do not have it
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<RePlays.Capture.AudioTrackInfo> trackMap { get; set; }
    }

    // the saved cuts of one video: seconds from its start, as the host holds them. The revision goes up with every write, so
    // that a writer that read an older draft is told so instead of overwriting a newer one
    public class EditDraftInfo {
        public int version { get; set; } = 1;
        public long revision { get; set; }
        public DateTime updatedAt { get; set; }
        public List<EditDraftSegment> segments { get; set; } = new();
    }

    public class EditDraftSegment {
        public double start { get; set; }
        public double end { get; set; }
    }

    public class ClipInfo {
        public double requestedSeconds { get; set; }
        public double actualSeconds { get; set; }
        public bool trimmed { get; set; }
        // the cut failed and this is the whole replay that was kept instead of a clip
        public bool trimFailed { get; set; }
        // the buffer held less than the shortcut asked for
        public bool shortened { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string reason { get; set; }
        // copy, reencode or as_is: how the cut was made
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string method { get; set; }
        public string shortcutId { get; set; }
        public DateTime pressedAt { get; set; }
    }

    public class CaptureInfo {
        public string encoder { get; set; }
        public string codec { get; set; }
        public string res { get; set; }
        public int fps { get; set; }
        public string backend { get; set; }
        public string source { get; set; }
    }

    public class ScreenshotInfo {
        public string game { get; set; }
        public DateTime takenAt { get; set; }
        public int width { get; set; }
        public int height { get; set; }
        public string source { get; set; }
    }
}

namespace RePlays.Services {
    public class Bookmark {
        public enum BookmarkType {
            Manual,
            Kill,
            Death,
            Assist
        }
        public BookmarkType type { get; set; }
        public double time { get; set; }
        // "auto" for markers placed by the auto highlights, "manual" for the hotkey and for
        // clips made in the player. Absent in files written before they were tracked
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string source { get; set; }
        // the game's own identity of the event, used to avoid marking it twice
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string eventId { get; set; }
        // what the user called the marker in the player; absent in files written before markers had names
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string label { get; set; }
    }
}
