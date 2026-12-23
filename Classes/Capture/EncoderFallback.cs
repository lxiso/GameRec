using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace RePlays.Capture {
    // The ffmpeg the application ships with has no libx265, and the commands ask for it in two places: the H.265 the user chose in
    // Settings > Clip, and the cut of a 10-bit video. Every command goes through here on its way to ffmpeg: one that asks for an
    // encoder that is there is left as it is, and the others get the nearest one that works on this computer
    public static class EncoderFallback {
        const string Missing = "libx265";

        // by the path of the ffmpeg. The lists do not change while the application runs; a card that refused is asked again
        static readonly ConcurrentDictionary<string, HashSet<string>> known = new(StringComparer.OrdinalIgnoreCase);

        // run: starts that ffmpeg and gives its exit code and its stdout
        public static async Task<IReadOnlyList<string>> AdaptAsync(string ffmpeg, IReadOnlyList<string> args, Func<IReadOnlyList<string>, Task<(int Exit, string StdOut)>> run) {
            int at = IndexOfCodec(args);
            if (at < 0) return args;
            if (!known.TryGetValue(ffmpeg, out var encoders)) {
                var listed = await run(["-hide_banner", "-encoders"]).ConfigureAwait(false);
                // it could not be asked: the command says by itself what is wrong
                if (listed.Exit != 0) return args;
                known[ffmpeg] = encoders = ParseEncoders(listed.StdOut);
            }
            if (encoders.Contains(Missing)) return args;
            bool card = encoders.Contains("hevc_nvenc") &&
                (await run(["-v", "error", "-nostdin", "-f", "lavfi", "-i", "color=c=black:s=256x256:r=30:d=0.2", "-c:v", "hevc_nvenc", "-f", "null", "-"]).ConfigureAwait(false)).Exit == 0;
            return Replace(args, card, encoders.Contains("libsvtav1"));
        }

        static int IndexOfCodec(IReadOnlyList<string> args) {
            for (int i = 0; i + 1 < args.Count; i++) if (args[i] == "-c:v" && args[i + 1] == Missing) return i;
            return -1;
        }

        // " V....D libx264   the name of it": the flags, and then the name
        public static HashSet<string> ParseEncoders(string text) =>
            (text ?? "").Split('\n').Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(w => w.Length > 1 && w[0].Length == 6 && w[0][0] == 'V').Select(w => w[1]).ToHashSet(StringComparer.Ordinal);

        // card: H.265 by the NVIDIA card. Without it a 10-bit video becomes AV1, that keeps the 10 bits, and any other H.264
        public static IReadOnlyList<string> Replace(IReadOnlyList<string> args, bool card, bool av1) {
            int at = IndexOfCodec(args);
            if (at < 0) return args;
            string Of(string name) {
                for (int i = 0; i + 1 < args.Count; i++) if (args[i] == name) return args[i + 1];
                return null;
            }
            string quality = Of("-crf") ?? "23", pixels = Of("-pix_fmt"), tag = Of("-tag:v");
            bool tenBit = pixels != null && (pixels.Contains("10") || pixels.Contains("12"));
            List<string> codec;
            if (card) {
                codec = ["-c:v", "hevc_nvenc", "-cq:v", quality, "-b:v", "0"];
                if (pixels != null) codec.AddRange(["-pix_fmt", tenBit ? "p010le" : "yuv420p"]);
                if (tag != null) codec.AddRange(["-tag:v", tag]);
            }
            else if (tenBit && av1) codec = ["-c:v", "libsvtav1", "-preset", "10", "-crf", "24", "-pix_fmt", "yuv420p10le"];
            else codec = ["-c:v", "libx264", "-preset", "veryfast", "-crf", quality, "-pix_fmt", "yuv420p"];

            var result = new List<string>();
            for (int i = 0; i < args.Count; i++) {
                if (i == at) result.AddRange(codec);
                if (i + 1 < args.Count && (i == at || args[i] is "-preset" or "-crf" or "-pix_fmt" or "-tag:v")) i++;
                else result.Add(args[i]);
            }
            return result;
        }
    }
}
