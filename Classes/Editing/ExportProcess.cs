using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Editing {
    // The bounds of one run of an outside tool. Every one is clamped to a range, so a caller cannot ask for "no limit"
    public sealed record ProcessLimits {
        public static readonly TimeSpan MaxTimeout = TimeSpan.FromHours(6);
        public const int MaxStdErrCharsCeiling = 64 * 1024;
        public const int MaxCaptureCharsCeiling = 128 * 1024 * 1024;

        // how long the process may run before it and its children are killed
        public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(60);
        // how much of the end of stderr is kept (the end is where an error is)
        public int StdErrChars { get; init; } = 8 * 1024;
        // how long to wait for the process to be gone and for its pipes to close after it was killed
        public TimeSpan KillGrace { get; init; } = TimeSpan.FromSeconds(5);

        internal TimeSpan EffectiveTimeout => Clamp(Timeout, TimeSpan.FromSeconds(1), MaxTimeout);
        internal TimeSpan EffectiveGrace => Clamp(KillGrace, TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(1));
        internal int EffectiveStdErr => Math.Clamp(StdErrChars, 256, MaxStdErrCharsCeiling);

        static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) => value < min ? min : value > max ? max : value;
    }

    // what one supervised run produced. StdOut is only filled when a capture limit was asked for
    internal sealed record ProcessRun(int ExitCode, bool TimedOut, bool Overflow, string StdOut, string StdErr, string StartError);

    // Starts a tool without a shell (ArgumentList: one element is one argument, whatever it contains) and sees it to the end:
    //  - stdout and stderr are both read to the end all the time, so a tool that writes more than a pipe holds never blocks
    //  - stdout goes to a callback in pieces, or is captured up to a limit (past it the process is killed and Overflow is set)
    //  - only the end of stderr is kept, bounded
    //  - when the token fires, the time is up or the capture overflows, the process AND ITS CHILDREN are killed
    //    (Kill(entireProcessTree: true)) and the run waits, for a bounded time, for them to be gone
    // A cancel throws OperationCanceledException; everything else comes back in the ProcessRun
    internal static class BoundedProcess {
        const int CancelReason = 1, TimeoutReason = 2, OverflowReason = 3;

        public static async Task<ProcessRun> RunAsync(string executable, IReadOnlyList<string> args, ProcessLimits limits, Action<string> onStdout, int captureLimit, Action<int> started, CancellationToken cancel) {
            limits ??= new ProcessLimits();
            if (string.IsNullOrWhiteSpace(executable)) throw new ArgumentException("no executable", nameof(executable));
            cancel.ThrowIfCancellationRequested();

            var info = new ProcessStartInfo {
                FileName = executable,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false),
            };
            foreach (string a in args ?? []) {
                if (a == null || a.IndexOf('\0') >= 0) throw new ArgumentException("an argument is null or has a NUL", nameof(args));
                info.ArgumentList.Add(a);
            }

            using var process = new Process { StartInfo = info };
            try {
                process.Start();
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException or UnauthorizedAccessException) {
                return new ProcessRun(-1, false, false, "", "", e.Message);
            }

            int reason = 0;
            var killed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool closed = false;

            void Kill(int why) {
                try {
                    // already gone: nothing was cut short, so a late cancel or timeout is not recorded as the cause
                    if (process.HasExited) return;
                }
                catch (InvalidOperationException) {
                    return;
                }
                if (Interlocked.CompareExchange(ref reason, why, 0) != 0) return;
                try {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception) {
                    // exited meanwhile, or not allowed: the wait below is bounded either way
                }
                killed.TrySetResult();
            }

            // the pipes are drained from here on, before anything else can block
            var stderrTail = new StringBuilder();
            var capture = new StringBuilder();
            int stderrCap = limits.EffectiveStdErr;
            var stdoutPump = Task.Run(() => PumpAsync(process.StandardOutput, chunk => {
                if (captureLimit > 0) {
                    bool over;
                    lock (capture) {
                        over = capture.Length + chunk.Length > captureLimit;
                        if (!over) capture.Append(chunk);
                    }
                    if (over) Kill(OverflowReason);
                }
                if (onStdout != null && !Volatile.Read(ref closed)) {
                    try {
                        onStdout(chunk);
                    }
                    catch (Exception) {
                        // a listener that throws must not stop the drain: the tool would block on a full pipe
                    }
                }
            }));
            var stderrPump = Task.Run(() => PumpAsync(process.StandardError, chunk => {
                lock (stderrTail) {
                    stderrTail.Append(chunk);
                    if (stderrTail.Length > stderrCap) stderrTail.Remove(0, stderrTail.Length - stderrCap);
                }
            }));

            try {
                started?.Invoke(process.Id);
            }
            catch (Exception) {
                // an observer is not part of the run
            }
            try {
                process.StandardInput.Close();
            }
            catch (Exception) {
                // the tool may not even have a stdin open
            }

            using var timeout = new CancellationTokenSource(limits.EffectiveTimeout);
            using var onTimeout = timeout.Token.Register(() => Kill(TimeoutReason));
            using var onCancel = cancel.Register(() => Kill(CancelReason));

            var exited = process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAny(exited, killed.Task).ConfigureAwait(false);
            if (!exited.IsCompleted) await Task.WhenAny(exited, Task.Delay(limits.EffectiveGrace)).ConfigureAwait(false);

            // the rest of what it wrote; bounded, because a grandchild that kept a pipe open would hold the end of it back
            await Task.WhenAny(Task.WhenAll(stdoutPump, stderrPump), Task.Delay(limits.EffectiveGrace)).ConfigureAwait(false);
            Volatile.Write(ref closed, true);

            int code;
            try {
                code = process.HasExited ? process.ExitCode : -1;
            }
            catch (InvalidOperationException) {
                code = -1;
            }
            string stdout, stderr;
            lock (capture) stdout = capture.ToString();
            lock (stderrTail) stderr = stderrTail.ToString();

            int why = Volatile.Read(ref reason);
            if (why == CancelReason) throw new OperationCanceledException(cancel);
            return new ProcessRun(code, why == TimeoutReason, why == OverflowReason, stdout, stderr, null);
        }

        static async Task PumpAsync(StreamReader reader, Action<string> onChunk) {
            var buffer = new char[4096];
            try {
                while (true) {
                    int n = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                    if (n <= 0) return;
                    onChunk(new string(buffer, 0, n));
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) {
                // the pipe was closed under us (process disposed after the grace): the run is over
            }
        }
    }
}
