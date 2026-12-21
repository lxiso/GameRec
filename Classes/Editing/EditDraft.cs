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
        public const string Unexpected = "unexpected";
    }

    // Draft = what the host holds after the call (null: there is none). Applied = this call changed it
    public sealed record EditDraftOutcome(bool Ok, string Code, EditDraftInfo Draft, bool Applied);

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

        public EditDraftService(IExportMediaResolver resolver, MediaMetadataService metadata, Func<DateTime> clock = null, Action<string> log = null) {
            this.resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
            this.metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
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
    //
    // draft is {version, revision, updatedAt, segments}, in seconds; it is absent when the host holds none. On a
    // revision_conflict the draft is the one the host holds. Nothing the interface sends names a file.
    public sealed class EditDraftMessages {
        public const int MaxDataLength = 64 * 1024;
        public static readonly IReadOnlyList<string> Names = ["EditDraftGet", "EditDraftSave"];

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
