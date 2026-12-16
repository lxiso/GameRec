using RePlays.Capture;
using RePlays.Utils;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace RePlays.Services {
    // RePlays.exe --bench-replay <folder> [--buffer 30] [--run 40] [--saves 3] [--kbps 4000]
    // Runs the measurements of the replay backends that can run without the interface and writes
    // bench-report.json and bench-samples.csv in the folder. It exists so that the numbers that decide
    // whether the disk backend may ever be offered come from a command that can be repeated on any
    // machine. The RAM backend (the replay_buffer of libobs) is reported as not measured: it needs libobs
    // started headless, which this command does not do
    public static class BenchCli {
        public static int Run(string[] args) {
            try {
                string folder = ValueAfter(args, "--bench-replay");
                if (string.IsNullOrWhiteSpace(folder) || folder.StartsWith("--")) {
                    Console.Error.WriteLine("usage: --bench-replay <folder> [--buffer 30] [--run 40] [--saves 3] [--kbps 4000]");
                    return 2;
                }
                Directory.CreateDirectory(folder);
                int buffer = Int(args, "--buffer", 30);
                int run = Int(args, "--run", buffer + 20);
                int saves = Int(args, "--saves", 3);
                int kbps = Int(args, "--kbps", 4000);

                string ffmpegFolder = Functions.GetFFmpegFolder();
                var tools = new FfmpegTools(Path.Join(ffmpegFolder, "ffmpeg"), Path.Join(ffmpegFolder, "ffprobe"));
                var runs = Task.Run(() => ReplayBench.RunAsync(tools, folder, buffer, run, saves, 30, kbps)).GetAwaiter().GetResult();

                int bufferMb = (int)Math.Ceiling(buffer * kbps * 1000 / 8.0 * BufferCapacity.SizeHeadroom / 1048576.0);
                var report = runs.Select(r => new { run = r, verdict = BenchVerdict.Evaluate(r, bufferMb) }).ToList();
                File.WriteAllText(Path.Combine(folder, "bench-report.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                File.WriteAllText(Path.Combine(folder, "bench-samples.csv"), BenchVerdict.ToCsv(runs));
                foreach (var r in report) {
                    Console.WriteLine($"{r.run.Backend}: {(r.run.Measured ? (r.verdict.Count == 0 ? "meets the proposed limits" : "does not meet: " + string.Join("; ", r.verdict)) : r.verdict.FirstOrDefault())}");
                }
                Console.WriteLine("Reports written to " + folder + ". This is one machine: it does not approve a backend by itself (ReplayBackendGate).");
                return 0;
            }
            catch (Exception e) {
                Console.Error.WriteLine("bench failed: " + e.Message);
                return 1;
            }
        }

        private static string ValueAfter(string[] args, string name) {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        private static int Int(string[] args, string name, int fallback) =>
            int.TryParse(ValueAfter(args, name), out int v) && v > 0 ? v : fallback;
    }
}