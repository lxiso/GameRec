using RePlays.Capture;
using RePlays.Library;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Editing {
    // what the interface asked for: values only. The media is an id the host resolves, the track is an index among the audio
    // streams, the start is a time in seconds. There is no field for a path, a name, a format or a length
    public sealed record AudioPreviewRequest(string MediaId, int TrackIndex, double StartSec);

    // the answer. Code is null on success and one of AudioPreviewCodes otherwise; PreviewId names the file in the cache (the
    // address is made from it by the host, never a path). Reused: no new run was needed (it was ready, or one was running)
    public sealed record AudioPreviewOutcome(bool Ok, string Code, string PreviewId = null, double StartSec = 0, double DurationSec = 0, bool Reused = false);

    // stable words, never the text of a tool or of an exception
    public static class AudioPreviewCodes {
        public const string InvalidRequest = "invalid_request";
        public const string DuplicateRequest = "duplicate_request";
        public const string UnknownMedia = "unknown_media";
        public const string UnknownTrack = "unknown_track";
        public const string UnreadableSource = "unreadable_source";
        public const string TooManyPreviews = "too_many_previews";
        public const string CacheUnavailable = "cache_unavailable";
        public const string ProcessFailed = "process_failed";
        public const string ProcessTimedOut = "process_timed_out";
        public const string VerificationRejected = "verification_rejected";
        public const string ShuttingDown = "shutting_down";
        public const string Cancelled = "cancelled";
        public const string Unexpected = "unexpected";
    }

    public sealed record AudioPreviewLimits {
        // a preview is a window of the track, never the whole of it
        public double MaxSeconds { get; init; } = 60;
        // the start is a time of a recording: past this it is not one
        public double MaxStartSec { get; init; } = 48 * 3600;
        public int MaxTrackIndex { get; init; } = ExportCoordinator.MaxTracks - 1;
        // ready previews kept, and the bytes they may take together; a preview that does not fit in MaxEntryBytes is refused
        public int MaxEntries { get; init; } = 8;
        public long MaxTotalBytes { get; init; } = 48L * 1024 * 1024;
        public long MaxEntryBytes { get; init; } = 12L * 1024 * 1024;
        // previews being made (running or waiting) and how many of them run at once
        public int MaxPending { get; init; } = 4;
        public int MaxConcurrent { get; init; } = 2;
        // the whole of one preview, from the first look at it to the file: past this it is told as timed out
        public TimeSpan RunTimeout { get; init; } = TimeSpan.FromMinutes(2);
        // a ready preview not used for this long is removed
        public TimeSpan Ttl { get; init; } = TimeSpan.FromMinutes(20);
        // a file of the cache that no preview holds (a crash, a delete that was refused) goes after this
        public TimeSpan OrphanAge { get; init; } = TimeSpan.FromMinutes(10);
        // how often the lazy sweep of orphans runs
        public TimeSpan SweepEvery { get; init; } = TimeSpan.FromMinutes(5);
    }

    // The ffmpeg arguments of a preview, as a list (no shell). One audio stream, no picture, no subtitles or data, two channels
    // of AAC at a modest rate, the length and the size bounded by the tool itself and written where the host says
    public static class AudioPreviewArgs {
        public static IReadOnlyList<string> Build(string source, string output, int track, double startSec, double lengthSec, long maxBytes) {
            if (!ExportArgs.SafePath(source) || !ExportArgs.SafePath(output)) throw new ArgumentException("not an absolute path");
            if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("the output is the source");
            if (track < 0 || !double.IsFinite(startSec) || startSec < 0 || !double.IsFinite(lengthSec) || lengthSec <= 0 || maxBytes <= 0) throw new ArgumentException("out of range");
            return [
                "-v", "error", "-hide_banner", "-nostdin", "-n", "-progress", "pipe:1", "-nostats",
                "-ss", N(startSec), "-i", source, "-t", N(lengthSec),
                "-map", $"0:a:{track.ToString(CultureInfo.InvariantCulture)}", "-vn", "-sn", "-dn",
                "-ac", "2", "-c:a", "aac", "-b:a", "128k",
                "-fs", maxBytes.ToString(CultureInfo.InvariantCulture),
                "-movflags", "+faststart",
                output,
            ];
        }

        static string N(double seconds) => seconds.ToString("0.###", CultureInfo.InvariantCulture);
    }

    // Makes, keeps and forgets the short audio previews of one track of a media, for the player (the browser cannot choose a
    // track of a video). It is the one place that knows how a request becomes a file:
    //
    //  - the media is found from its id by the same resolver the exports use; a reference outside the library is only read,
    //    and everything written goes to the cache folder (AudioPreviewStore), never beside the media and never into the Exports;
    //  - the track is checked against what ffprobe measures, the window is at most MaxSeconds from the (whole second) start;
    //  - the same media, track, window and file (size and time) share one preview: a second request while it is made waits for
    //    the same run, one after it is ready gets the same file;
    //  - at most MaxPending are made at a time (MaxConcurrent of them running), MaxEntries/MaxTotalBytes are kept and the least
    //    recently used goes first; nothing that is being made is ever taken away;
    //  - a caller that stops waiting (its token) leaves; when the last one leaves the run is cancelled, the process killed and its
    //    file removed.
    //
    // What the caller sees is a code (AudioPreviewCodes); the text of a tool and of an exception only reach the log, with the
    // correlation id of the request
    public sealed class AudioPreviewService {
        readonly IExportMediaResolver media;
        readonly AudioPreviewStore store;
        readonly IProcessRunner runner;
        readonly IExportProbe probe;
        readonly AudioPreviewLimits limits;
        readonly Func<DateTime> now;
        readonly IPathInspector inspector;
        readonly Action<string> log;
        readonly SemaphoreSlim slots;

        readonly object gate = new();
        readonly Dictionary<string, Entry> byKey = [];
        readonly Dictionary<string, Entry> byId = [];
        bool closed;
        DateTime lastSweep = DateTime.MinValue;

        sealed class Entry {
            public string Key;
            public string Id;
            public string Path;
            public long Bytes;
            public double StartSec;
            public double DurationSec;
            public DateTime LastUsedUtc;
            public bool Ready;
            public bool Removed;
            public int Waiters;
            public Task<AudioPreviewOutcome> Run = Task.FromResult<AudioPreviewOutcome>(null);
            public CancellationTokenSource Cts = new();
        }

        public AudioPreviewService(IExportMediaResolver media, AudioPreviewStore store, IProcessRunner runner, IExportProbe probe,
            AudioPreviewLimits limits = null, Func<DateTime> now = null, IPathInspector inspector = null, Action<string> log = null) {
            this.media = media ?? throw new ArgumentNullException(nameof(media));
            this.store = store ?? throw new ArgumentNullException(nameof(store));
            this.runner = runner ?? throw new ArgumentNullException(nameof(runner));
            this.probe = probe ?? throw new ArgumentNullException(nameof(probe));
            this.limits = limits ?? new AudioPreviewLimits();
            this.now = now ?? (() => DateTime.UtcNow);
            this.inspector = inspector ?? DiskPathInspector.Instance;
            this.log = log ?? (_ => { });
            slots = new SemaphoreSlim(Math.Max(1, this.limits.MaxConcurrent));
        }

        public int Ready {
            get {
                lock (gate) return byKey.Values.Count(e => e.Ready);
            }
        }

        public int Pending {
            get {
                lock (gate) return byKey.Values.Count(e => !e.Ready);
            }
        }

        public long TotalBytes {
            get {
                lock (gate) return byKey.Values.Where(e => e.Ready).Sum(e => e.Bytes);
            }
        }

        static AudioPreviewOutcome Fail(string code) => new(false, code);

        // The preview of one track. correlation is only for the log. Never throws for a failure of the work: it answers with a code
        public async Task<AudioPreviewOutcome> PrepareAsync(AudioPreviewRequest request, string correlation, CancellationToken cancel = default) {
            string tag = string.IsNullOrEmpty(correlation) ? "-" : correlation;
            if (request == null || request.TrackIndex < 0 || request.TrackIndex > limits.MaxTrackIndex
                || !double.IsFinite(request.StartSec) || request.StartSec < 0 || request.StartSec > limits.MaxStartSec) {
                log($"AudioPreview [{tag}]: request turned down");
                return Fail(AudioPreviewCodes.InvalidRequest);
            }
            double start = Math.Floor(request.StartSec);

            ExportMedia source;
            try {
                source = media.Resolve(request.MediaId);
            }
            catch (Exception e) {
                log($"AudioPreview [{tag}]: the media could not be resolved: {e.GetType().Name}: {e.Message}");
                source = null;
            }
            if (source == null) {
                log($"AudioPreview [{tag}]: no such media, or its file is not there");
                return Fail(AudioPreviewCodes.UnknownMedia);
            }
            // the same rules the exports apply to the path the host resolved: an absolute plain file, not inside a working folder
            if (!ExportJob.TrustedSource(source.Path, inspector, out string why)) {
                log($"AudioPreview [{tag}]: the source is not trusted ({why})");
                return Fail(AudioPreviewCodes.UnknownMedia);
            }
            string key;
            try {
                var info = new FileInfo(source.Path);
                key = string.Join("|", source.Id, request.TrackIndex.ToString(CultureInfo.InvariantCulture), start.ToString("0", CultureInfo.InvariantCulture),
                    info.Length.ToString(CultureInfo.InvariantCulture), info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                log($"AudioPreview [{tag}]: the source could not be read: {e.GetType().Name}");
                return Fail(AudioPreviewCodes.UnknownMedia);
            }

            Maintain();

            Entry entry;
            bool started = false;
            AudioPreviewOutcome ready = null;
            lock (gate) {
                if (closed) return Fail(AudioPreviewCodes.ShuttingDown);
                if (byKey.TryGetValue(key, out entry) && entry.Ready && inspector.Inspect(entry.Path) != PathEntryKind.File) {
                    // the file was taken away from under us: forget it and make it again
                    RemoveLocked(entry);
                    entry = null;
                }
                if (entry != null && entry.Ready) {
                    entry.LastUsedUtc = now();
                    ready = new AudioPreviewOutcome(true, null, entry.Id, entry.StartSec, entry.DurationSec, Reused: true);
                }
                else if (entry != null) {
                    entry.Waiters++;
                }
                else {
                    if (byKey.Values.Count(e => !e.Ready) >= limits.MaxPending) return Fail(AudioPreviewCodes.TooManyPreviews);
                    entry = new Entry { Key = key, Id = AudioPreviewStore.NewId(), Waiters = 1, LastUsedUtc = now() };
                    byKey[key] = entry;
                    started = true;
                    // under the lock: a request that joins finds the run, never an entry without one
                    var run = entry;
                    run.Run = Task.Run(() => RunAsync(run, source, request.TrackIndex, start, tag));
                }
            }
            if (ready != null) return ready;

            try {
                var outcome = await entry.Run.WaitAsync(cancel).ConfigureAwait(false);
                return started ? outcome : outcome with { Reused = outcome.Ok };
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
                Leave(entry);
                return Fail(AudioPreviewCodes.Cancelled);
            }
        }

        // a caller stops waiting. The last one to leave a run that is not done takes the run down with it
        void Leave(Entry entry) {
            bool cancelRun = false;
            lock (gate) {
                if (entry.Ready || entry.Removed) return;
                entry.Waiters--;
                if (entry.Waiters <= 0) {
                    // out of the table first: a new request for the same preview makes a new run, it does not join a dying one
                    RemoveLocked(entry);
                    cancelRun = true;
                }
            }
            if (cancelRun) CancelEntry(entry);
        }

        // Cts.Cancel() runs the continuations of the token inline: never under the lock
        static void CancelEntry(Entry entry) {
            try {
                entry.Cts.Cancel();
            }
            catch (ObjectDisposedException) {
                // the run ended first
            }
        }

        // under the lock. The table forgets the entry; its files are removed by whoever calls DeleteFiles (outside the lock)
        void RemoveLocked(Entry entry) {
            entry.Removed = true;
            if (byKey.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry)) byKey.Remove(entry.Key);
            byId.Remove(entry.Id);
        }

        void DeleteFiles(Entry entry, string tag) {
            try {
                if (!store.Delete(entry.Id)) log($"AudioPreview [{tag}]: a file of the cache could not be removed now; the sweep will do it");
            }
            catch (Exception e) {
                log($"AudioPreview [{tag}]: could not remove a file of the cache: {e.GetType().Name}");
            }
        }

        async Task<AudioPreviewOutcome> RunAsync(Entry entry, ExportMedia source, int track, double start, string tag) {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(entry.Cts.Token);
            linked.CancelAfter(limits.RunTimeout);
            var token = linked.Token;
            bool slotTaken = false;
            AudioPreviewOutcome outcome;
            try {
                await slots.WaitAsync(token).ConfigureAwait(false);
                slotTaken = true;
                outcome = await MakeAsync(entry, source, track, start, tag, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                // a caller that left (or the end of the application) or the limit of time
                outcome = Fail(entry.Cts.IsCancellationRequested ? AudioPreviewCodes.Cancelled : AudioPreviewCodes.ProcessTimedOut);
                if (outcome.Code == AudioPreviewCodes.ProcessTimedOut) log($"AudioPreview [{tag}]: timed out");
            }
            catch (Exception e) {
                log($"AudioPreview [{tag}]: {e.GetType().Name}: {e.Message}");
                outcome = Fail(AudioPreviewCodes.Unexpected);
            }
            finally {
                if (slotTaken) slots.Release();
            }

            if (!outcome.Ok) {
                lock (gate) RemoveLocked(entry);
                DeleteFiles(entry, tag);
            }
            else {
                List<Entry> evicted;
                bool keep;
                lock (gate) {
                    keep = !closed && !entry.Removed;
                    if (keep) {
                        entry.Ready = true;
                        entry.LastUsedUtc = now();
                        byId[entry.Id] = entry;
                    }
                    evicted = keep ? TrimLocked(entry) : [];
                }
                foreach (var old in evicted) DeleteFiles(old, tag);
                if (!keep) {
                    // the last caller left (or the application closed) after the file was made: it is not kept
                    DeleteFiles(entry, tag);
                    outcome = Fail(AudioPreviewCodes.Cancelled);
                }
            }
            entry.Cts.Dispose();
            return outcome;
        }

        async Task<AudioPreviewOutcome> MakeAsync(Entry entry, ExportMedia source, int track, double start, string tag, CancellationToken cancel) {
            var sourceProbe = await probe.ProbeAsync(source.Path, cancel).ConfigureAwait(false);
            if (sourceProbe == null || !sourceProbe.Ok) {
                log($"AudioPreview [{tag}]: unreadable source: {sourceProbe?.Error}");
                return Fail(AudioPreviewCodes.UnreadableSource);
            }
            var stream = (sourceProbe.AudioStreams ?? []).FirstOrDefault(a => a.Index == track);
            if (stream == null) {
                log($"AudioPreview [{tag}]: no audio track {track}");
                return Fail(AudioPreviewCodes.UnknownTrack);
            }
            double total = sourceProbe.FormatDuration > 0 ? sourceProbe.FormatDuration : stream.DurationSec ?? 0;
            if (!double.IsFinite(total) || total <= 0 || start >= total) {
                log($"AudioPreview [{tag}]: the start {start} is past the end ({total})");
                return Fail(AudioPreviewCodes.InvalidRequest);
            }
            double length = Math.Min(limits.MaxSeconds, total - start);
            if (length < 0.05) return Fail(AudioPreviewCodes.InvalidRequest);

            // nothing is created before the folder is proven ours and apart from the library, the references and this media
            if (!store.TryEnsureRoot([Path.GetDirectoryName(source.Path)], out string rootWhy)) {
                log($"AudioPreview [{tag}]: the cache folder is not usable: {rootWhy}");
                return Fail(AudioPreviewCodes.CacheUnavailable);
            }

            IReadOnlyList<string> args;
            try {
                args = AudioPreviewArgs.Build(source.Path, store.TempPath(entry.Id), track, start, length, limits.MaxEntryBytes);
            }
            catch (ArgumentException e) {
                log($"AudioPreview [{tag}]: arguments rejected: {e.Message}");
                return Fail(AudioPreviewCodes.Unexpected);
            }
            cancel.ThrowIfCancellationRequested();

            var run = await runner.RunAsync(args, _ => { }, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (run.TimedOut) return Fail(AudioPreviewCodes.ProcessTimedOut);
            if (run.ExitCode != 0) {
                log($"AudioPreview [{tag}]: the tool ended with {run.ExitCode}: {Tail(run.StdErr)}");
                return Fail(AudioPreviewCodes.ProcessFailed);
            }

            string temp = store.TempPath(entry.Id);
            if (inspector.Inspect(temp) != PathEntryKind.File) {
                log($"AudioPreview [{tag}]: the tool made no file");
                return Fail(AudioPreviewCodes.VerificationRejected);
            }
            var output = await probe.ProbeAsync(temp, cancel).ConfigureAwait(false);
            if (output == null || !output.Ok || output.HasVideo || (output.AudioStreams?.Count ?? 0) != 1
                || !(output.FormatDuration > 0.02) || output.FormatDuration > length + 2) {
                log($"AudioPreview [{tag}]: the output was not accepted");
                return Fail(AudioPreviewCodes.VerificationRejected);
            }
            cancel.ThrowIfCancellationRequested();

            long? bytes = store.Commit(entry.Id, limits.MaxEntryBytes);
            if (bytes == null) {
                log($"AudioPreview [{tag}]: the file could not be put in place or is out of bounds");
                return Fail(AudioPreviewCodes.VerificationRejected);
            }
            string final = store.FinalPath(entry.Id);
            lock (gate) {
                entry.Path = final;
                entry.Bytes = bytes.Value;
                entry.StartSec = start;
                entry.DurationSec = Math.Min(length, output.FormatDuration);
            }
            return new AudioPreviewOutcome(true, null, entry.Id, start, entry.DurationSec);
        }

        static string Tail(string text) {
            if (string.IsNullOrWhiteSpace(text)) return "";
            text = text.Trim();
            return text.Length <= 300 ? text : text[^300..];
        }

        // the entry just made is `keep`: the others go (oldest use first) while there are too many or too many bytes. Returns
        // what to delete outside the lock. Only ready entries are candidates: a preview being made is never taken away
        List<Entry> TrimLocked(Entry keep) {
            var removed = new List<Entry>();
            DateTime cutoff = now() - limits.Ttl;
            foreach (var old in byKey.Values.Where(e => e.Ready && !ReferenceEquals(e, keep) && e.LastUsedUtc < cutoff).ToList()) {
                RemoveLocked(old);
                removed.Add(old);
            }
            while (true) {
                var ready = byKey.Values.Where(e => e.Ready).ToList();
                if (ready.Count <= limits.MaxEntries && ready.Sum(e => e.Bytes) <= limits.MaxTotalBytes) break;
                var oldest = ready.Where(e => !ReferenceEquals(e, keep)).OrderBy(e => e.LastUsedUtc).FirstOrDefault();
                if (oldest == null) break;
                RemoveLocked(oldest);
                removed.Add(oldest);
            }
            return removed;
        }

        // before a request: previews not used for Ttl go, and now and then the folder is swept of what no preview holds
        public void Maintain() {
            List<Entry> expired = [];
            bool sweep = false;
            lock (gate) {
                if (closed) return;
                DateTime cutoff = now() - limits.Ttl;
                foreach (var old in byKey.Values.Where(e => e.Ready && e.LastUsedUtc < cutoff).ToList()) {
                    RemoveLocked(old);
                    expired.Add(old);
                }
                DateTime at = now();
                if (at - lastSweep >= limits.SweepEvery) {
                    lastSweep = at;
                    sweep = true;
                }
            }
            foreach (var old in expired) DeleteFiles(old, "-");
            if (sweep) SweepOrphans();
        }

        // removes the files of the cache that no preview holds and that are old enough; never in a folder that is not ours
        public PreviewSweepResult SweepOrphans() {
            try {
                var result = store.Sweep(IsLive, limits.OrphanAge);
                if (result.Removed > 0) log($"AudioPreview: {result.Removed} old file(s) removed from the cache");
                foreach (string error in result.Errors) log("AudioPreview: sweep: " + error);
                return result;
            }
            catch (Exception e) {
                log($"AudioPreview: the sweep failed: {e.GetType().Name}: {e.Message}");
                return new PreviewSweepResult(0, 0, []);
            }
        }

        bool IsLive(string id) {
            lock (gate) return byKey.Values.Any(e => string.Equals(e.Id, id, StringComparison.Ordinal));
        }

        // the file of a ready preview, for the server that serves it: by id only. A file that is not ready, was forgotten or is
        // gone is not served. Counts as a use
        public string ResolveFile(string previewId) {
            if (!AudioPreviewNames.IsId(previewId)) return null;
            lock (gate) {
                if (!byId.TryGetValue(previewId, out var entry) || !entry.Ready) return null;
                if (inspector.Inspect(entry.Path) != PathEntryKind.File) return null;
                entry.LastUsedUtc = now();
                return entry.Path;
            }
        }

        // the application is closing: nothing new, what runs is stopped, and every preview made is removed
        public void Shutdown(TimeSpan wait) {
            List<Entry> all;
            lock (gate) {
                closed = true;
                all = byKey.Values.ToList();
            }
            foreach (var entry in all) CancelEntry(entry);
            try {
                Task.WhenAll(all.Select(e => e.Run)).Wait(wait);
            }
            catch (Exception) {
                // a run that ended in a failure or a cancel: its own handler cleaned up
            }
            lock (gate) {
                foreach (var entry in all) RemoveLocked(entry);
            }
            foreach (var entry in all) DeleteFiles(entry, "-");
        }

        // waits for the runs in hand, up to the limit
        public async Task<bool> WhenIdleAsync(TimeSpan limit) {
            List<Task> running;
            lock (gate) running = byKey.Values.Where(e => !e.Run.IsCompleted).Select(e => (Task)e.Run).ToList();
            try {
                await Task.WhenAll(running).WaitAsync(limit).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException) {
                return false;
            }
        }
    }
}
