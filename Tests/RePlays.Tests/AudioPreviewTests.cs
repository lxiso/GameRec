using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RePlays.Capture;
using RePlays.Editing;
using RePlays.Library;
using RePlays.Web;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // an inspector that says "link" for the paths it is told about, so that the rules about links can be tested without the
    // right to create one
    sealed class LinkingInspector(List<string> links) : IPathInspector {
        public PathEntryKind Inspect(string fullPath) {
            string trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return links.Any(l => string.Equals(l.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), trimmed, StringComparison.OrdinalIgnoreCase))
                ? PathEntryKind.Link
                : DiskPathInspector.Instance.Inspect(fullPath);
        }
    }

    // the service with fakes for the media, the tools and the clock, over a cache folder in a real temporary folder
    sealed class PreviewRig : IDisposable {
        public ExportEnv Env { get; } = new();
        public string Cfg { get; }
        public string Root { get; }
        public FakeMediaResolver Resolver { get; } = new();
        public MultiProbe Probe { get; } = new();
        public FakeExportRunner Runner { get; }
        public List<string> Logs { get; } = [];
        public DateTime Now { get; set; } = DateTime.UtcNow;
        public AudioPreviewStore Store { get; }
        public AudioPreviewService Service { get; }
        public string External { get; }
        public string LibraryMediaPath { get; }

        public PreviewRig(AudioPreviewLimits limits = null, IPathInspector inspector = null, string root = null, bool createParent = true) {
            Runner = new FakeExportRunner([]);
            Cfg = Path.Combine(Env.Base, "cfg");
            if (createParent) Directory.CreateDirectory(Cfg);
            Root = root ?? Path.Combine(Cfg, "preview-cache");
            External = ExportExternalSourceTests.BuildExternal(Env);
            LibraryMediaPath = Path.Combine(Env.Library, "Games", "clip.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(LibraryMediaPath));
            File.WriteAllText(LibraryMediaPath, "the library media");
            Resolver.Items["ext1"] = new ExportMedia("ext1", External, "match.mp4", "Games", true);
            Resolver.Items["lib1"] = new ExportMedia("lib1", LibraryMediaPath, "clip.mp4", "Games", false);
            Probe.Sources.Add(External);
            Probe.Sources.Add(LibraryMediaPath);
            Probe.SourceProbe = Probes.Media(30, 2);
            // what the tool made: one audio stream, no picture
            Probe.Output = _ => new MediaProbe(true, 5, false, true, null, null, null, null, null) {
                AudioStreams = [new AudioStreamInfo(0, 0, "aac", 2, null, 5, 0)],
            };
            Store = new AudioPreviewStore(new AudioPreviewStoreOptions {
                Root = Root,
                Forbidden = () => [Env.Library, Env.External],
                Inspector = inspector ?? DiskPathInspector.Instance,
                Wait = _ => { },
            });
            Service = new AudioPreviewService(Resolver, Store, Runner, Probe, limits, () => Now, inspector, line => { lock (Logs) Logs.Add(line); });
        }

        public static string After(IReadOnlyList<string> args, string flag) => args[args.ToList().IndexOf(flag) + 1];

        public static IReadOnlyList<string> CacheFiles(string root) =>
            Directory.Exists(root) ? Directory.GetFileSystemEntries(root).Select(Path.GetFileName).Where(n => n != AudioPreviewStore.MarkerName).OrderBy(n => n, StringComparer.Ordinal).ToList() : [];

        public void Dispose() {
            Service.Shutdown(TimeSpan.FromSeconds(2));
            Env.Dispose();
        }
    }

    public class AudioPreviewTests {
        static AudioPreviewRequest Req(string media = "ext1", int track = 1, double start = 0) => new(media, track, start);

        // ---- success -----------------------------------------------------------------------------------------------

        [Fact]
        public async Task A_preview_of_a_track_is_made_in_the_cache_and_nowhere_else() {
            using var rig = new PreviewRig();
            var before = ExportEnv.Snapshot(rig.Env.External);

            var outcome = await rig.Service.PrepareAsync(Req(start: 3.7), "c0rr");

            Assert.True(outcome.Ok, outcome.Code);
            Assert.True(AudioPreviewNames.IsId(outcome.PreviewId));
            Assert.Equal(3, outcome.StartSec);
            Assert.False(outcome.Reused);
            string file = rig.Service.ResolveFile(outcome.PreviewId);
            Assert.Equal(Path.Combine(rig.Root, "pv-" + outcome.PreviewId + ".m4a"), file);
            Assert.True(File.Exists(file));
            // the folder holds the marker and the one file: no temporary is left
            Assert.Equal(["pv-" + outcome.PreviewId + ".m4a"], PreviewRig.CacheFiles(rig.Root));
            Assert.True(File.Exists(Path.Combine(rig.Root, AudioPreviewStore.MarkerName)));

            // the tool was told: whole second start, the track by its index, the window, no picture, a cap on the size, and the output
            // is the temporary name in the cache
            var args = rig.Runner.Calls.Single();
            Assert.Equal("3", PreviewRig.After(args, "-ss"));
            Assert.Equal(rig.External, PreviewRig.After(args, "-i"));
            Assert.Equal("27", PreviewRig.After(args, "-t"));
            Assert.Equal("0:a:1", PreviewRig.After(args, "-map"));
            Assert.Contains("-vn", args);
            Assert.Equal(new AudioPreviewLimits().MaxEntryBytes.ToString(), PreviewRig.After(args, "-fs"));
            Assert.Equal(Path.Combine(rig.Root, "pv-" + outcome.PreviewId + ".part.m4a"), args[^1]);
            Assert.DoesNotContain("-y", args);
            Assert.Contains("-n", args);

            // the external root is as it was, and nothing was made in the Exports of the library or beside the media
            Assert.Equal(before, ExportEnv.Snapshot(rig.Env.External));
            Assert.False(Directory.Exists(Path.Combine(rig.Env.Library, ExportDestinations.LibraryFolderName)));
            Assert.Empty(Directory.GetFileSystemEntries(rig.Env.Library, ExportWorkspace.FolderPrefix + "*", SearchOption.AllDirectories));
        }

        [Fact]
        public async Task A_recording_of_the_library_is_previewed_without_a_file_next_to_it() {
            using var rig = new PreviewRig();
            var folder = Path.GetDirectoryName(rig.LibraryMediaPath);
            var before = Directory.GetFileSystemEntries(folder).OrderBy(x => x).ToList();

            var outcome = await rig.Service.PrepareAsync(Req("lib1", 0), "x");

            Assert.True(outcome.Ok, outcome.Code);
            Assert.Equal(before, Directory.GetFileSystemEntries(folder).OrderBy(x => x).ToList());
            Assert.False(Directory.Exists(Path.Combine(rig.Env.Library, ExportDestinations.LibraryFolderName)));
        }

        [Fact]
        public async Task The_window_is_bounded_and_never_goes_past_the_end() {
            using var rig = new PreviewRig();
            rig.Probe.SourceProbe = Probes.Media(600, 1);
            var long1 = await rig.Service.PrepareAsync(Req(track: 0, start: 100), "a");
            Assert.True(long1.Ok);
            Assert.Equal("60", PreviewRig.After(rig.Runner.Calls[0], "-t"));

            var tail = await rig.Service.PrepareAsync(Req(track: 0, start: 590), "b");
            Assert.True(tail.Ok);
            Assert.Equal("10", PreviewRig.After(rig.Runner.Calls[1], "-t"));
        }

        // ---- duplicates --------------------------------------------------------------------------------------------

        [Fact]
        public async Task The_same_preview_asked_again_is_the_same_file_and_runs_nothing() {
            using var rig = new PreviewRig();
            var first = await rig.Service.PrepareAsync(Req(start: 5), "a");
            var second = await rig.Service.PrepareAsync(Req(start: 5.9), "b");

            Assert.True(first.Ok && second.Ok);
            Assert.Equal(first.PreviewId, second.PreviewId);
            Assert.False(first.Reused);
            Assert.True(second.Reused);
            Assert.Single(rig.Runner.Calls);
            Assert.Equal(1, rig.Service.Ready);
            Assert.Single(PreviewRig.CacheFiles(rig.Root));
        }

        [Fact]
        public async Task Requests_that_arrive_while_it_is_made_share_one_run() {
            using var rig = new PreviewRig();
            var release = new TaskCompletionSource();
            rig.Runner.Script = async (args, onStdout, cancel) => {
                await release.Task.WaitAsync(cancel);
                return FakeExportRunner.Default(args, onStdout);
            };

            var a = rig.Service.PrepareAsync(Req(), "a");
            var b = rig.Service.PrepareAsync(Req(), "b");
            var c = rig.Service.PrepareAsync(Req(), "c");
            await Task.Delay(100);
            Assert.Equal(1, rig.Service.Pending);
            release.SetResult();
            var all = await Task.WhenAll(a, b, c);

            Assert.All(all, o => Assert.True(o.Ok, o.Code));
            Assert.Single(all.Select(o => o.PreviewId).Distinct());
            Assert.Single(rig.Runner.Calls);
            Assert.Equal(1, all.Count(o => !o.Reused));
        }

        [Fact]
        public async Task Another_track_or_another_window_is_another_preview() {
            using var rig = new PreviewRig();
            var t0 = await rig.Service.PrepareAsync(Req(track: 0), "a");
            var t1 = await rig.Service.PrepareAsync(Req(track: 1), "b");
            var later = await rig.Service.PrepareAsync(Req(track: 1, start: 10), "c");
            Assert.Equal(3, new[] { t0.PreviewId, t1.PreviewId, later.PreviewId }.Distinct().Count());
            Assert.Equal(3, rig.Runner.Calls.Count);
        }

        [Fact]
        public async Task A_changed_source_is_not_answered_with_the_old_preview() {
            using var rig = new PreviewRig();
            var first = await rig.Service.PrepareAsync(Req(), "a");
            File.WriteAllText(rig.External, "the media, replaced by a longer one");
            var second = await rig.Service.PrepareAsync(Req(), "b");
            Assert.NotEqual(first.PreviewId, second.PreviewId);
        }

        [Fact]
        public async Task A_preview_whose_file_was_taken_away_is_made_again() {
            using var rig = new PreviewRig();
            var first = await rig.Service.PrepareAsync(Req(), "a");
            File.Delete(rig.Service.ResolveFile(first.PreviewId));
            Assert.Null(rig.Service.ResolveFile(first.PreviewId));
            var second = await rig.Service.PrepareAsync(Req(), "b");
            Assert.True(second.Ok);
            Assert.NotEqual(first.PreviewId, second.PreviewId);
            Assert.Equal(2, rig.Runner.Calls.Count);
        }

        // ---- invalid media, track, path ----------------------------------------------------------------------------

        [Theory]
        [InlineData("nope")]
        [InlineData("")]
        [InlineData(null)]
        [InlineData("../../etc/passwd")]
        [InlineData(@"..\..\Windows\System32\drivers\etc\hosts")]
        [InlineData("C:\\Users\\x\\clip.mp4")]
        [InlineData("/etc/passwd")]
        public async Task A_media_that_is_not_an_id_of_the_host_is_unknown_and_nothing_runs(string media) {
            using var rig = new PreviewRig();
            var outcome = await rig.Service.PrepareAsync(Req(media), "a");
            Assert.False(outcome.Ok);
            Assert.Equal(AudioPreviewCodes.UnknownMedia, outcome.Code);
            Assert.Empty(rig.Runner.Calls);
            Assert.False(Directory.Exists(rig.Root));
        }

        [Fact]
        public async Task A_path_the_resolver_returns_that_is_not_a_plain_file_is_not_trusted() {
            using var rig = new PreviewRig();
            rig.Resolver.Items["rel"] = new ExportMedia("rel", "clip.mp4", "clip.mp4", null, false);
            rig.Resolver.Items["dir"] = new ExportMedia("dir", rig.Env.External, "x.mp4", null, true);
            rig.Resolver.Items["gone"] = new ExportMedia("gone", Path.Combine(rig.Env.External, "gone.mp4"), "gone.mp4", null, true);
            rig.Resolver.Items["inside"] = new ExportMedia("inside", Path.Combine(rig.Env.Library, ExportWorkspace.FolderPrefix + "abc", "x.mp4"), "x.mp4", null, false);
            foreach (string id in new[] { "rel", "dir", "gone", "inside" }) {
                var outcome = await rig.Service.PrepareAsync(Req(id), "a");
                Assert.Equal(AudioPreviewCodes.UnknownMedia, outcome.Code);
            }
            Assert.Empty(rig.Runner.Calls);
        }

        [Theory]
        [InlineData(-1, 0)]
        [InlineData(64, 0)]
        [InlineData(1000000, 0)]
        [InlineData(0, -1)]
        [InlineData(0, double.NaN)]
        [InlineData(0, double.PositiveInfinity)]
        [InlineData(0, double.NegativeInfinity)]
        [InlineData(0, 1e12)]
        public async Task A_track_or_a_start_out_of_range_is_an_invalid_request(int track, double start) {
            using var rig = new PreviewRig();
            var outcome = await rig.Service.PrepareAsync(Req(track: track, start: start), "a");
            Assert.Equal(AudioPreviewCodes.InvalidRequest, outcome.Code);
            Assert.Empty(rig.Runner.Calls);
            Assert.Null((await rig.Service.PrepareAsync(null, "a")).PreviewId);
        }

        [Fact]
        public async Task A_track_the_media_does_not_have_is_unknown_and_a_start_past_the_end_is_invalid() {
            using var rig = new PreviewRig();
            var noTrack = await rig.Service.PrepareAsync(Req(track: 5), "a");
            Assert.Equal(AudioPreviewCodes.UnknownTrack, noTrack.Code);
            var past = await rig.Service.PrepareAsync(Req(track: 0, start: 30), "b");
            Assert.Equal(AudioPreviewCodes.InvalidRequest, past.Code);
            Assert.Empty(rig.Runner.Calls);
            Assert.Empty(PreviewRig.CacheFiles(rig.Root));
        }

        [Fact]
        public async Task A_media_that_cannot_be_probed_is_unreadable() {
            using var rig = new PreviewRig();
            rig.Probe.SourceProbe = new MediaProbe(false, 0, false, false, null, null, null, null, "SECRET probe text");
            var outcome = await rig.Service.PrepareAsync(Req(), "a");
            Assert.Equal(AudioPreviewCodes.UnreadableSource, outcome.Code);
            Assert.Empty(rig.Runner.Calls);
        }

        // ---- failures of the tool ------------------------------------------------------------------------------------

        [Fact]
        public async Task A_failed_tool_is_a_code_the_text_stays_in_the_log_with_the_correlation_and_nothing_is_kept() {
            using var rig = new PreviewRig();
            rig.Runner.Script = (args, _, _) => {
                File.WriteAllText(args[^1], "half");
                return Task.FromResult(new ExportProcessResult(1, false, "SECRET ffmpeg said: Invalid data found"));
            };

            var outcome = await rig.Service.PrepareAsync(Req(), "corr-77");

            Assert.Equal(AudioPreviewCodes.ProcessFailed, outcome.Code);
            Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(outcome));
            Assert.Contains(rig.Logs, l => l.Contains("[corr-77]") && l.Contains("SECRET ffmpeg said"));
            Assert.Empty(PreviewRig.CacheFiles(rig.Root));
            Assert.Equal(0, rig.Service.Pending + rig.Service.Ready);

            // not remembered as a failure: the next request tries again
            rig.Runner.Script = null;
            Assert.True((await rig.Service.PrepareAsync(Req(), "again")).Ok);
        }

        [Fact]
        public async Task A_tool_that_times_out_is_a_code_and_the_limit_of_the_service_stops_a_tool_that_never_answers() {
            using var rig = new PreviewRig();
            rig.Runner.Script = (_, _, _) => Task.FromResult(new ExportProcessResult(-1, TimedOut: true));
            Assert.Equal(AudioPreviewCodes.ProcessTimedOut, (await rig.Service.PrepareAsync(Req(), "a")).Code);

            using var slow = new PreviewRig(new AudioPreviewLimits { RunTimeout = TimeSpan.FromMilliseconds(300) });
            bool sawCancel = false;
            slow.Runner.Script = async (_, _, cancel) => {
                try {
                    await Task.Delay(Timeout.Infinite, cancel);
                }
                catch (OperationCanceledException) {
                    sawCancel = true;
                    throw;
                }
                return new ExportProcessResult(0);
            };
            var outcome = await slow.Service.PrepareAsync(Req(), "b");
            Assert.Equal(AudioPreviewCodes.ProcessTimedOut, outcome.Code);
            Assert.True(sawCancel);
            Assert.Empty(PreviewRig.CacheFiles(slow.Root));
        }

        [Fact]
        public async Task An_output_that_is_not_one_audio_stream_or_is_empty_or_too_big_is_rejected_and_removed() {
            using var rig = new PreviewRig();
            rig.Probe.Output = _ => Probes.Media(5, 1);   // has a picture
            Assert.Equal(AudioPreviewCodes.VerificationRejected, (await rig.Service.PrepareAsync(Req(), "a")).Code);
            Assert.Empty(PreviewRig.CacheFiles(rig.Root));

            rig.Probe.Output = _ => new MediaProbe(true, 5, false, true, null, null, null, null, null) {
                AudioStreams = [new AudioStreamInfo(0, 0, "aac", 2, null, 5, 0), new AudioStreamInfo(1, 1, "aac", 2, null, 5, 0)],
            };
            Assert.Equal(AudioPreviewCodes.VerificationRejected, (await rig.Service.PrepareAsync(Req(), "b")).Code);

            rig.Probe.Output = _ => new MediaProbe(true, 500, false, true, null, null, null, null, null) {
                AudioStreams = [new AudioStreamInfo(0, 0, "aac", 2, null, 500, 0)],
            };
            Assert.Equal(AudioPreviewCodes.VerificationRejected, (await rig.Service.PrepareAsync(Req(), "c")).Code);

            rig.Probe.Output = _ => Probes.Media(5, 1) with { HasVideo = false };
            rig.Runner.Script = (args, _, _) => {
                File.WriteAllBytes(args[^1], []);
                return Task.FromResult(new ExportProcessResult(0));
            };
            Assert.Equal(AudioPreviewCodes.VerificationRejected, (await rig.Service.PrepareAsync(Req(), "d")).Code);

            using var small = new PreviewRig(new AudioPreviewLimits { MaxEntryBytes = 2 });
            small.Probe.Output = rig.Probe.Output;
            Assert.Equal(AudioPreviewCodes.VerificationRejected, (await small.Service.PrepareAsync(Req(), "e")).Code);
            Assert.Empty(PreviewRig.CacheFiles(small.Root));
            Assert.Empty(PreviewRig.CacheFiles(rig.Root));
        }

        [Fact]
        public async Task A_tool_that_made_no_file_is_rejected() {
            using var rig = new PreviewRig();
            rig.Runner.Script = (_, _, _) => Task.FromResult(new ExportProcessResult(0));
            Assert.Equal(AudioPreviewCodes.VerificationRejected, (await rig.Service.PrepareAsync(Req(), "a")).Code);
        }

        [Fact]
        public async Task An_exception_of_the_runner_is_an_unexpected_code_without_its_text() {
            using var rig = new PreviewRig();
            rig.Runner.Script = (_, _, _) => throw new InvalidOperationException("SECRET stack detail");
            var outcome = await rig.Service.PrepareAsync(Req(), "z1");
            Assert.Equal(AudioPreviewCodes.Unexpected, outcome.Code);
            Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(outcome));
            Assert.Contains(rig.Logs, l => l.Contains("[z1]") && l.Contains("SECRET stack detail"));
        }

        // ---- cancel ----------------------------------------------------------------------------------------------------

        [Fact]
        public async Task A_cancel_stops_the_tool_and_leaves_no_file() {
            using var rig = new PreviewRig();
            var started = new TaskCompletionSource();
            bool sawCancel = false;
            rig.Runner.Script = async (args, _, cancel) => {
                File.WriteAllText(args[^1], "partial");
                started.SetResult();
                try {
                    await Task.Delay(Timeout.Infinite, cancel);
                }
                catch (OperationCanceledException) {
                    sawCancel = true;
                    throw;
                }
                return new ExportProcessResult(0);
            };
            using var cts = new CancellationTokenSource();
            var pending = rig.Service.PrepareAsync(Req(), "a", cts.Token);
            await started.Task;
            Assert.True(File.Exists(Directory.GetFiles(rig.Root, "*.part.m4a").Single()));

            cts.Cancel();
            var outcome = await pending;

            Assert.Equal(AudioPreviewCodes.Cancelled, outcome.Code);
            Assert.True(await rig.Service.WhenIdleAsync(TimeSpan.FromSeconds(5)) || rig.Service.Pending == 0);
            await Eventually(() => sawCancel && PreviewRig.CacheFiles(rig.Root).Count == 0);
            Assert.Equal(0, rig.Service.Pending + rig.Service.Ready);
        }

        [Fact]
        public async Task The_run_goes_on_while_someone_still_waits_and_stops_when_the_last_one_leaves() {
            using var rig = new PreviewRig();
            var started = new TaskCompletionSource();
            bool sawCancel = false;
            rig.Runner.Script = async (args, _, cancel) => {
                started.TrySetResult();
                try {
                    await Task.Delay(Timeout.Infinite, cancel);
                }
                catch (OperationCanceledException) {
                    sawCancel = true;
                    throw;
                }
                return new ExportProcessResult(0);
            };
            using var one = new CancellationTokenSource();
            using var two = new CancellationTokenSource();
            var a = rig.Service.PrepareAsync(Req(), "a", one.Token);
            var b = rig.Service.PrepareAsync(Req(), "b", two.Token);
            await started.Task;

            one.Cancel();
            Assert.Equal(AudioPreviewCodes.Cancelled, (await a).Code);
            await Task.Delay(150);
            Assert.False(sawCancel);
            Assert.Equal(1, rig.Service.Pending);

            two.Cancel();
            Assert.Equal(AudioPreviewCodes.Cancelled, (await b).Code);
            await Eventually(() => sawCancel && rig.Service.Pending == 0);
        }

        [Fact]
        public async Task A_request_already_cancelled_runs_nothing() {
            using var rig = new PreviewRig();
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            var outcome = await rig.Service.PrepareAsync(Req(), "a", cts.Token);
            Assert.Equal(AudioPreviewCodes.Cancelled, outcome.Code);
            await Eventually(() => rig.Service.Pending == 0);
            Assert.Empty(PreviewRig.CacheFiles(rig.Root));
        }

        [Fact]
        public async Task Closing_the_service_cancels_what_runs_and_removes_what_is_ready() {
            using var rig = new PreviewRig();
            var ready = await rig.Service.PrepareAsync(Req(track: 0), "a");
            Assert.True(ready.Ok);
            var started = new TaskCompletionSource();
            rig.Runner.Script = async (args, _, cancel) => {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancel);
                return new ExportProcessResult(0);
            };
            var running = rig.Service.PrepareAsync(Req(track: 1), "b");
            await started.Task;

            rig.Service.Shutdown(TimeSpan.FromSeconds(5));

            Assert.Equal(AudioPreviewCodes.Cancelled, (await running).Code);
            Assert.Empty(PreviewRig.CacheFiles(rig.Root));
            Assert.Equal(AudioPreviewCodes.ShuttingDown, (await rig.Service.PrepareAsync(Req(), "c")).Code);
        }

        // ---- concurrency and size ----------------------------------------------------------------------------------------

        [Fact]
        public async Task Only_so_many_run_at_once_and_only_so_many_wait() {
            using var rig = new PreviewRig(new AudioPreviewLimits { MaxConcurrent = 1, MaxPending = 3 });
            var release = new TaskCompletionSource();
            rig.Runner.Script = async (args, onStdout, cancel) => {
                await release.Task.WaitAsync(cancel);
                return FakeExportRunner.Default(args, onStdout);
            };
            rig.Probe.SourceProbe = Probes.Media(30, 5);
            var first = Enumerable.Range(0, 3).Select(i => rig.Service.PrepareAsync(Req(track: i), "p" + i)).ToList();
            await Eventually(() => rig.Service.Pending == 3);

            var refused = await rig.Service.PrepareAsync(Req(track: 3), "p3");
            Assert.Equal(AudioPreviewCodes.TooManyPreviews, refused.Code);

            release.SetResult();
            var done = await Task.WhenAll(first);
            Assert.All(done, o => Assert.True(o.Ok, o.Code));
            Assert.Equal(1, rig.Runner.MaxActive);
            Assert.Equal(3, rig.Runner.Calls.Count);
        }

        [Fact]
        public async Task The_cache_keeps_a_number_of_previews_and_a_total_size_and_forgets_the_oldest_use_first() {
            using var rig = new PreviewRig(new AudioPreviewLimits { MaxEntries = 2 });
            rig.Probe.SourceProbe = Probes.Media(30, 3);
            var a = await rig.Service.PrepareAsync(Req(track: 0), "a");
            rig.Now = rig.Now.AddSeconds(1);
            var b = await rig.Service.PrepareAsync(Req(track: 1), "b");
            rig.Now = rig.Now.AddSeconds(1);
            // a is used again: b is now the oldest
            Assert.True((await rig.Service.PrepareAsync(Req(track: 0), "a2")).Reused);
            rig.Now = rig.Now.AddSeconds(1);
            var c = await rig.Service.PrepareAsync(Req(track: 2), "c");

            Assert.True(c.Ok);
            Assert.Equal(2, rig.Service.Ready);
            Assert.NotNull(rig.Service.ResolveFile(a.PreviewId));
            Assert.Null(rig.Service.ResolveFile(b.PreviewId));
            Assert.NotNull(rig.Service.ResolveFile(c.PreviewId));
            Assert.Equal(2, PreviewRig.CacheFiles(rig.Root).Count);

            // by size: each file is 3 bytes
            using var small = new PreviewRig(new AudioPreviewLimits { MaxTotalBytes = 7 });
            small.Probe.SourceProbe = Probes.Media(30, 3);
            await small.Service.PrepareAsync(Req(track: 0), "a");
            small.Now = small.Now.AddSeconds(1);
            await small.Service.PrepareAsync(Req(track: 1), "b");
            small.Now = small.Now.AddSeconds(1);
            await small.Service.PrepareAsync(Req(track: 2), "c");
            Assert.Equal(2, small.Service.Ready);
            Assert.True(small.Service.TotalBytes <= 7);
        }

        [Fact]
        public async Task A_preview_not_used_for_a_while_is_removed() {
            using var rig = new PreviewRig(new AudioPreviewLimits { Ttl = TimeSpan.FromMinutes(5) });
            var first = await rig.Service.PrepareAsync(Req(), "a");
            string file = rig.Service.ResolveFile(first.PreviewId);
            rig.Now = rig.Now.AddMinutes(4);
            rig.Service.Maintain();
            Assert.True(File.Exists(file));

            rig.Now = rig.Now.AddMinutes(6);
            rig.Service.Maintain();
            Assert.False(File.Exists(file));
            Assert.Null(rig.Service.ResolveFile(first.PreviewId));
            Assert.Equal(0, rig.Service.Ready);
        }

        // ---- the old files of the cache --------------------------------------------------------------------------------

        static string Old(string path, string content = "x") {
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-3));
            return path;
        }

        [Fact]
        public async Task The_sweep_removes_old_files_nobody_holds_and_nothing_else() {
            using var rig = new PreviewRig();
            var live = await rig.Service.PrepareAsync(Req(), "a");
            string id1 = AudioPreviewStore.NewId(), id2 = AudioPreviewStore.NewId(), id3 = AudioPreviewStore.NewId(), id4 = AudioPreviewStore.NewId();
            string oldFinal = Old(Path.Combine(rig.Root, "pv-" + id1 + ".m4a"));
            string oldPart = Old(Path.Combine(rig.Root, "pv-" + id2 + ".part.m4a"));
            string young = Path.Combine(rig.Root, "pv-" + id3 + ".m4a");
            File.WriteAllText(young, "x");
            string other = Old(Path.Combine(rig.Root, "notes.txt"));
            string notOurName = Old(Path.Combine(rig.Root, "pv-" + id1 + ".mp3"));
            string uppercase = Old(Path.Combine(rig.Root, "PV-" + id1.ToUpperInvariant() + ".M4A"));
            string dir = Path.Combine(rig.Root, "pv-" + id4 + ".m4a");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "inside.txt"), "keep");
            Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddHours(-3));

            var result = rig.Service.SweepOrphans();

            Assert.Equal(2, result.Removed);
            Assert.False(File.Exists(oldFinal));
            Assert.False(File.Exists(oldPart));
            Assert.True(File.Exists(young));
            Assert.True(File.Exists(other));
            Assert.True(File.Exists(notOurName));
            Assert.True(File.Exists(Path.Combine(dir, "inside.txt")));
            Assert.True(File.Exists(rig.Service.ResolveFile(live.PreviewId)));
            if (!OperatingSystem.IsWindows()) Assert.True(File.Exists(uppercase));
        }

        [Fact]
        public void The_sweep_does_nothing_in_a_folder_that_is_not_marked() {
            using var rig = new PreviewRig();
            Directory.CreateDirectory(rig.Root);
            string old = Old(Path.Combine(rig.Root, "pv-" + AudioPreviewStore.NewId() + ".m4a"));
            var result = rig.Service.SweepOrphans();
            Assert.Equal(0, result.Removed);
            Assert.True(File.Exists(old));

            // with a marker that is not ours, the same
            File.WriteAllText(Path.Combine(rig.Root, AudioPreviewStore.MarkerName), "{\"kind\":\"something else\"}");
            Assert.Equal(0, rig.Service.SweepOrphans().Removed);
            Assert.True(File.Exists(old));
        }

        [Fact]
        public async Task The_lazy_sweep_of_a_request_removes_the_old_files_of_a_crashed_run() {
            using var rig = new PreviewRig();
            Assert.True((await rig.Service.PrepareAsync(Req(), "a")).Ok);   // the folder exists and is marked now
            string old = Old(Path.Combine(rig.Root, "pv-" + AudioPreviewStore.NewId() + ".m4a"));
            rig.Now = rig.Now.AddMinutes(10);
            Assert.True((await rig.Service.PrepareAsync(Req(track: 0), "b")).Ok);
            Assert.False(File.Exists(old));
        }

        [Fact]
        public void A_link_with_the_name_of_a_preview_is_removed_without_touching_its_target() {
            using var rig = new PreviewRig();
            Directory.CreateDirectory(rig.Root);
            Assert.True(rig.Store.TryEnsureRoot([], out _));
            string target = Path.Combine(rig.Env.Other, "precious.txt");
            File.WriteAllText(target, "precious");
            string link = Path.Combine(rig.Root, "pv-" + AudioPreviewStore.NewId() + ".m4a");
            try {
                File.CreateSymbolicLink(link, target);
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or PlatformNotSupportedException) {
                return;   // no right to make a link here
            }
            File.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-5));
            rig.Service.SweepOrphans();
            Assert.Equal("precious", File.ReadAllText(target));
        }

        // ---- the folder of the cache ---------------------------------------------------------------------------------------

        [Fact]
        public async Task A_folder_that_was_there_with_something_in_it_is_never_adopted() {
            using var rig = new PreviewRig();
            Directory.CreateDirectory(rig.Root);
            File.WriteAllText(Path.Combine(rig.Root, "someone-elses.txt"), "theirs");

            var outcome = await rig.Service.PrepareAsync(Req(), "a");

            Assert.Equal(AudioPreviewCodes.CacheUnavailable, outcome.Code);
            Assert.Empty(rig.Runner.Calls);
            Assert.Equal(["someone-elses.txt"], Directory.GetFileSystemEntries(rig.Root).Select(Path.GetFileName));
        }

        [Fact]
        public async Task An_empty_folder_is_adopted_and_a_foreign_marker_is_not() {
            using var rig = new PreviewRig();
            Directory.CreateDirectory(rig.Root);
            Assert.True((await rig.Service.PrepareAsync(Req(), "a")).Ok);

            using var foreign = new PreviewRig();
            Directory.CreateDirectory(foreign.Root);
            File.WriteAllText(Path.Combine(foreign.Root, AudioPreviewStore.MarkerName), "{\"kind\":\"other-app\"}");
            Assert.Equal(AudioPreviewCodes.CacheUnavailable, (await foreign.Service.PrepareAsync(Req(), "b")).Code);
            File.WriteAllText(Path.Combine(foreign.Root, AudioPreviewStore.MarkerName), "not json at all");
            Assert.Equal(AudioPreviewCodes.CacheUnavailable, (await foreign.Service.PrepareAsync(Req(), "c")).Code);
            Assert.Empty(foreign.Runner.Calls);
        }

        [Fact]
        public void The_cache_is_never_made_in_or_around_the_library_a_reference_or_the_media() {
            using var rig = new PreviewRig();
            // the library folder, a folder under it, the external root, the folder of the media, and a folder that holds the library
            var cases = new Func<PreviewRig, string>[] {
                r => Path.Combine(r.Env.Library, "cache"),
                r => r.Env.Library,
                r => Path.Combine(r.Env.External, "cache"),
                r => Path.Combine(r.Env.External, "Games"),
                r => r.Env.Base,
            };
            foreach (var pick in cases) {
                string root = pick(rig);
                var store = new AudioPreviewStore(new AudioPreviewStoreOptions { Root = root, Forbidden = () => [rig.Env.Library, rig.Env.External] });
                Assert.False(store.TryEnsureRoot([Path.GetDirectoryName(rig.External)], out string why), root);
                Assert.NotNull(why);
                Assert.False(File.Exists(Path.Combine(root, AudioPreviewStore.MarkerName)), root);
            }
        }

        [Fact]
        public void The_folder_of_the_media_being_previewed_is_refused_even_when_nobody_listed_it() {
            using var rig = new PreviewRig();
            string beside = Path.Combine(rig.Env.Other, "media");
            Directory.CreateDirectory(beside);
            var store = new AudioPreviewStore(new AudioPreviewStoreOptions { Root = Path.Combine(beside, "cache") });
            Assert.False(store.TryEnsureRoot([beside], out _));
            Assert.False(Directory.Exists(Path.Combine(beside, "cache")));
            Assert.False(store.TryEnsureRoot([Path.Combine(beside, "cache")], out _));
        }

        [Fact]
        public async Task A_cache_folder_that_is_a_link_or_a_file_or_has_no_parent_is_refused() {
            var links = new List<string>();
            using var linked = new PreviewRig(inspector: new LinkingInspector(links));
            Directory.CreateDirectory(linked.Root);
            links.Add(linked.Root);
            Assert.Equal(AudioPreviewCodes.CacheUnavailable, (await linked.Service.PrepareAsync(Req(), "a")).Code);

            using var asFile = new PreviewRig();
            File.WriteAllText(asFile.Root, "a file");
            Assert.Equal(AudioPreviewCodes.CacheUnavailable, (await asFile.Service.PrepareAsync(Req(), "b")).Code);
            Assert.Equal("a file", File.ReadAllText(asFile.Root));

            using var orphan = new PreviewRig(createParent: false);
            Assert.Equal(AudioPreviewCodes.CacheUnavailable, (await orphan.Service.PrepareAsync(Req(), "c")).Code);
            Assert.False(Directory.Exists(orphan.Cfg));

            using var relative = new PreviewRig(root: Path.Combine("relative", "cache"));
            Assert.Equal(AudioPreviewCodes.CacheUnavailable, (await relative.Service.PrepareAsync(Req(), "d")).Code);
            Assert.False(Directory.Exists(Path.Combine("relative", "cache")));
        }

        [Fact]
        public async Task On_unix_a_folder_that_others_can_write_is_refused_and_a_new_one_is_private() {
            if (OperatingSystem.IsWindows()) return;
            using var rig = new PreviewRig();
            Assert.True((await rig.Service.PrepareAsync(Req(), "a")).Ok);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(rig.Root));

            File.SetUnixFileMode(rig.Root, File.GetUnixFileMode(rig.Root) | UnixFileMode.OtherWrite);
            Assert.Equal(AudioPreviewCodes.CacheUnavailable, (await rig.Service.PrepareAsync(Req(track: 0), "b")).Code);
        }

        // ---- the code does not do what it must never do --------------------------------------------------------------------------

        [Fact]
        public void The_preview_code_never_overwrites_deletes_a_folder_or_uses_the_shared_temp_folder() {
            string classes = FindClasses();
            var files = Directory.GetFiles(Path.Combine(classes, "Editing"), "AudioPreview*.cs").Append(Path.Combine(classes, "Web", "AudioPreviewFileProvider.cs")).ToList();
            Assert.Equal(4, files.Count);
            foreach (string file in files) {
                string text = File.ReadAllText(file);
                foreach (string forbidden in new[] { "\"-y\"", "overwrite: true", "FileMode.Create,", "FileMode.Truncate", "File.Copy(", "Directory.Delete(", "recursive: true", "GetTempPath", "GetTempFileName" })
                    Assert.False(text.Contains(forbidden), $"{Path.GetFileName(file)} has {forbidden}");
            }
        }

        static string FindClasses() {
            string dir = AppContext.BaseDirectory;
            for (int i = 0; i < 10 && dir != null; i++, dir = Path.GetDirectoryName(dir)) {
                string candidate = Path.Combine(dir, "Classes", "Editing");
                if (Directory.Exists(candidate)) return Path.Combine(dir, "Classes");
            }
            throw new DirectoryNotFoundException("Classes");
        }

        internal static async Task Eventually(Func<bool> condition, int milliseconds = 5000) {
            var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
            while (!condition()) {
                if (DateTime.UtcNow > until) Assert.Fail("the condition did not become true");
                await Task.Delay(20);
            }
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    public class AudioPreviewMessagesTests {
        sealed class MessageRig : IDisposable {
            public PreviewRig Rig2 { get; }
            public List<(string Name, string Json)> Sent { get; } = [];
            public AudioPreviewMessages Messages { get; }

            public MessageRig(AudioPreviewLimits limits = null) {
                Rig2 = new PreviewRig(limits);
                Messages = new AudioPreviewMessages(Rig2.Service, (name, json) => { lock (Sent) Sent.Add((name, json)); }, () => "http://localhost:3001/media/TOKEN/", line => { lock (Rig2.Logs) Rig2.Logs.Add(line); });
            }

            public JsonElement Reply(int index = 0) {
                lock (Sent) return JsonDocument.Parse(Sent.Where(s => s.Name == "AudioPreview").ElementAt(index).Json).RootElement.Clone();
            }

            public void Dispose() {
                Rig2.Dispose();
            }
        }

        static string Prepare(string requestId = "r1", string media = "ext1", int? track = 1, double? start = null, string extra = null) {
            var sb = new StringBuilder("{");
            if (requestId != null) sb.Append($"\"requestId\":\"{requestId}\",");
            sb.Append($"\"mediaId\":\"{media}\"");
            if (track != null) sb.Append($",\"trackIndex\":{track}");
            if (start != null) sb.Append($",\"startSec\":{start.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            if (extra != null) sb.Append(',').Append(extra);
            return sb.Append('}').ToString();
        }

        [Fact]
        public async Task A_prepare_answers_later_with_the_address_of_the_preview_the_correlation_and_no_path() {
            using var rig = new MessageRig();
            rig.Messages.Handle("AudioPreviewPrepare", Prepare(start: 2));
            Assert.True(await rig.Messages.WhenIdleAsync(TimeSpan.FromSeconds(5)));
            // the reply is told before the entry of the request leaves; wait for it
            await AudioPreviewTests.Eventually(() => { lock (rig.Sent) return rig.Sent.Count == 1; });

            var reply = rig.Reply();
            Assert.True(reply.GetProperty("ok").GetBoolean());
            Assert.Equal("r1", reply.GetProperty("requestId").GetString());
            Assert.Equal("ext1", reply.GetProperty("mediaId").GetString());
            Assert.Equal(1, reply.GetProperty("trackIndex").GetInt32());
            Assert.Matches("^[0-9a-f]{8}$", reply.GetProperty("correlationId").GetString());
            string id = reply.GetProperty("previewId").GetString();
            Assert.Equal($"http://localhost:3001/media/TOKEN/.pv/{id}.m4a", reply.GetProperty("url").GetString());
            Assert.Equal(2, reply.GetProperty("startSec").GetDouble());
            string json = rig.Sent[0].Json;
            Assert.DoesNotContain(rig.Rig2.Root, json);
            Assert.DoesNotContain(rig.Rig2.External, json);
            Assert.DoesNotContain(rig.Rig2.Env.Base, json);
        }

        [Fact]
        public async Task A_message_with_paths_in_any_field_does_not_change_where_anything_is_made() {
            using var rig = new MessageRig();
            string evil = Path.Combine(rig.Rig2.Env.Other, "evil").Replace("\\", "\\\\");
            string extra = $"\"path\":\"{evil}\",\"output\":\"{evil}\",\"cacheDir\":\"{evil}\",\"destinationId\":\"{evil}\",\"format\":\"wav\",\"length\":9999,\"file\":\"{evil}\"";
            rig.Messages.Handle("AudioPreviewPrepare", Prepare(extra: extra));
            await rig.Messages.WhenIdleAsync(TimeSpan.FromSeconds(5));
            await AudioPreviewTests.Eventually(() => { lock (rig.Sent) return rig.Sent.Count == 1; });

            Assert.True(rig.Reply().GetProperty("ok").GetBoolean());
            Assert.False(Directory.Exists(Path.Combine(rig.Rig2.Env.Other, "evil")));
            var args = rig.Rig2.Runner.Calls.Single();
            Assert.StartsWith(rig.Rig2.Root, args[^1]);
            Assert.DoesNotContain(args, a => a.Contains("evil") || a == "wav");
            Assert.Equal("30", PreviewRig.After(args, "-t"));
        }

        [Theory]
        [InlineData(null, "ext1", 1)]
        [InlineData("bad id with spaces", "ext1", 1)]
        [InlineData("r1", "ext1", null)]
        [InlineData("r1", "", 1)]
        public async Task A_message_without_a_valid_request_id_media_or_track_is_an_invalid_request(string requestId, string media, int? track) {
            using var rig = new MessageRig();
            rig.Messages.Handle("AudioPreviewPrepare", Prepare(requestId, media, track));
            await AudioPreviewTests.Eventually(() => { lock (rig.Sent) return rig.Sent.Count == 1; });
            var reply = rig.Reply();
            Assert.False(reply.GetProperty("ok").GetBoolean());
            Assert.Equal("invalid_request", reply.GetProperty("code").GetString());
            Assert.Empty(rig.Rig2.Runner.Calls);
        }

        [Theory]
        [InlineData("")]
        [InlineData("not json")]
        [InlineData("[1,2]")]
        public async Task Data_that_is_not_a_message_is_an_invalid_request(string data) {
            using var rig = new MessageRig();
            rig.Messages.Handle("AudioPreviewPrepare", data);
            await AudioPreviewTests.Eventually(() => { lock (rig.Sent) return rig.Sent.Count == 1; });
            Assert.Equal("invalid_request", rig.Reply().GetProperty("code").GetString());
        }

        [Fact]
        public async Task Data_that_is_too_long_is_an_invalid_request() {
            using var rig = new MessageRig();
            rig.Messages.Handle("AudioPreviewPrepare", Prepare(extra: "\"x\":\"" + new string('a', AudioPreviewMessages.MaxDataLength) + "\""));
            await AudioPreviewTests.Eventually(() => { lock (rig.Sent) return rig.Sent.Count == 1; });
            Assert.Equal("invalid_request", rig.Reply().GetProperty("code").GetString());
            Assert.Empty(rig.Rig2.Runner.Calls);
        }

        [Fact]
        public async Task A_media_id_that_is_a_path_is_unknown() {
            using var rig = new MessageRig();
            rig.Messages.Handle("AudioPreviewPrepare", Prepare(media: "..\\\\..\\\\secret.mp4"));
            await AudioPreviewTests.Eventually(() => { lock (rig.Sent) return rig.Sent.Count == 1; });
            var reply = rig.Reply();
            Assert.Equal("unknown_media", reply.GetProperty("code").GetString());
            Assert.False(reply.TryGetProperty("url", out var url) && url.ValueKind != JsonValueKind.Null);
        }

        [Fact]
        public async Task The_text_of_the_tool_never_reaches_the_interface() {
            using var rig = new MessageRig();
            rig.Rig2.Runner.Script = (_, _, _) => Task.FromResult(new ExportProcessResult(1, false, "SECRET C:\\Users\\x\\clip.mp4: Invalid data"));
            rig.Messages.Handle("AudioPreviewPrepare", Prepare());
            await AudioPreviewTests.Eventually(() => { lock (rig.Sent) return rig.Sent.Count == 1; });
            var reply = rig.Reply();
            Assert.Equal("process_failed", reply.GetProperty("code").GetString());
            Assert.DoesNotContain("SECRET", rig.Sent[0].Json);
            string correlation = reply.GetProperty("correlationId").GetString();
            Assert.Contains(rig.Rig2.Logs, l => l.Contains("[" + correlation + "]") && l.Contains("SECRET"));
        }

        [Fact]
        public async Task A_cancel_by_request_id_ends_the_request_as_cancelled_and_a_second_use_of_the_id_is_refused_while_it_is_active() {
            using var rig = new MessageRig();
            var started = new TaskCompletionSource();
            rig.Rig2.Runner.Script = async (_, _, cancel) => {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancel);
                return new ExportProcessResult(0);
            };
            rig.Messages.Handle("AudioPreviewPrepare", Prepare("same"));
            await started.Task;

            rig.Messages.Handle("AudioPreviewPrepare", Prepare("same", track: 0));
            await AudioPreviewTests.Eventually(() => { lock (rig.Sent) return rig.Sent.Count(s => s.Name == "AudioPreview") == 1; });
            Assert.Equal("duplicate_request", rig.Reply(0).GetProperty("code").GetString());

            rig.Messages.Handle("AudioPreviewCancel", "{\"requestId\":\"same\"}");
            await AudioPreviewTests.Eventually(() => { lock (rig.Sent) return rig.Sent.Count(s => s.Name == "AudioPreview") == 2; });
            Assert.Equal("cancelled", rig.Reply(1).GetProperty("code").GetString());
            lock (rig.Sent) {
                var ack = JsonDocument.Parse(rig.Sent.Single(s => s.Name == "AudioPreviewCancelAck").Json).RootElement;
                Assert.True(ack.GetProperty("ok").GetBoolean());
            }
            await AudioPreviewTests.Eventually(() => rig.Rig2.Service.Pending == 0 && PreviewRig.CacheFiles(rig.Rig2.Root).Count == 0);

            // the id is free again, and a cancel of an id that is not active says so
            rig.Messages.Handle("AudioPreviewCancel", "{\"requestId\":\"same\"}");
            rig.Messages.Handle("AudioPreviewCancel", "{\"requestId\":\"bad id\"}");
            lock (rig.Sent) {
                var acks = rig.Sent.Where(s => s.Name == "AudioPreviewCancelAck").Select(s => JsonDocument.Parse(s.Json).RootElement.GetProperty("ok").GetBoolean()).ToList();
                Assert.Equal([true, false, false], acks);
            }
        }

        [Fact]
        public async Task The_socket_is_not_blocked_while_a_preview_is_made() {
            using var rig = new MessageRig();
            var release = new TaskCompletionSource();
            rig.Rig2.Runner.Script = async (args, onStdout, cancel) => {
                await release.Task.WaitAsync(cancel);
                return FakeExportRunner.Default(args, onStdout);
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            rig.Messages.Handle("AudioPreviewPrepare", Prepare());
            Assert.True(sw.ElapsedMilliseconds < 1000);
            lock (rig.Sent) Assert.Empty(rig.Sent);
            release.SetResult();
            await rig.Messages.WhenIdleAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public void Only_the_names_of_the_previews_are_handled() {
            Assert.True(AudioPreviewMessages.Handles("AudioPreviewPrepare"));
            Assert.True(AudioPreviewMessages.Handles("AudioPreviewCancel"));
            Assert.False(AudioPreviewMessages.Handles("ExportStart"));
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // the pipeline of WebServer.Start for the media with the previews, on a real Kestrel on a free port
    sealed class PreviewServer : IAsyncDisposable {
        public LocalAccessGate Gate { get; } = new(LocalAccessGate.NewToken(), LocalAccessGate.DefaultOrigins(3001));
        public string Base { get; }
        public int Port { get; }
        readonly WebApplication app;
        public string Plays => plays;
        readonly string plays = Path.Combine(Path.GetTempPath(), "replays-preview-" + Guid.NewGuid().ToString("N"));

        public PreviewServer(AudioPreviewService service, bool withPreviews = true) {
            Directory.CreateDirectory(Path.Combine(plays, "Game"));
            File.WriteAllBytes(Path.Combine(plays, "Game", "a-ses.mp4"), [1, 2, 3]);
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            app = builder.Build();
            app.Use(LocalAccessGate.Middleware(Gate));
            MediaPipeline.UseLibraryMedia(app, Gate, () => null, new PhysicalFileProvider(plays, Microsoft.Extensions.FileProviders.Physical.ExclusionFilters.None), withPreviews ? () => service : null);
            app.Start();
            Base = app.Urls.First();
            Port = new Uri(Base).Port;
        }

        public string Url(string id) => Base + Gate.MediaRequestPath + "/.pv/" + id + ".m4a";

        public async Task<HttpResponseMessage> Get(string url, Action<HttpRequestMessage> configure = null) {
            using var client = new HttpClient();
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            configure?.Invoke(request);
            return await client.SendAsync(request);
        }

        public async Task<int> Raw(string target, string host = null) {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync("127.0.0.1", Port);
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: {host ?? "localhost:" + Port}\r\nConnection: close\r\n\r\n"));
            using var all = new MemoryStream();
            await stream.CopyToAsync(all);
            return int.Parse(Encoding.ASCII.GetString(all.ToArray(), 0, 16).Split(' ')[1]);
        }

        public async ValueTask DisposeAsync() {
            await app.StopAsync();
            await app.DisposeAsync();
            try { Directory.Delete(plays, true); } catch (Exception) { }
        }
    }

    public class AudioPreviewServingTests {
        static async Task<(PreviewRig rig, string id, byte[] bytes)> Ready() {
            var rig = new PreviewRig();
            byte[] bytes = Enumerable.Range(0, 3000).Select(i => (byte)((i * 7) % 253)).ToArray();
            rig.Runner.Script = (args, _, _) => {
                File.WriteAllBytes(args[^1], bytes);
                return Task.FromResult(new ExportProcessResult(0));
            };
            var outcome = await rig.Service.PrepareAsync(new AudioPreviewRequest("ext1", 1, 0), "a");
            Assert.True(outcome.Ok, outcome.Code);
            return (rig, outcome.PreviewId, bytes);
        }

        [Fact]
        public async Task A_preview_is_served_with_the_token_as_audio_that_can_be_sought_and_is_not_cached() {
            var (rig, id, bytes) = await Ready();
            using var _ = rig;
            await using var server = new PreviewServer(rig.Service);

            using var whole = await server.Get(server.Url(id));
            Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
            Assert.Equal(bytes, await whole.Content.ReadAsByteArrayAsync());
            Assert.Equal("audio/mp4", whole.Content.Headers.ContentType?.MediaType);
            Assert.Contains("no-store", whole.Headers.CacheControl?.ToString());
            Assert.Equal("nosniff", whole.Headers.GetValues("X-Content-Type-Options").Single());

            using var part = await server.Get(server.Url(id), r => r.Headers.Range = new RangeHeaderValue(1000, 1999));
            Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
            Assert.Equal(bytes.Skip(1000).Take(1000).ToArray(), await part.Content.ReadAsByteArrayAsync());
        }

        [Fact]
        public async Task Without_the_token_or_with_another_one_or_from_another_host_nothing_is_served() {
            var (rig, id, _) = await Ready();
            using var _ = rig;
            await using var server = new PreviewServer(rig.Service);

            Assert.Equal(HttpStatusCode.Forbidden, (await server.Get(server.Base + "/media/.pv/" + id + ".m4a")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await server.Get(server.Base + "/media/wrong-token/.pv/" + id + ".m4a")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await server.Get(server.Base + "/media/" + server.Gate.Token + "x/.pv/" + id + ".m4a")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await server.Get(server.Url(id), r => r.Headers.Add("Origin", "https://evil.example"))).StatusCode);
            Assert.Equal(403, await server.Raw($"{new Uri(server.Url(id)).AbsolutePath}", host: "evil.example"));
            Assert.Equal(HttpStatusCode.OK, (await server.Get(server.Url(id))).StatusCode);
        }

        [Fact]
        public async Task Only_the_id_of_a_ready_preview_is_found() {
            var (rig, id, _) = await Ready();
            using var _ = rig;
            await using var server = new PreviewServer(rig.Service);
            string dir = "/media/" + server.Gate.Token + "/.pv/";
            string other = AudioPreviewStore.NewId();

            foreach (string target in new[] {
                other + ".m4a",                 // an id nobody made
                id + ".mp4",                    // another type
                id,                             // no type
                "pv-" + id + ".m4a",            // the name of the file, not the id
                id + ".part.m4a",
                id.ToUpperInvariant() + ".m4a",
                id + ".m4a/extra",
                "..%2f" + id + ".m4a",
                "%2e%2e/" + id + ".m4a",
                "..\\" + id + ".m4a",
                "sub/" + id + ".m4a",
                ".gamerec-preview-cache.json",
                "",
            }) {
                int status = await server.Raw(dir + target);
                Assert.True(status == 404 || status == 400, $"{target} -> {status}");
            }
            // the marker is not reachable through the recordings either
            Assert.Equal(404, await server.Raw("/media/" + server.Gate.Token + "/.gamerec-preview-cache.json"));
        }

        [Fact]
        public async Task The_preview_namespace_never_falls_through_to_the_recordings_folder() {
            var (rig, id, bytes) = await Ready();
            using var _ = rig;
            await using var server = new PreviewServer(rig.Service);
            string other = AudioPreviewStore.NewId();
            // files planted in the recordings folder with the names a preview would have (and a dot folder with a plain name)
            foreach (string planted in new[] { other, id + "x" }) {
                Directory.CreateDirectory(Path.Combine(server.Plays, ".pv"));
                File.WriteAllText(Path.Combine(server.Plays, ".pv", planted + ".m4a"), "planted");
            }
            File.WriteAllText(Path.Combine(server.Plays, ".pv", "plain.txt"), "planted");
            string token = "/media/" + server.Gate.Token;

            foreach (string target in new[] {
                token + "/.pv/" + other + ".m4a",
                token + "/.PV/" + other + ".m4a",
                token + "//.pv/" + other + ".m4a",
                token + "/.pv/plain.txt",
                token + "/.pv/",
                token + "/.pv",
                token + "/.pv/" + id + ".m4a/",
            }) {
                Assert.Equal(404, await server.Raw(target));
            }
            // the registered one still comes from the preview provider
            using var served = await server.Get(server.Url(id));
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal(bytes, await served.Content.ReadAsByteArrayAsync());
            // a recording elsewhere is still served
            Assert.Equal(200, await server.Raw(token + "/Game/a-ses.mp4"));

            // with no preview service at all the namespace is still closed
            await using var bare = new PreviewServer(null, withPreviews: false);
            Directory.CreateDirectory(Path.Combine(bare.Plays, ".pv"));
            File.WriteAllText(Path.Combine(bare.Plays, ".pv", other + ".m4a"), "planted");
            Assert.Equal(404, await bare.Raw("/media/" + bare.Gate.Token + "/.pv/" + other + ".m4a"));
            Assert.Equal(200, await bare.Raw("/media/" + bare.Gate.Token + "/Game/a-ses.mp4"));
        }

        [Fact]
        public async Task Delete_only_takes_ids_of_the_cache() {
            using var rig = new PreviewRig();
            Assert.True((await rig.Service.PrepareAsync(new AudioPreviewRequest("ext1", 0, 0), "a")).Ok);
            string outside = Path.Combine(Path.GetDirectoryName(rig.Root), "pv-" + new string('a', 32) + ".m4a");
            File.WriteAllText(outside, "mine");
            try {
                var store = new AudioPreviewStore(new AudioPreviewStoreOptions { Root = rig.Root });
                Assert.False(store.Delete("../pv-" + new string('a', 32)));
                Assert.False(store.Delete(null));
                Assert.True(File.Exists(outside));
            }
            finally { File.Delete(outside); }
        }

        [Fact]
        public async Task A_preview_that_is_being_made_or_was_forgotten_is_not_served() {
            using var rig = new PreviewRig();
            var release = new TaskCompletionSource();
            rig.Runner.Script = async (args, _, cancel) => {
                File.WriteAllBytes(args[^1], [9]);
                await release.Task.WaitAsync(cancel);
                File.WriteAllBytes(args[^1], [1, 2, 3]);
                return new ExportProcessResult(0);
            };
            var pending = rig.Service.PrepareAsync(new AudioPreviewRequest("ext1", 0, 0), "a");
            await AudioPreviewTests.Eventually(() => rig.Service.Pending == 1 && Directory.Exists(rig.Root) && Directory.GetFiles(rig.Root, "pv-*").Length == 1);
            string tempId = AudioPreviewNames.IdOf(Path.GetFileName(Directory.GetFiles(rig.Root, "pv-*").Single()));
            await using var server = new PreviewServer(rig.Service);

            // the temporary is a file of the cache, but there is no ready preview of that id
            Assert.Equal(HttpStatusCode.NotFound, (await server.Get(server.Url(tempId))).StatusCode);

            release.SetResult();
            var outcome = await pending;
            Assert.Equal(HttpStatusCode.OK, (await server.Get(server.Url(outcome.PreviewId))).StatusCode);

            rig.Service.Shutdown(TimeSpan.FromSeconds(2));
            Assert.Equal(HttpStatusCode.NotFound, (await server.Get(server.Url(outcome.PreviewId))).StatusCode);
        }

        [Fact]
        public async Task A_file_planted_in_the_cache_with_the_right_name_is_not_served() {
            using var rig = new PreviewRig();
            Assert.True((await rig.Service.PrepareAsync(new AudioPreviewRequest("ext1", 0, 0), "a")).Ok);
            string planted = AudioPreviewStore.NewId();
            File.WriteAllText(Path.Combine(rig.Root, "pv-" + planted + ".m4a"), "planted");
            await using var server = new PreviewServer(rig.Service);
            Assert.Equal(HttpStatusCode.NotFound, (await server.Get(server.Url(planted))).StatusCode);
        }
    }

    // ------------------------------------------------------------------------------------------------------------------
    // the real ffmpeg and ffprobe. Skipped (silently) when there are none, like the other tests of this collection
    [Collection("Real FFmpeg")]
    public class AudioPreviewRealFfmpegTests : IDisposable {
        readonly string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "gamerec preview 'real' " + Guid.NewGuid().ToString("N"))).FullName;
        readonly FfmpegTools tools = TestFfmpeg.Find();

        public void Dispose() {
            try { Directory.Delete(dir, true); } catch { }
        }

        async Task<(string path, string library)> TwoAudioSourceAsync() {
            string library = Directory.CreateDirectory(Path.Combine(dir, "refs")).FullName;
            string one = await TestFfmpeg.MakeSourceAsync(tools, library, "one.mp4", 20, 30);
            string two = Path.Combine(library, "two audio.mp4");
            var r = await tools.RunAsync(tools.Ffmpeg, ["-v", "error", "-i", one, "-i", one, "-map", "0", "-map", "1:a", "-c", "copy", two], TimeSpan.FromMinutes(1));
            Assert.Equal(0, r.ExitCode);
            File.Delete(one);
            return (two, library);
        }

        [Fact]
        public async Task A_real_track_is_previewed_as_short_aac_in_the_cache_and_the_external_source_is_untouched() {
            if (tools == null) return;
            var (source, refs) = await TwoAudioSourceAsync();
            File.SetAttributes(source, FileAttributes.ReadOnly);
            string cache = Path.Combine(dir, "cfg", "preview-cache");
            Directory.CreateDirectory(Path.GetDirectoryName(cache));
            var resolver = new FakeMediaResolver();
            resolver.Items["m1"] = new ExportMedia("m1", source, "two audio.mp4", null, true);
            var store = new AudioPreviewStore(new AudioPreviewStoreOptions { Root = cache, Forbidden = () => [refs] });
            var service = new AudioPreviewService(resolver, store, new FfmpegProcessRunner(tools, new ProcessLimits { Timeout = TimeSpan.FromMinutes(1) }),
                new FfmpegExportProbe(tools, measureVideoSpan: false), new AudioPreviewLimits { MaxSeconds = 6 });
            var before = ExportEnv.Snapshot(refs);

            var outcome = await service.PrepareAsync(new AudioPreviewRequest("m1", 1, 2), "real");

            Assert.True(outcome.Ok, outcome.Code);
            string file = service.ResolveFile(outcome.PreviewId);
            Assert.StartsWith(cache, file);
            var probe = await tools.ProbeAsync(file);
            Assert.True(probe.Ok);
            Assert.False(probe.HasVideo);
            Assert.Single(probe.AudioStreams);
            Assert.Equal("aac", probe.AudioStreams[0].Codec);
            Assert.Equal(2, probe.AudioStreams[0].Channels);
            Assert.InRange(probe.FormatDuration, 5, 7);
            Assert.Equal(before, ExportEnv.Snapshot(refs));
            Assert.Equal(["pv-" + outcome.PreviewId + ".m4a"], PreviewRig.CacheFiles(cache));

            // served, the bytes are the file's own
            await using var server = new PreviewServer(service);
            using var response = await server.Get(server.Url(outcome.PreviewId));
            Assert.Equal(File.ReadAllBytes(file), await response.Content.ReadAsByteArrayAsync());

            // the same request again is the same file, with no new run
            Assert.Equal(outcome.PreviewId, (await service.PrepareAsync(new AudioPreviewRequest("m1", 1, 2), "real2")).PreviewId);

            // a track the media does not have
            Assert.Equal(AudioPreviewCodes.UnknownTrack, (await service.PrepareAsync(new AudioPreviewRequest("m1", 2, 0), "real3")).Code);
            service.Shutdown(TimeSpan.FromSeconds(2));
            Assert.Empty(PreviewRig.CacheFiles(cache));
            File.SetAttributes(source, FileAttributes.Normal);
        }

        [Fact]
        public async Task A_file_that_is_not_media_is_unreadable_and_leaves_nothing() {
            if (tools == null) return;
            string junk = Path.Combine(dir, "junk.mp4");
            File.WriteAllText(junk, "this is not a video");
            string cache = Path.Combine(dir, "cache-junk");
            var resolver = new FakeMediaResolver();
            resolver.Items["j"] = new ExportMedia("j", junk, "junk.mp4", null, true);
            var service = new AudioPreviewService(resolver, new AudioPreviewStore(new AudioPreviewStoreOptions { Root = cache }),
                new FfmpegProcessRunner(tools), new FfmpegExportProbe(tools, measureVideoSpan: false));

            var outcome = await service.PrepareAsync(new AudioPreviewRequest("j", 0, 0), "j");

            Assert.Equal(AudioPreviewCodes.UnreadableSource, outcome.Code);
            Assert.False(Directory.Exists(cache));
        }
    }
}
