using RePlays.Capture;
using RePlays.Editing;
using RePlays.Identity;
using RePlays.Library;
using RePlays.Recorders;
using RePlays.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Timers;
using static RePlays.Identity.Texts;
using Process = System.Diagnostics.Process;
using Timer = System.Timers.Timer;

namespace RePlays.Utils {
    public static class Functions {
        static string[] programArgs;

        public static void SetProgramArgs(string[] args) {
            programArgs = args;
        }

        public static string[] GetProgramArgs() {
            return programArgs;
        }

#if DEBUG
        public static string GetSolutionPath() {
            DirectoryInfo? directory = new(AppContext.BaseDirectory);
            while (directory != null && !directory.GetFiles("*.sln").Any()) {
                directory = directory.Parent;
            }
            if (directory != null) {
                return directory.FullName;
            }
            try {
                return Directory.GetParent(Directory.GetCurrentDirectory()).Parent.Parent.Parent.FullName;
            }
            catch (NullReferenceException) {
                return Directory.GetCurrentDirectory();
            }
        }
#endif
        public static void PlaySound(string fileName) {
#if WINDOWS
            System.Media.SoundPlayer bookmarkSound = new(fileName);
            bookmarkSound.Play();
#endif
        }

        public static string GenerateShortID() {
            var ticks = new DateTime(2021, 1, 1).Ticks;
            var ans = DateTime.Now.Ticks - ticks;
            return ans.ToString("x");
        }

        public static string GetStartupPath() {
            return Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
        }

        public static string GetRePlaysURI() {
#if DEBUG 
            if (GetProgramArgs().Any("--use-build-ui".Contains)) {
                return "file://" + GetSolutionPath() + "/ClientApp/build/index.html" + WebSocketTokenQuery();
            }
            return "http://localhost:3000/" + WebSocketTokenQuery() + "#/";
#else
            return "file://" + GetStartupPath() + "/ClientApp/build/index.html" + WebSocketTokenQuery();
#endif
        }

        // the interface that talks through the local web socket gets the token of the run in the address it is loaded
        // from, and keeps it in memory. The Windows release talks through the native messages and has no use for it
        static string WebSocketTokenQuery() {
#if WINDOWS && !DEBUG
            return "";
#else
            return "?t=" + RePlays.Classes.Utils.WebServer.Token;
#endif
        }

        static void AddArguments(ProcessStartInfo startInfo, IEnumerable<string> arguments) {
            foreach (string argument in arguments) startInfo.ArgumentList.Add(argument);
        }

        public static string GetPlaysLtcFolder() {
            //var path = Path.Join(GetStartupPath(), @"Plays-ltc\0.54.7\"); this doesnt work for some reason, plays-ltc has to be in the localappdata folder
            var path = Environment.GetEnvironmentVariable("LocalAppData") + @"\Plays-ltc\0.54.7\";
            return path;
        }

        // a Linux account without a videos folder gives no answer for it, and "Plays" alone would be inside the folder the app
        // was started from
        public static string DefaultPlaysFolder() {
            string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrEmpty(videos)) videos = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
            return Path.Join(videos, "Plays");
        }

        public static string GetPlaysFolder() {
            var videoSaveDir = SettingsService.Settings.storageSettings.videoSaveDir.Replace('\\', '/');
            if (!DriveInfo.GetDrives().Where(drive => drive.Name.StartsWith(videoSaveDir[..1])).Any()) {
                SettingsService.Settings.storageSettings.videoSaveDir = DefaultPlaysFolder();
                SettingsService.SaveSettings();
#if WINDOWS
                if (WindowsInterface.webView2 == null) {
                    Task.Run(() => SendDisplayModalWithDelay(T("The program was unable to access the drive. As a result, the storage location has been reverted to the default location."), T("Drive Disconnected"), "info", 10000));
                }
                else {
                    WebMessage.DisplayModal(T("The program was unable to access the drive. As a result, the storage location has been reverted to the default location."), T("Drive Disconnected"), "info");
                }
#endif
                return SettingsService.Settings.storageSettings.videoSaveDir.Replace('\\', '/');
            }

            if (!Directory.Exists(videoSaveDir))
                Directory.CreateDirectory(videoSaveDir);
            return videoSaveDir;
        }

        public static async Task SendDisplayModalWithDelay(string context, string title, string icon, int delay) {
            await Task.Delay(delay);
            WebMessage.DisplayModal(context, title, icon);
        }

        public static string GetTempFolder() {
            var tempSaveDir = SettingsService.Settings.storageSettings.tempSaveDir.Replace('\\', '/');
            if (!Directory.Exists(tempSaveDir))
                Directory.CreateDirectory(tempSaveDir);
            return tempSaveDir;
        }

        static string cfgFolder;
        static readonly object cfgFolderLock = new();

        // settings, logs, detections and the webview profile. they used to live in the install
        // folder (cfg next to the current version), which velopack's setup wipes when it installs
        // over an existing install. an installed ReClutch keeps them in the roaming AppData folder
        // (AppData/Roaming/ReClutch) instead and moves what it finds in the old place there once.
        // the data of the app under its former name, or of an installed RePlays, is copied there too and
        // stays where it was (see DataFolderImport).
        // a development build is not installed and keeps using the cfg folder next to its output
        public static string GetCfgFolder() {
            lock (cfgFolderLock) {
                if (cfgFolder != null) return cfgFolder;
                var legacyDir = Path.GetFullPath(Path.Join(GetStartupPath(), @"../cfg/"));
                var installed = File.Exists(Path.Join(GetStartupPath(), @"../Update.exe"));
                if (!installed) {
                    Directory.CreateDirectory(legacyDir);
                    return cfgFolder = legacyDir;
                }
                var dir = Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppIdentity.DataFolder + "/");
                string moved = null;
                if (!File.Exists(Path.Join(dir, "userSettings.json")) && File.Exists(Path.Join(legacyDir, "userSettings.json"))) {
                    try {
                        CopyDirectory(legacyDir, dir);
                        moved = $"Moved the cfg folder from {legacyDir} to {dir}";
                        try {
                            Directory.Delete(legacyDir, true);
                        }
                        catch (Exception exception) {
                            moved += $" (the old folder could not be removed: {exception.Message})";
                        }
                    }
                    catch (Exception exception) {
                        moved = $"Could not move the cfg folder from {legacyDir} to {dir}: {exception.Message}";
                    }
                }
                moved ??= DataFolderImport.RunFirst(AppIdentity.FormerDataFolders.Select(name => Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), name)), dir);
                Directory.CreateDirectory(dir);
                cfgFolder = dir;
                if (moved != null) Logger.WriteLine(moved);
                return cfgFolder;
            }
        }

        static void CopyDirectory(string source, string destination) {
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Join(destination, Path.GetFileName(file)), true);
            foreach (var directory in Directory.EnumerateDirectories(source))
                CopyDirectory(directory, Path.Join(destination, Path.GetFileName(directory)));
        }

        public static string GetResourcesFolder() {
#if (DEBUG)
            return GetSolutionPath() + @"/Resources/";
#elif (RELEASE)
            return GetStartupPath() + @"/Resources/";
#endif
        }

        public static string GetFFmpegFolder() {
#if !WINDOWS
#if DEBUG
            string ffmpegFolder = Path.Join(GetSolutionPath(), @"ClientApp/node_modules/ffmpeg-ffprobe-static/");
#else
            string ffmpegFolder = GetStartupPath();
#endif
            if (File.Exists(Path.Join(ffmpegFolder, "ffmpeg")) && File.Exists(Path.Join(ffmpegFolder, "ffprobe"))) {
#else
            string ffmpegFolder = GetStartupPath();
            if (File.Exists(Path.Join(ffmpegFolder, "ffmpeg.exe")) && File.Exists(Path.Join(ffmpegFolder, "ffprobe.exe"))) {
#endif
                return ffmpegFolder;
            }
            else {
                throw new FileNotFoundException($"Missing ffmpeg and/or ffprobe in '{ffmpegFolder}'");
            }
        }

        public static string Get7zipExecutable() {
#if DEBUG
            string _7zipExecutable = Path.Join(GetSolutionPath(), @"ClientApp\node_modules\7zip-bin\win\x64\7za.exe");
#else
            string _7zipExecutable = Path.Join(GetStartupPath(), @"ClientApp\node_modules\7zip-bin\win\x64\7za.exe");
#endif
            if (File.Exists(_7zipExecutable)) {
                return _7zipExecutable;
            }
            else {
                throw new FileNotFoundException(_7zipExecutable);
            }
        }

        public static string MakeValidFolderNameSimple(string folderName) {
            if (string.IsNullOrEmpty(folderName)) return folderName;

            foreach (var c in Path.GetInvalidFileNameChars())
                folderName = folderName.Replace(c.ToString(), string.Empty);

            foreach (var c in Path.GetInvalidPathChars())
                folderName = folderName.Replace(c.ToString(), string.Empty);

            return folderName;
        }

        public static void GetAudioDevices() {
            var outputCache = SettingsService.Settings.captureSettings.outputDevicesCache;
            var inputCache = SettingsService.Settings.captureSettings.inputDevicesCache;
            outputCache.Clear();
            inputCache.Clear();
            outputCache.Add(new("default", "Default Device", false));
            inputCache.Add(new("default", "Default Device", true, false));
#if WINDOWS
            outputCache.Add(new("communications", "Default Communication Device", false));
            inputCache.Add(new("communications", "Default Communication Device", true, false));
            ManagementObjectSearcher searcher = new("Select * From Win32_PnPEntity");
            ManagementObjectCollection deviceCollection = searcher.Get();
            foreach (ManagementObject obj in deviceCollection) {
                if (obj == null) continue;
                if (obj.Properties["PNPClass"].Value == null) continue;

                if (obj.Properties["PNPClass"].Value.ToString() == "AudioEndpoint") {
                    string id = obj.Properties["PNPDeviceID"].Value.ToString().Split('\\').Last();
                    bool isOutput = id.StartsWith("{0.0.0.00000000}");
                    AudioDevice dev = new(id, obj.Properties["Name"].Value.ToString(), !isOutput) {
                        deviceId = id.ToLower(),
                        deviceLabel = obj.Properties["Name"].Value.ToString(),
                        deviceVolume = 100
                    };
                    if (isOutput) outputCache.Add(dev);
                    else inputCache.Add(dev);
                    Logger.WriteLine(dev.deviceId + " | " + dev.deviceLabel);

                }
            }
#else
            // TODO: Get audio devices on Linux
#endif
            if (SettingsService.Settings.captureSettings.inputDevices.Count == 0) {
                SettingsService.Settings.captureSettings.inputDevices.Add(inputCache[0]);
            }
            if (SettingsService.Settings.captureSettings.outputDevices.Count == 0) {
                SettingsService.Settings.captureSettings.outputDevices.Add(outputCache[0]);
            }
            SettingsService.SaveSettings();
        }

        public static string GetUserSettings() {
            SettingsService.LoadSettings();

            WebMessage webMessage = new() {
                message = "UserSettings",
                data = JsonSerializer.Serialize(SettingsService.Settings)
            };
            return JsonSerializer.Serialize(webMessage);
        }

        public static string GetAllVideos(string game, string sortBy, bool isRePlaysWebView = false) => GetAllVideos(game, sortBy, isRePlaysWebView, null);

        // The answer to a RetrieveVideos of the interface carries the id of the request, so that an old answer that arrives after a
        // newer one can be told apart; the lists the host pushes by itself carry none and are always taken
        public static string GetAllVideos(string game, string sortBy, bool isRePlaysWebView, string requestId) {
            VideoList videoList = GetAllVideos(game, sortBy, true, isRePlaysWebView);
            if (videoList == null) return "{}";
            WebMessage webMessage = new() {
                message = "RetrieveVideos",
                data = videoList.ToJson(requestId)
            };
            return JsonSerializer.Serialize(webMessage);
        }

        // the lists of the interface, read from the library index. When the index cannot be used the listing is made
        // as it always was (GetAllVideosLegacy), so that a problem in the index shows up in the log and not as an empty library
        public static VideoList GetAllVideos(string game, string sortBy, bool isVideoList, bool isRePlaysWebView = false) {
            if (UseLibraryIndex) {
                try {
                    return GetLibraryFacade().Build(game, sortBy, isRePlaysWebView);
                }
                catch (Exception e) {
                    Logger.WriteLine($"The library index could not be used, listing from the disk: {e}");
                }
            }
            return GetAllVideosLegacy(game, sortBy, isVideoList, isRePlaysWebView);
        }

        // the way back: the listing made by walking the disk on every call
        public static bool UseLibraryIndex = true;

        public static VideoList GetAllVideosLegacy(string game, string sortBy, bool isVideoList, bool isRePlaysWebView = false) {
            // numbered before the disk is read (this way has no lock): the number never says "later" of a list read earlier
            long revision = VideoList.NextRevision();
            var list = LegacyListing.Build(GetListingServices(), game, sortBy, isRePlaysWebView);
            if (list != null) list.revision = revision;
            return list;
        }

        sealed class RealProbe : IMediaProbe {
            public double Duration(string videoPath) => GetVideoDuration(videoPath);
            public double Fps(string videoPath) => GetVideoFps(videoPath);
        }

        sealed class RealThumbnails : IThumbnailMaker {
            public string VideoThumbnail(string videoPath, double duration) => GetOrCreateThumbnail(videoPath, duration);
            public string ScreenshotThumbnail(string imagePath) => GetOrCreateScreenshotThumbnail(imagePath);
        }

        static readonly object listingLock = new();
        static ListingServices listingServices;
        static LibraryFacade libraryFacade;

        static MediaMetadataService Metadata {
            get {
                GetListingServices();
                return listingServices.Metadata;
            }
        }

        static ListingServices GetListingServices() {
            lock (listingLock) {
                return listingServices ??= new ListingServices {
                    PlaysFolder = GetPlaysFolder,
                    IsBeingRecorded = IsBeingRecorded,
                    IsRecording = () => RecordingService.IsRecording,
                    Metadata = new MediaMetadataService(GetPlaysFolder, new RealProbe(), IsBeingRecorded, DiskFileOps.Instance, line => Logger.WriteLine(line)),
                    Thumbnails = new RealThumbnails(),
                    FolderUrl = FolderUrlOf,
                    Log = line => Logger.WriteLine(line),
                    // the files the library keeps outside the recordings folder: fetched by id from the local server (or, when the
                    // user chose it and the host allows it, by file://), with the pictures made in the cfg folder
                    ExternalLinks = new ExternalMediaLinks(() => RePlays.Classes.Utils.WebServer.MediaBaseUrl, () => ExternalMediaPolicy.FileUriAllowed(OperatingSystem.IsWindows(), IsReleaseBuild, SettingsService.Settings?.storageSettings?.library?.import?.externalMediaUri)),
                    ExternalThumbnails = new ExternalThumbnails(ExternalThumbnailFolder, new ProcessToolRunner(), () => Path.Join(GetFFmpegFolder(), "ffmpeg"), line => Logger.WriteLine(line)),
                };
            }
        }

        static LibraryService libraryService;

#if RELEASE
        const bool IsReleaseBuild = true;
#else
        const bool IsReleaseBuild = false;
#endif

        // where the pictures of the references are kept: never next to the file they are of
        static string ExternalThumbnailFolder() => Path.Combine(GetCfgFolder(), "library", "thumbs");

        // what the local web server asks to find a reference by its id
        public static ExternalMediaResolver GetExternalMediaResolver() => new(GetLibraryFacade().Store, ExternalThumbnailFolder);

        // what the interface asks of the library (queries, and the operations of the next steps)
        public static LibraryService GetLibraryService() {
            lock (listingLock) {
                return libraryService ??= new LibraryService(GetLibraryFacade(), GetListingServices()) {
                    // read when the cleanup runs: the user changes these while the application is open
                    PolicyProvider = () => RetentionPolicyFactory.From(SettingsService.Settings.storageSettings.autoManageSpace, SettingsService.Settings.storageSettings.manageSpaceLimit, SettingsService.Settings.storageSettings.manageTimeLimit, SettingsService.Settings.storageSettings.library),
                    // the videos a project of the editor uses are left out of the cleanup
                    References = GetProjectStore(),
                    Import = new ImportService(GetLibraryFacade().Store, new ImportServices {
                        Probe = new FfprobeImportProbe(new ProcessToolRunner(), () => Path.Join(GetFFmpegFolder(), "ffprobe")),
                        LibraryFolder = GetPlaysFolder,
                        Settings = () => SettingsService.Settings.storageSettings.library?.import ?? new ImportSettings(),
                        IsRecording = () => RecordingService.IsRecording,
                        IsBeingRecorded = IsBeingRecorded,
                        Log = line => Logger.WriteLine(line),
                    }),
                };
            }
        }

        static ImportCoordinator importCoordinator;

        // the import the interface drives: one job at a time, the plan of the last preview. The dialog exists on Windows
        // only; elsewhere the interface offers the typed path (the picker for Linux waits for spike S5)
        public static ImportCoordinator GetImportCoordinator() {
            lock (listingLock) {
                return importCoordinator ??= new ImportCoordinator(
                    GetLibraryService().Import,
                    (message, data) => WebMessage.SendMessage(JsonSerializer.Serialize(new WebMessage { message = message, data = data })),
                    NativeImportPicker.Available ? NativeImportPicker.Pick : null,
                    () => SettingsService.Settings.storageSettings.library?.import?.defaultMode,
                    log: line => Logger.WriteLine(line));
            }
        }

        static RelinkCoordinator relinkCoordinator;

        // "Locate..." for a video that is missing. The dialog exists on Windows only; elsewhere the interface sends a typed path.
        // When it works, the list and the interface are told that the library changed
        public static RelinkCoordinator GetRelinkCoordinator() {
            lock (listingLock) {
                return relinkCoordinator ??= new RelinkCoordinator(
                    (mediaId, path) => GetLibraryService().Import.Relink(mediaId, path),
                    (message, data) => WebMessage.SendMessage(JsonSerializer.Serialize(new WebMessage { message = message, data = data })),
                    NativeImportPicker.Available ? NativeImportPicker.PickOne : null,
                    mediaId => GetLibraryService().Import.FolderOf(mediaId),
                    () => {
                        GetLibraryService().Changed();
                        WebMessage.SendMessage(JsonSerializer.Serialize(new WebMessage { message = "LibraryChanged", data = LibraryService.Serialize(new { revision = GetLibraryFacade().Store.Revision }) }));
                    },
                    line => Logger.WriteLine(line),
                    suggestRemux: mediaId => GetLibraryService().Import.SuggestRemux(mediaId),
                    acceptRemux: (mediaId, path, stamp) => GetLibraryService().Import.AcceptRemux(mediaId, path, stamp),
                    itemRemoved: id => GetListingServices().ExternalThumbnails?.Delete(id));
            }
        }

        static WatchService watchService;
        static readonly object settingsWriteLock = new();

        // the folders outside the library that are watched for new videos: the periodic scan, the watchers that make it come
        // sooner, the import of what is new. Built on first use; the host starts it (StartLibraryWatch). It reads the folders and
        // the interval from storageSettings.library, stops while a recording goes on, and writes only the settings and the index
        public static WatchService GetWatchService() {
            lock (listingLock) {
                return watchService ??= new WatchService(new WatchServiceOptions {
                    Store = GetLibraryFacade().Store,
                    Import = GetLibraryService().Import,
                    // what a listing does first: the store is loaded and the recordings folder is brought in line with the disk
                    Prepare = () => GetLibraryFacade().Refresh(),
                    ReadSettings = () => SettingsService.Settings.storageSettings.library ??= new LibrarySettings(),
                    UpdateSettings = change => {
                        lock (settingsWriteLock) {
                            var library = SettingsService.Settings.storageSettings.library ??= new LibrarySettings();
                            string before = JsonSerializer.Serialize(library);
                            change(library);
                            if (SettingsService.SaveSettings()) return true;
                            // not in the file: the folders go back to what they were, so that what the interface is told ("not saved")
                            // is what stays, and the watching is set again from them
                            SettingsService.Settings.storageSettings.library = JsonSerializer.Deserialize<LibrarySettings>(before);
                            try {
                                ReloadLibraryWatch();
                            }
                            catch (Exception e) {
                                Logger.WriteLine("Could not reload the watched folders after a settings write that failed: " + e.Message);
                            }
                            return false;
                        }
                    },
                    LibraryFolder = GetPlaysFolder,
                    // the folder of the settings and of the library's own files is not one to be watched
                    ReservedFolders = () => [GetCfgFolder()],
                    IsRecording = () => RecordingService.IsRecording,
                    IsBeingRecorded = IsBeingRecorded,
                    LibraryChanged = () => GetLibraryService().Changed(),
                    Send = (message, data) => WebMessage.SendMessage(JsonSerializer.Serialize(new WebMessage { message = message, data = data })),
                    Log = line => Logger.WriteLine(line),
                    PickFolder = NativeImportPicker.FolderAvailable ? NativeImportPicker.PickFolder : null,
                    // a reference taken out of the library leaves no picture of ours behind (the file itself is never touched)
                    ItemsForgotten = ids => {
                        var thumbnails = GetListingServices().ExternalThumbnails;
                        foreach (string id in ids) thumbnails?.Delete(id);
                    },
                });
            }
        }

        // starts the watching of the folders (once, and only if the library works): it does not hold the caller
        public static void StartLibraryWatch() {
            try {
                GetWatchService().Start();
            }
            catch (Exception e) {
                Logger.WriteLine($"The watching of folders could not start: {e}");
            }
        }

        // what the interface is told about the monitoring of folders: true only while it runs. Does not start anything
        public static bool LibraryWatchFunctional {
            get {
                WatchService service;
                lock (listingLock) service = watchService;
                return service != null && service.IsFunctional;
            }
        }

        // the settings were saved: the folders and the interval are read again at the next turn (and only if it was ever started)
        public static void ReloadLibraryWatch() {
            WatchService service;
            lock (listingLock) service = watchService;
            service?.Reconfigure();
        }

        public static LibraryPage QueryLibrary(LibraryQuery query, bool isRePlaysWebView) => GetLibraryService().Query(query, isRePlaysWebView);

        internal static LibraryFacade GetLibraryFacade() {
            lock (listingLock) {
                if (libraryFacade != null) return libraryFacade;
                libraryFacade = new LibraryFacade(new JsonJournalStore(Path.Combine(GetCfgFolder(), "library"), DiskFileOps.Instance, null, line => Logger.WriteLine(line)), GetListingServices());
                // the interface is told when the background work has made something it can show (and when it waits for a
                // recording to end); a process that ends takes the queue down with it, after the job in hand
                libraryFacade.Probes.Progress = progress => WebMessage.SendMessage(JsonSerializer.Serialize(new WebMessage {
                    message = "LibraryProbeProgress",
                    data = LibraryService.Serialize(new { pending = progress.Pending, paused = progress.Paused, updated = progress.Updated }),
                }));
                AppDomain.CurrentDomain.ProcessExit += (_, _) => ShutdownLibrary();
                return libraryFacade;
            }
        }

        // stops the background work of the library: what is waiting is dropped, the job in hand is told to stop. Safe to call
        // more than once, and when the library was never used
        public static void ShutdownLibrary() {
            LibraryFacade facade;
            WatchService watch;
            lock (listingLock) {
                facade = libraryFacade;
                watch = watchService;
            }
            watch?.Stop(TimeSpan.FromSeconds(3));
            facade?.Probes.Dispose(TimeSpan.FromSeconds(3));
        }

        // where the interface fetches the files of a video from: the web server, or the files themselves when the
        // interface is the webview of the application
        static string FolderUrlOf(string fileFullName, bool isRePlaysWebView) {
#if DEBUG && WINDOWS
            return RePlays.Classes.Utils.WebServer.MediaBaseUrl;
#else
            return isRePlaysWebView
                ? "file://" + Path.GetFullPath(Path.Combine(Path.GetDirectoryName(fileFullName), "..")).Replace("\\", "/")
                : RePlays.Classes.Utils.WebServer.MediaBaseUrl;
#endif
        }

        public static double GetVideoDuration(string videoPath) {
            var startInfo = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffprobe"),
            };
            AddArguments(startInfo, FfmpegArgs.Duration(videoPath));

            var process = new Process {
                StartInfo = startInfo
            };
            process.Start();
            string stdout = "", stderr = "";
            double duration;
            try {
                stdout = process.StandardOutput.ReadToEnd();
                stderr = process.StandardError.ReadToEnd();
                duration = double.Parse(stdout, CultureInfo.InvariantCulture);
            }
            catch (Exception e) {
                // if exception happens, usually means video is not valid?
                Logger.WriteLine($"Issue retrieving duration of video? exception: '{e.Message}'");
                Logger.WriteLine($"arguments: {string.Join(' ', startInfo.ArgumentList)}");
                Logger.WriteLine($"reason: {stdout + stderr}");
                duration = 0;
            }
            process.WaitForExit();
            process.Close();

            return duration;
        }

        public static double GetVideoFps(string videoPath) {
            var startInfo = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffprobe"),
            };
            AddArguments(startInfo, FfmpegArgs.Fps(videoPath));

            var process = new Process {
                StartInfo = startInfo
            };
            process.Start();
            string stdout = "", stderr = "";
            double fps;
            try {
                stdout = process.StandardOutput.ReadToEnd().Trim();
                stderr = process.StandardError.ReadToEnd();
                // ffprobe reports the frame rate as a fraction, e.g. "60/1" or "30000/1001"
                string[] fraction = stdout.Split('/');
                fps = double.Parse(fraction[0], CultureInfo.InvariantCulture);
                if (fraction.Length == 2) fps /= double.Parse(fraction[1], CultureInfo.InvariantCulture);
                if (double.IsNaN(fps) || double.IsInfinity(fps)) fps = 0;
            }
            catch (Exception e) {
                Logger.WriteLine($"Issue retrieving fps of video? exception: '{e.Message}'");
                Logger.WriteLine($"arguments: {string.Join(' ', startInfo.ArgumentList)}");
                Logger.WriteLine($"reason: {stdout + stderr}");
                fps = 0;
            }
            process.WaitForExit();
            process.Close();

            return fps;
        }

        public static string GetOrCreateThumbnail(string videoPath, double duration = 0) {
            string thumbsDir = Path.Combine(Path.GetDirectoryName(videoPath), ".thumbs/");
            string[] thumbnailExtensions = [".jpg", ".webp", ".png"];
            string thumbnailPath = thumbnailExtensions.Select(ext => Path.Combine(thumbsDir, Path.GetFileNameWithoutExtension(videoPath) + ext))
                .FirstOrDefault(File.Exists);
            string metadataPath = Path.Combine(thumbsDir, Path.GetFileNameWithoutExtension(videoPath) + ".metadata");

            if (thumbnailPath != null) return thumbnailPath;
            else thumbnailPath = Path.Combine(thumbsDir, Path.GetFileNameWithoutExtension(videoPath) + ".jpg");
            // .thumbs may be a link to a folder outside the recordings: nothing is created or written through it
            if (!GuardedSidecar.EnsureDirectory(GetPlaysFolder(), thumbsDir, line => Logger.WriteLine(line))) return thumbnailPath;

            if (duration == 0) {
                if (!File.Exists(metadataPath)) {
                    duration = GetVideoDuration(videoPath);
                    if (duration == 0) {
                        Logger.WriteLine($"Failed to create thumbnail {thumbnailPath}, details: duration of video is 0, corrupted video?");
                        return thumbnailPath;
                    }
                }
            }

            var startInfo = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
            };
            AddArguments(startInfo, FfmpegArgs.Thumbnail(videoPath, duration / 2, thumbnailPath));
            if (!GuardedSidecar.TryResolve(GetPlaysFolder(), thumbnailPath, out _, line => Logger.WriteLine(line))) return thumbnailPath;

            var process = new Process {
                StartInfo = startInfo
            };
            process.Start();
            var details = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();

            if (!File.Exists(thumbnailPath)) {
                Logger.WriteLine(string.Join(' ', startInfo.ArgumentList));
                Logger.WriteLine($"Failed to create thumbnail {thumbnailPath}, details: {details}");
            }
            else Logger.WriteLine($"Created new thumbnail: {thumbnailPath}");

            process.WaitForExit();
            process.Close();

            return thumbnailPath;
        }

        // the .metadata of a video: see MediaMetadataService, which holds the rules (and is tested on its own)
        public static VideoMetadata GetMetadata(string videoPath) => Metadata.Get(videoPath);

        // Probing the file the recorder is still writing yields no duration (mp4 has
        // no moov atom yet) or a partial one, so it must wait until the recording stops.
        private static bool IsBeingRecorded(string videoPath) {
            return RecordingService.IsRecording &&
                string.Equals(RecordingService.GetCurrentSession()?.VideoSavePath, videoPath, StringComparison.OrdinalIgnoreCase);
        }

        public static VideoMetadata GetOrCreateMetadata(string videoPath) => Metadata.GetOrCreate(videoPath);

        // screenshots keep their metadata like the videos do (.thumbs/<name>.metadata) but are never probed:
        // an image has no duration or frame rate to read
        public static VideoMetadata GetOrCreateScreenshotMetadata(string imagePath) => Metadata.GetOrCreateScreenshot(imagePath);

        public static void UpdateScreenshotMetadata(string imagePath, ScreenshotInfo info) => Metadata.UpdateScreenshot(imagePath, info);

        // a small jpg next to the metadata, so the library does not decode full size pictures for its grid
        public static string GetOrCreateScreenshotThumbnail(string imagePath) {
            string thumbsDir = Path.Combine(Path.GetDirectoryName(imagePath), ".thumbs/");
            string thumbnailPath = Path.Combine(thumbsDir, Path.GetFileNameWithoutExtension(imagePath) + ".jpg");
            if (File.Exists(thumbnailPath)) return thumbnailPath;
            if (!GuardedSidecar.EnsureDirectory(GetPlaysFolder(), thumbsDir, line => Logger.WriteLine(line))) return thumbnailPath;
            if (!GuardedSidecar.TryResolve(GetPlaysFolder(), thumbnailPath, out _, line => Logger.WriteLine(line))) return thumbnailPath;

            var startInfo = new ProcessStartInfo {
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                FileName = Path.Join(GetFFmpegFolder(), "ffmpeg"),
            };
            foreach (string a in new[] { "-v", "error", "-y", "-i", imagePath, "-vf", "scale=640:-2", "-frames:v", "1", thumbnailPath }) startInfo.ArgumentList.Add(a);
            using var process = Process.Start(startInfo);
            string details = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (!File.Exists(thumbnailPath)) Logger.WriteLine($"Failed to create the thumbnail of {imagePath}, details: {details}");
            return thumbnailPath;
        }

        public static VideoMetadata UpdateMetadata(string videoPath, Action<VideoMetadata> update) => Metadata.Update(videoPath, update);

        // a video and its thumbnail and metadata. Only what is inside the recording folder, with no link on the way
        // to it, is deleted: anything else throws a MediaPathException and nothing is touched
        public static void DeleteVideo(string filePath) {
            DeleteVideo(MediaPathGuard.ResolveFull(GetPlaysFolder(), filePath));
        }

        public static void DeleteVideo(GuardedPath media) {
            MediaDeleter.Delete(media, DiskFileOps.Instance, line => Logger.WriteLine(line));
        }

        static ClipExporter clipExporter;

        // what CreateClips runs: the job of the editing code, the destination is the library's Exports folder, the encoder is
        // the clip settings. Built once; what depends on the settings and on the library folder is asked for at every export
        public static ClipExporter GetClipExporter() {
            lock (listingLock) {
                return clipExporter ??= new ClipExporter(
                    BuildClipExportServices,
                    () => {
                        var clip = SettingsService.Settings.clipSettings;
                        return new ClipEncoderPreference(clip.reEncode, clip.renderCodec, clip.renderHardware, clip.renderQuality, clip.renderCustomFps);
                    },
                    (finalPath, sourcePath) => {
                        string libraryRoot = Path.GetFullPath(GetPlaysFolder()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        string relative = Path.GetRelativePath(libraryRoot, sourcePath).Replace('\\', '/');
                        string rootName = Path.GetFileName(libraryRoot);
                        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                        var source = GetLibraryFacade().Store.Items.FirstOrDefault(item =>
                            item.RootId == LibraryIndexer.MainRootId && string.Equals(item.Rel, relative, comparison));
                        string game = source?.Game ?? MediaKinds.GameOf(relative, rootName);
                        AnnotateEditedClip(finalPath, Path.GetFileName(sourcePath), game);
                    },
                    log: line => Logger.WriteLine(line));
            }
        }

        // the sidecar of a clip made by an export: where it came from (the file name only) and the game of its source
        static void AnnotateEditedClip(string finalPath, string parentFileName, string game, string title = null) {
            UpdateMetadata(finalPath, metadata => {
                metadata.title = title;
                metadata.parentFile = parentFileName;
                metadata.source = ClipExporter.SourceKind;
                if (game != null) metadata.game = GameNames.Sanitize(game);
            });
        }

        static ExportCoordinator exportCoordinator;
        static ExportMessages exportMessages;

        // what the export messages of the interface run (ExportStart, ExportCancel, MediaStreams...): the media is found by its
        // id (the library for a recording, the external resolver for a reference), the job is the one CreateClips uses and the
        // destination is the library's Exports folder (there is no picker of other destinations yet)
        public static ExportMessages GetExportMessages() {
            GetExportCoordinator();
            return exportMessages;
        }

        static ExportCoordinator GetExportCoordinator() {
            lock (listingLock) {
                if (exportCoordinator != null) return exportCoordinator;
                var facade = GetLibraryFacade();
                // the index is read before the first message: the resolver only looks records up, and nothing else may have loaded it yet
                facade.EnsureStoreLoaded();
                var coordinator = new ExportCoordinator(
                    new LibraryExportMediaResolver(facade.Store, GetPlaysFolder, id => facade.ExternalResolver.ResolveVideo(id)),
                    BuildClipExportServices,
                    () => {
                        var clip = SettingsService.Settings.clipSettings;
                        return new ClipEncoderPreference(clip.reEncode, clip.renderCodec, clip.renderHardware, clip.renderQuality, clip.renderCustomFps);
                    },
                    (finalPath, source) => AnnotateEditedClip(finalPath, source.FileName, source.Game, source.Title),
                    progress => exportMessages?.SendProgress(progress),
                    result => exportMessages?.SendResult(result),
                    log: line => Logger.WriteLine(line),
                    // a reference has no metadata of the application next to it
                    trackMap: source => source.External ? null : GetMetadata(source.Path)?.trackMap);
                exportCoordinator = coordinator;
                exportMessages = new ExportMessages(coordinator,
                    (name, json) => WebMessage.SendMessage(JsonSerializer.Serialize(new WebMessage { message = name, data = json })),
                    line => Logger.WriteLine(line),
                    () => RePlays.Classes.Utils.WebServer.MediaBaseUrl);
                // a job in hand is told to stop when the application closes: its working folder is cleaned and nothing half made is published
                AppDomain.CurrentDomain.ProcessExit += (_, _) => coordinator.CancelAll();
                return coordinator;
            }
        }

        static AudioPreviewService audioPreviewService;
        static AudioPreviewMessages audioPreviewMessages;

        // the short audio previews of one track of a media, for the player. Made in a folder of the application (the cache of
        // the configuration folder), apart from the library, the references and the Exports; the interface only asks by media id
        // and track index, and the file is served under the media address of the web server, by the id of the preview
        public static AudioPreviewService GetAudioPreviewService() {
            lock (listingLock) {
                if (audioPreviewService != null) return audioPreviewService;
                var facade = GetLibraryFacade();
                facade.EnsureStoreLoaded();
                var tools = new FfmpegTools(Path.Join(GetFFmpegFolder(), "ffmpeg"), Path.Join(GetFFmpegFolder(), "ffprobe"));
                var store = new AudioPreviewStore(new AudioPreviewStoreOptions {
                    Root = Path.Combine(GetCfgFolder(), "preview-cache"),
                    // never in (or around) the recordings folder or a folder the library only reads
                    Forbidden = () => new[] { GetPlaysFolder() }.Concat(GetLibraryFacade().Store.Roots.Select(root => root.Path)).Where(path => !string.IsNullOrWhiteSpace(path)).ToList(),
                });
                var service = new AudioPreviewService(
                    new LibraryExportMediaResolver(facade.Store, GetPlaysFolder, id => facade.ExternalResolver.ResolveVideo(id)),
                    store,
                    new FfmpegProcessRunner(tools, new ProcessLimits { Timeout = TimeSpan.FromMinutes(2) }),
                    new FfmpegExportProbe(tools, measureVideoSpan: false),
                    log: line => Logger.WriteLine(line));
                // what an earlier run left behind (a crash) goes now; what this run makes goes when the application closes
                service.SweepOrphans();
                AppDomain.CurrentDomain.ProcessExit += (_, _) => {
                    audioPreviewMessages?.CancelAll();
                    service.Shutdown(TimeSpan.FromSeconds(3));
                };
                return audioPreviewService = service;
            }
        }

        public static AudioPreviewMessages GetAudioPreviewMessages() {
            var service = GetAudioPreviewService();
            lock (listingLock) {
                return audioPreviewMessages ??= new AudioPreviewMessages(service,
                    (name, json) => WebMessage.SendMessage(JsonSerializer.Serialize(new WebMessage { message = name, data = json })),
                    () => RePlays.Classes.Utils.WebServer.MediaBaseUrl,
                    line => Logger.WriteLine(line));
            }
        }

        static EditDraftMessages editDraftMessages;

        static MontageProjectStore projectStore;
        static MontageProjectMessages projectMessages;

        // the projects of the editor, kept with the settings
        static MontageProjectStore GetProjectStore() {
            lock (listingLock) return projectStore ??= new MontageProjectStore(() => Path.Combine(GetCfgFolder(), "projects"), log: line => Logger.WriteLine(line));
        }

        public static MontageProjectMessages GetProjectMessages() {
            lock (listingLock) {
                return projectMessages ??= new MontageProjectMessages(GetProjectStore(),
                    (name, json) => WebMessage.SendMessage(JsonSerializer.Serialize(new WebMessage { message = name, data = json })),
                    line => Logger.WriteLine(line),
                    (project, title, reply) => GetExportCoordinator().StartMontage(project, reply, _ => WebMessage.SendMessage(
#if RELEASE && WINDOWS
                        GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy, true)
#else
                        GetAllVideos(WebMessage.videoSortSettings.game, WebMessage.videoSortSettings.sortBy)
#endif
                    ), GetProjectMusic().PathOf(project.Music?.Id), title));
            }
        }

        static MontageMusicFiles projectMusic;

        static MontageMusicFiles GetProjectMusic() {
            lock (listingLock) return projectMusic ??= new MontageMusicFiles(() => Path.Combine(GetCfgFolder(), "projects", "music.list"), log: line => Logger.WriteLine(line));
        }

        // pick: asks the user for a file, null when none was chosen. The page plays the file only where it is itself opened from one
        public static MontageMusicMessages GetProjectMusicMessages(Func<string> pick, bool isRePlaysWebView) =>
            new(GetProjectMusic(), pick, path => isRePlaysWebView ? new Uri(path).AbsoluteUri : null,
                (name, json) => WebMessage.SendMessage(JsonSerializer.Serialize(new WebMessage { message = name, data = json })),
                line => Logger.WriteLine(line));

        // what EditDraftGet and EditDraftSave run: the media is found by its id like the exports do (the index is loaded first),
        // and the draft lives in the .metadata of the recording
        public static EditDraftMessages GetEditDraftMessages() {
            lock (listingLock) {
                if (editDraftMessages != null) return editDraftMessages;
                var facade = GetLibraryFacade();
                facade.EnsureStoreLoaded();
                var service = new EditDraftService(
                    new LibraryExportMediaResolver(facade.Store, GetPlaysFolder, id => facade.ExternalResolver.ResolveVideo(id)),
                    Metadata,
                    log: line => Logger.WriteLine(line),
                    legacyNames: new StoreLegacyNameIndex(facade.Store));
                return editDraftMessages = new EditDraftMessages(service,
                    (name, json) => WebMessage.SendMessage(JsonSerializer.Serialize(new WebMessage { message = name, data = json })),
                    line => Logger.WriteLine(line));
            }
        }

        static ExportJobServices BuildClipExportServices() {
            var tools = new FfmpegTools(Path.Join(GetFFmpegFolder(), "ffmpeg"), Path.Join(GetFFmpegFolder(), "ffprobe"));
            return new ExportJobServices {
                Destinations = new ExportDestinations(GetPlaysFolder(), () => [], () => GetLibraryFacade().Store.Roots),
                Probe = new FfmpegExportProbe(tools),
                SourceProbe = new FfmpegExportProbe(tools, measureVideoSpan: false),
                Runner = new FfmpegProcessRunner(tools),
                // the same policy as the library's own work: a re-encode does not start beside a recording
                ReencodeBlocked = () => (SettingsService.Settings.storageSettings.library?.import?.pauseWhileRecording ?? true) && RecordingService.IsRecording,
            };
        }

        public static void DirectoryCopy(string sourceDirName, string destDirName, bool copySubDirs) {
            // Get the subdirectories for the specified directory.
            DirectoryInfo dir = new DirectoryInfo(sourceDirName);

            if (!dir.Exists) {
                throw new DirectoryNotFoundException(
                    "Source directory does not exist or could not be found: "
                    + sourceDirName);
            }

            DirectoryInfo[] dirs = dir.GetDirectories();

            // If the destination directory doesn't exist, create it.       
            Directory.CreateDirectory(destDirName);

            // Get the files in the directory and copy them to the new location.
            FileInfo[] files = dir.GetFiles();
            foreach (FileInfo file in files) {
                string tempPath = Path.Combine(destDirName, file.Name);
                file.CopyTo(tempPath, true);
            }

            // If copying subdirectories, copy them and their contents to new location.
            if (copySubDirs) {
                foreach (DirectoryInfo subdir in dirs) {
                    string tempPath = Path.Combine(destDirName, subdir.Name);
                    DirectoryCopy(subdir.FullName, tempPath, copySubDirs);
                }
            }
        }

        // the replays that were saved to be cut and never were (the app closed or crashed in between).
        // At startup nothing is recording, so nothing in the staging folder is still needed
        public static void PurgeStaging() {
            try {
                string staging = Path.Combine(GetPlaysFolder(), RePlays.Recorders.LibObsRecorder.StagingFolder);
                if (!Directory.Exists(staging)) return;
                foreach (string file in Directory.GetFiles(staging)) {
                    try {
                        File.Delete(file);
                    }
                    catch (Exception e) {
                        Logger.WriteLine($"Failed to delete staged replay {file} : {e.Message}");
                    }
                }
            }
            catch (Exception e) {
                Logger.WriteLine("Failed to purge the staging folder: " + e.Message);
            }
        }

        public static void PurgeTempVideos() {
            var tempVideos = Directory.GetFiles(GetTempFolder(), "*.mp4*", SearchOption.AllDirectories);

            if (tempVideos.Length == 0) return;

            Logger.WriteLine("Purging temporary video files");

            foreach (string video in tempVideos) {
                try {
                    File.Delete(video);
                }
                catch (Exception e) {
                    Logger.WriteLine(string.Format("Failed to delete video {0} : {1}", video, e));
                }
            }
        }

        public static string EncryptString(string stringToEncrypt, string optionalEntropy = null) {
#if WINDOWS
            return Convert.ToBase64String(
                ProtectedData.Protect(
                    Encoding.UTF8.GetBytes(stringToEncrypt)
                    , optionalEntropy != null ? Encoding.UTF8.GetBytes(optionalEntropy) : null
                    , DataProtectionScope.CurrentUser));
#else
            return stringToEncrypt;
#endif
        }

        public static string DecryptString(string encryptedString, string optionalEntropy = null) {
#if WINDOWS
            return Encoding.UTF8.GetString(
                ProtectedData.Unprotect(
                    Convert.FromBase64String(encryptedString)
                    , optionalEntropy != null ? Encoding.UTF8.GetBytes(optionalEntropy) : null
                    , DataProtectionScope.CurrentUser));
#else
            return encryptedString;
#endif
        }

        public static string GetReadableFileSize(double bytes) {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            while (bytes >= 1024 && order < sizes.Length - 1) {
                order++;
                bytes = bytes / 1024;
            }

            return string.Format("{0:0.##} {1}", bytes, sizes[order]);
        }

        public static string GetAspectRatio(int width, int height) {
            BigInteger gcd = BigInteger.GreatestCommonDivisor(width, height);
            if (gcd == 0)
                return $"0:0";

            int aspectWidth = width / (int)gcd;
            int aspectHeight = height / (int)gcd;
            return $"{aspectWidth}:{aspectHeight}";
        }

        public static bool IsValidAspectRatio(int width, int height) {
            if (width <= 0 || height <= 0)
                return false;

            // standard gaming aspect ratios: 5:4, 4:3, 3:2, 16:10, 16:9, 21:9 variants (64:27, 43:18, 12:5), 32:9
            double[] validRatios = { 5 / 4d, 4 / 3d, 3 / 2d, 16 / 10d, 16 / 9d, 64 / 27d, 43 / 18d, 12 / 5d, 32 / 9d };
            double ratio = width / (double)height;
            // tolerance catches near-standard resolutions (e.g. 1366x768, 1360x768) that don't reduce to an exact ratio
            return validRatios.Any(valid => Math.Abs(ratio - valid) < 0.01);
        }

        public static IEnumerable<(T item, int index)> WithIndex<T>(this IEnumerable<T> source) {
            return source.Select((item, index) => (item, index));
        }

        public static float CalculateStringSimilarity(string path1, string path2) {
            int maxLength = Math.Max(path1.Length, path2.Length);
            int distance = GetDamerauLevenshteinDistance(path1, path2);
            float similarity = 1 - (float)distance / maxLength;

            return similarity;
        }

        public static int GetDamerauLevenshteinDistance(string s, string t) {
            int n = s.Length; // length of s
            int m = t.Length; // length of t

            if (n == 0) {
                return m;
            }

            if (m == 0) {
                return n;
            }

            int[] p = new int[n + 1]; //'previous' cost array, horizontally
            int[] d = new int[n + 1]; // cost array, horizontally

            // indexes into strings s and t
            int i; // iterates through s
            int j; // iterates through t

            for (i = 0; i <= n; i++) {
                p[i] = i;
            }

            for (j = 1; j <= m; j++) {
                char tJ = t[j - 1]; // jth character of t
                d[0] = j;

                for (i = 1; i <= n; i++) {
                    int cost = s[i - 1] == tJ ? 0 : 1; // cost
                    // minimum of cell to the left+1, to the top+1, diagonally left and up +cost                
                    d[i] = Math.Min(Math.Min(d[i - 1] + 1, p[i] + 1), p[i - 1] + cost);
                }

                // copy current distance counts to 'previous row' distance counts
                int[] dPlaceholder = p; //placeholder to assist in swapping p and d
                p = d;
                d = dPlaceholder;
            }

            // our last action in the above loop was to switch d and p, so p now 
            // actually has the most recent cost counts
            return p[n];
        }

        public static string? GetGpuManufacturer() {
#if !WINDOWS
            try {
                ProcessStartInfo psi = new ProcessStartInfo {
                    FileName = "lspci",
                    Arguments = "-nn",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (Process proc = new Process { StartInfo = psi }) {
                    proc.Start();
                    string output = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit();
                    foreach (string line in output.Split('\n')) {
                        if (!line.Contains("VGA", StringComparison.OrdinalIgnoreCase)
                            && !line.Contains("3D controller", StringComparison.OrdinalIgnoreCase)
                            && !line.Contains("Display controller", StringComparison.OrdinalIgnoreCase)) continue;
                        if (line.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return "NVIDIA";
                        if (line.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("ATI", StringComparison.OrdinalIgnoreCase)) return "AMD";
                        if (line.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return "Intel";
                    }
                }
            }
            catch (Exception ex) {
                Logger.WriteLine($"Error detecting GPU type on Linux: {ex.Message}");
            }
            return null;
#else
            try {
                using (var searcher = new ManagementObjectSearcher("SELECT * FROM Win32_VideoController")) {
                    foreach (var obj in searcher.Get()) {
                        string name = obj["Name"]?.ToString() ?? string.Empty;
                        if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) {
                            return "NVIDIA";
                        }
                        else if (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("ATI", StringComparison.OrdinalIgnoreCase)) {
                            return "AMD";
                        }
                        else if (name.Contains("Intel", StringComparison.OrdinalIgnoreCase)) {
                            return "Intel";
                        }
                    }
                }
            }
            catch (Exception ex) {
                Logger.WriteLine($"Error detecting GPU type: {ex.Message}");
            }
            return null;
#endif
        }

        private static int elapsedSeconds;
        private static Timer checkForNvidiaUpdateTimer;

        public static async void DownloadNvidiaAudioSDK() {
            var query = new ObjectQuery("SELECT * FROM Win32_VideoController");
            var searcher = new ManagementObjectSearcher(query);

            // Regex pattern to extract the graphics card version (Example: 3060, 4090 TI, 2070)
            Regex regex = new Regex(@"\b[2-4]0[0-9]0\b");
            string gpuRTX = null;

            // Retrieve and display the graphics card information
            foreach (ManagementObject obj in searcher.Get()) {
                string gpuName = obj["Name"].ToString();
                Logger.WriteLine("Detected GPU: " + gpuName);
                Match match = regex.Match(gpuName);

                if (match.Success) {
                    gpuRTX = match.Value;
                }
            }

            if (gpuRTX == null) {
                WebMessage.DisplayModal(T("You must have an RTX graphics card to use NVIDIA Noise Removal"), T("Warning"), "warning");
                return;
            }

            int versionNumber = int.Parse(gpuRTX[..2]);
            string url;

            switch (versionNumber) {
                case 20:
                    url = "https://international.download.nvidia.com/Windows/broadcast/sdk/AFX/2022-12-22_nvidia_afx_sdk_win_v1.3.0.21_turing.exe";
                    break;
                case 30:
                    url = "https://international.download.nvidia.com/Windows/broadcast/sdk/AFX/2022-12-22_nvidia_afx_sdk_win_v1.3.0.21_ampere.exe";
                    break;
                case 40:
                    url = "https://international.download.nvidia.com/Windows/broadcast/sdk/AFX/2022-12-22_nvidia_afx_sdk_win_v1.3.0.21_ada.exe";
                    break;
                default:
                    WebMessage.DisplayModal(T("You must have an RTX graphics card to use NVIDIA Noise Removal"), T("Warning"), "warning");
                    return;
            }

            string savePath = Path.Join(GetTempFolder(), "nvidia.exe");

            using (HttpClient client = new HttpClient()) {
                using (HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead)) {
                    response.EnsureSuccessStatusCode();

                    long? totalBytes = response.Content.Headers.ContentLength;

                    using (Stream contentStream = await response.Content.ReadAsStreamAsync()) {
                        await ProcessContentStream(contentStream, totalBytes, savePath);
                    }
                }
            }

            WebMessage.DestroyToast("Nvidia");
            Logger.WriteLine("Download completed!");

            ProcessStartInfo startInfo = new ProcessStartInfo(savePath) {
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(startInfo);

            elapsedSeconds = 0;
            checkForNvidiaUpdateTimer = new Timer(1000);
            checkForNvidiaUpdateTimer.Elapsed += TimerElapsed;
            checkForNvidiaUpdateTimer.AutoReset = true;
            checkForNvidiaUpdateTimer.Start();
        }

        private static void TimerElapsed(object sender, ElapsedEventArgs e) {
            elapsedSeconds++;

            LibObsRecorder activeRecorder = (LibObsRecorder)RecordingService.ActiveRecorder;
            if (activeRecorder.HasNvidiaAudioSDK()) {
                checkForNvidiaUpdateTimer.Stop();
                WebMessage.SendMessage(GetUserSettings());
            }

            const int maxSeconds = 600;
            if (elapsedSeconds >= maxSeconds) {
                checkForNvidiaUpdateTimer.Stop();
            }
        }

        public static string GetGitSHA1Hash(string filePath) {
            var hash = "";
            try {
                using var sha1 = SHA1.Create();
                using var stream = File.OpenRead(filePath);
                byte[] contentBytes = Encoding.ASCII.GetBytes($"blob {stream.Length}\0");
                sha1.TransformBlock(contentBytes, 0, contentBytes.Length, contentBytes, 0);

                byte[] fileBytes = new byte[4096];
                int bytesRead;
                while ((bytesRead = stream.Read(fileBytes, 0, fileBytes.Length)) > 0) {
                    sha1.TransformBlock(fileBytes, 0, bytesRead, fileBytes, 0);
                }
                sha1.TransformFinalBlock(fileBytes, 0, 0);
                hash = BitConverter.ToString(sha1.Hash).Replace("-", "").ToLower();
            }
            catch (Exception ex) {
                Logger.WriteLine($"Error retrieving sha1 file hash: {ex.Message}");
            }
            return hash;
        }

        static async Task ProcessContentStream(Stream contentStream, long? totalBytes, string savePath) {
            long totalDownloaded = 0;
            byte[] buffer = new byte[8192];
            int bytesRead;

            using (FileStream fileStream = new FileStream(savePath, FileMode.Create, FileAccess.Write, FileShare.None, 8192, true)) {
                while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length)) > 0) {
                    await fileStream.WriteAsync(buffer, 0, bytesRead);
                    totalDownloaded += bytesRead;

                    if (totalBytes.HasValue) {
                        int progressPercentage = (int)((totalDownloaded * 100) / totalBytes.Value);
                        WebMessage.DisplayToast("Nvidia", "Nvidia Audio SDK", T("Downloading"), "none", progressPercentage, 100);
                    }
                }
            }
        }
    }
}
