using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RePlays.Services {
    internal static class BookmarkService {
        static readonly List<Bookmark> bookmarks = new();
        static readonly object bookmarksLock = new();
        static int latestBookmarkKeyPress;

        public static void AddBookmark(Bookmark bookmark, DateTime? dateTime = null) {
            if (dateTime == null) {
                dateTime = DateTime.Now;
            }
            int secondsSinceEpoch = (int)(dateTime.Value - new DateTime(1970, 1, 1)).TotalSeconds;

            if ((secondsSinceEpoch - latestBookmarkKeyPress >= 2) || !bookmark.type.Equals(Bookmark.BookmarkType.Manual)) {
                latestBookmarkKeyPress = secondsSinceEpoch;

                bool savesClip = ProfileService.Current.bookmarkSavesClip;
                if (bookmark.type.Equals(Bookmark.BookmarkType.Manual) && HighlightService.ReplayBufferRecording && savesClip) {
                    // a replay buffer save goes through the highlight queue, which holds it until
                    // its file is confirmed and its markers written. The hotkey's marker travels
                    // with that request instead of the shared list
                    Functions.PlaySound(Functions.GetResourcesFolder() + "bookmark.wav");
                    Logger.WriteLine("Manual bookmark, saving the replay buffer");
                    HighlightService.RequestManualSave(dateTime.Value);
                    return;
                }

                double bookmarkTimestamp = RecordingService.GetTotalRecordingTimeInSecondsWithDecimals(dateTime);
                Logger.WriteLine("Adding bookmark: " + bookmarkTimestamp);
                bookmark.time = bookmarkTimestamp;
                lock (bookmarksLock) {
                    bookmarks.Add(bookmark);
                }

                if (bookmark.type.Equals(Bookmark.BookmarkType.Manual)) {
                    Functions.PlaySound(Functions.GetResourcesFolder() + "bookmark.wav");
                    // with the replay buffer on and the profile saying the bookmark is only a marker, nothing
                    // is saved: the marker waits for the next clip
                    if (!(HighlightService.ReplayBufferRecording && !savesClip))
                        RecordingService.ActiveRecorder.TrySaveReplayBufferAndBookmarks();
                }
            }
        }

        // the bookmarks waiting for a save, handed over to one save request
        public static List<Bookmark> TakeBookmarks() {
            lock (bookmarksLock) {
                var taken = new List<Bookmark>(bookmarks);
                bookmarks.Clear();
                return taken;
            }
        }

        // a request that could not be saved gives its bookmarks back, ahead of newer ones
        public static void RestoreBookmarks(List<Bookmark> restored) {
            lock (bookmarksLock) {
                bookmarks.InsertRange(0, restored);
            }
        }

        public static void SaveBookmarks(string videoPath) {
            List<Bookmark> toSave;
            lock (bookmarksLock) {
                if (bookmarks.Count == 0) return;
                toSave = new List<Bookmark>(bookmarks);
            }
            Logger.WriteLine($"Saving {toSave.Count} bookmarks to metadata file");

            try {
                Functions.UpdateMetadata(videoPath, metadata => {
                    metadata.bookmarks.AddRange(toSave);
                });
                lock (bookmarksLock) {
                    // only what was written is removed: a bookmark added meanwhile stays for the next save
                    bookmarks.RemoveRange(0, Math.Min(toSave.Count, bookmarks.Count));
                }
            }
            catch (Exception e) {
                Logger.WriteLine($"Bookmark status: Failed with exception {e.Message}");
            }
        }
    }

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
    }
}
