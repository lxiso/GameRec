using System;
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
            // every sound track goes along as it is: the video is replaced by the result, and what is left out would be lost
            return ["-nostdin", "-i", inputPath, "-map", "0:v:0", "-map", "0:a?", "-c:v", "libx264", "-preset", preset, "-c:a", "copy", outputPath];
        }

        // how far a line of progress of ffmpeg is, in seconds ("... size=  256KiB time=00:00:15.50 bitrate=..."). The columns
        // before it change width from one version to another, so it is found by its name. Null when there is none ("time=N/A")
        public static double? ProgressSeconds(string line) {
            int at = line?.IndexOf("time=", StringComparison.Ordinal) ?? -1;
            if (at < 0) return null;
            string value = line[(at + 5)..].TrimStart().Split(' ')[0];
            return TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var time) && time >= TimeSpan.Zero ? time.TotalSeconds : null;
        }
    }
}
