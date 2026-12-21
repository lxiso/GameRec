using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace RePlays.Library {
    // the file that looks like the video that went missing, remuxed: same folder, same base name, another extension, and (by the
    // probe) the same length. Only a suggestion: nothing is changed until the user says yes
    public sealed class RemuxCandidate {
        public string Path { get; set; }
        public string FileName { get; set; }
        public long SizeBytes { get; set; }
        public DateTime MtimeUtc { get; set; }
        public double DurationSec { get; set; }
        public double OriginalDurationSec { get; set; }
        public double DeltaSec { get; set; }
        // what the user confirmed is the file as it was seen (size and date): a file that changed since is not the one agreed to
        public string Stamp { get; set; }
        // the watcher already brought this file in as a video of its own: confirming takes that one out of the library
        public string NewMediaId { get; set; }
    }

    public sealed class RemuxSuggestion {
        public bool Ok { get; set; }
        // null when there is a candidate that can be accepted; else one of RemuxFailure, ImportRejection, ImportFailure, RelinkFailure
        public string Code { get; set; }
        public string Message { get; set; }
        public string MediaId { get; set; }
        // set when Ok, and also when the file was found but cannot be accepted as it is (NewItemHasUserData)
        public RemuxCandidate Candidate { get; set; }
    }

    public sealed class RemuxResult {
        public bool Ok { get; set; }
        public string Code { get; set; }
        public string Message { get; set; }
        public string MediaId { get; set; }
        // the item the watcher had made of the new file, taken out of the library by the merge (its picture goes with it)
        public string RemovedMediaId { get; set; }
        public string Path { get; set; }
    }

    public static class RemuxFailure {
        // the item has no length to compare with
        public const string NoDuration = "NoDuration";
        // nothing in the folder looks like a remux of it
        public const string NoCandidate = "NoCandidate";
        // more than one file, or more than one missing video, could be the pair
        public const string Ambiguous = "Ambiguous";
        // the file is too young: a recorder may still be writing it
        public const string NotStable = "NotStable";
        // a recording is going on and the user asked that nothing be read meanwhile
        public const string Recording = "Recording";
        public const string DurationMismatch = "DurationMismatch";
        // the file was brought in as a video of its own and the user did something with it (a favorite, a tag, a title, an album)
        public const string NewItemHasUserData = "NewItemHasUserData";
        // the file is not what was suggested any more
        public const string SuggestionStale = "SuggestionStale";
        public const string RootMismatch = "RootMismatch";
        public const string FolderUnreadable = "FolderUnreadable";
    }

    public sealed partial class ImportService {
        // two files are the same recording when the lengths differ by less than this
        public const double RemuxDurationToleranceSec = 1.0;
        const int ProbeCacheLimit = 256;
        readonly object probeCacheGate = new();
        readonly Dictionary<string, ImportProbeResult> probeCache = new(StringComparer.Ordinal);

        sealed class RemuxPlan {
            public Candidate C;
            public ImportProbeResult Probe;
            public MediaRecord NewItem;
            public double Delta;
        }

        static string StampOf(ImportStat stat) => stat.Size + ":" + stat.MtimeUtc.Ticks;

        // Looks for the remux of a missing reference. Reads only: the folder is listed, the candidate is opened, fingerprinted and
        // probed, and nothing is written anywhere
        public RemuxSuggestion SuggestRemux(string mediaId, CancellationToken cancel = default) {
            try {
                return Evaluate(mediaId, cancel, useCache: true, out _);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return Say(mediaId, ImportRejection.Unreadable.ToString(), e.Message);
            }
        }

        static RemuxSuggestion Say(string mediaId, string code, string message, RemuxCandidate candidate = null) =>
            new() { MediaId = mediaId, Code = code, Message = message, Candidate = candidate };

        RemuxSuggestion Evaluate(string mediaId, CancellationToken cancel, bool useCache, out RemuxPlan plan) {
            plan = null;
            var item = store.Find(mediaId ?? "");
            var refusal = Eligible(item, new RelinkResult());
            if (refusal != null) return Say(mediaId, refusal.Code, refusal.Message);
            if (item.DurationSec is not double originalLength || originalLength <= 0) return Say(mediaId, RemuxFailure.NoDuration, "the video has no length to compare with");

            var root = store.FindRoot(item.RootId);
            string originalFull = Path.Combine(root.Path, item.Rel.Replace('/', Path.DirectorySeparatorChar));
            if (s.Files.Stat(originalFull).Kind != ImportEntryKind.Missing) return Say(mediaId, RelinkFailure.NotMissing, "the file of the video is there");

            var names = SameStemNames(item, originalFull, out string folderError);
            if (folderError != null) return Say(mediaId, RemuxFailure.FolderUnreadable, folderError);
            if (names.Count == 0) return Say(mediaId, RemuxFailure.NoCandidate, "no file with the same name and another extension");
            if (names.Count > 1) return Say(mediaId, RemuxFailure.Ambiguous, $"{names.Count} files could be it");
            string candidateFull = Path.Combine(Path.GetDirectoryName(originalFull), names[0]);
            if (CompetingOriginals(item, candidateFull).Count > 0) return Say(mediaId, RemuxFailure.Ambiguous, "another missing video of the folder has the same name");

            var c = Inspect(candidateFull);
            if (c.Rejection != ImportRejection.None) return Say(mediaId, c.Rejection.ToString(), c.Detail);
            var home = ReferenceRoot(c.Full, out string overlap);
            if (home == null) return Say(mediaId, ImportRejection.OverlapsLibrary.ToString(), overlap);
            if (home.Id != item.RootId) return Say(mediaId, RemuxFailure.RootMismatch, "the file is under another folder of the library");

            // nothing is read while a recording goes on, if the user asked so: the probe and the fingerprint read the file
            if ((s.Settings()?.pauseWhileRecording ?? true) && s.IsRecording()) return Say(mediaId, RemuxFailure.Recording, "a recording is going on");
            // the file must have been left alone for as long as the folder is told to wait for a new file
            var age = s.Clock() - c.Stat.MtimeUtc;
            if (age < TimeSpan.FromSeconds(Math.Max(1, root.StableSeconds))) return Say(mediaId, RemuxFailure.NotStable, "the file was written a moment ago");

            var probe = ProbeOf(c, cancel, useCache);
            cancel.ThrowIfCancellationRequested();
            switch (probe.Outcome) {
                case ProbeOutcome.Ok: break;
                case ProbeOutcome.TimedOut: return Say(mediaId, ImportFailure.ProbeTimedOut, probe.Message);
                case ProbeOutcome.ToolMissing: return Say(mediaId, ImportFailure.ProbeUnavailable, probe.Message);
                default: return Say(mediaId, ImportFailure.NotPlayable, probe.Message);
            }
            double delta = Math.Abs(probe.DurationSec - originalLength);
            if (!(delta < RemuxDurationToleranceSec)) return Say(mediaId, RemuxFailure.DurationMismatch, $"the lengths differ by {delta:0.##} s");
            if (!TryFp(c, out var unreadable)) return Say(mediaId, unreadable.ToString(), c.Detail);
            // read, and not touched meanwhile
            var after = s.Files.Stat(c.Full);
            if (after.Kind != ImportEntryKind.File || after.Size != c.Stat.Size || after.MtimeUtc != c.Stat.MtimeUtc) return Say(mediaId, ImportFailure.SourceChanged, "the file changed while it was checked");

            var candidate = new RemuxCandidate {
                Path = c.Full,
                FileName = c.FileName,
                SizeBytes = c.Stat.Size,
                MtimeUtc = c.Stat.MtimeUtc,
                DurationSec = probe.DurationSec,
                OriginalDurationSec = originalLength,
                DeltaSec = delta,
                Stamp = StampOf(c.Stat),
            };
            FindNewItem(c, mediaId, out string problem, out MediaRecord newItem);
            if (problem != null) return Say(mediaId, problem, "the file is already in the library", candidate);
            candidate.NewMediaId = newItem?.Id;
            if (newItem != null) {
                string why = MergeBlocker(newItem, root.Id);
                if (why != null) return Say(mediaId, why, "the new file is in the library as another video that the watcher did not make alone, or that the user changed", candidate);
            }
            plan = new RemuxPlan { C = c, Probe = probe, NewItem = newItem, Delta = delta };
            return new RemuxSuggestion { Ok = true, MediaId = mediaId, Candidate = candidate };
        }

        // the names in the folder of the original with its base name, another extension, one the library takes as a video. A link or
        // a file that cannot be read counts: it is there, and is told by Inspect
        List<string> SameStemNames(MediaRecord item, string originalFull, out string error) {
            error = null;
            var names = new List<string>();
            string folder = Path.GetDirectoryName(originalFull);
            string stem = Path.GetFileNameWithoutExtension(originalFull);
            string extension = Path.GetExtension(originalFull);
            IReadOnlyList<ImportDirEntry> entries;
            try {
                entries = s.Files.List(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                error = e.Message;
                return names;
            }
            foreach (var entry in entries) {
                if (entry.Kind == ImportEntryKind.Directory || entry.Kind == ImportEntryKind.Missing) continue;
                string other = Path.GetExtension(entry.Name);
                if (string.Equals(other, extension, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(Path.GetFileNameWithoutExtension(entry.Name), stem, ImportPaths.Comparison)) continue;
                if (!MediaKinds.VideoExtensions.Contains(other.ToLowerInvariant())) continue;
                names.Add(entry.Name);
            }
            return names;
        }

        // other videos that are missing, in the same folder, with the same base name: either could be the one the file is a remux of
        List<MediaRecord> CompetingOriginals(MediaRecord item, string candidateFull) {
            string folder = Path.GetDirectoryName(item.Rel.Replace('/', Path.DirectorySeparatorChar)) ?? "";
            string stem = Path.GetFileNameWithoutExtension(item.Rel);
            return store.Items.Where(i => i.Id != item.Id && i.RootId == item.RootId && i.ImportMode == "reference" && i.State == ItemState.Missing
                && string.Equals(Path.GetDirectoryName(i.Rel.Replace('/', Path.DirectorySeparatorChar)) ?? "", folder, ImportPaths.Comparison)
                && string.Equals(Path.GetFileNameWithoutExtension(i.Rel), stem, ImportPaths.Comparison)).ToList();
        }

        ImportProbeResult ProbeOf(Candidate c, CancellationToken cancel, bool useCache) {
            string key = c.Key + "|" + StampOf(c.Stat);
            if (useCache) {
                lock (probeCacheGate) {
                    if (probeCache.TryGetValue(key, out var known)) return known;
                }
            }
            var probe = s.Probe.Probe(c.Full, cancel);
            // only a good answer is kept: a tool that was missing or a timeout may be different next time
            if (useCache && probe.Outcome == ProbeOutcome.Ok) {
                lock (probeCacheGate) {
                    if (probeCache.Count >= ProbeCacheLimit) probeCache.Clear();
                    probeCache[key] = probe;
                }
            }
            return probe;
        }

        // the item the library has for the file (by its path in the index, or by what the ledger brought in from it). At most one,
        // and not the item itself; the code says why it cannot be told apart
        bool FindNewItem(Candidate c, string mediaId, out string problem, out MediaRecord found) {
            problem = null;
            found = null;
            string atPath = AnotherItemAt(c.Key, mediaId);
            var ledger = store.FindLedger(c.Key);
            string viaLedger = ledger != null && ledger.State == LedgerState.Imported && ledger.MediaId != null && ledger.MediaId != mediaId && store.Find(ledger.MediaId) != null ? ledger.MediaId : null;
            if (atPath != null && viaLedger != null && atPath != viaLedger) {
                problem = RelinkFailure.AlreadyInLibrary;
                return false;
            }
            string id = atPath ?? viaLedger;
            if (id == null) return true;
            found = store.Find(id);
            return true;
        }

        // null when the item can go out of the library without losing anything of the user's. Only an item the watcher made (Origin
        // Watched, which no message from the interface can set) and that is still as the watcher made it qualifies: a reference of the
        // same folder, the game the folder rule gives, no kind of its own, no favorite, tag, title or album, no parent or clip made
        // from it. A manual import of the same path, or anything the user touched, answers NewItemHasUserData and is left as it is
        string MergeBlocker(MediaRecord newItem, string rootId) {
            if (newItem.Origin != MediaOrigin.Watched) return RemuxFailure.NewItemHasUserData;
            var root = store.FindRoot(newItem.RootId);
            bool plain = root != null && newItem.RootId == rootId && newItem.ImportMode == "reference" && !newItem.Favorite
                && (newItem.Tags == null || newItem.Tags.Count == 0) && string.IsNullOrEmpty(newItem.Title) && newItem.KindOverride == null
                && newItem.Kind == MediaKind.Import && string.IsNullOrEmpty(newItem.ParentId) && string.IsNullOrEmpty(newItem.ParentFile)
                && string.Equals(newItem.Game ?? NoGame, WatchedGame.Of(root, newItem.Rel ?? ""), StringComparison.Ordinal);
            if (!plain) return RemuxFailure.NewItemHasUserData;
            if (store.Albums.Any(a => a.MediaIds.Contains(newItem.Id))) return RemuxFailure.NewItemHasUserData;
            if (store.Items.Any(i => i.ParentId == newItem.Id)) return RemuxFailure.NewItemHasUserData;
            return null;
        }

        // The user said yes to the suggestion {path, stamp}. Everything is looked at again; what changed since the user saw it turns
        // the answer down. The item is the SAME afterwards (id, favorite, tags, albums, title, game, date): it points at the new file,
        // with the new size, date, fingerprint and length. The video the watcher may have made of the new file goes out of the
        // library (the index only: no file is touched), and its path and the old one are told to the ledger so that no scan brings
        // either back
        public RemuxResult AcceptRemux(string mediaId, string path, string stamp, CancellationToken cancel = default) {
            var result = new RemuxResult { MediaId = mediaId };
            try {
                var suggestion = Evaluate(mediaId, cancel, useCache: false, out var plan);
                if (!suggestion.Ok) return Refused(result, suggestion.Code, suggestion.Message);
                if (!Agreed(plan, path, stamp)) return Refused(result, RemuxFailure.SuggestionStale, "the file is not the one that was suggested");
                RemuxResult applied = null;
                ExclusiveTurn(() => applied = ApplyRemux(mediaId, plan, stamp, result));
                return applied;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                return Refused(result, ImportFailure.JournalFailed, e.Message);
            }
        }

        static bool Agreed(RemuxPlan plan, string path, string stamp) {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(stamp)) return false;
            try {
                return ImportPaths.Key(path) == plan.C.Key && stamp == StampOf(plan.C.Stat);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) {
                return false;
            }
        }

        static RemuxResult Refused(RemuxResult result, string code, string message) {
            result.Ok = false;
            result.Code = code;
            result.Message = message;
            return result;
        }

        RemuxResult ApplyRemux(string mediaId, RemuxPlan plan, string stamp, RemuxResult result) {
            if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return Refused(result, ImportFailure.Busy, "an import is running");
            try {
                // what was read is read again, in the turn that writes: the scan may have restored the item, the watcher may have
                // brought the file in (or made something of it) while the file was probed
                var item = store.Find(mediaId);
                var refusal = Eligible(item, new RelinkResult());
                if (refusal != null) return Refused(result, refusal.Code, refusal.Message);
                var root = store.FindRoot(item.RootId);
                string originalFull = Path.Combine(root.Path, item.Rel.Replace('/', Path.DirectorySeparatorChar));
                if (s.Files.Stat(originalFull).Kind != ImportEntryKind.Missing) return Refused(result, RelinkFailure.NotMissing, "the file of the video is there");
                var names = SameStemNames(item, originalFull, out string folderError);
                if (folderError != null) return Refused(result, RemuxFailure.FolderUnreadable, folderError);
                if (names.Count != 1 || !string.Equals(names[0], plan.C.FileName, ImportPaths.Comparison)) return Refused(result, RemuxFailure.Ambiguous, "the folder is not what it was when the file was checked");
                if (CompetingOriginals(item, plan.C.Full).Count > 0) return Refused(result, RemuxFailure.Ambiguous, "another missing video of the folder has the same name");
                var after = s.Files.Stat(plan.C.Full);
                if (after.Kind != ImportEntryKind.File || StampOf(after) != stamp) return Refused(result, ImportFailure.SourceChanged, "the file changed while it was checked");
                if (s.IsBeingRecorded(plan.C.Full)) return Refused(result, nameof(ImportRejection.BeingRecorded), "it is the recording in progress");

                if (!FindNewItem(plan.C, mediaId, out string problem, out var newItem)) return Refused(result, problem, "the file is already in the library");
                if (newItem != null) {
                    string why = MergeBlocker(newItem, root.Id);
                    if (why != null) return Refused(result, why, "the new file is in the library as another video that the watcher did not make alone, or that the user changed");
                }

                var now = s.Clock();
                var ops = new List<JournalOp>();
                var remuxed = item.Clone();
                remuxed.Rel = Path.GetRelativePath(root.Path, plan.C.Full).Replace(Path.DirectorySeparatorChar, '/');
                remuxed.SizeBytes = plan.C.Stat.Size;
                remuxed.MtimeUtc = plan.C.Stat.MtimeUtc;
                remuxed.Fp = plan.C.Fp;
                remuxed.DurationSec = plan.Probe.DurationSec;
                remuxed.Fps = plan.Probe.Fps ?? item.Fps;
                remuxed.State = ItemState.Ok;
                remuxed.StateSinceUtc = now;
                ops.Add(JournalOp.Upsert(remuxed));

                // every path the item was brought in from stops being a way to reach it: if the old file comes back it is not
                // taken for this item (which now has another content), and is not offered as new either
                foreach (var entry in store.Ledger.Where(l => l.MediaId == mediaId && l.PathKey != plan.C.Key).ToList()) {
                    var old = entry.Clone();
                    old.State = LedgerState.Ignored;
                    old.MediaId = null;
                    old.SinceUtc = now;
                    ops.Add(JournalOp.ForLedger(old));
                }
                if (newItem != null) {
                    ops.Add(JournalOp.Remove(newItem.Id));
                    foreach (var entry in store.Ledger.Where(l => l.MediaId == newItem.Id && l.PathKey != plan.C.Key).ToList()) {
                        var other = entry.Clone();
                        other.State = LedgerState.Ignored;
                        other.MediaId = null;
                        other.SinceUtc = now;
                        ops.Add(JournalOp.ForLedger(other));
                    }
                    result.RemovedMediaId = newItem.Id;
                }
                ops.Add(JournalOp.ForLedger(LedgerOf(plan.C, mediaId, now)));
                store.ApplyBatch(ops);
                result.Ok = true;
                result.Path = plan.C.Full;
                return result;
            }
            finally {
                Interlocked.Exchange(ref running, 0);
            }
        }
    }
}
