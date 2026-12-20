using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RePlays.Library {
    // a video found in a watched folder that is not in the library yet (New), or that is there with another size or date (Changed).
    // Nothing is read from it until it has stopped changing
    public sealed class WatchCandidate {
        public string RootId { get; set; }
        public string Rel { get; set; }
        public string Path { get; set; }
        public long Size { get; set; }
        public DateTime MtimeUtc { get; set; }
        public int StableSeconds { get; set; } = 5;
        // set when the library has an item at this path: what to do with it depends on what the file is now
        public string ChangedItemId { get; set; }
    }

    public enum StabilityEvent { Stable, Gone, Unreadable }

    public sealed class StabilityReport {
        public StabilityEvent Event { get; set; }
        public WatchCandidate Candidate { get; set; }
    }

    // "wait for the file to finish being written", as a state machine with the clock and the disk handed in. A file is stable
    // when two readings of its size and date, at least stableSeconds apart, are the same and it can be opened for reading.
    // Opening it is one more sign, not a guarantee: whether a recorder locks the file it writes depends on the recorder.
    //
    //   Seen/Stabilizing --(same size and date, a second reading late enough, opens)--> Stable
    //          |  changed: the reading starts again          |  gone: dropped, nothing was written anywhere
    //          '--- cannot be opened too many times --> Unreadable
    public sealed class FileStabilizer {
        public const int MaxTracked = 5000;
        public const int MaxUnreadable = 5;

        sealed class Entry {
            public WatchCandidate Candidate;
            public long Size;
            public DateTime MtimeUtc;
            // when Size and MtimeUtc were read
            public DateTime ReadAtUtc;
            public int Unreadable;
        }

        readonly IImportFiles files;
        readonly Func<DateTime> clock;
        readonly Func<string, bool> isBeingRecorded;
        readonly Dictionary<string, Entry> entries = new(ImportPaths.Comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        public FileStabilizer(IImportFiles files, Func<DateTime> clock, Func<string, bool> isBeingRecorded = null) {
            this.files = files;
            this.clock = clock;
            this.isBeingRecorded = isBeingRecorded ?? (_ => false);
        }

        public int Count => entries.Count;
        public bool IsTracking(string path) => entries.ContainsKey(path);

        // a reading from a scan: the first of a file, or one that says it changed since the last (the count starts again)
        public bool Observe(WatchCandidate candidate) {
            var now = clock();
            if (entries.TryGetValue(candidate.Path, out var entry)) {
                entry.Candidate = candidate;
                if (entry.Size != candidate.Size || entry.MtimeUtc != candidate.MtimeUtc) Restart(entry, candidate.Size, candidate.MtimeUtc, now);
                return true;
            }
            if (entries.Count >= MaxTracked) return false;
            entries[candidate.Path] = new Entry { Candidate = candidate, Size = candidate.Size, MtimeUtc = candidate.MtimeUtc, ReadAtUtc = now };
            return true;
        }

        public void Forget(string path) => entries.Remove(path);

        // everything that was waiting in one folder (it stopped being watched, or it went away)
        public int ForgetRoot(string rootId) {
            var paths = entries.Where(e => e.Value.Candidate.RootId == rootId).Select(e => e.Key).ToList();
            foreach (string path in paths) entries.Remove(path);
            return paths.Count;
        }

        static void Restart(Entry entry, long size, DateTime mtimeUtc, DateTime now) {
            entry.Size = size;
            entry.MtimeUtc = mtimeUtc;
            entry.ReadAtUtc = now;
            entry.Unreadable = 0;
        }

        // the second readings that are due. What is not due is not looked at: nothing is read while the first reading is young
        public List<StabilityReport> Poll() {
            var now = clock();
            var reports = new List<StabilityReport>();
            foreach (var entry in entries.Values.OrderBy(e => e.ReadAtUtc).ToList()) {
                if (now - entry.ReadAtUtc < TimeSpan.FromSeconds(entry.Candidate.StableSeconds)) continue;
                var stat = files.Stat(entry.Candidate.Path);
                if (stat.Kind == ImportEntryKind.Missing || stat.Kind == ImportEntryKind.Directory || stat.Kind == ImportEntryKind.Link) {
                    entries.Remove(entry.Candidate.Path);
                    reports.Add(new StabilityReport { Event = StabilityEvent.Gone, Candidate = entry.Candidate });
                    continue;
                }
                if (stat.Kind != ImportEntryKind.File) {
                    // it cannot be looked at now: the same as one that cannot be opened
                    CountUnreadable(entry, now, reports);
                    continue;
                }
                if (stat.Size != entry.Size || stat.MtimeUtc != entry.MtimeUtc) {
                    Restart(entry, stat.Size, stat.MtimeUtc, now);
                    continue;
                }
                // nothing to wait for in a file with nothing in it: it is a file that is about to be written
                if (stat.Size <= 0) {
                    entry.ReadAtUtc = now;
                    continue;
                }
                // the recording of the application itself is not a candidate, whatever its size says
                if (isBeingRecorded(entry.Candidate.Path)) {
                    entry.ReadAtUtc = now;
                    continue;
                }
                try {
                    using var probe = files.OpenRead(entry.Candidate.Path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    CountUnreadable(entry, now, reports);
                    continue;
                }
                entries.Remove(entry.Candidate.Path);
                entry.Candidate.Size = stat.Size;
                entry.Candidate.MtimeUtc = stat.MtimeUtc;
                reports.Add(new StabilityReport { Event = StabilityEvent.Stable, Candidate = entry.Candidate });
            }
            return reports;
        }

        void CountUnreadable(Entry entry, DateTime now, List<StabilityReport> reports) {
            entry.Unreadable++;
            entry.ReadAtUtc = now;
            if (entry.Unreadable < MaxUnreadable) return;
            entries.Remove(entry.Candidate.Path);
            reports.Add(new StabilityReport { Event = StabilityEvent.Unreadable, Candidate = entry.Candidate });
        }
    }
}
