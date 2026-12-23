using RePlays.Capture;
using RePlays.Services;
using RePlays.Utils;
using System;
using System.IO;
using System.Text.Json;

namespace RePlays.Library {
    // what reads the length and the frame rate of a video (ffprobe in the application)
    public interface IMediaProbe {
        double Duration(string videoPath);
        double Fps(string videoPath);
    }

    // what makes the small pictures the interface shows (ffmpeg in the application). Both give back the path the picture
    // has or would have: a picture that could not be made is a path with no file
    public interface IThumbnailMaker {
        string VideoThumbnail(string videoPath, double duration);
        string ScreenshotThumbnail(string imagePath);
    }

    // where the small pictures of a media are, when they are there. Looking never makes one
    public static class ThumbnailFiles {
        public static readonly string[] Extensions = [".jpg", ".webp", ".png"];

        public static string Find(string mediaPath) {
            string thumbs = Path.Combine(Path.GetDirectoryName(mediaPath), ".thumbs");
            string stem = Path.GetFileNameWithoutExtension(mediaPath);
            foreach (string ext in Extensions) {
                string candidate = Path.Combine(thumbs, stem + ext);
                if (File.Exists(candidate)) return candidate;
            }
            return null;
        }
    }

    public enum MetadataUpdate { Unchanged, Written, WriteFailed }

    // the .metadata next to each video, read, made (probing the video when there is none) and updated, one at a time.
    // The rules are the ones the application has always had; the probe, the folder it all happens in, the question of
    // which video is still being recorded and the log are given to it so that it can be tested on a temporary folder
    public sealed class MediaMetadataService {
        readonly Func<string> playsFolder;
        readonly IMediaProbe probe;
        readonly Func<string, bool> isBeingRecorded;
        readonly IFileOps fs;
        readonly Action<string> log;
        readonly object gate = new();

        public MediaMetadataService(Func<string> playsFolder, IMediaProbe probe, Func<string, bool> isBeingRecorded, IFileOps fs = null, Action<string> log = null) {
            this.playsFolder = playsFolder;
            this.probe = probe;
            this.isBeingRecorded = isBeingRecorded ?? (_ => false);
            this.fs = fs ?? DiskFileOps.Instance;
            this.log = log ?? (_ => { });
        }

        public static string SidecarPath(string mediaPath) =>
            Path.Combine(Path.GetDirectoryName(mediaPath), ".thumbs/", Path.GetFileNameWithoutExtension(mediaPath) + ".metadata");

        static bool IsValid(string text) {
            try {
                return JsonSerializer.Deserialize<VideoMetadata>(text) != null;
            }
            catch (Exception) {
                return false;
            }
        }

        // every write of a .metadata goes through here: whole or not at all, under the guard, and a sidecar that cannot be
        // read is copied to .metadata.corrupt before it is replaced (and not replaced when the copy fails)
        bool Write(string metadataPath, VideoMetadata metadata) =>
            GuardedSidecar.Write(playsFolder(), metadataPath, JsonSerializer.Serialize(metadata), IsValid, fs, log);

        public VideoMetadata Get(string videoPath) {
            lock (gate) {
                string metadataPath = SidecarPath(videoPath);
                // a sidecar that cannot be read is never deleted: it may be all that is left of what the user wrote
                var metadata = SidecarFiles.Read(fs, metadataPath, text => JsonSerializer.Deserialize<VideoMetadata>(text),
                    line => log($"Video metadata of '{Path.GetFileName(videoPath)}': {line}"));
                if (metadata != null) metadata.filePath = metadataPath;
                return metadata;
            }
        }

        // the probe is a process and takes as long as it takes: it is made outside the lock, so that whoever only reads a
        // metadata (the listing of the library) is never held up behind it. Two callers can probe the same file at the same
        // time; they find the same thing and the last write wins
        public VideoMetadata GetOrCreate(string videoPath) {
            string metadataPath = SidecarPath(videoPath);
            VideoMetadata existing;
            lock (gate) existing = Get(videoPath);

            if (existing != null) {
                // a metadata created while its video was still recording has no duration yet, and one created before
                // fps was tracked has no fps - fill them in once the file is finished
                if ((existing.duration == 0 || existing.fps == 0) && !isBeingRecorded(videoPath)) {
                    var probedDuration = existing.duration > 0 ? existing.duration : probe.Duration(videoPath);
                    var probedFps = probedDuration > 0 ? probe.Fps(videoPath) : 0;
                    if (probedDuration != existing.duration || probedFps != existing.fps) {
                        lock (gate) {
                            // read again: someone may have written the sidecar (bookmarks, a rename) while the probe ran
                            var current = Get(videoPath) ?? existing;
                            current.duration = probedDuration;
                            current.fps = probedFps;
                            Write(metadataPath, current);
                            return current;
                        }
                    }
                }
                return existing;
            }

            var metadata = new VideoMetadata();
            metadata.duration = isBeingRecorded(videoPath) ? 0 : probe.Duration(videoPath);
            metadata.fps = metadata.duration > 0 ? probe.Fps(videoPath) : 0;
            metadata.filePath = metadataPath;

            lock (gate) {
                var made = Get(videoPath);
                if (made != null) return made;
                log($"Created video metadata for '{Path.GetFileName(videoPath)}'");
                Write(metadataPath, metadata);
                return metadata;
            }
        }

        // screenshots keep their metadata like the videos do but are never probed: an image has no duration or frame rate
        public VideoMetadata GetOrCreateScreenshot(string imagePath) {
            lock (gate) {
                string metadataPath = SidecarPath(imagePath);
                var existing = SidecarFiles.Read(fs, metadataPath, text => JsonSerializer.Deserialize<VideoMetadata>(text),
                    line => log($"Screenshot metadata of '{Path.GetFileName(imagePath)}': {line}"));
                if (existing != null) {
                    existing.filePath = metadataPath;
                    return existing;
                }
                var metadata = new VideoMetadata {
                    filePath = metadataPath,
                    screenshot = new ScreenshotInfo {
                        game = Path.GetFileName(Path.GetDirectoryName(imagePath)),
                        takenAt = File.GetCreationTime(imagePath),
                    },
                };
                Write(metadataPath, metadata);
                return metadata;
            }
        }

        public void UpdateScreenshot(string imagePath, ScreenshotInfo info) {
            lock (gate) {
                var metadata = GetOrCreateScreenshot(imagePath);
                metadata.screenshot = info;
                Write(metadata.filePath, metadata);
            }
        }

        // the read, the decision and the write of one update, with nobody else's write in between. update says whether it
        // changed anything: when it did not, nothing is written (a sidecar a video did not have yet is still made, as in any read)
        public MetadataUpdate TryUpdate(string videoPath, Func<VideoMetadata, bool> update) {
            lock (gate) {
                var metadata = GetOrCreate(videoPath);
                if (!update(metadata)) return MetadataUpdate.Unchanged;
                return Write(metadata.filePath, metadata) ? MetadataUpdate.Written : MetadataUpdate.WriteFailed;
            }
        }

        public VideoMetadata Update(string videoPath, Action<VideoMetadata> update) {
            lock (gate) {
                var metadata = GetOrCreate(videoPath);
                update(metadata);
                Write(metadata.filePath, metadata);
                return metadata;
            }
        }
    }
}
