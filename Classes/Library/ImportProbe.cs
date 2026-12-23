using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Library {
    public enum ProbeOutcome { Ok, NotMedia, TimedOut, ToolMissing, Failed }

    public sealed class ImportProbeResult {
        public ProbeOutcome Outcome { get; set; }
        public double DurationSec { get; set; }
        public double? Fps { get; set; }
        public bool HasVideo { get; set; }
        public string Message { get; set; }

        public static ImportProbeResult Of(ProbeOutcome outcome, string message = null) => new() { Outcome = outcome, Message = message };
    }

    // what the import asks of a file before taking it: is it a video, and how long
    public interface IImportProbe {
        ImportProbeResult Probe(string fullPath, CancellationToken cancel);
    }

    public sealed class ToolResult {
        public int ExitCode { get; set; }
        public string StdOut { get; set; } = "";
        public string StdErr { get; set; } = "";
        public bool TimedOut { get; set; }
    }

    // runs a program with a list of arguments (never a command line) and a time limit. The program is not found: it throws
    // what the system throws, and the caller says what that means
    public interface IToolRunner {
        ToolResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancel);
    }

    public sealed class ProcessToolRunner : IToolRunner {
        public ToolResult Run(string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancel) {
            var info = new ProcessStartInfo {
                FileName = executable,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            // one argument each: a name with a quote or a space in it is still one
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            using var process = new Process { StartInfo = info };
            process.Start();
            // nothing is going to be typed to it
            try { process.StandardInput.Close(); } catch (Exception) { }
            // both pipes are read as it runs, or a program that writes much blocks on a full pipe until the time is up
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using var limit = new CancellationTokenSource(timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancel);
            try {
                process.WaitForExitAsync(linked.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) {
                try { process.Kill(true); } catch (Exception) { }
                // asked to stop is not the same as too slow
                cancel.ThrowIfCancellationRequested();
                return new ToolResult { ExitCode = -1, TimedOut = true };
            }
            return new ToolResult { ExitCode = process.ExitCode, StdOut = stdout.GetAwaiter().GetResult(), StdErr = stderr.GetAwaiter().GetResult() };
        }
    }

    // ffprobe on the file, with the name as one argument and a time limit, so that a damaged file cannot hold the queue.
    // What it prints is read as data
    public sealed class FfprobeImportProbe : IImportProbe {
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

        readonly IToolRunner runner;
        readonly Func<string> ffprobePath;
        readonly TimeSpan timeout;

        public FfprobeImportProbe(IToolRunner runner, Func<string> ffprobePath, TimeSpan? timeout = null) {
            this.runner = runner;
            this.ffprobePath = ffprobePath;
            this.timeout = timeout ?? DefaultTimeout;
        }

        public ImportProbeResult Probe(string fullPath, CancellationToken cancel) {
            ToolResult result;
            try {
                result = runner.Run(ffprobePath(), FfmpegArgs.ProbeForImport(fullPath), timeout, cancel);
            }
            catch (OperationCanceledException) {
                throw;
            }
            catch (Exception e) {
                // not installed, not allowed to run, not found: the file is not the problem
                return ImportProbeResult.Of(ProbeOutcome.ToolMissing, e.Message);
            }
            if (result.TimedOut) return ImportProbeResult.Of(ProbeOutcome.TimedOut, "ffprobe took too long");
            if (result.ExitCode != 0) return ImportProbeResult.Of(ProbeOutcome.NotMedia, Trim(result.StdErr));
            return Parse(result.StdOut);
        }

        public static ImportProbeResult Parse(string json) {
            try {
                using var document = JsonDocument.Parse(json);
                var root = document.RootElement;
                var answer = new ImportProbeResult { Outcome = ProbeOutcome.Ok };
                if (root.TryGetProperty("format", out var format) && format.TryGetProperty("duration", out var duration)) {
                    string text = duration.ValueKind == JsonValueKind.String ? duration.GetString() : duration.ToString();
                    if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && !double.IsNaN(seconds) && !double.IsInfinity(seconds)) answer.DurationSec = seconds;
                }
                if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array) {
                    foreach (var stream in streams.EnumerateArray()) {
                        if (!stream.TryGetProperty("codec_type", out var type) || type.GetString() != "video") continue;
                        answer.HasVideo = true;
                        if (answer.Fps == null && stream.TryGetProperty("avg_frame_rate", out var rate)) answer.Fps = ParseRate(rate.GetString());
                    }
                }
                // a duration of zero or no video stream: not something to play
                if (answer.DurationSec <= 0 || !answer.HasVideo) answer.Outcome = ProbeOutcome.NotMedia;
                return answer;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException) {
                return ImportProbeResult.Of(ProbeOutcome.Failed, "ffprobe gave an answer that is not JSON");
            }
        }

        // "60/1", "30000/1001", "0/0"
        static double? ParseRate(string text) {
            if (string.IsNullOrEmpty(text)) return null;
            string[] parts = text.Split('/');
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double numerator)) return null;
            double denominator = 1;
            if (parts.Length > 1 && !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out denominator)) return null;
            if (denominator == 0 || numerator <= 0) return null;
            return numerator / denominator;
        }

        static string Trim(string text) => text != null && text.Length > 300 ? text.Substring(0, 300) : text;
    }
}
