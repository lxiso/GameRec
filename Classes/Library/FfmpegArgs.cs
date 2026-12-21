using System.Collections.Generic;
using System.Globalization;

namespace RePlays.Library {
    // the argument lists of the ffprobe and ffmpeg calls that take a file name. The names are the user's (a game
    // folder, a title) and are given as separate arguments, never glued into a command line: a name with a quote in it
    // is one argument, whatever the platform
    public static class FfmpegArgs {
        public static List<string> Duration(string videoPath) {
            return ["-i", videoPath, "-show_entries", "format=duration", "-v", "quiet", "-of", "csv=p = 0"];
        }

        public static List<string> Fps(string videoPath) {
            return ["-i", videoPath, "-select_streams", "v:0", "-show_entries", "stream=avg_frame_rate", "-v", "quiet", "-of", "csv=p = 0"];
        }

        // what the import asks of a file before taking it: how long it is, and which streams it has, in one JSON answer
        public static List<string> ProbeForImport(string mediaPath) {
            return ["-v", "error", "-show_entries", "format=duration:stream=codec_type,avg_frame_rate", "-of", "json", "-i", mediaPath];
        }

        // errors are what it prints, nothing when the file is whole
        public static List<string> Verify(string mediaPath) {
            return ["-v", "error", "-i", mediaPath];
        }

        public static List<string> Thumbnail(string videoPath, double seekSeconds, string thumbnailPath) {
            return ["-ss", seekSeconds.ToString(CultureInfo.InvariantCulture), "-y", "-i", videoPath, "-vframes", "1", "-s", "1024x576", thumbnailPath];
        }

        public static List<string> Compress(string inputPath, string preset, string outputPath) {
            return ["-i", inputPath, "-vcodec", "libx264", "-preset", preset, outputPath];
        }
    }
}
