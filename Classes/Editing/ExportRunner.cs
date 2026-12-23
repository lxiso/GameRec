using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RePlays.Capture;

namespace RePlays.Editing {
    // how a run of the tool ended. StdErr is the tail of what it printed on the error stream (for the log, never for a decision)
    public sealed record ExportProcessResult(int ExitCode, bool TimedOut = false, string StdErr = null);

    // runs the tool of an export (ffmpeg) with arguments that ExportArgs chose. The job knows nothing of how: the real one
    // (E4.2) starts the process, reads stdout in chunks and kills the whole tree on cancel; the fake of the tests answers
    // from a script
    public interface IProcessRunner {
        // args: one element per argument, without the executable. onStdout gets pieces of text that can end in the middle of
        // a line (ExportProgress.FeedChunk takes them as they are), possibly from another thread. When cancel fires the run
        // is stopped (the process and its children) and OperationCanceledException is thrown
        Task<ExportProcessResult> RunAsync(IReadOnlyList<string> args, Action<string> onStdout, CancellationToken cancel);
    }

    // what the job reads of the media with ffprobe: the source before the plan is accepted, the output before it is published
    public interface IExportProbe {
        Task<MediaProbe> ProbeAsync(string path, CancellationToken cancel);
        // every packet of the picture. It reads the whole file
        Task<IReadOnlyList<PacketInfo>> ProbePacketsAsync(string path, CancellationToken cancel);
        // the keyframe each of these moments is reached from, which is all a copy depends on: only that part of the file is read.
        // Only asked for when the mode is Auto
        Task<IReadOnlyList<PacketInfo>> ProbeKeyframesAsync(string path, IReadOnlyList<double> startsSec, CancellationToken cancel) => ProbePacketsAsync(path, cancel);
    }

    // one re-encode at a time, for every job that shares the gate (a copy does not take it). Waiting is cancellable
    public sealed class ReencodeGate {
        readonly SemaphoreSlim slot = new(1, 1);

        // the gate of this process: what ExportJobServices uses unless a gate is injected (tests), so that services built
        // apart still share one queue
        public static ReencodeGate Shared { get; } = new();

        public bool Busy => slot.CurrentCount == 0;

        public async Task<IDisposable> EnterAsync(CancellationToken cancel) {
            await slot.WaitAsync(cancel).ConfigureAwait(false);
            return new Lease(slot);
        }

        sealed class Lease(SemaphoreSlim slot) : IDisposable {
            int released;

            public void Dispose() {
                if (Interlocked.Exchange(ref released, 1) == 0) slot.Release();
            }
        }
    }
}
