using RePlays.Library;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace RePlays.Editing {
    public static class EditDraftCodes {
        public const string InvalidRequest = "invalid_request";
        public const string UnknownMedia = "unknown_media";
        // a reference to a file elsewhere: the host never writes next to it, and keeps no copy of its own yet
        public const string ExternalReadOnly = "external_read_only";
        public const string InvalidSegments = "invalid_segments";
        public const string TooManySegments = "too_many_segments";
        public const string RevisionConflict = "revision_conflict";
        public const string WriteFailed = "write_failed";
        // the old browser draft is named by a file name; it is only moved when exactly one media of the whole library has that name
        public const string LegacyAmbiguous = "legacy_ambiguous";
        public const string Unexpected = "unexpected";
    }

    // Draft = what the host holds after the call (null: there is none). Applied = this call changed it
    public sealed record EditDraftOutcome(bool Ok, string Code, EditDraftInfo Draft, bool Applied);

    // How many media of the whole library index carry a file name, and whether the media asked about is one of them. Every media
    // counts, whatever its kind, state (offline, missing, unreadable...) or root (references included): the old drafts of the
    // browser were kept by name over lists that held only part of that
    public sealed record LegacyNameCount(bool MediaKnown, bool MediaHasName, int Matches);

    public interface ILegacyNameIndex {
        LegacyNameCount Count(string mediaId, string fileName);
    }

    public sealed class StoreLegacyNameIndex : ILegacyNameIndex {
        readonly JsonJournalStore store;

        public StoreLegacyNameIndex(JsonJournalStore store) {
            this.store = store ?? throw new ArgumentNullException(nameof(store));
        }

        // names compare without regard to case on every system: a wrong "same" only keeps an old draft where it is
        public LegacyNameCount Count(string mediaId, string fileName) {
            bool known = false, has = false;
            int matches = 0;
            foreach (var item in store.ReadOnlyItems()) {
                if (string.IsNullOrEmpty(item.Rel)) continue;
                bool named = string.Equals(item.Rel.Substring(item.Rel.LastIndexOf('/') + 1), fileName, StringComparison.OrdinalIgnoreCase);
                if (named) matches++;
                if (item.Id == mediaId) {
                    known = true;
                    has = named;
                }
            }
            return new LegacyNameCount(known, has, matches);
        }
    }

    public sealed record LegacyCheckOutcome(bool Ok, string Code, bool Unique);

    // The cuts of a video the user has not exported yet, kept in the video's own .metadata (editDraft) so that they follow the
    // video (a move, a rename) and survive the browser's storage being cleared. The media is an id and is found the way the
    // exports find it: nothing here takes a path. A reference to a file elsewhere has no sidecar of ours, so its draft is
    // refused with a stable code (ExternalReadOnly) and nothing is written near the file. Every write is one update under the
    // metadata's lock, so two writers cannot both win: the second one sees the revision of the first.
    public sealed class EditDraftService {
        public const int MaxSegments = ExportCoordinator.MaxSegments;
        // a draft is a sketch, so no minimum length; but nothing can be longer than what an export accepts
        public static readonly double MaxSeconds = EditLimits.Default.MaxTotalSec;
        // how far past the length the metadata knows a cut may reach (a file whose length was probed while it was still growing)
        const double DurationSlackSec = 1;

        readonly IExportMediaResolver resolver;
        readonly MediaMetadataService metadata;
        readonly Func<DateTime> clock;
        readonly Action<string> log;
        readonly ILegacyNameIndex legacyNames;

        // legacyNames: the whole index, for the check of an old draft's name; without it no old draft is ever said to be unique
        public EditDraftService(IExportMediaResolver resolver, MediaMetadataService metadata, Func<DateTime> clock = null, Action<string> log = null, ILegacyNameIndex legacyNames = null) {
            this.resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
            this.metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
            this.legacyNames = legacyNames;
            this.clock = clock ?? (() => DateTime.UtcNow);
            this.log = log ?? (_ => { });
        }

        ExportMedia Find(string mediaId, out EditDraftOutcome refusal) {
            refusal = null;
            var media = resolver.Resolve(mediaId);
            if (media == null) refusal = new EditDraftOutcome(false, EditDraftCodes.UnknownMedia, null, false);
            else if (media.External) refusal = new EditDraftOutcome(false, EditDraftCodes.ExternalReadOnly, null, false);
            return media;
        }

        public const int MaxLegacyNameLength = 255;

        // Read-only. Is `fileName` (the key of an old browser draft) the name of this media and of no other media of the whole
        // library index? Only then may the old draft be taken as this media's. A reference is answered too (its draft stays in
        // the browser, but it is the same name against the same index). Limits: the index is what the host knows (a file it has
        // not listed yet is not counted), and the answer is not held: a same-named file that arrives later is not seen by it
        public LegacyCheckOutcome CheckLegacyName(string mediaId, string fileName) {
            try {
                if (!LibraryExportMediaResolver.ShapeOk(mediaId) || !ValidLegacyName(fileName)) return new LegacyCheckOutcome(false, EditDraftCodes.InvalidRequest, false);
                if (legacyNames == null) return new LegacyCheckOutcome(true, null, false);
                var count = legacyNames.Count(mediaId, fileName);
                if (!count.MediaKnown) return new LegacyCheckOutcome(false, EditDraftCodes.UnknownMedia, false);
                return new LegacyCheckOutcome(true, null, count.MediaHasName && count.Matches == 1);
            }
            catch (Exception e) {
                log($"EditDraftLegacyCheck: {e.GetType().Name}: {e.Message}");
                return new LegacyCheckOutcome(false, EditDraftCodes.Unexpected, false);
            }
        }

        // a bare file name: no folder, no control character, no "." or ".."
        static bool ValidLegacyName(string name) {
            if (string.IsNullOrEmpty(name) || name.Length > MaxLegacyNameLength || name == "." || name == "..") return false;
            foreach (char c in name) if (c == '/' || c == '\\' || char.IsControl(c)) return false;
            return true;
        }

        // reading never makes a sidecar and never probes the video
        public EditDraftOutcome Get(string mediaId) {
            try {
                var media = Find(mediaId, out var refusal);
                if (media == null || refusal != null) return refusal;
                return new EditDraftOutcome(true, null, Copy(metadata.Get(media.Path)?.editDraft), false);
            }
            catch (Exception e) {
                log($"EditDraftGet: {e.GetType().Name}: {e.Message}");
                return new EditDraftOutcome(false, EditDraftCodes.Unexpected, null, false);
            }
        }

        // ifAbsent: only when the host has no draft yet (the one-time migration from the browser's storage, which can be sent
        // again and again and never undoes what the host holds). Otherwise the draft is replaced, and baseRevision must be the
        // revision the writer read (absent or 0 when it read none): a different one is a conflict that carries the current draft
        public EditDraftOutcome Save(string mediaId, IReadOnlyList<EditDraftSegment> segments, long? baseRevision, bool ifAbsent = false) {
            try {
                var media = Find(mediaId, out var refusal);
                if (media == null || refusal != null) return refusal;
                if (segments == null) return new EditDraftOutcome(false, EditDraftCodes.InvalidRequest, null, false);
                if (segments.Count > MaxSegments) return new EditDraftOutcome(false, EditDraftCodes.TooManySegments, null, false);
                if (baseRevision < 0) return new EditDraftOutcome(false, EditDraftCodes.InvalidRequest, null, false);
                // nothing to migrate is not a draft: the host keeps none and an empty storage can be asked again later
                if (ifAbsent && segments.Count == 0) return new EditDraftOutcome(true, null, Copy(metadata.Get(media.Path)?.editDraft), false);

                var clean = new List<EditDraftSegment>(segments.Count);
                foreach (var s in segments) {
                    if (s == null || !EditPlanner.IsFinite(s.start) || !EditPlanner.IsFinite(s.end)) return new EditDraftOutcome(false, EditDraftCodes.InvalidSegments, null, false);
                    double start = EditPlanner.Round(s.start), end = EditPlanner.Round(s.end);
                    if (start < 0 || end <= start || end > MaxSeconds) return new EditDraftOutcome(false, EditDraftCodes.InvalidSegments, null, false);
                    clean.Add(new EditDraftSegment { start = start, end = end });
                }

                EditDraftOutcome decided = null;
                var result = metadata.TryUpdate(media.Path, current => {
                    var existing = current.editDraft;
                    if (ifAbsent && existing != null) {
                        decided = new EditDraftOutcome(true, null, Copy(existing), false);
                        return false;
                    }
                    long have = existing?.revision ?? 0;
                    if (!ifAbsent && (baseRevision ?? 0) != have) {
                        decided = new EditDraftOutcome(false, EditDraftCodes.RevisionConflict, Copy(existing), false);
                        return false;
                    }
                    if (current.duration > 0 && clean.Any(s => s.end > current.duration + DurationSlackSec)) {
                        decided = new EditDraftOutcome(false, EditDraftCodes.InvalidSegments, null, false);
                        return false;
                    }
                    current.editDraft = new EditDraftInfo { revision = have + 1, updatedAt = clock(), segments = clean };
                    decided = new EditDraftOutcome(true, null, Copy(current.editDraft), true);
                    return true;
                });
                if (result == MetadataUpdate.WriteFailed) {
                    log($"EditDraftSave: the sidecar of '{media.FileName}' could not be written");
                    return new EditDraftOutcome(false, EditDraftCodes.WriteFailed, null, false);
                }
                return decided;
            }
            catch (Exception e) {
                log($"EditDraftSave: {e.GetType().Name}: {e.Message}");
                return new EditDraftOutcome(false, EditDraftCodes.Unexpected, null, false);
            }
        }

        // what leaves is a copy: the metadata object is the service's, not the caller's
        static EditDraftInfo Copy(EditDraftInfo draft) => draft == null ? null : new EditDraftInfo {
            version = draft.version,
            revision = draft.revision,
            updatedAt = draft.updatedAt,
            segments = (draft.segments ?? []).Select(s => new EditDraftSegment { start = s.start, end = s.end }).ToList(),
        };
    }

    public sealed class EditDraftGetMessage {
        public string requestId { get; set; }
        public string mediaId { get; set; }
    }

    public sealed class EditDraftLegacyCheckMessage {
        public string requestId { get; set; }
        public string mediaId { get; set; }
        // the file name the old browser draft was kept under (no folder)
        public string legacyName { get; set; }
    }

    public sealed class EditDraftSaveMessage {
        public string requestId { get; set; }
        public string mediaId { get; set; }
        // the revision the interface read; absent or 0 when it read no draft
        public long? baseRevision { get; set; }
        // "replace" (default) | "ifAbsent"
        public string mode { get; set; }
        public List<EditDraftSegment> segments { get; set; }
    }

    // The messages of the drafts, without the switch of the host or its socket (send delivers a message to the interface):
    //
    //   interface -> host   EditDraftGet {requestId?, mediaId}
    //                         -> EditDraft {requestId?, mediaId, ok, code?, draft?}
    //                       EditDraftSave {requestId?, mediaId, baseRevision?, mode?, segments:[{start, end}]}
    //                         -> EditDraftSaved {requestId?, mediaId, ok, code?, applied, draft?}
    //                       EditDraftLegacyCheck {requestId?, mediaId, legacyName}
    //                         -> EditDraftLegacy {requestId?, mediaId, ok, code?, unique}   (read-only)
    //
    // draft is {version, revision, updatedAt, segments}, in seconds; it is absent when the host holds none. On a
    // revision_conflict the draft is the one the host holds. Nothing the interface sends names a file.
    public sealed class EditDraftMessages {
        public const int MaxDataLength = 64 * 1024;
        public static readonly IReadOnlyList<string> Names = ["EditDraftGet", "EditDraftSave", "EditDraftLegacyCheck"];

        static readonly JsonSerializerOptions Read = new() { PropertyNameCaseInsensitive = true };

        readonly EditDraftService service;
        readonly Action<string, string> send;
        readonly Action<string> log;

        public EditDraftMessages(EditDraftService service, Action<string, string> send, Action<string> log = null) {
            this.service = service ?? throw new ArgumentNullException(nameof(service));
            this.send = send ?? throw new ArgumentNullException(nameof(send));
            this.log = log ?? (_ => { });
        }

        public static bool Handles(string message) => Names.Contains(message);

        public void Handle(string message, string data) {
            try {
                switch (message) {
                    case "EditDraftGet": {
                            var m = Parse<EditDraftGetMessage>(data);
                            string requestId = RequestId(m?.requestId);
                            var outcome = m == null ? Invalid() : service.Get(m.mediaId);
                            Send("EditDraft", new { requestId, mediaId = Clip(m?.mediaId), ok = outcome.Ok, code = outcome.Code, draft = outcome.Draft });
                        }
                        break;
                    case "EditDraftLegacyCheck": {
                            var m = Parse<EditDraftLegacyCheckMessage>(data);
                            string requestId = RequestId(m?.requestId);
                            var outcome = m == null ? new LegacyCheckOutcome(false, EditDraftCodes.InvalidRequest, false) : service.CheckLegacyName(m.mediaId, m.legacyName);
                            Send("EditDraftLegacy", new { requestId, mediaId = Clip(m?.mediaId), ok = outcome.Ok, code = outcome.Code, unique = outcome.Unique });
                        }
                        break;
                    case "EditDraftSave": {
                            var m = Parse<EditDraftSaveMessage>(data);
                            string requestId = RequestId(m?.requestId);
                            EditDraftOutcome outcome;
                            string mode = m?.mode?.ToLowerInvariant();
                            if (m == null || (mode != null && mode != "replace" && mode != "ifabsent")) outcome = Invalid();
                            else outcome = service.Save(m.mediaId, m.segments, m.baseRevision, ifAbsent: mode == "ifabsent");
                            Send("EditDraftSaved", new { requestId, mediaId = Clip(m?.mediaId), ok = outcome.Ok, code = outcome.Code, applied = outcome.Applied, draft = outcome.Draft });
                        }
                        break;
                }
            }
            catch (Exception e) {
                log($"{message}: {e.GetType().Name}: {e.Message}");
            }
        }

        static EditDraftOutcome Invalid() => new(false, EditDraftCodes.InvalidRequest, null, false);

        static string RequestId(string id) => VideoList.IsValidRequestId(id) ? id : null;

        void Send(string name, object payload) {
            try {
                send(name, JsonSerializer.Serialize(payload, LibraryJson.Options));
            }
            catch (Exception e) {
                log($"{name}: could not be sent: {e.GetType().Name}: {e.Message}");
            }
        }

        static string Clip(string text) => text == null ? null : text.Length <= 64 ? text : text[..64];

        static T Parse<T>(string data) where T : class {
            if (string.IsNullOrWhiteSpace(data) || data.Length > MaxDataLength) return null;
            try {
                return JsonSerializer.Deserialize<T>(data, Read);
            }
            catch (JsonException) {
                return null;
            }
        }
    }
}
