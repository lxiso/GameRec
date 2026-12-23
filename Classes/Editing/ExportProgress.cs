using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RePlays.Editing {
    // Reads what `ffmpeg -progress pipe:1` prints: blocks of key=value lines (frame=, out_time_us=, ..., progress=continue,
    // and progress=end after the last block) and turns them into a fraction of the whole export, 0 to 1.
    //
    // The fraction never goes back (ffmpeg's out_time jumps around at the start, can be N/A, and a second step of a job
    // starts from zero again) and never reaches 1 by itself: it stops at Cap until Complete is called, which the job does
    // after the output was verified and published. A run that ends is not a run that succeeded
    public sealed class ExportProgress {
        public const double Cap = 0.99;

        private readonly double[] expected;
        private readonly double total;
        private readonly StringBuilder partial = new();
        private int step;
        private double stepSec;
        private double fraction;

        // stepExpectedSec: how much output time each step of the job will report (ExportStep.ExpectedSec)
        public ExportProgress(IReadOnlyList<double> stepExpectedSec) {
            expected = (stepExpectedSec ?? []).Select(v => ExpectedOf(v)).ToArray();
            total = expected.Sum();
        }

        public double Fraction => fraction;
        public int Step => step;
        public bool Completed { get; private set; }

        // true when the step that is running printed progress=end
        public bool StepEnded { get; private set; }

        // moves to the next step: what it reports counts after the steps before it
        public void BeginStep(int index) {
            if (index < 0 || index >= expected.Length) throw new ArgumentOutOfRangeException(nameof(index));
            if (index < step) return;
            step = index;
            stepSec = 0;
            StepEnded = false;
        }

        // one complete line. Returns true when the fraction went up
        public bool Feed(string line) {
            if (line == null || Completed) return false;
            line = line.Trim();
            int eq = line.IndexOf('=');
            if (eq <= 0) return false;
            string key = line[..eq].Trim();
            string value = line[(eq + 1)..].Trim();

            switch (key) {
                case "out_time_us":
                case "out_time_ms": // named milliseconds, but ffmpeg prints microseconds in it as well
                    return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long us) && Advance(us / 1e6);
                case "out_time":
                    return TryClock(value, out double sec) && Advance(sec);
                case "progress":
                    if (value == "end") {
                        StepEnded = true;
                        return Advance(expected.Length > step ? expected[step] : 0);
                    }
                    return false;
                default:
                    return false;
            }
        }

        // a piece of text from the pipe, which can end in the middle of a line: only the lines that are complete are read
        public bool FeedChunk(string text) {
            if (string.IsNullOrEmpty(text)) return false;
            partial.Append(text);
            string all = partial.ToString();
            int last = all.LastIndexOf('\n');
            if (last < 0) {
                // a line that never ends is not progress: do not let it grow without bound
                if (partial.Length > 4096) partial.Clear();
                return false;
            }
            partial.Clear().Append(all[(last + 1)..]);
            bool moved = false;
            foreach (string line in all[..last].Split('\n')) moved |= Feed(line);
            return moved;
        }

        // the output was verified and published
        public void Complete() {
            Completed = true;
            fraction = 1;
        }

        private bool Advance(double sec) {
            if (expected.Length == 0 || total <= 0) return false;
            // N/A and the negative start of a stream are not time that passed
            if (double.IsNaN(sec) || double.IsInfinity(sec) || sec < 0) return false;
            double inStep = Math.Min(sec, expected[step]);
            // a regression of the time inside a step is ignored; the fraction is monotonic below anyway
            if (inStep <= stepSec && !StepEnded) return false;
            stepSec = Math.Max(stepSec, inStep);
            double before = 0;
            for (int i = 0; i < step; i++) before += expected[i];
            double next = Math.Min(Cap, (before + stepSec) / total);
            if (next <= fraction) return false;
            fraction = next;
            return true;
        }

        private static double ExpectedOf(double v) => double.IsNaN(v) || double.IsInfinity(v) || v < 0 ? 0 : v;

        // 00:01:02.500000
        private static bool TryClock(string s, out double seconds) {
            seconds = 0;
            var parts = s.Split(':');
            if (parts.Length != 3) return false;
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int h)) return false;
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int m)) return false;
            if (!double.TryParse(parts[2], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double sec)) return false;
            seconds = h * 3600.0 + m * 60.0 + sec;
            return true;
        }
    }
}
