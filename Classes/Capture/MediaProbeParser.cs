using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace RePlays.Capture {
    // one audio stream of a file. Index counts the audio streams only (what -map 0:a:N takes), StreamIndex is the
    // position among all the streams of the container
    public sealed record AudioStreamInfo(
        int Index,
        int StreamIndex,
        string Codec,
        int Channels,
        string Title,
        double? DurationSec,
        double? StartSec);

    // the pure half of ProbeAsync: reads the JSON ffprobe prints for TrimCommands.ProbeStreams. No process here
    public static class MediaProbeParser {
        public static MediaProbe ParseStreams(string json) {
            double formatDuration = 0;
            bool video = false, audio = false;
            string vcodec = null, pix = null;
            double? audioStart = null, videoStreamStart = null;
            var audioStreams = new List<AudioStreamInfo>();
            try {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("format", out var fmt)) formatDuration = Num(fmt, "duration");
                if (double.IsNaN(formatDuration) || double.IsInfinity(formatDuration)) formatDuration = 0;
                if (doc.RootElement.TryGetProperty("streams", out var ss)) {
                    int streamIndex = -1;
                    foreach (var s in ss.EnumerateArray()) {
                        streamIndex++;
                        string type = s.TryGetProperty("codec_type", out var t) ? t.GetString() : null;
                        if (type == "video" && !video) {
                            // a cover image of an mp4 is a video stream with one frame: not what is played
                            video = true;
                            vcodec = s.TryGetProperty("codec_name", out var c) ? c.GetString() : null;
                            pix = s.TryGetProperty("pix_fmt", out var px) ? px.GetString() : null;
                            double vs = Num(s, "start_time");
                            if (!double.IsNaN(vs)) videoStreamStart = vs;
                        }
                        else if (type == "audio") {
                            double a = Num(s, "start_time");
                            if (!audio && !double.IsNaN(a)) audioStart = a;
                            audio = true;
                            double dur = Num(s, "duration");
                            audioStreams.Add(new AudioStreamInfo(
                                audioStreams.Count,
                                Int(s, "index") ?? streamIndex,
                                s.TryGetProperty("codec_name", out var cn) ? cn.GetString() : null,
                                Int(s, "channels") ?? 0,
                                Title(s),
                                double.IsNaN(dur) || double.IsInfinity(dur) ? null : dur,
                                double.IsNaN(a) || double.IsInfinity(a) ? null : a));
                        }
                    }
                }
            }
            catch (JsonException e) {
                return new MediaProbe(false, 0, false, false, null, null, null, null, e.Message);
            }
            catch (InvalidOperationException e) {
                // a JSON whose shape is not the one ffprobe prints (an array where an object is)
                return new MediaProbe(false, 0, false, false, null, null, null, null, e.Message);
            }
            return new MediaProbe(true, formatDuration, video, audio, vcodec, pix, null, null, null) {
                AudioStart = audioStart,
                VideoStreamStart = videoStreamStart,
                AudioStreams = audioStreams,
            };
        }

        private static int? Int(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i) ? i : null;

        private static string Title(JsonElement stream) {
            if (!stream.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object) return null;
            foreach (var p in tags.EnumerateObject()) {
                // ffprobe keeps the case the muxer wrote (title, TITLE)
                if (string.Equals(p.Name, "title", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String) {
                    string v = p.Value.GetString();
                    return string.IsNullOrWhiteSpace(v) ? null : v;
                }
            }
            return null;
        }

        private static double Num(JsonElement e, string name) {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return double.NaN;
            string s = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : double.NaN;
        }
    }
}
