using System;
using System.IO;
using System.Runtime.InteropServices;

namespace RePlays.Editing {
    public enum MoveStatus { Moved, Exists, Failed }

    public enum MoveFailure {
        None,
        // another process holds the file for a moment (Windows ERROR_SHARING_VIOLATION, an antivirus, an indexer): the same
        // candidate may be tried again, never in another mode
        Sharing,
        // the source and the destination are on different volumes (EXDEV, ERROR_NOT_SAME_DEVICE): there is no atomic way
        CrossDevice,
        // the file system can neither link nor rename without replacing (FAT/exFAT, some network shares)
        NotSupported,
        SourceMissing,
        Other,
    }

    public readonly record struct MoveOutcome(MoveStatus Result, MoveFailure Failure = MoveFailure.None, int Code = 0) {
        public static readonly MoveOutcome Moved = new(MoveStatus.Moved);
        public static readonly MoveOutcome Exists = new(MoveStatus.Exists);
        public static MoveOutcome Failed(MoveFailure failure, int code = 0) => new(MoveStatus.Failed, failure, code);
        public bool Transient => Result == MoveStatus.Failed && Failure == MoveFailure.Sharing;
    }

    // moves a finished file to its final name WITHOUT ever replacing what is there: the one call is the reservation of the
    // name (no separate "create the destination first" step: that would make the move fail). The contract has no overwrite
    // parameter on purpose. The decision is always the result of the call itself, never of an earlier "does it exist"
    public interface INoReplaceMover {
        MoveOutcome TryMove(string source, string destination);
    }

    public static class NoReplaceMover {
        public static INoReplaceMover Default { get; } = OperatingSystem.IsWindows() ? new WindowsNoReplaceMover() : new UnixNoReplaceMover();
    }

    // MoveFileEx without MOVEFILE_REPLACE_EXISTING: on one volume it is a rename that fails when the destination exists
    // (a file, a directory, any case). The exception is classified by its HResult, never by its message
    public sealed class WindowsNoReplaceMover : INoReplaceMover {
        const int ErrorFileNotFound = 2;
        const int ErrorPathNotFound = 3;
        const int ErrorSharingViolation = 32;
        const int ErrorNotSameDevice = 17;
        const int ErrorFileExists = 80;
        const int ErrorAlreadyExists = 183;

        public MoveOutcome TryMove(string source, string destination) {
            try {
                File.Move(source, destination, overwrite: false);
                return MoveOutcome.Moved;
            }
            catch (FileNotFoundException) {
                return MoveOutcome.Failed(MoveFailure.SourceMissing, ErrorFileNotFound);
            }
            catch (DirectoryNotFoundException) {
                return MoveOutcome.Failed(MoveFailure.Other, ErrorPathNotFound);
            }
            catch (UnauthorizedAccessException) {
                return MoveOutcome.Failed(MoveFailure.Other, 5);
            }
            catch (IOException e) {
                return Classify(e.HResult & 0xFFFF);
            }
        }

        public static MoveOutcome Classify(int win32) => win32 switch {
            ErrorFileExists or ErrorAlreadyExists => MoveOutcome.Exists,
            ErrorSharingViolation => MoveOutcome.Failed(MoveFailure.Sharing, win32),
            ErrorNotSameDevice => MoveOutcome.Failed(MoveFailure.CrossDevice, win32),
            ErrorFileNotFound => MoveOutcome.Failed(MoveFailure.SourceMissing, win32),
            _ => MoveOutcome.Failed(MoveFailure.Other, win32),
        };
    }

    // the raw calls the Unix mover needs, so that the decision table can be tested with a fake on any machine
    public interface IUnixLinkApi {
        // 0 on success, otherwise the errno
        int Link(string source, string destination);
        int Unlink(string path);
        // renameat2(RENAME_NOREPLACE); 0 on success, otherwise the errno (ENOSYS/EINVAL when the kernel or the file
        // system does not know the flag)
        int RenameNoReplace(string source, string destination);
    }

    // File.Move(overwrite: false) is NOT assumed atomic on Unix (it may look and then rename, which replaces), so it is never
    // used here. link(2) fails atomically with EEXIST when the name is taken (a file, a directory, a dangling link), and
    // the source is then unlinked. renameat2 with RENAME_NOREPLACE is the fallback when the file system cannot hard link.
    // When neither works the answer is NotSupported: there is no fallback to a check followed by a rename
    public sealed class UnixNoReplaceMover : INoReplaceMover {
        public const int EPERM = 1, ENOENT = 2, EXDEV = 18, EEXIST = 17, EINVAL = 22, ENOSYS = 38, ENOTSUP = 95, EMLINK = 31, EACCES = 13;
        readonly IUnixLinkApi api;

        public UnixNoReplaceMover() : this(new LibcApi()) { }
        public UnixNoReplaceMover(IUnixLinkApi api) {
            this.api = api;
        }

        public MoveOutcome TryMove(string source, string destination) {
            int errno = api.Link(source, destination);
            if (errno == 0) {
                // the final file is complete and published. When the old name cannot be removed it stays a second name
                // of the same file; the Cleanup of the workspace removes it
                api.Unlink(source);
                return MoveOutcome.Moved;
            }
            if (errno == EEXIST) return MoveOutcome.Exists;
            if (errno == ENOENT) return MoveOutcome.Failed(MoveFailure.SourceMissing, errno);
            if (errno == EXDEV) return MoveOutcome.Failed(MoveFailure.CrossDevice, errno);
            if (errno == EPERM || errno == ENOTSUP || errno == EINVAL || errno == ENOSYS || errno == EMLINK) {
                // the file system does not hard link (FAT, exFAT, a share): the other atomic primitive, if there is one
                int renamed = api.RenameNoReplace(source, destination);
                if (renamed == 0) return MoveOutcome.Moved;
                if (renamed == EEXIST) return MoveOutcome.Exists;
                if (renamed == ENOENT) return MoveOutcome.Failed(MoveFailure.SourceMissing, renamed);
                if (renamed == EXDEV) return MoveOutcome.Failed(MoveFailure.CrossDevice, renamed);
                if (renamed == EINVAL || renamed == ENOSYS || renamed == ENOTSUP || renamed == EPERM)
                    return MoveOutcome.Failed(MoveFailure.NotSupported, renamed);
                return MoveOutcome.Failed(MoveFailure.Other, renamed);
            }
            return MoveOutcome.Failed(MoveFailure.Other, errno);
        }
    }

    sealed class LibcApi : IUnixLinkApi {
        const int AtFdcwd = -100;
        const uint RenameNoReplaceFlag = 1;

        [DllImport("libc", EntryPoint = "link", SetLastError = true)]
        static extern int link([MarshalAs(UnmanagedType.LPUTF8Str)] string oldpath, [MarshalAs(UnmanagedType.LPUTF8Str)] string newpath);

        [DllImport("libc", EntryPoint = "unlink", SetLastError = true)]
        static extern int unlink([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
        static extern int renameat2(int olddirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string oldpath, int newdirfd,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string newpath, uint flags);

        public int Link(string source, string destination) {
            try {
                return link(source, destination) == 0 ? 0 : Marshal.GetLastWin32Error();
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) {
                return UnixNoReplaceMover.ENOSYS;
            }
        }

        public int Unlink(string path) {
            try {
                return unlink(path) == 0 ? 0 : Marshal.GetLastWin32Error();
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) {
                return UnixNoReplaceMover.ENOSYS;
            }
        }

        public int RenameNoReplace(string source, string destination) {
            try {
                return renameat2(AtFdcwd, source, AtFdcwd, destination, RenameNoReplaceFlag) == 0 ? 0 : Marshal.GetLastWin32Error();
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) {
                return UnixNoReplaceMover.ENOSYS;
            }
        }
    }
}
