using RePlays.Highlights;
using RePlays.Recorders;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static RePlays.Utils.Functions;

namespace RePlays.Services {
    // the entry point of the auto highlights for the rest of the app. The rules live in
    // RePlays.Highlights; this wires them to the recorder, the settings, the metadata and the UI
    public static class HighlightService {
        private static readonly AppHighlightHost host = new();
        private static readonly HighlightCoordinator coordinator = new(host);
        private static readonly object timerLock = new();
        private static Timer timer;

        // the manual hotkey saves through the highlight queue whenever the recording is a replay
        // buffer, with the feature on or off: that queue is what keeps a save from being mixed
        // with the next one
        public static bool ReplayBufferRecording => host.IsRecording && host.ReplayBufferActive;

        public static bool IsEnabledFor(string game, string type) => coordinator.IsEnabledFor(game, type);

        // false means the auto highlights do not apply to this event and the caller should add its
        // plain bookmark like it always did
        public static bool TryHandleEvent(string game, string type, string eventId, DateTime observedAt) {
            var outcome = coordinator.OnEvent(game, type, eventId, observedAt);
            if (outcome == EventOutcome.Scheduled) EnsureTimer();
            return outcome != EventOutcome.NotHandled;
        }

        public static void SealOpenGroup() => coordinator.SealOpenGroup();

        // the manual hotkey. The press is registered right here, synchronously and without waiting
        // for anything: its time is turned into the recording's time now, and from this point the
        // final flush of a stop or restart sees it and either saves it or reports it. Only the
        // save itself is handed to the thread pool, so the input hook thread is never held while
        // libobs writes the file. The plain bookmarks waiting for a save travel with the request
        public static void RequestManualSave(DateTime at) {
            var waiting = BookmarkService.TakeBookmarks();
            var request = coordinator.RegisterManual(at, waiting.Select(b => (b.type.ToString(), b.time)));
            Task.Run(async () => {
                bool saved = false;
                try {
                    saved = await coordinator.RunManualAsync(request);
                }
                catch (Exception e) {
                    Logger.WriteLine("Failed to save the replay buffer: " + e);
                }
                // as before, bookmarks that did not make it into a file wait for the next save
                if (!saved) BookmarkService.RestoreBookmarks(waiting);
            });
        }

        // saves what is waiting and waits for a save that is running, then stops taking events.
        // Must complete before the recorder stops, since stopping a replay buffer recording
        // writes no file. ResetSession (the next recording) takes events again
        public static async Task FlushAsync(FlushReason reason) {
            try {
                await coordinator.FlushAsync(reason, closeIntake: true);
            }
            catch (Exception e) {
                Logger.WriteLine("Failed to flush auto highlights: " + e);
            }
        }

        // the session file changed (restart) or ended: event ids start over
        public static void ResetSession() {
            coordinator.ResetSession();
        }

        public static void EndSession() {
            coordinator.ResetSession();
            lock (timerLock) {
                timer?.Dispose();
                timer = null;
            }
        }

        private static void EnsureTimer() {
            lock (timerLock) {
                timer ??= new Timer(async _ => {
                    try {
                        await coordinator.ProcessDueAsync();
                    }
                    catch (Exception e) {
                        Logger.WriteLine("Auto highlight timer failed: " + e);
                    }
                }, null, 250, 250);
            }
        }

        private sealed class AppHighlightHost : IHighlightHost {
            private static LibObsRecorder Recorder => RecordingService.ActiveRecorder as LibObsRecorder;
            private int toastCounter;

            public DateTime Now => DateTime.Now;
            public DateTime RecordingStart => RecordingService.startTime;
            public bool IsRecording => RecordingService.IsRecording;
            public string GameTitle => RecordingService.GetCurrentSession().GameTitle;
            public bool ReplayBufferActive => Recorder?.ReplayBufferActive ?? false;
            public int ReplayBufferDurationSec => Recorder?.ReplayBufferDurationSec ?? 0;
            public int ReplayBufferSizeMb => Recorder?.ReplayBufferSizeMb ?? 0;
            public HighlightSettings Settings => SettingsService.Settings.highlightSettings;

            public long? GetFreeBytes() {
                try {
                    string dir = Path.GetDirectoryName(RecordingService.GetCurrentSession().VideoSavePath);
                    return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))).AvailableFreeSpace;
                }
                catch (Exception e) {
                    Logger.WriteLine("Could not read the free disk space: " + e.Message);
                    return null;
                }
            }

            public Task<ReplaySaveResult> SaveReplayBufferAsync() {
                var recorder = Recorder;
                if (recorder == null) return Task.FromResult(ReplaySaveResult.Fail("the recorder is not running"));
                return recorder.SaveReplayBufferAsync();
            }

            // waits for the file to appear and stop growing (see ClipFileWaiter), then measures it
            public Task<ClipFileInfo> InspectClipAsync(string path) {
                return Task.Run(() => {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    return ClipFileWaiter.WaitAsync(
                        () => File.Exists(path) ? new FileSnapshot(true, new FileInfo(path).Length) : new FileSnapshot(false, 0),
                        () => {
                            try {
                                return GetVideoDuration(path);
                            }
                            catch (Exception e) {
                                Logger.WriteLine("Could not probe the clip: " + e.Message);
                                return 0;
                            }
                        },
                        ms => Task.Delay(ms),
                        () => watch.ElapsedMilliseconds);
                });
            }
            public void DeleteClipFile(string path) {
                try {
                    if (File.Exists(path)) File.Delete(path);
                }
                catch (Exception e) {
                    Logger.WriteLine($"Could not delete {path}: {e.Message}");
                }
            }

            public void PublishClip(string path, IReadOnlyList<ClipMarker> markers, AutoClipInfo info) {
                UpdateMetadata(path, metadata => {
                    metadata.bookmarks.AddRange(markers.Select(ToBookmark));
                    // only clips with auto highlights carry it
                    if (info != null) metadata.autoClip = info;
                });

                try {
                    StorageService.ManageStorage();
                }
                catch (Exception e) {
                    Logger.WriteLine("Failed to manage storage after an auto clip: " + e.Message);
                }

#if RELEASE && WINDOWS
                var t = Task.Run(() => GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy, true));
#else
                var t = Task.Run(() => GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy));
#endif
                t.ContinueWith(h => WebMessage.SendMessage(h.Result), TaskContinuationOptions.OnlyOnRanToCompletion);
            }

            public void AddSessionMarker(ClipMarker marker, DateTime observedAt) {
                BookmarkService.AddBookmark(ToBookmark(marker), observedAt);
            }

            public void Notify(HighlightNotice notice) {
                // the messages become hand made json in WebMessage
                string message = notice.Message.Replace('"', '\'').Replace('\\', '/');
                if (notice.Kind is HighlightNoticeKind.ClipSaved or HighlightNoticeKind.ClipShortened) {
                    string id = "AutoClip" + Interlocked.Increment(ref toastCounter);
                    WebMessage.DisplayToast(id, message, "Auto clip", "none");
                    Task.Delay(8000).ContinueWith(_ => WebMessage.DestroyToast(id));
                }
                else {
                    WebMessage.DisplayModal(message, "Auto clip", "warning");
                }
            }

            public void Log(string message) {
                Logger.WriteLine("[highlights] " + message);
            }

            private static Bookmark ToBookmark(ClipMarker marker) {
                return new Bookmark {
                    type = Enum.TryParse<Bookmark.BookmarkType>(marker.Type, out var type) ? type : Bookmark.BookmarkType.Manual,
                    time = marker.Time,
                    // plain bookmarks that waited for a save never had a source
                    source = marker.Source == "legacy" ? null : marker.Source,
                    eventId = marker.Source == "legacy" ? null : marker.EventId,
                };
            }
        }
    }
}
