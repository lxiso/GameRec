using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RePlays.Capture;
using RePlays.Editing;
using Xunit;

namespace RePlays.Tests {
    public class EncoderFallbackTests {
        static readonly string[] TenBit = ["-i", "a.mp4", "-c:v", "libx265", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p10le", "-tag:v", "hvc1", "-c:a", "aac", "o.mp4"];
        static readonly string[] Chosen = ["-i", "a.mp4", "-c:v", "libx265", "-crf", "23", "-r", "30", "-c:a", "aac", "o.mp4"];

        static Task<IReadOnlyList<string>> Adapt(string[] args, string encoders, bool cardWorks, List<string> asked = null) =>
            EncoderFallback.AdaptAsync(Guid.NewGuid().ToString(), args, q => {
                asked?.Add(q[^1]);
                return Task.FromResult(q.Contains("-encoders") ? (0, encoders) : (cardWorks ? 0 : 1, ""));
            });

        [Fact]
        public async Task An_encoder_that_is_missing_becomes_the_nearest_one_that_works() {
            const string shipped = "Encoders:\r\n V..... = Video\r\n V....D libx264 x\r\n V..... libsvtav1 x\r\n V....D hevc_nvenc x\r\n A....D aac x\r\n";
            Assert.Equal("-i a.mp4 -c:v hevc_nvenc -cq:v 20 -b:v 0 -pix_fmt p010le -tag:v hvc1 -c:a aac o.mp4", string.Join(' ', await Adapt(TenBit, shipped, true)));
            Assert.Equal("-i a.mp4 -c:v hevc_nvenc -cq:v 23 -b:v 0 -r 30 -c:a aac o.mp4", string.Join(' ', await Adapt(Chosen, shipped, true)));
            Assert.Equal("-i a.mp4 -c:v libsvtav1 -preset 10 -crf 24 -pix_fmt yuv420p10le -c:a aac o.mp4", string.Join(' ', await Adapt(TenBit, shipped, false)));
            Assert.Equal("-i a.mp4 -c:v libx264 -preset veryfast -crf 23 -pix_fmt yuv420p -r 30 -c:a aac o.mp4", string.Join(' ', await Adapt(Chosen, shipped, false)));
        }

        [Fact]
        public async Task A_command_that_can_run_is_left_as_it_is() {
            var asked = new List<string>();
            string[] other = ["-i", "a.mp4", "-c:v", "libx264", "-crf", "18", "o.mp4"];
            Assert.Same(other, await Adapt(other, "", true, asked));
            Assert.Empty(asked);
            Assert.Same(Chosen, await Adapt(Chosen, " V....D libx265 x\n V....D hevc_nvenc x\n", true, asked));
            Assert.Equal(["-encoders"], asked);
        }
    }

    [Collection("Real FFmpeg")]
    public class EncoderFallbackRealTests {
        [Fact]
        public async Task H265_and_ten_bits_come_out_of_the_ffmpeg_that_is_there() {
            var tools = TestFfmpeg.Find();
            if (tools == null) return;
            string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gamerec-enc-" + Guid.NewGuid().ToString("N"))).FullName;
            try {
                var runner = new FfmpegProcessRunner(tools);
                foreach (var (name, codec) in new (string, string[])[] {
                    ("ten.mp4", ["-c:v", "libx265", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p10le", "-tag:v", "hvc1"]),
                    ("chosen.mp4", ["-c:v", "libx265", "-crf", "23", "-r", "30"]),
                }) {
                    string output = Path.Combine(dir, name);
                    var r = await runner.RunAsync(["-v", "error", "-f", "lavfi", "-i", "testsrc2=s=320x240:r=30:d=1", .. codec, output], null, CancellationToken.None);
                    Assert.True(r.ExitCode == 0, r.StdErr);
                    var probe = await tools.ProbeAsync(output);
                    Assert.True(probe.Ok && probe.HasVideo, probe.Error);
                    if (name == "ten.mp4") Assert.Contains("10", probe.PixFmt);
                    Assert.InRange(probe.FormatDuration, 0.95, 1.05);
                }
            }
            finally {
                Directory.Delete(dir, true);
            }
        }
    }
}
