using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RePlays.Capture;
using RePlays.Library;

namespace RePlays.Editing {
    public enum ExportState { Queued, Running, Verifying, Publishing, Done, Failed, Cancelled }

    // why a job failed. The names are what the host sends (ExportFailureCodes.Of): they do not change when the text of a
    // message does. Cancelled is a state, not a failure
    public enum ExportFailure {
        None,
        // the path of the media is not an absolute path to a plain file
        InvalidSource,
        // the request did not pass ExportRequestValidator (Detail says which rule)
        InvalidRequest,
        // the destination policy refused (DestinationFailure says which rule)
        DestinationRejected,
        UnknownDestination,
        DestinationNotWritable,
        // the destination was fine when the job started and was not any more
        DestinationChanged,
        WorkspaceUnavailable,
        // ExportArgs refused, or named a file that is not in the workspace
        ArgumentsRejected,
        // the list of the concat could not be created exclusively
        ListFailed,
        ProcessFailed,
        ProcessTimedOut,
        OutputMissing,
        VerificationRejected,
        InvalidName,
        NameExhausted,
        PublishFailed,
        PublishNotSupported,
        // a re-encode was asked for while the host says the encoder is in use (a recording, with pauseWhileRecording on)
        EncoderInUse,
        Unexpected,
    }

    public static class ExportFailureCodes {
        public static string Of(ExportFailure failure) => failure switch {
            ExportFailure.None => null,
            ExportFailure.InvalidSource => "invalid_source",
            ExportFailure.InvalidRequest => "invalid_request",
            ExportFailure.DestinationRejected => "destination_rejected",
            ExportFailure.UnknownDestination => "unknown_destination",
            ExportFailure.DestinationNotWritable => "destination_not_writable",
            ExportFailure.DestinationChanged => "destination_changed",
            ExportFailure.WorkspaceUnavailable => "workspace_unavailable",
            ExportFailure.ArgumentsRejected => "arguments_rejected",
            ExportFailure.ListFailed => "list_failed",
            ExportFailure.ProcessFailed => "process_failed",
            ExportFailure.ProcessTimedOut => "process_timed_out",
            ExportFailure.OutputMissing => "output_missing",
            ExportFailure.VerificationRejected => "verification_rejected",
            ExportFailure.InvalidName => "invalid_name",
            ExportFailure.NameExhausted => "name_exhausted",
            ExportFailure.PublishFailed => "publish_failed",
            ExportFailure.PublishNotSupported => "publish_not_supported",
            ExportFailure.EncoderInUse => "encoder_in_use",
            _ => "unexpected",
        };
    }

    // What the host hands to a job. SourcePath is the file of the media, resolved by the host from the media's id
    // (TryResolveMedia) and passed down as an absolute path: the client never sends it, and neither the destination nor any
    // temporary comes from the client: DestinationId is an id the host knows (null is the library)
    //
    // Montage: the excerpts of several videos, resolved the same way. Then there is no SourcePath, and of the request only the
    // name and the encoder count
    public sealed record ExportJobInput(string SourcePath, ExportRequest Request, string DestinationId = null, string JobId = null, MontageInput Montage = null);

    public sealed class ExportJobServices {
        public required ExportDestinations Destinations { get; init; }
        public required IExportProbe Probe { get; init; }
        // reads the sources of a montage, which can be many and long: only their streams and length are needed. Null: Probe
        public IExportProbe SourceProbe { get; init; }
        public required IProcessRunner Runner { get; init; }
        // jobs that share a gate run their re-encodes one at a time; the default is the gate of the process, so separate
        // services still queue together (inject another one only to isolate a test)
        public ReencodeGate Gate { get; init; } = ReencodeGate.Shared;
        // true while the encoder must not be used (the capture owns it). Asked for a re-encode only, again once its turn at
        // the gate came (a recording can start while a job waits); a copy never asks. Null: never blocked
        public Func<bool> ReencodeBlocked { get; init; }
        public ExportWorkspaceOptions Workspace { get; init; } = new();
        public EditLimits Limits { get; init; }
        // null: the system of this process (only the text of the concat list depends on it)
        public bool? WindowsPaths { get; init; }
    }

    // what a listener sees. Fraction never goes down, and it is 1 only on the report of Done
    public sealed record ExportJobProgress(string JobId, ExportState State, string Stage, double Fraction);

    public sealed record ExportJobResult(
        string JobId,
        ExportState State,
        ExportFailure Failure,
        string Detail,
        // where it was published (informational: it never comes back as an input)
        string FinalPath,
        DestinationFailure DestinationFailure,
        // something that is not the job's own is in its working folder, or a file of it could not be removed: the folder
        // stays for the sweep of orphans. It does not change the state (a published file stays published)
        bool WorkspaceLeftover,
        IReadOnlyList<string> CleanupErrors) {
        public bool Ok => State == ExportState.Done;
        public string Code => ExportFailureCodes.Of(Failure);
    }

    // One export from the media the host resolved to a published file: the plan is validated and normalized against the
    // measured source, the destination is resolved by policy, the working folder is acquired inside it, ExportArgs builds the
    // steps, the runner runs them, the verifier measures the output, the destination is validated again and the file is
    // published without replacing anything. The working folder is cleaned in every end.
    //
    // The source is only read (by ffprobe and ffmpeg); nothing is created, changed or removed beside it. A job runs once
    public sealed class ExportJob {
        readonly ExportJobInput input;
        readonly ExportJobServices services;
        readonly Action<ExportJobProgress> sink;
        readonly object gate = new();
        int started;
        ExportState state = ExportState.Queued;
        double reported;
        ExportProgress progress;
        string stage = "queued";

        // run state
        ExportWorkspace workspace;
        IDisposable lease;
        string finalPath;

        public ExportJob(ExportJobInput input, ExportJobServices services, Action<ExportJobProgress> sink = null) {
            this.input = input ?? throw new ArgumentNullException(nameof(input));
            this.services = services ?? throw new ArgumentNullException(nameof(services));
            this.sink = sink;
            Id = string.IsNullOrWhiteSpace(input.JobId) ? RandomIdSource.Instance.Next() : input.JobId;
        }

        public string Id { get; }

        public ExportState State {
            get {
                lock (gate) return state;
            }
        }

        public double Fraction {
            get {
                lock (gate) return reported;
            }
        }

        sealed record Outcome(ExportState State, ExportFailure Failure = ExportFailure.None, string Detail = null, DestinationFailure Destination = DestinationFailure.None);

        static Outcome Fail(ExportFailure failure, string detail = null, DestinationFailure destination = DestinationFailure.None) =>
            new(ExportState.Failed, failure, detail, destination);

        public async Task<ExportJobResult> RunAsync(CancellationToken cancel = default) {
            if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("an export job runs once");
            Report(ExportState.Queued, "queued");
            Outcome outcome;
            try {
                outcome = await ExecuteAsync(cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
                outcome = new Outcome(ExportState.Cancelled);
            }
            catch (Exception e) {
                outcome = Fail(ExportFailure.Unexpected, e.GetType().Name + ": " + e.Message);
            }
            // published is published, whatever happened after
            if (finalPath != null) outcome = new Outcome(ExportState.Done);

            var errors = new List<string>();
            bool leftover = false;
            try {
                if (workspace != null) {
                    var cleanup = workspace.Cleanup();
                    leftover = cleanup.Leftover;
                    errors.AddRange(cleanup.Errors);
                }
            }
            catch (Exception e) {
                leftover = true;
                errors.Add(e.Message);
            }
            if (leftoversOfAcquire.Count > 0) {
                leftover = true;
                errors.AddRange(leftoversOfAcquire);
            }
            lease?.Dispose();

            // the end is told after the cleaning: a listener that sees Done finds the folder as it will stay
            if (outcome.State == ExportState.Done) progress?.Complete();
            Report(outcome.State, outcome.State.ToString().ToLowerInvariant(), done: outcome.State == ExportState.Done);
            return new ExportJobResult(Id, outcome.State, outcome.Failure, outcome.Detail, finalPath, outcome.Destination, leftover, errors);
        }

        readonly List<string> leftoversOfAcquire = [];

        // what there is to do, once the sources were measured. Source: the media the destination must not be the folder of (null
        // for a montage: it may use the clips of the folder it is published in, and publishing never replaces a file)
        sealed record Work(string Source, bool Reencode, ExportExpectation Expected, string Name, string Extension, Func<string, ExportCommands> Build);

        async Task<(Work Work, Outcome Refusal)> PrepareAsync(CancellationToken cancel) {
            string source = input.SourcePath;
            var inspector = services.Workspace.Inspector;
            if (!TrustedSource(source, inspector, out string why)) return (null, Fail(ExportFailure.InvalidSource, why));

            var sourceProbe = await (services.SourceProbe ?? services.Probe).ProbeAsync(source, cancel).ConfigureAwait(false);
            var validation = ExportRequestValidator.Validate(input.Request, sourceProbe, services.Limits);
            if (!validation.Valid) return (null, Fail(ExportFailure.InvalidRequest, validation.Reason));
            var plan = validation.Plan;
            if (plan.Kind == ExportKind.Video) {
                var packets = plan.VideoMode == VideoMode.Auto ? await services.Probe.ProbeKeyframesAsync(source, plan.Plan.Segments.Select(s => s.StartSec).ToList(), cancel).ConfigureAwait(false) : null;
                plan = plan with { VideoMode = ExportModeResolver.Resolve(plan.VideoMode, plan.Plan.Segments, packets) };
            }
            return (new Work(source, plan.VideoMode == VideoMode.Reencode, ExportExpectation.From(plan), plan.Name, plan.Extension,
                output => ExportArgs.Build(plan, new ExportPaths(source, output, workspace.NewTempPath), services.WindowsPaths)), null);
        }

        async Task<(Work Work, Outcome Refusal)> PrepareMontageAsync(CancellationToken cancel) {
            var montage = input.Montage;
            var probes = new Dictionary<string, MediaProbe>(StringComparer.Ordinal);
            foreach (string source in (montage.Clips ?? []).Select(c => c.Path).Distinct(StringComparer.Ordinal)) {
                if (!TrustedSource(source, services.Workspace.Inspector, out string why)) return (null, Fail(ExportFailure.InvalidSource, why));
                probes[source] = await (services.SourceProbe ?? services.Probe).ProbeAsync(source, cancel).ConfigureAwait(false);
            }
            bool musicMono = false;
            if (montage.MusicPath != null) {
                if (!TrustedSource(montage.MusicPath, services.Workspace.Inspector, out string why)) return (null, Fail(ExportFailure.InvalidSource, why));
                var music = await (services.SourceProbe ?? services.Probe).ProbeAsync(montage.MusicPath, cancel).ConfigureAwait(false);
                if (music?.HasAudio != true) return (null, Fail(ExportFailure.InvalidSource, "the music has no sound that can be read"));
                musicMono = music.AudioStreams is { Count: > 0 } heard && heard[0].Channels == 1;
            }
            var plan = MontagePlanner.Plan(montage.Clips, probes);
            if (!plan.Valid) return (null, Fail(ExportFailure.InvalidRequest, plan.Reason));
            var encoder = ExportRequestValidator.EncoderValid(input.Request.Encoder) ? input.Request.Encoder : null;
            // the length is exact by construction, so the joins get no tolerance of their own
            var expected = new ExportExpectation(ExportKind.Video, plan.TotalSec, 1, 1, [2]);
            return (new Work(null, true, expected, ExportNames.Sanitize(input.Request.DesiredName), ".mp4",
                output => MontageArgs.Build(plan.Pieces, Look(montage, plan), encoder, output, workspace.NewTempPath, services.WindowsPaths, montage.MusicPath, montage.MusicVolume, musicMono)), null);
        }

        // the title goes to the working folder, and leaves with it
        MontageLook Look(MontageInput montage, MontagePlan plan) {
            if (montage.Title == null) return new MontageLook(montage.Height, montage.Vertical);
            string path = workspace.NewTempPath("title.png");
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) file.Write(montage.Title);
            long frames = montage.TitleSec > 0 ? (long)Math.Round(montage.TitleSec * MontageArgs.Fps, MidpointRounding.AwayFromZero) : plan.Pieces.Sum(p => (long)p.Frames);
            return new MontageLook(montage.Height, montage.Vertical, path, frames);
        }

        async Task<Outcome> ExecuteAsync(CancellationToken cancel) {
            cancel.ThrowIfCancellationRequested();

            // 1. the sources and the request, against what ffprobe measures
            var inspector = services.Workspace.Inspector;
            var (work, refusal) = input.Montage != null ? await PrepareMontageAsync(cancel).ConfigureAwait(false) : await PrepareAsync(cancel).ConfigureAwait(false);
            if (refusal != null) return refusal;

            // 2. the destination, by policy: an id the host knows, never a path
            var resolution = services.Destinations.Resolve(input.DestinationId, work.Source);
            if (!resolution.Ok) {
                var failure = resolution.Failure == DestinationFailure.UnknownDestination ? ExportFailure.UnknownDestination : ExportFailure.DestinationRejected;
                return Fail(failure, resolution.Detail, resolution.Failure);
            }
            var destination = resolution.Destination;

            // a re-encode waits its turn, still queued (and cancellable); a copy goes on
            if (work.Reencode) {
                if (Blocked()) return Fail(ExportFailure.EncoderInUse);
                lease = await services.Gate.EnterAsync(cancel).ConfigureAwait(false);
                if (Blocked()) return Fail(ExportFailure.EncoderInUse);
            }
            cancel.ThrowIfCancellationRequested();
            Report(ExportState.Running, "workspace");

            // 3. the working folder, inside the destination
            var acquisition = ExportWorkspace.Acquire(destination, services.Workspace);
            leftoversOfAcquire.AddRange(acquisition.Leftovers);
            if (!acquisition.Ok) return Fail(MapWorkspace(acquisition.Failure), acquisition.Failure.ToString(), acquisition.DestinationFailure);
            workspace = acquisition.Workspace;

            // 4. the arguments. TempPath registers each name it hands out, so a name is asked for once: the concat list is
            //    created below at the path already registered, not through another request for the same name
            string output;
            ExportCommands commands;
            try {
                output = workspace.NewTempPath("output" + work.Extension);
                commands = work.Build(output);
            }
            catch (Exception e) when (e is ArgumentException or IOException) {
                return Fail(ExportFailure.ArgumentsRejected, e.Message);
            }
            if (!commands.Ok) return Fail(ExportFailure.ArgumentsRejected, commands.Error);
            string notOurs = UnregisteredPath(commands, output);
            if (notOurs != null) return Fail(ExportFailure.ArgumentsRejected, "a step names a file that is not in the working folder");

            lock (gate) progress = new ExportProgress(commands.Steps.Select(s => s.ExpectedSec).ToList());

            // 5. the steps, one process at a time
            for (int i = 0; i < commands.Steps.Count; i++) {
                cancel.ThrowIfCancellationRequested();
                var step = commands.Steps[i];
                lock (gate) progress.BeginStep(i);
                Report(ExportState.Running, step.Name);
                if (commands.ListPath != null && step.Args.Contains(commands.ListPath, StringComparer.Ordinal)) {
                    try {
                        WriteList(commands.ListPath, commands.ListContent);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                        return Fail(ExportFailure.ListFailed, e.Message);
                    }
                }
                var result = await services.Runner.RunAsync(step.Args, OnStdout, cancel).ConfigureAwait(false);
                // a cancel that arrived while the process was ending counts: nothing is verified or published after it
                cancel.ThrowIfCancellationRequested();
                if (result.TimedOut) return Fail(ExportFailure.ProcessTimedOut, step.Name);
                if (result.ExitCode != 0) return Fail(ExportFailure.ProcessFailed, $"{step.Name}: exit {result.ExitCode} {Tail(result.StdErr)}".TrimEnd());
                if (inspector.Inspect(step.OutputPath) != PathEntryKind.File) return Fail(ExportFailure.OutputMissing, step.Name);
            }

            // 6. the output is measured before it is anything else
            Report(ExportState.Verifying, "verifying");
            var outputProbe = await services.Probe.ProbeAsync(output, cancel).ConfigureAwait(false);
            var verdict = ExportVerifier.Verify(work.Expected, outputProbe);
            if (!verdict.Accepted) return Fail(ExportFailure.VerificationRejected, verdict.Reason);

            // 7. the destination is looked at again by Publish, which then moves the file without replacing anything. Once
            //    moved it is published and nothing cancels it
            cancel.ThrowIfCancellationRequested();
            Report(ExportState.Publishing, "publishing");
            var published = workspace.Publish(output, work.Name + work.Extension, cancel);
            if (published.Ok) {
                finalPath = published.FinalPath;
                return new Outcome(ExportState.Done);
            }
            return published.Failure switch {
                PublishFailure.Cancelled => new Outcome(ExportState.Cancelled),
                PublishFailure.DestinationChanged => Fail(ExportFailure.DestinationChanged, published.Detail, DestinationFailure.DestinationChanged),
                PublishFailure.InvalidName => Fail(ExportFailure.InvalidName),
                PublishFailure.TemporaryMissing => Fail(ExportFailure.OutputMissing, "publish"),
                PublishFailure.NameExhausted => Fail(ExportFailure.NameExhausted),
                PublishFailure.PublishNotSupported => Fail(ExportFailure.PublishNotSupported, published.Detail),
                _ => Fail(ExportFailure.PublishFailed, published.Detail),
            };
        }

        // a probe of the host that throws is a block: the safe side
        bool Blocked() {
            try {
                return services.ReencodeBlocked?.Invoke() ?? false;
            }
            catch (Exception) {
                return true;
            }
        }

        static ExportFailure MapWorkspace(WorkspaceFailure failure) => failure switch {
            WorkspaceFailure.DestinationChanged => ExportFailure.DestinationChanged,
            WorkspaceFailure.DestinationInvalid => ExportFailure.DestinationRejected,
            WorkspaceFailure.DestinationNotWritable => ExportFailure.DestinationNotWritable,
            _ => ExportFailure.WorkspaceUnavailable,
        };

        // the host resolved the path: it must still be one absolute, plain path to a file, with nothing a tool could read as
        // something else (an option, a protocol, a device) and not inside a working folder of an export
        internal static bool TrustedSource(string path, IPathInspector inspector, out string why) {
            why = null;
            if (!ExportArgs.SafePath(path) || path.IndexOf('\0') >= 0) why = "not an absolute path";
            else if (path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal)) why = "device path";
            else if (path.Split('/', '\\').Contains("..")) why = "parent segment";
            else if (path.Split('/', '\\').Any(MediaKinds.IsExportWorkspaceName)) why = "inside an export working folder";
            else if (inspector.Inspect(path) != PathEntryKind.File) why = "not a plain file";
            return why == null;
        }

        // every file a step creates, the list and the final output must be names the workspace registered
        string UnregisteredPath(ExportCommands commands, string output) {
            var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var mine = workspace.RegisteredPaths;
            foreach (var step in commands.Steps) {
                if (!mine.Contains(step.OutputPath, cmp)) return step.OutputPath;
            }
            if (commands.ListPath != null && !mine.Contains(commands.ListPath, cmp)) return commands.ListPath;
            return cmp.Equals(commands.Steps[^1].OutputPath, output) ? null : output;
        }

        // exclusive, at the path ExportArgs registered through TempPath: if anything is there, it is not ours to overwrite
        static void WriteList(string path, string content) {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            byte[] bytes = new UTF8Encoding(false).GetBytes(content ?? "");
            file.Write(bytes, 0, bytes.Length);
            file.Flush(flushToDisk: true);
        }

        static string Tail(string text) {
            if (string.IsNullOrWhiteSpace(text)) return "";
            text = text.Trim();
            return text.Length <= 300 ? text : text[^300..];
        }

        void OnStdout(string chunk) {
            lock (gate) {
                if (progress == null || !progress.FeedChunk(chunk)) return;
                ReportLocked(state, stage);
            }
        }

        void Report(ExportState next, string name, bool done = false) {
            lock (gate) {
                state = next;
                stage = name;
                ReportLocked(next, name, done);
            }
        }

        // under the lock, so the listener sees the reports in the order they were made. The fraction is the largest seen
        void ReportLocked(ExportState next, string name, bool done = false) {
            double fraction = done ? 1 : Math.Min(ExportProgress.Cap, Math.Max(reported, progress?.Fraction ?? 0));
            reported = Math.Max(reported, fraction);
            try {
                sink?.Invoke(new ExportJobProgress(Id, next, name, reported));
            }
            catch (Exception) {
                // a listener that throws does not stop an export
            }
        }
    }
}
