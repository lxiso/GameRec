using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Library {
    // what the host hands in: the real ffprobe-backed import, the real settings, the real recorder. The tests hand in fakes
    public sealed class WatchServiceOptions {
        public JsonJournalStore Store { get; set; }
        public ImportService Import { get; set; }
        // opens the library (loads the store, brings the recordings folder in line) before the first scan
        public Action Prepare { get; set; }
        public Func<LibrarySettings> ReadSettings { get; set; }
        public Func<Action<LibrarySettings>, bool> UpdateSettings { get; set; }
        public Func<string> LibraryFolder { get; set; }
        // folders of the application itself (the configuration): not to be watched
        public Func<IEnumerable<string>> ReservedFolders { get; set; } = () => [];
        public Func<bool> IsRecording { get; set; } = () => false;
        public Func<string, bool> IsBeingRecorded { get; set; } = _ => false;
        // the library's own list is told that something changed on the disk (the next query reads it again)
        public Action LibraryChanged { get; set; }
        public Action<string, string> Send { get; set; } = (_, _) => { };
        public Action<string> Log { get; set; } = _ => { };
        // the dialog that chooses a folder (null where there is none)
        public Func<string> PickFolder { get; set; }
        // items that went out of the library with their folder (what the host made for them, the pictures, goes too)
        public Action<IReadOnlyList<string>> ItemsForgotten { get; set; }
        public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;
        public IRootProbe Probe { get; set; } = DiskRootProbe.Instance;
        public IImportFiles Files { get; set; } = DiskImportFiles.Instance;
        public IPathInspector Inspector { get; set; } = DiskPathInspector.Instance;
        public IFolderWatcherFactory Watchers { get; set; } = FileSystemFolderWatcherFactory.Instance;
        public WatchTimings Timings { get; set; } = new();
        public WatchedServices ImporterTuning { get; set; }
    }

    // the folders outside the library, as one piece for the host: registry, reconciler, importer, scheduler and the messages,
    // wired to the settings, the recorder and the interface. The library does not start it by itself: the host calls Start
    public sealed class WatchService : IDisposable {
        readonly WatchServiceOptions o;
        long lastRevision = -1;

        public RootRegistry Registry { get; }
        public ExternalReconciler Reconciler { get; }
        public WatchedImporter Importer { get; }
        public WatchScheduler Scheduler { get; }
        public WatchCoordinator Coordinator { get; }

        public WatchService(WatchServiceOptions options) {
            o = options ?? throw new ArgumentNullException(nameof(options));
            if (o.Store == null || o.Import == null || o.ReadSettings == null || o.UpdateSettings == null) throw new ArgumentException("the store, the import and the settings are needed");
            Registry = new RootRegistry(o.Store, new RootRegistryServices {
                Inspector = o.Inspector,
                LibraryFolder = o.LibraryFolder,
                ReservedFolders = o.ReservedFolders,
                Clock = o.Clock,
            });
            Reconciler = new ExternalReconciler(o.Store, new ExternalReconcilerServices { Probe = o.Probe, Files = o.Files, Clock = o.Clock, Log = o.Log });
            var tuning = o.ImporterTuning ?? new WatchedServices();
            tuning.Files = o.Files;
            tuning.Clock = o.Clock;
            tuning.IsRecording = o.IsRecording;
            tuning.IsBeingRecorded = o.IsBeingRecorded;
            tuning.Settings = () => ImportSettingsNow();
            tuning.Log = o.Log;
            tuning.Retries ??= new WatchRetryStore(o.Store.FolderPath, o.Store.Files, o.Clock, o.Log);
            Importer = new WatchedImporter(o.Store, o.Import, tuning);
            Scheduler = new WatchScheduler(new WatchSchedulerServices {
                Store = o.Store,
                Registry = Registry,
                Reconciler = Reconciler,
                Importer = Importer,
                Watchers = o.Watchers,
                Config = ConfigNow,
                IsRecording = o.IsRecording,
                Clock = o.Clock,
                Prepare = o.Prepare,
                Log = o.Log,
                OnChanged = Changed,
                Timings = o.Timings,
            });
            // a manual relink takes the turn of the scheduler, so that a scan does not write the old place back
            o.Import.Exclusive = work => Scheduler.Exclusive(work);
            o.Import.ExclusiveTurn = work => Scheduler.Exclusive(() => { work(); return true; });
            Coordinator = new WatchCoordinator(Scheduler, Registry, o.ReadSettings, o.UpdateSettings, o.Send, o.Log, o.PickFolder) { ItemsForgotten = o.ItemsForgotten };
        }

        // true only while the scheduler is running: this is what the interface is told about the monitoring
        public bool IsFunctional => Scheduler.IsFunctional;

        public void Start() => Scheduler.Start();

        public void Reconfigure() => Scheduler.Reconfigure();

        public bool Stop(TimeSpan wait) => Scheduler.Stop(wait);

        public void Dispose() => Scheduler.Dispose();

        ImportSettings ImportSettingsNow() => o.ReadSettings()?.import ?? new ImportSettings();

        WatchConfig ConfigNow() {
            var library = o.ReadSettings() ?? new LibrarySettings();
            return new WatchConfig {
                Roots = (library.roots ?? new List<LibraryRootSetting>()).ToList(),
                IntervalMinutes = library.watchIntervalMinutes,
                PauseWhileRecording = library.import?.pauseWhileRecording ?? true,
            };
        }

        // the scheduler says something changed (at most once a second): the list reads the disk again, and the interface
        // is told of the state of the folders and, when items changed, that the list is out of date
        void Changed(bool items) {
            if (items) o.LibraryChanged?.Invoke();
            Coordinator.SendState(null);
            long revision = o.Store.Revision;
            if (items && revision != lastRevision) {
                lastRevision = revision;
                try {
                    o.Send("LibraryChanged", LibraryService.Serialize(new { revision }));
                }
                catch (Exception e) {
                    o.Log($"LibraryChanged: could not be sent: {e.Message}");
                }
            }
        }
    }
}