using RePlays.Capture;
using RePlays.Highlights;
using RePlays.Recorders;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static RePlays.Identity.Texts;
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

        // a press of a clip shortcut: registered here, synchronously, and cut from the next save of the
        // queue (together with the other shortcuts pressed in the same moment) on the thread pool
        public static void RequestClip(ClipRequest request) {
            var press = coordinator.RegisterClip(request);
            Task.Run(async () => {
                try {
                    await coordinator.RunClipAsync(press);
                }
                catch (Exception e) {
                    Logger.WriteLine("Failed to save a clip: " + e);
                }
            });
        }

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
        public static async Task FlushAsync(FlushReason reason, bool closeIntake = true) {
            try {
                await coordinator.FlushAsync(reason, closeIntake);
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

        private sealed class AppHighlightHost : IHighlightHost, ICaptureClipHost {
            // the session the clip is taken from, by the name of its file: the library links the clip to it
            static string RunningSessionFile() => RecordingService.IsRecording ? Path.GetFileName(RecordingService.GetCurrentSession()?.VideoSavePath) : null;

            private static LibObsRecorder Recorder => RecordingService.ActiveRecorder as LibObsRecorder;
            private int toastCounter;

            public DateTime Now => DateTime.Now;
            public DateTime RecordingStart => RecordingService.startTime;
            public bool IsRecording => RecordingService.IsRecording;
            public string GameTitle => RecordingService.GetCurrentSession().GameTitle;
            public bool ReplayBufferActive => Recorder?.ReplayBufferActive ?? false;
            // the capacity the buffer really has, which is the duration only while the size lasts. The windows of
            // the auto clips and what a save can still hold are worked out from this
            public int ReplayBufferDurationSec => Recorder == null ? 0 : (int)Math.Floor(Math.Min(Recorder.ReplayBufferDurationSec, Recorder.ReplayBufferCapacitySec));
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
                return Task.Run(async () => {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var info = await ClipFileWaiter.WaitAsync(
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
                    // what a save weighs per second is what tells how long the buffer really is when the rate of
                    // the encoder is not fixed (CQP, CRF): from the first save on it is measured and not guessed
                    if (info.Exists && info.Settled) Recorder?.ObserveSave(info.SizeBytes, info.DurationSec);
                    return info;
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

            // the gate of its own keeps the end of a recording from waiting for a long export
            private static readonly Lazy<ClipCutter> autoClipCutter = new(() => {
                string folder = GetFFmpegFolder();
                var tools = new FfmpegTools(Path.Join(folder, "ffmpeg"), Path.Join(folder, "ffprobe")) { LowPriority = true };
                return new ClipCutter(tools, m => Logger.WriteLine("[highlights] " + m), new RePlays.Editing.ReencodeGate());
            });

            public async Task<double?> TrimClipAsync(string path, TrimPlan cut) {
                // the cut is made beside the file and takes its place only after it was measured
                var result = await autoClipCutter.Value.CutAsync(path, path, cut);
                if (!result.Success) {
                    Logger.WriteLine($"[highlights] {Path.GetFileName(path)} could not be cut: {result.Error}");
                    return null;
                }
                return result.Probe?.FormatDuration ?? cut.Length;
            }

            public void PublishClip(string path, IReadOnlyList<ClipMarker> markers, AutoClipInfo info) {
                // a replay saved to the staging folder (the clip shortcuts are on) becomes a session of the
                // game that is on, where the library lists it and the markers are written next to it
                path = MoveOutOfStaging(path, GameTitle);
                UpdateMetadata(path, metadata => {
                    metadata.bookmarks.AddRange(markers.Select(ToBookmark));
                    // only clips with auto highlights carry it
                    if (info != null) {
                        metadata.autoClip = info;
                        // the library may have listed the file, and measured it, before it was cut
                        metadata.duration = info.actualLength;
                    }
                    metadata.parentFile = RunningSessionFile();
                    FillCaptureInfo(metadata);
                });

                AfterPublish();
            }

            private static void AfterPublish() {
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

            private static bool IsStaged(string path) =>
                string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), LibObsRecorder.StagingFolder, StringComparison.OrdinalIgnoreCase);

            // staging/2026-12-15 20-11-03-stg.mp4 -> <game>/2026-12-15 20-11-03-ses.mp4, on the same volume
            private static string MoveOutOfStaging(string path, string game, string suffix = "-ses") {
                if (!IsStaged(path) || !File.Exists(path)) return path;
                string folder = Path.Join(GetPlaysFolder(), MakeValidFolderNameSimple(game));
                Directory.CreateDirectory(folder);
                string name = Path.GetFileNameWithoutExtension(path);
                if (name.EndsWith("-stg")) name = name[..^4];
                string target = Path.Join(folder, name + suffix + Path.GetExtension(path));
                for (int n = 2; File.Exists(target); n++) target = Path.Join(folder, $"{name}_{n}{suffix}{Path.GetExtension(path)}");
                File.Move(path, target);
                return target;
            }

            private static void FillCaptureInfo(VideoMetadata metadata) {
                var resolved = ProfileService.CurrentResolved;
                if (resolved == null) return;
                var p = resolved.Profile;
                metadata.capture = new CaptureInfo {
                    encoder = p.Encoder,
                    codec = EncoderCatalog.CodecOf(p.Encoder),
                    res = p.Resolution + "p",
                    fps = p.FrameRate,
                    backend = p.BufferBackend,
                    source = p.SourceMode,
                };
                var segments = SourceSwitchService.Segments.Snapshot();
                if (segments.Count > 1) metadata.sourceSegments = segments.ToList();
            }

            // ICaptureClipHost
            public double ReplayBufferCapacitySec => Recorder?.ReplayBufferCapacitySec ?? 0;

            private static readonly Lazy<ClipCutter> cutter = new(() => {
                string folder = GetFFmpegFolder();
                return new ClipCutter(new FfmpegTools(Path.Join(folder, "ffmpeg"), Path.Join(folder, "ffprobe")), m => Logger.WriteLine("[clips] " + m));
            });

            public async Task<ClipOutcome> CutAndPublishAsync(string savedPath, double fileLength, ClipRequest request, TrimPlan plan, double markerTime, bool lastOfSave) {
                string folder = Path.Join(GetPlaysFolder(), MakeValidFolderNameSimple(string.IsNullOrWhiteSpace(request.Game) ? "Game Unknown" : request.Game));
                Directory.CreateDirectory(folder);
                string stamp = request.At.ToString("yyyy_MM_dd_HH_mm_ss") + "_" + (request.IsFull ? "full" : request.Seconds.ToString("0.#") + "s");
                string destination = Path.Join(folder, stamp + "-clp.mp4");
                for (int n = 2; File.Exists(destination); n++) destination = Path.Join(folder, $"{stamp}_{n}-clp.mp4");

                var cut = await cutter.Value.CutAsync(savedPath, destination, plan, keepSource: !lastOfSave);
                if (!cut.Success) {
                    Logger.WriteLine($"[clips] {request.ShortcutId} could not be cut: {cut.Error}");
                    return new ClipOutcome(false, null, 0, false, true, cut.Method, cut.Error);
                }

                double actual = cut.Probe?.FormatDuration ?? plan.Length;
                try {
                    UpdateMetadata(destination, metadata => {
                        metadata.parentFile = RunningSessionFile();
                        // the press, at the end of the clip it asked for
                        metadata.bookmarks.Add(new Bookmark { type = Bookmark.BookmarkType.Manual, time = markerTime, source = "manual", eventId = "clip:" + request.Id });
                        metadata.clip = new ClipInfo {
                            requestedSeconds = request.Seconds,
                            actualSeconds = actual,
                            trimmed = !plan.SkipTrim,
                            shortened = plan.Shortened,
                            reason = plan.Reason,
                            method = cut.Method,
                            shortcutId = request.ShortcutId,
                            pressedAt = request.At,
                        };
                        FillCaptureInfo(metadata);
                        var clipSegments = SourceSwitchService.Segments.ForClip(RecordingService.GetTotalRecordingTimeInSecondsWithDecimals(request.At) - markerTime, plan.Length);
                        if (clipSegments.Count > 1) metadata.sourceSegments = clipSegments.ToList();
                    });
                }
                catch (Exception e) {
                    Logger.WriteLine("[clips] could not write the metadata of a clip: " + e.Message);
                }
                AfterPublish();
                return new ClipOutcome(true, destination, actual, plan.Shortened, false, cut.Method, null);
            }

            public void KeepFullReplay(string savedPath, IReadOnlyList<ClipRequest> failed, string reason) {
                try {
                    if (!File.Exists(savedPath)) return;
                    string game = failed.Select(f => f.Game).FirstOrDefault(g => !string.IsNullOrWhiteSpace(g)) ?? GameTitle;
                    // not a clip: the whole replay, in the sessions, with the failure written in its metadata
                    string kept = IsStaged(savedPath) ? MoveOutOfStaging(savedPath, game) : savedPath;
                    UpdateMetadata(kept, metadata => {
                        metadata.clip = new ClipInfo {
                            requestedSeconds = failed[0].Seconds,
                            actualSeconds = 0,
                            trimFailed = true,
                            reason = reason,
                            shortcutId = string.Join(",", failed.Select(f => f.ShortcutId)),
                            pressedAt = failed[0].At,
                        };
                        FillCaptureInfo(metadata);
                    });
                    Logger.WriteLine($"[clips] the full replay was kept as {kept}");
                    AfterPublish();
                }
                catch (Exception e) {
                    Logger.WriteLine("[clips] could not keep the full replay: " + e.Message);
                }
            }

            public void AddSessionMarker(ClipMarker marker, DateTime observedAt) {
                BookmarkService.AddBookmark(ToBookmark(marker), observedAt);
            }

            public void Notify(HighlightNotice notice) {
                // the messages become hand made json in WebMessage
                string message = notice.Message.Replace('"', '\'').Replace('\\', '/');
                if (notice.Kind is HighlightNoticeKind.ClipSaved or HighlightNoticeKind.ClipShortened) {
                    string id = "AutoClip" + Interlocked.Increment(ref toastCounter);
                    // with the window closed to the tray there is no page to show a toast: the balloon of the
                    // tray says it, so a clip pressed in the middle of a game is never silent
                    if (!TrayBalloon(message)) {
                        WebMessage.DisplayToast(id, message, T("Clip"), "none");
                        Task.Delay(8000).ContinueWith(_ => WebMessage.DestroyToast(id));
                    }
                }
                else {
                    if (!TrayBalloon(message)) WebMessage.DisplayModal(message, T("Clip"), "warning");
                }
            }

            public void Log(string message) {
                Logger.WriteLine("[highlights] " + message);
            }

            private static bool TrayBalloon(string message) => RePlays.Services.Notify.TryBalloon(T("Clip"), message);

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
