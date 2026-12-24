using RePlays.Capture;
using RePlays.Classes.Utils;
using RePlays.Editing;
using RePlays.Library;
using RePlays.Recorders;
using RePlays.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using static RePlays.Identity.Texts;
using static RePlays.Services.SettingsService;
using static RePlays.Utils.Compression;
using static RePlays.Utils.Functions;

namespace RePlays.Utils {
    public class RetrieveVideos {
        public string game { get; set; }
        public string sortBy { get; set; }
        // the interface numbers its requests; the answer repeats it. Absent in the requests of an old interface
        public string requestId { get; set; }
    }

    // by the identity the library gives a media: the interface does not say where the file is
    public class LibraryShowInFolder {
        public string id { get; set; }
    }

    public class ShowInFolder {
        private string _filePath;
        public string filePath {
            get {
                return _filePath.Replace("/", "\\");
            }
            set {
                _filePath = value;
            }
        }
    }

    public class CompressClip {
        private string _filePath;
        public string filePath {
            get {
                return _filePath.Replace("/", "\\");
            }
            set {
                _filePath = value;
            }
        }

        public string game { get; set; }
        public string quality { get; set; }
    }

    public class Delete {
        private string[] _filePaths;
        public string[] filePaths {
            get {
                return _filePaths;
            }
            set {
                _filePaths = value;
                for (int i = 0; i < _filePaths.Length; i++) {
                    _filePaths[i] = _filePaths[i].Replace("/", "\\");
                }
            }
        }
    }

    public class CreateClips {
        public string game { get; set; }
        private string _videoPath;
        public string videoPath {
            get {
                return _videoPath;
            }
            set {
                _videoPath = value.Replace("/", "\\");
            }
        }
        public ClipSegment[] clipSegments { get; set; }
    }

    public class UploadVideo {
        private string _destination;
        public string destination {
            get {
                return _destination;
            }
            set {
                _destination = value;
            }
        }
        private string _title;
        public string title {
            get {
                return _title;
            }
            set {
                _title = value;
            }
        }
        private string _file;
        public string file {
            get {
                return _file;
            }
            set {
                _file = value;
            }
        }
        private string _game;
        public string game {
            get {
                return _game;
            }
            set {
                _game = value;
            }
        }
        private bool _makePublic;
        public bool makePublic {
            get {
                return _makePublic;
            }
            set {
                _makePublic = value;
            }
        }
    }

    public class CapabilityRequest {
        public string game { get; set; }
    }

    public class AddProgramManual {
        public string list { get; set; }
        public string exe { get; set; }
        public string name { get; set; }
    }

    public class RemoveProgram {
        public string list { get; set; }
        public string exe { get; set; }
    }

    public class UpdateBookmarks {
        private string _videoPath;
        public string videoPath {
            get {
                return _videoPath;
            }
            set {
                _videoPath = value.Replace("\\", "/");
            }
        }
        // merge appends to the bookmarks already in the metadata (used by the one-time
        // localStorage migration); otherwise the list is replaced outright
        public bool merge { get; set; }
        public List<Bookmark> bookmarks { get; set; }
    }

    public class WebMessage {
        public string message { get; set; }
        public string data { get; set; }
        public string userAgent { get; set; }

        public static Dictionary<string, WebMessage> modalList = new();
        public static Dictionary<string, WebMessage> toastList = new();
        public static VideoSortSettings videoSortSettings = new() {
            game = "All Games",
            sortBy = "Latest"
        };

        public static bool SendMessage(string message) {
            List<WebSocket> activeSockets = WebServer.GetActiveSockets();
            foreach (var socket in activeSockets) {
                var responseMessage = Encoding.UTF8.GetBytes(message);
                Task.Run(() => {
                    socket.SendAsync(new ArraySegment<byte>(responseMessage), WebSocketMessageType.Text, true, CancellationToken.None);
                }).Wait();
            }
#if WINDOWS
            var webView2 = WindowsInterface.webView2;
            if (webView2 == null || webView2.IsDisposed) return false;
            try {
                if (webView2.InvokeRequired) {
                    // Call this same method but make sure it is on UI thread
                    return (bool)webView2.Invoke(new Func<bool>(() => {
                        return SendMessage(message);
                    }));
                }
                // the control exists for a few seconds before CoreWebView2 finishes initializing,
                // so both Source and CoreWebView2 can still be null here; that just means the
                // interface is not ready yet, so the message gets queued by the caller instead
                if (webView2.CoreWebView2 == null || webView2.Source == null ||
                    webView2.Source.AbsolutePath.Contains("preload")) return false;
                webView2.CoreWebView2.PostWebMessageAsJson(message);
                return true;
            }
            catch (Exception exception) {
                // never let a failed message bring down the caller (i.e. the updater)
                Logger.WriteLine($"Failed to send message to interface: {exception.Message}");
                return false;
            }
#endif
            return true;
        }

        // the file the user chooses as the music of a montage, or null
        static string PickMusic() {
#if WINDOWS
            using var dialog = new System.Windows.Forms.OpenFileDialog();
            dialog.Filter = "Audio|" + string.Join(";", MontageMusicFiles.Extensions.Select(e => "*" + e));
            return dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK ? dialog.FileName : null;
#else
            return null;
#endif
        }

        public static async Task<WebMessage> ReceiveMessage(string message) {
            if (message == null) return null;
            WebMessage webMessage = JsonSerializer.Deserialize<WebMessage>(message);
            if (webMessage.data == null || webMessage.data.Trim() == string.Empty) webMessage.data = "{}";
            bool isReplaysWebView = false;
            if (webMessage.userAgent != null && webMessage.userAgent.Equals("RePlays/WebView")) isReplaysWebView = true;
            if (webMessage.message == "UpdateSettings")
                Logger.WriteLine($"{webMessage.message} ::: {"{Object too large to log}"}");
            // it may carry the picture of a title
            else if (webMessage.message == "ProjectExport" && webMessage.data.Length > 1000)
                Logger.WriteLine($"{webMessage.message} ::: {webMessage.data[..200]}... ({webMessage.data.Length} characters)");
            else
                Logger.WriteLine($"{webMessage.message} ::: {webMessage.data}{webMessage.userAgent ?? $" : {webMessage.userAgent}"}");

            switch (webMessage.message) {
                case "BrowserReady": {
                        GetAudioDevices();
#if WINDOWS
                        // Serves what the frontend cannot open as a file: the audio previews and the media kept outside the recordings
                        // folder (and, in debug, the recordings). Without it the application still records and plays its own videos
                        WebServer.TryStart();
                        WindowsInterface.webView2.CoreWebView2.Navigate(GetRePlaysURI());
#endif
                        break;
                    }
                case "Initialize": {
                        // INIT USER SETTINGS
                        SendMessage(GetUserSettings());

                        Logger.WriteLine($"Initializing {toastList.Count} Toasts");
                        foreach (var toast in toastList) {
                            SendMessage(JsonSerializer.Serialize(toast.Value));
                        }

                        Logger.WriteLine($"Initializing {modalList.Count} Modals");
                        foreach (var modal in modalList) {
                            SendMessage(JsonSerializer.Serialize(modal.Value));
                            modalList.Remove(modal.Key);
                        }
                    }
                    break;
                case "CheckForUpdates": {
                        // true is the button that installs the version that was found
                        Updater.CheckForUpdates(webMessage.data.Contains("true") ? RePlays.Identity.UpdateRequest.Install : RePlays.Identity.UpdateRequest.Look);
                    }
                    break;
                case "UpdateSettings": {
                        SaveSettings(webMessage);
                        SendMessage(GetUserSettings());
                    }
                    break;
                case "RetrieveVideos": {
                        RetrieveVideos data = JsonSerializer.Deserialize<RetrieveVideos>(webMessage.data);
                        // the id is echoed in the answer: one that does not fit is turned down with no answer and no change of the order
                        if (!VideoList.IsValidRequestId(data.requestId)) {
                            Logger.WriteLine("RetrieveVideos: request turned down, its id is not valid");
                            break;
                        }
                        videoSortSettings.game = data.game;
                        videoSortSettings.sortBy = data.sortBy;
                        var t = await Task.Run(() => GetAllVideos(
                            videoSortSettings.game, videoSortSettings.sortBy, isReplaysWebView, data.requestId
                        ));
                        SendMessage(t);
                    }
                    break;
                case "LibraryQuery": {
                        // the interface asks for a page of the library; the answer carries the id of the request so that an
                        // old answer can be told from the latest one
                        var query = JsonSerializer.Deserialize<LibraryQuery>(webMessage.data, LibraryJson.Options);
                        var page = await Task.Run(() => QueryLibrary(query, isReplaysWebView));
                        SendMessage(JsonSerializer.Serialize(new WebMessage { message = "LibraryPage", data = LibraryService.Serialize(page) }));
                    }
                    break;
                case "LibraryMutate": {
                        // favorites, tags, titles, albums, the game of a media: one answer for the whole batch
                        var request = JsonSerializer.Deserialize<MutateRequest>(webMessage.data, LibraryJson.Options);
                        var result = await Task.Run(() => GetLibraryService().Mutate(request, (done, total) =>
                            SendMessage(JsonSerializer.Serialize(new WebMessage { message = "LibraryProgress", data = LibraryService.Serialize(new { requestId = request.RequestId, done, total }) }))));
                        SendMessage(JsonSerializer.Serialize(new WebMessage { message = "LibraryMutateResult", data = LibraryService.Serialize(result) }));
                        // the lists the interface is showing come from the index: they are sent again
                        var refreshed = await Task.Run(() => GetAllVideos(videoSortSettings.game, videoSortSettings.sortBy, isReplaysWebView));
                        SendMessage(refreshed);
                    }
                    break;
                case "ImportPick": {
                        // the dialog opens here, on the interface thread; the preview then runs on its own and answers ImportPlan.
                        // Nothing here waits for the job: a later ImportCancel has to be heard while it runs
                        _ = GetImportCoordinator().Pick();
                    }
                    break;
                case "ImportPreview": {
                        _ = GetImportCoordinator().Preview(webMessage.data);
                    }
                    break;
                case "ImportCommit": {
                        // when it ends, the lists the interface is showing come from the index: they are sent again
                        _ = GetImportCoordinator().Commit(webMessage.data, report => {
                            if (report.Imported > 0) SendMessage(GetAllVideos(videoSortSettings.game, videoSortSettings.sortBy, isReplaysWebView));
                        });
                    }
                    break;
                case "ImportCancel": {
                        GetImportCoordinator().Cancel();
                    }
                    break;
                case "LibraryRelinkPick": {
                        // the dialog opens here, on the interface thread; the relink then runs on its own and answers LibraryRelinkResult
                        _ = GetRelinkCoordinator().Pick(webMessage.data);
                    }
                    break;
                case "LibraryRelink": {
                        _ = GetRelinkCoordinator().Relink(webMessage.data);
                    }
                    break;
                case "LibraryRemuxSuggest": {
                        // read only: it looks in the folder and probes the file, and changes nothing
                        _ = GetRelinkCoordinator().SuggestRemux(webMessage.data);
                    }
                    break;
                case "LibraryRemuxAccept": {
                        // only the user's yes, sent from the confirmation of the interface, links the file
                        _ = GetRelinkCoordinator().AcceptRemux(webMessage.data);
                    }
                    break;
                case "RootsList": {
                        await Task.Run(() => GetWatchService().Coordinator.List());
                    }
                    break;
                case "RootsPick": {
                        // the dialog opens here, on the interface thread, like ImportPick; the answer is only a path for the field
                        GetWatchService().Coordinator.PickFolder();
                    }
                    break;
                case "RootsUpsert": {
                        await Task.Run(() => GetWatchService().Coordinator.Upsert(webMessage.data));
                        // the settings page holds a copy of the settings: it gets the one that has the folder in it
                        SendMessage(GetUserSettings());
                    }
                    break;
                case "RootsRemove": {
                        await Task.Run(() => GetWatchService().Coordinator.Remove(webMessage.data));
                        SendMessage(GetUserSettings());
                    }
                    break;
                case "RootsRescan": {
                        await Task.Run(() => GetWatchService().Coordinator.Rescan(webMessage.data));
                    }
                    break;
                case "AudioApplications":
                    // the applications with a window open now, for the settings page to pick from
                    SendMessage(await Task.Run(() => AudioApplicationService.Reply(webMessage.data)));
                    break;
                case "GetCapabilities": {
                        // what this machine and this scope (global or a game) can offer, for the settings page
                        string scope = null;
                        try {
                            scope = JsonSerializer.Deserialize<CapabilityRequest>(webMessage.data)?.game;
                        }
                        catch (JsonException) { }
                        SendMessage(CapabilityApi.Build(string.IsNullOrWhiteSpace(scope) || scope == "global" ? null : scope));
                    }
                    break;
                case "AddProgramManual": {
                        // a program added by its path or its name, with no dialog and without it running; the
                        // same entry as the file dialog makes, so it works on every platform
                        AddProgramManual data = JsonSerializer.Deserialize<AddProgramManual>(webMessage.data);
                        string entry = ExecutableMatcher.ToEntry(data?.exe);
                        if (entry.Length == 0) break;
                        switch (data.list) {
                            case "blacklist":
                                if (!Settings.detectionSettings.blacklist.Contains(entry)) Settings.detectionSettings.blacklist.Add(entry);
                                break;
                            case "whitelist":
                                if (!Settings.detectionSettings.whitelist.Any(w => w.gameExe == entry))
                                    Settings.detectionSettings.whitelist.Add(new CustomGame(entry, string.IsNullOrWhiteSpace(data.name) ? ExecutableMatcher.DisplayName(entry) : data.name));
                                break;
                            default:
                                break;
                        }
                        Logger.WriteLine($"Added {entry} to {data.list}");
                        SaveSettings();
                        SendMessage(GetUserSettings());
                    }
                    break;
                case "EnterEditKeybind": {
                        var id = webMessage.data.Replace("\"", "");
                        KeybindService.EditId = id;
                    }
                    break;
                case "ExitEditKeybind": {
                        var id = webMessage.data.Replace("\"", "");
                        KeybindService.EditId = null;
                    }
                    break;
#if WINDOWS
                case "SelectFolder": {
                        var type = webMessage.data.Replace("\"", "");
                        switch (type) {
                            case "extraSaveDir":
                                break;
                            default:
                                using (var fbd = new System.Windows.Forms.FolderBrowserDialog()) {
                                    System.Windows.Forms.DialogResult result = fbd.ShowDialog();
                                    if (result == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(fbd.SelectedPath)) {
                                        if (type == "videoSaveDir") Settings.storageSettings.videoSaveDir = fbd.SelectedPath;
                                        else if (type == "tempSaveDir") Settings.storageSettings.tempSaveDir = fbd.SelectedPath;
                                        else if (type == "localFolderDir") Settings.uploadSettings.localFolderSettings.dir = fbd.SelectedPath;
                                        SaveSettings();
                                        SendMessage(GetUserSettings());
                                        var t = await Task.Run(() => GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy, true));
                                        WebMessage.SendMessage(t);
                                    }
                                }
                                break;
                        }
                    }
                    break;
#endif
                case "ShowFolder": {
                        // a link, or one of the folders of the settings: it is not a way to start anything else
                        var target = ExternalOpenPolicy.ClassifyFolderOrLink(ExternalOpenPolicy.ReadJsonString(webMessage.data), new[] {
                            Settings.storageSettings.videoSaveDir,
                            Settings.storageSettings.tempSaveDir,
                            Settings.uploadSettings?.localFolderSettings?.dir,
                        });
                        if (target.Kind == OpenTargetKind.Refused) {
                            Logger.WriteLine("ShowFolder: refused, it is neither a link nor a folder of the settings");
                            break;
                        }
                        Logger.WriteLine(target.Value);
                        OpenWithSystem(target);
                    }
                    break;
                case "OpenLink": {
                        var target = ExternalOpenPolicy.ClassifyLink(ExternalOpenPolicy.ReadJsonString(webMessage.data));
                        if (target.Kind != OpenTargetKind.Url) {
                            Logger.WriteLine("OpenLink: refused, it is not an http or https link");
                            break;
                        }
                        OpenWithSystem(target);
                    }
                    break;
                case "CompressClip": {
                        CompressClip data = JsonSerializer.Deserialize<CompressClip>(webMessage.data);
                        if (!TryResolveMedia(data.filePath, "CompressClip", out var media)) break;
                        CompressFile(media, data);
                    }
                    break;
                case "ShowInFolder": {
                        ShowInFolder data = JsonSerializer.Deserialize<ShowInFolder>(webMessage.data);
                        if (!TryResolveMedia(data.filePath, "ShowInFolder", out var media)) break;
                        var filePath = media.FullPath;
#if WINDOWS
                        // a Windows name cannot hold a quote, and the guard has seen to it
                        Process.Start("explorer.exe", string.Format("/select,\"{0}\"", filePath.Replace('/', '\\')));
#else
                        var dolphin = new ProcessStartInfo("dolphin");
                        dolphin.ArgumentList.Add("--select");
                        dolphin.ArgumentList.Add(filePath);
                        Process.Start(dolphin);
#endif
                    }
                    break;
                case "LibraryShowInFolder": {
                        LibraryShowInFolder data = JsonSerializer.Deserialize<LibraryShowInFolder>(webMessage.data);
                        string found = GetLibraryService().PathOf(data?.id);
                        if (found == null) {
                            Logger.WriteLine("LibraryShowInFolder: no such media, or the file is not there");
                            break;
                        }
#if WINDOWS
                        Process.Start("explorer.exe", string.Format("/select,\"{0}\"", found));
#else
                        var dolphin = new ProcessStartInfo("dolphin");
                        dolphin.ArgumentList.Add("--select");
                        dolphin.ArgumentList.Add(found);
                        Process.Start(dolphin);
#endif
                    }
                    break;
                case "ShowLicense": {
#if WINDOWS
                        Process.Start("notepad.exe", Path.Join(GetStartupPath(), @"LICENSE"));
#else
                        Process.Start("xdg-open", Path.Join(GetStartupPath(), @"LICENSE"));
#endif
                    }
                    break;
                case "ShowLogs": {
                        var logsPath = Path.GetFullPath(Path.Join(GetCfgFolder(), "logs.txt"));
                        if (!File.Exists(logsPath))
                            break;
#if WINDOWS
                        Process.Start("explorer.exe", string.Format("/select,\"{0}\"", logsPath.Replace('/', '\\')));
#else
                        Process.Start("xdg-open", logsPath);
#endif
                    }
                    break;
                case "Delete": {
                        // what the buttons of the interface that are still by name ask for: it goes to the library's trash, in the
                        // recordings folder only (what another root holds under the same name is not touched)
                        Delete data = JsonSerializer.Deserialize<Delete>(webMessage.data);
                        var result = await Task.Run(() => GetLibraryService().TrashByKeys(data.filePaths ?? []));
                        if (result.Failed.Count > 0) {
                            Logger.WriteLine($"Delete: {result.Failed.Count} failed: {string.Join(", ", result.Failed.Select(f => f.Code))}");
                            DisplayModal(T("Failed to delete video (in use by another process?)"), T("Delete Failed"), "warning");
                        }
                        var t = await Task.Run(() => GetAllVideos(videoSortSettings.game, videoSortSettings.sortBy, isReplaysWebView));
                        SendMessage(t);
                    }
                    break;
                case "LibraryStorage": {
                        // the space, the trash and whether the disk is low, for the storage page
                        SendMessage(JsonSerializer.Serialize(new WebMessage { message = "LibraryStorageInfo", data = LibraryService.Serialize(await Task.Run(() => GetLibraryService().StorageInfo())) }));
                    }
                    break;
                case "LibraryRetentionPreview": {
                        var preview = await Task.Run(() => GetLibraryService().PreviewRetention());
                        SendMessage(JsonSerializer.Serialize(new WebMessage { message = "LibraryRetentionPreviewResult", data = LibraryService.Serialize(preview) }));
                    }
                    break;
                case "LibraryRetentionRun": {
                        var run = await Task.Run(() => GetLibraryService().RunRetention());
                        SendMessage(JsonSerializer.Serialize(new WebMessage { message = "LibraryRetentionRunResult", data = LibraryService.Serialize(run) }));
                        SendMessage(JsonSerializer.Serialize(new WebMessage { message = "LibraryStorageInfo", data = LibraryService.Serialize(await Task.Run(() => GetLibraryService().StorageInfo())) }));
                        var refreshed = await Task.Run(() => GetAllVideos(videoSortSettings.game, videoSortSettings.sortBy, isReplaysWebView));
                        SendMessage(refreshed);
                    }
                    break;
                case "CreateClips": {
                        CreateClips data = JsonSerializer.Deserialize<CreateClips>(webMessage.data);
                        if (!TryResolveMedia(data.videoPath, "CreateClips", out var media)) break;
                        string game = WebUtility.UrlDecode(data.game);
                        string toast = Guid.NewGuid().ToString();
                        // the file the host resolved is the source; the segments are the only thing taken from the message
                        var outcome = await GetClipExporter().ExportAsync(media.FullPath, data.clipSegments?.Select(s => s == null ? null : new ClipCut(s.start, s.duration)),
                            p => DisplayToast(toast, game, T("Creating clip"), "none", (long)(p.Fraction * 1000), 1000));
                        DestroyToast(toast);
                        if (!outcome.Ok) {
                            DisplayModal(outcome.Code == "encoder_in_use" ? T("A recording is in progress. Try creating the clip after it ends.") : T("Failed to create clip"), T("Error"), "warning");
                        }
                        else {
                            DisplayModal(T("Successfully created clip"), T("Success"), "success");
                            var t = await Task.Run(() => GetAllVideos(videoSortSettings.game, videoSortSettings.sortBy, isReplaysWebView));
                            SendMessage(t);
                        }
                    }
                    break;
                case "ExportDestinations":
                case "ExportStart":
                case "ExportCancel":
                case "ExportProgress":
                case "ExportResult":
                case "MediaStreams":
                    // the media and the destination are ids; the job runs in the background and reports by ExportProgress and
                    // ExportResult. The list of videos is sent again once a clip is published
                    await GetExportMessages().HandleAsync(webMessage.message, webMessage.data, result => {
                        if (result.Kind != ExportKind.Video) return;
                        SendMessage(GetAllVideos(videoSortSettings.game, videoSortSettings.sortBy, isReplaysWebView));
                    });
                    break;
                case "AudioPreviewPrepare":
                case "AudioPreviewCancel":
                    // the media is an id and the track an index; the preview is made in the background, in the cache folder of the
                    // application, and the answer (AudioPreview) comes when it is ready. Nothing here waits for it
                    GetAudioPreviewMessages().Handle(webMessage.message, webMessage.data);
                    break;
                case "UpdateBookmarks": {
                        UpdateBookmarks data = JsonSerializer.Deserialize<UpdateBookmarks>(webMessage.data);
                        if (!TryResolveMedia(data.videoPath, "UpdateBookmarks", out var media)) break;
                        var filePath = media.FullPath;
                        if (File.Exists(filePath)) {
                            UpdateMetadata(filePath, metadata => {
                                if (data.merge) metadata.bookmarks.AddRange(data.bookmarks ?? new List<Bookmark>());
                                else metadata.bookmarks = data.bookmarks ?? new List<Bookmark>();
                            });
                        }
                        else {
                            Logger.WriteLine($"UpdateBookmarks: video not found: {filePath}");
                        }
                    }
                    break;
                case "EditDraftGet":
                case "EditDraftLegacyCheck":
                case "EditDraftSave": {
                        // the media is an id and the cuts are seconds; the draft is read and written in the recording's .metadata
                        var drafts = GetEditDraftMessages();
                        await Task.Run(() => drafts.Handle(webMessage.message, webMessage.data));
                    }
                    break;
                case "ProjectList":
                case "ProjectGet":
                case "ProjectCreate":
                case "ProjectSave":
                case "ProjectDelete":
                case "ProjectExport": {
                        // the media of a project are ids; the projects are files of the settings folder
                        var projects = GetProjectMessages();
                        await Task.Run(() => projects.Handle(webMessage.message, webMessage.data));
                    }
                    break;
                case "ProjectMusicPick":
                case "ProjectMusicGet":
                    GetProjectMusicMessages(PickMusic, isReplaysWebView).Handle(webMessage.message, webMessage.data);
                    break;
                case "UploadVideo": {
                        UploadVideo data = JsonSerializer.Deserialize<UploadVideo>(webMessage.data);
                        if (!TryResolveMedia(data.file, "UploadVideo", out var media)) break;
                        var filePath = media.FullPath;
                        if (File.Exists(filePath)) {
                            Logger.WriteLine($"Preparing to upload {filePath} to {data.destination}");
                            UploadService.Upload(data.destination, data.title, filePath, data.game, data.makePublic);
                        }
                    }
                    break;
                case "DownloadNvidiaAudioSDK": {
                        DownloadNvidiaAudioSDK();
                    }
                    break;
#if WINDOWS
                case "ShowRecentLinks": {
                        WindowsInterface.Instance.PopulateRecentLinks();
                    }
                    break;
                case "HideRecentLinks": {
                        WindowsInterface.Instance.HideRecentLinks();
                    }
                    break;
                case "AddProgram": {
                        var list = webMessage.data.Replace("\"", "");
                        using var fbd = new System.Windows.Forms.OpenFileDialog();
                        fbd.Filter = "Executable files (*.exe)|*.exe";
                        System.Windows.Forms.DialogResult result = fbd.ShowDialog();
                        if (result != System.Windows.Forms.DialogResult.OK && string.IsNullOrWhiteSpace(fbd.FileName)) break;
                        switch (list) {
                            case "blacklist":
                                Settings.detectionSettings.blacklist.Add(fbd.FileName.ToLower());
                                Logger.WriteLine($"Added {fbd.FileName} to blacklist");
                                break;
                            case "whitelist":
                                Settings.detectionSettings.whitelist.Add(new CustomGame(fbd.FileName.ToLower(), Path.GetFileName(fbd.FileName)));
                                Logger.WriteLine($"Added {fbd.FileName} to custom games");
                                break;
                        }
                        SaveSettings();
                        SendMessage(GetUserSettings());
                    }
                    break;
#endif
                case "RemoveProgram": {
                        RemoveProgram data = JsonSerializer.Deserialize<RemoveProgram>(webMessage.data);
                        Logger.WriteLine($"{data.exe} | {data.list}");
                        switch (data.list) {
                            case "blacklist":
                                Settings.detectionSettings.blacklist.Remove(data.exe.ToLower());
                                break;
                            case "whitelist":
                                Settings.detectionSettings.whitelist.RemoveAll((x) => x.gameExe == data.exe);
                                break;
                            default:
                                break;
                        }
                        SaveSettings();
                        SendMessage(GetUserSettings());
                    }
                    break;
                case "StopRecording": {
                        RecordingService.StopRecording(true);
                    }
                    break;
#if WINDOWS
                case "Restart":
                    Updater.Restart();
                    break;
#endif
                default:
                    break;
            }

            return webMessage;
        }

        // a path from the interface, as a path inside the recording folder, or not at all. The interface is not trusted
        // to say which file: a refused path is logged and the operation does not happen
        static bool TryResolveMedia(string fromInterface, string operation, out GuardedPath media) {
            var rejection = MediaPathGuard.TryResolve(GetPlaysFolder(), GetLibraryFacade().RelOf(MediaPathGuard.NormalizeFromUi(fromInterface)), out media, out string detail);
            if (rejection == PathRejection.None) return true;
            Logger.WriteLine($"{operation}: refused a path from the interface ({rejection}: {detail}): {fromInterface}");
            return false;
        }

        static void OpenWithSystem(OpenTarget target) {
            var startInfo = new ProcessStartInfo();
            if (target.Kind == OpenTargetKind.Url) {
                startInfo.UseShellExecute = true;
                startInfo.FileName = target.Value;
            }
            else {
#if WINDOWS
                startInfo.FileName = "explorer.exe";
#else
                startInfo.FileName = "xdg-open";
#endif
                startInfo.ArgumentList.Add(target.Value);
            }
            Process.Start(startInfo);
        }

        public static async void DisplayModal(string context, string title = "Title", string icon = "none", long progress = 0, long progressMax = 0) {
            WebMessage webMessage = new();
            webMessage.message = "DisplayModal";
            webMessage.data = "{" +
                "\"context\": \"" + context + "\", " +
                "\"title\": \"" + title + "\", " +
                "\"progress\": " + progress + ", " +
                "\"progressMax\": " + progressMax + ", " +
                "\"icon\": \"" + icon + "\"}";

            bool success = SendMessage(JsonSerializer.Serialize(webMessage));
            if (!success) {
                // if message was not successful (interface was probably minimized), save to list to show later
                modalList[context] = webMessage;
            }
        }

        public static void DisplayToast(string id, string context, string title = "Title", string icon = "none", long progress = 0, long progressMax = 0) {
            WebMessage webMessage = new();
            webMessage.message = "DisplayToast";
            webMessage.data = "{" +
                "\"id\": \"" + id + "\", " +
                "\"context\": \"" + context + "\", " +
                "\"title\": \"" + title + "\", " +
                "\"progress\": " + progress + ", " +
                "\"progressMax\": " + progressMax + ", " +
                "\"icon\": \"" + icon + "\"}";

            if (toastList.ContainsKey(id)) {
                if (toastList[id].data == webMessage.data) return; // prevents message flooding if toast is identical
                toastList[id] = webMessage;
            }
            else toastList.Add(id, webMessage);

            SendMessage(JsonSerializer.Serialize(webMessage));
        }

        public static void DestroyToast(string id) {
            if (toastList.ContainsKey(id))
                toastList.Remove(id);

            WebMessage webMessage = new();
            webMessage.message = "DestroyToast";
            webMessage.data = "{" +
                "\"id\": \"" + id + "\"}";
            SendMessage(JsonSerializer.Serialize(webMessage));
        }

    }
}
