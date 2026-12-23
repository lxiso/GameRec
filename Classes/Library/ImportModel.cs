using System;
using System.Collections.Generic;

namespace RePlays.Library {
    public enum ImportMode { Reference, Copy }

    // why a path cannot be imported at all (the interface shows it per row; the host decides, never the interface)
    public enum ImportRejection {
        None,
        Empty,
        NotAbsolute,
        InvalidName,
        NotFound,
        NotARegularFile,
        Link,
        Extension,
        ZeroSize,
        Unreadable,
        BeingWritten,
        BeingRecorded,
        InsideLibrary,
        // a reference would make the folder of the file a root that only reads, and that folder holds the recordings folder
        OverlapsLibrary,
    }

    public enum DuplicateKind {
        None,
        // the same path was imported before (or is twice in the list)
        SamePath,
        // the same path was imported and the user took it out of the library: not blocked, but said
        RemovedBefore,
        // same size and same fingerprint, the whole file was not compared (it is large)
        ProbableContent,
        // same size and fingerprint, and the whole files were compared
        ExactContent,
    }

    public enum ImportRowStatus { Ready, Duplicate, Rejected }

    public sealed class ImportPreviewRequest {
        public List<string> Paths { get; set; } = new();
        // for a folder in Paths: what is in its subfolders too (links are never followed)
        public bool IncludeSubfolders { get; set; }
        // parentFolder | fixed | unassigned
        public string GameFrom { get; set; } = "parentFolder";
        public string FixedGame { get; set; }
    }

    public sealed class ImportPlanRow {
        public string Path { get; set; }
        public string FileName { get; set; }
        public ImportRowStatus Status { get; set; }
        public ImportRejection Rejection { get; set; }
        public string Detail { get; set; }
        public DuplicateKind Duplicate { get; set; }
        // the media (or the path) it duplicates, for the interface to say which
        public string DuplicateOfId { get; set; }
        public string DuplicateOfPath { get; set; }
        public long SizeBytes { get; set; }
        public DateTime MtimeUtc { get; set; }
        public string SuggestedGame { get; set; }
        public string SuggestedTitle { get; set; }
        public DateTime CapturedAtUtc { get; set; }
        // what the user has to say yes to, for the row to be imported anyway
        public bool NeedsConfirmation { get; set; }
    }

    public sealed class ImportPlan {
        public List<ImportPlanRow> Rows { get; set; } = new();
        // a folder or the list was longer than what one preview holds
        public bool Truncated { get; set; }
        // folders that could not be read to the end, what is under them is not in the rows
        public List<string> UnreadFolders { get; set; } = new();
        public int Ready => Count(ImportRowStatus.Ready);
        public int Duplicates => Count(ImportRowStatus.Duplicate);
        public int Rejected => Count(ImportRowStatus.Rejected);

        int Count(ImportRowStatus status) {
            int n = 0;
            foreach (var row in Rows) if (row.Status == status) n++;
            return n;
        }
    }

    public sealed class ImportCommitRow {
        public string Path { get; set; }
        public string Game { get; set; }
        public string Title { get; set; }
        public DateTime? CapturedAtUtc { get; set; }
        // yes to a duplicate: a new media with a new identity, on purpose
        public bool ImportAnyway { get; set; }
    }

    public sealed class ImportCommitRequest {
        public ImportMode Mode { get; set; } = ImportMode.Reference;
        public List<ImportCommitRow> Rows { get; set; } = new();
    }

    public enum ImportOutcome { Imported, SkippedDuplicate, Failed, Cancelled }

    public sealed class ImportItemReport {
        public string Path { get; set; }
        public ImportOutcome Outcome { get; set; }
        // what went wrong or why it was left alone: an ImportRejection or ImportFailure name, or a DuplicateKind name
        public string Code { get; set; }
        public string Message { get; set; }
        public string MediaId { get; set; }
        public string Rel { get; set; }
        public ImportMode Mode { get; set; }
        // not enough room to copy: the same file can be added by reference
        public bool OfferReference { get; set; }
        // said, not blocking: the path was taken out of the library by the user before
        public string Warning { get; set; }
    }

    public sealed class ImportReport {
        public int Imported { get; set; }
        public int Duplicates { get; set; }
        public int Failed { get; set; }
        public int Cancelled { get; set; }
        public List<ImportItemReport> Items { get; set; } = new();
        // the whole commit was turned down before anything was done
        public string Refused { get; set; }
    }

    public static class ImportFailure {
        public const string InsufficientSpace = "InsufficientSpace";
        public const string NotPlayable = "NotPlayable";
        public const string ProbeTimedOut = "ProbeTimedOut";
        public const string ProbeUnavailable = "ProbeUnavailable";
        public const string CopyFailed = "CopyFailed";
        public const string SourceChanged = "SourceChanged";
        public const string DestinationUnavailable = "DestinationUnavailable";
        public const string JournalFailed = "JournalFailed";
        public const string Busy = "Busy";
        public const string NotAReference = "NotAReference";
        public const string NotFound = "NotFound";
    }

    // what taking everything a folder holds out of the library did (ImportService.ForgetRoot)
    public sealed class RootForgetReport {
        // set when nothing could be done (no such folder) or the index could not be written
        public string Code { get; set; }
        public List<string> ForgottenIds { get; } = new();
        public int Forgotten => ForgottenIds.Count;
        // items of the folder that are not references: they stay
        public int Kept { get; set; }
        public int Failed { get; set; }
    }

    public enum ImportPhase { Checking, Waiting, Probing, Copying, Registering }

    public sealed class ImportProgress {
        public int Done { get; set; }
        public int Total { get; set; }
        public string Current { get; set; }
        public ImportPhase Phase { get; set; }
        // waiting for a recording to end: nothing is read or copied meanwhile
        public bool Paused { get; set; }
        public long BytesCopied { get; set; }
        public long BytesTotal { get; set; }
    }
}
