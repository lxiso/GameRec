using RePlays.Library;
using RePlays.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace RePlays.Tests {
    // the behavior of the background work of the library: one at a time, the visible first, nothing while recording, a file that
    // is gone or a job that fails does not stop it, and it can be shut down. The work is a function the tests give, held by
    // gates they open, so that no test depends on how long something takes
    public class ProbeQueueTests {
        static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        static bool Until(Func<bool> condition) {
            var until = DateTime.UtcNow + Patience;
            while (DateTime.UtcNow < until) {
                if (condition()) return true;
                Thread.Sleep(2);
            }
            return condition();
        }

        static ProbeQueue Queue(Func<string, CancellationToken, ProbeJobResult> work, Func<bool> recording = null, Action<string> log = null, Func<DateTime> clock = null, TimeSpan? notifyEvery = null) =>
            new(work, recording, clock, TimeSpan.FromMilliseconds(5), notifyEvery ?? TimeSpan.Zero, log);

        [Fact]
        public void Jobs_run_one_at_a_time_and_all_of_them_run() {
            int inside = 0, most = 0, done = 0;
            using var queue = Queue((key, token) => {
                int now = Interlocked.Increment(ref inside);
                int seen;
                while ((seen = Volatile.Read(ref most)) < now && Interlocked.CompareExchange(ref most, now, seen) != seen) { }
                Thread.Sleep(1);
                Interlocked.Decrement(ref inside);
                Interlocked.Increment(ref done);
                return ProbeJobResult.Done;
            });
            // many callers at once, as listings from several windows would be
            Parallel.For(0, 40, i => queue.Enqueue("m" + i, i % 2 == 0 ? ProbePriority.Visible : ProbePriority.Background));
            Assert.True(queue.WaitUntilIdle(Patience));
            Assert.Equal(40, done);
            Assert.Equal(1, most);
        }

        [Fact]
        public void What_the_user_can_see_goes_first_in_the_order_it_was_listed_and_asking_again_moves_one_up() {
            var order = new List<string>();
            var started = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            using var queue = Queue((key, token) => {
                if (key == "blocker") {
                    started.Set();
                    release.Wait(Patience);
                }
                lock (order) order.Add(key);
                return ProbeJobResult.Done;
            });
            queue.Enqueue("blocker", ProbePriority.Background);
            Assert.True(started.Wait(Patience));
            // the worker is held inside the first one: all of this is waiting when it comes back
            queue.EnqueueRange(["bg1", "bg2", "bg3"], ProbePriority.Background);
            queue.EnqueueRange(["v1", "v2"], ProbePriority.Visible);
            queue.Enqueue("bg3", ProbePriority.Visible); // the user opened the list it is in
            queue.Enqueue("v1", ProbePriority.Background); // asking with a lower priority does not move it down
            release.Set();
            Assert.True(queue.WaitUntilIdle(Patience));
            Assert.Equal(["blocker", "v1", "v2", "bg3", "bg1", "bg2"], order);
        }

        [Fact]
        public void A_media_asked_for_twice_is_worked_on_once_and_the_one_in_hand_is_not_put_in_again() {
            int calls = 0;
            var started = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            using var queue = Queue((key, token) => {
                Interlocked.Increment(ref calls);
                started.Set();
                release.Wait(Patience);
                return ProbeJobResult.Done;
            });
            queue.Enqueue("a", ProbePriority.Visible);
            Assert.True(started.Wait(Patience));
            Assert.True(queue.Enqueue("a", ProbePriority.Visible));
            queue.Enqueue("b", ProbePriority.Background);
            queue.Enqueue("b", ProbePriority.Background);
            Assert.Equal(2, queue.Snapshot().Pending);
            release.Set();
            Assert.True(queue.WaitUntilIdle(Patience));
            Assert.Equal(2, calls);
        }

        [Fact]
        public void While_a_recording_goes_nothing_is_started_and_it_goes_on_when_the_recording_ends() {
            int calls = 0;
            bool recording = true;
            var states = new List<ProbeProgress>();
            using var queue = Queue((key, token) => { Interlocked.Increment(ref calls); return ProbeJobResult.Done; }, () => Volatile.Read(ref recording));
            queue.Progress = p => { lock (states) states.Add(p); };
            queue.EnqueueRange(["a", "b", "c"], ProbePriority.Visible);
            // the queue says it is waiting, and what it waits with is still all there
            Assert.True(Until(() => queue.Snapshot().Paused));
            queue.Nudge();
            Thread.Sleep(30); // several polls: still nothing
            Assert.Equal(0, Volatile.Read(ref calls));
            Assert.Equal(3, queue.Snapshot().Pending);

            Volatile.Write(ref recording, false);
            queue.Nudge();
            Assert.True(queue.WaitUntilIdle(Patience));
            Assert.Equal(3, calls);
            Assert.False(queue.Snapshot().Paused);
            lock (states) {
                Assert.Contains(states, s => s.Paused && s.Pending == 3);
                Assert.Contains(states, s => !s.Paused && s.Pending == 0);
            }
        }

        [Fact]
        public void A_recording_that_starts_in_the_middle_stops_what_has_not_started_and_not_the_one_in_hand() {
            var order = new List<string>();
            bool recording = false;
            var started = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            using var queue = Queue((key, token) => {
                if (key == "first") {
                    started.Set();
                    release.Wait(Patience);
                }
                lock (order) order.Add(key);
                return ProbeJobResult.Done;
            }, () => Volatile.Read(ref recording));
            queue.EnqueueRange(["first", "second"], ProbePriority.Visible);
            Assert.True(started.Wait(Patience));
            Volatile.Write(ref recording, true);
            release.Set();
            Assert.True(Until(() => queue.Snapshot().Paused));
            lock (order) Assert.Equal(["first"], order);
            Volatile.Write(ref recording, false);
            queue.Nudge();
            Assert.True(queue.WaitUntilIdle(Patience));
            Assert.Equal(["first", "second"], order);
        }

        [Fact]
        public void A_job_that_fails_does_not_stop_the_queue_and_is_not_asked_again_and_again() {
            var calls = new Dictionary<string, int>();
            var log = new List<string>();
            using var queue = Queue((key, token) => {
                lock (calls) calls[key] = calls.GetValueOrDefault(key) + 1;
                if (key == "bad") throw new InvalidOperationException("cannot be read");
                return ProbeJobResult.Done;
            }, log: line => { lock (log) log.Add(line); });
            queue.EnqueueRange(["a", "bad", "b"], ProbePriority.Visible);
            Assert.True(queue.WaitUntilIdle(Patience));
            Assert.Equal(1, calls["a"]);
            Assert.Equal(1, calls["b"]);
            lock (log) Assert.Contains(log, l => l.Contains("bad") && l.Contains("cannot be read"));

            // each listing asks again for what is missing: it is tried ProbeQueue.MaxAttempts times in a run, and then left
            for (int i = 0; i < 5; i++) {
                queue.Enqueue("bad", ProbePriority.Visible);
                Assert.True(queue.WaitUntilIdle(Patience));
            }
            Assert.Equal(ProbeQueue.MaxAttempts, calls["bad"]);
            Assert.False(queue.Enqueue("bad", ProbePriority.Visible));
        }

        [Fact]
        public void A_file_that_is_gone_is_not_a_failure_and_one_still_being_written_is_left_for_the_next_listing() {
            int calls = 0;
            using var queue = Queue((key, token) => {
                Interlocked.Increment(ref calls);
                return key == "gone" ? ProbeJobResult.Missing : ProbeJobResult.Skipped;
            });
            for (int i = 0; i < 4; i++) {
                queue.EnqueueRange(["gone", "writing"], ProbePriority.Visible);
                Assert.True(queue.WaitUntilIdle(Patience));
            }
            // neither is counted against the media: both can still be asked for
            Assert.Equal(8, calls);
            Assert.True(queue.Enqueue("gone", ProbePriority.Visible));
            Assert.True(queue.Enqueue("writing", ProbePriority.Visible));
            Assert.True(queue.WaitUntilIdle(Patience));
        }

        [Fact]
        public void The_interface_hears_of_what_was_done_in_few_messages_and_always_once_the_queue_is_idle() {
            // the clock does not move: inside the interval only the first message is sent while there is more waiting
            var now = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
            var notices = new List<ProbeProgress>();
            var gate = new ManualResetEventSlim();
            // the worker is held by a recording so that all 30 are waiting before the first starts
            var held = new ProbeQueue((key, token) => ProbeJobResult.Done, () => !gate.IsSet, () => now, TimeSpan.FromMilliseconds(5), TimeSpan.FromSeconds(1));
            held.Progress = p => { lock (notices) notices.Add(p); };
            held.EnqueueRange(Enumerable.Range(0, 30).Select(i => "m" + i), ProbePriority.Visible);
            Assert.True(Until(() => held.Snapshot().Paused));
            gate.Set();
            held.Nudge();
            Assert.True(held.WaitUntilIdle(Patience));
            Assert.True(Until(() => { lock (notices) return notices.Any(n => n.Pending == 0 && !n.Paused); }));
            held.Dispose();
            lock (notices) {
                Assert.True(notices.Count <= 6, $"{notices.Count} messages for 30 jobs");
                Assert.Equal(30, notices.Sum(n => n.Updated));
                Assert.Equal(0, notices.Last().Pending);
            }
        }

        [Fact]
        public void Shutting_down_drops_what_waits_tells_the_job_in_hand_to_stop_and_joins_the_thread() {
            var order = new List<string>();
            var started = new ManualResetEventSlim();
            bool sawCancel = false;
            var queue = Queue((key, token) => {
                lock (order) order.Add(key);
                started.Set();
                // a job that looks at its token, as a probe with a timeout would
                sawCancel = token.WaitHandle.WaitOne(Patience);
                return ProbeJobResult.Skipped;
            });
            queue.EnqueueRange(["a", "b", "c"], ProbePriority.Visible);
            Assert.True(started.Wait(Patience));

            Assert.True(queue.Dispose(Patience));
            Assert.True(sawCancel);
            lock (order) Assert.Equal(["a"], order);
            // nothing is accepted afterwards, and shutting down again is harmless
            Assert.False(queue.Enqueue("d", ProbePriority.Visible));
            Assert.True(queue.Dispose(Patience));
            Assert.Equal(0, queue.Snapshot().Pending);
        }

        [Fact]
        public void Shutting_down_does_not_wait_for_ever_for_a_job_that_does_not_look_at_its_token() {
            var started = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            var queue = Queue((key, token) => {
                started.Set();
                release.Wait(Patience);
                return ProbeJobResult.Done;
            });
            queue.Enqueue("a", ProbePriority.Visible);
            Assert.True(started.Wait(Patience));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.False(queue.Dispose(TimeSpan.FromMilliseconds(50)));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
            release.Set();
        }

        [Fact]
        public void Shutting_down_while_paused_by_a_recording_returns_at_once() {
            var queue = Queue((key, token) => ProbeJobResult.Done, () => true);
            queue.Enqueue("a", ProbePriority.Visible);
            Assert.True(Until(() => queue.Snapshot().Paused));
            Assert.True(queue.Dispose(Patience));
        }

        [Fact]
        public void Cancelling_drops_what_waits_and_the_queue_takes_work_again() {
            var order = new List<string>();
            var started = new ManualResetEventSlim();
            var release = new ManualResetEventSlim();
            using var queue = Queue((key, token) => {
                lock (order) order.Add(key);
                if (key == "a") {
                    started.Set();
                    release.Wait(Patience);
                }
                return ProbeJobResult.Done;
            });
            queue.EnqueueRange(["a", "b", "c"], ProbePriority.Visible);
            Assert.True(started.Wait(Patience));
            queue.Cancel();
            Assert.Equal(1, queue.Snapshot().Pending);
            release.Set();
            Assert.True(queue.WaitUntilIdle(Patience));
            Assert.True(queue.Enqueue("d", ProbePriority.Visible));
            Assert.True(queue.WaitUntilIdle(Patience));
            Assert.Equal(["a", "d"], order);
        }
    }

    // the same, through the listing of the library: what the listing does not do, what it asks of the queue and what the
    // queue puts in the index
    public class BackgroundProbeListingTests {
        static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

        static bool Until(Func<bool> condition) {
            var until = DateTime.UtcNow + Patience;
            while (DateTime.UtcNow < until) {
                if (condition()) return true;
                Thread.Sleep(2);
            }
            return condition();
        }

        [Fact]
        public void The_listing_does_not_wait_for_a_probe_and_lists_the_videos_without_a_picture() {
            using var h = new ListingHarness();
            h.Populate();
            var gate = new ManualResetEventSlim();
            h.Probe.Gate = gate; // every probe is held: as slow as a very large library on a slow disk
            try {
                // the first listing, a second one and a read of the metadata, all while the first probe is held
                var work = Task.Run(() => {
                    var first = h.IndexedFirst("All Games", "Latest");
                    var second = h.IndexedFirst("CS2", "Oldest");
                    var meta = h.Services.Metadata.Get(Path.Combine(h.Root, "root-ses.mp4"));
                    return (first, second, meta);
                });
                Assert.True(work.Wait(TimeSpan.FromSeconds(10)), "the listing waited for a probe");
                var (list, cs2, _) = work.Result;
                // every video is there, the ones with no picture marked, and none was made by the listing
                Assert.Contains(list.sessions, v => v.fileName == "root-ses.mp4" && v.thumbnailPending && v.thumbnail == "");
                Assert.Contains(list.clips, v => v.thumbnailPending);
                Assert.Contains(list.screenshots, v => v.thumbnailPending);
                Assert.Contains(cs2.sessions, v => v.fileName == "nothumb-ses.mp4");
                Assert.Equal(0, h.Thumbs.Made);
                // a video not probed yet is not called damaged
                Assert.DoesNotContain(list.corrupted, v => v.fileName == "unfinished-ses.mp4");
                // and at most the one probe the queue is in the middle of has started
                Assert.True(Until(() => h.Probe.DurationCalls == 1));
                Assert.Equal(1, h.Probe.DurationCalls);
            }
            finally {
                gate.Set();
            }
            Assert.True(h.Facade.Probes.WaitUntilIdle(Patience));
            var after = h.IndexedFirst("All Games", "Latest");
            Assert.All(after.sessions.Where(v => !v.fileName.Contains("nothumb")), v => Assert.False(v.thumbnailPending));
            Assert.Contains(after.corrupted, v => v.fileName == "unfinished-ses.mp4");
        }

        [Fact]
        public void The_videos_of_the_list_the_user_opened_are_probed_before_the_rest_of_the_library() {
            using var h = new ListingHarness();
            h.Populate();
            h.IndexedFirst("CS2", "Latest");
            Assert.True(h.Facade.Probes.WaitUntilIdle(Patience));
            var cs2 = Directory.GetFiles(Path.Combine(h.Root, "CS2")).Select(Path.GetFileName).ToHashSet();
            var order = h.Probe.Order;
            Assert.True(order.FindLastIndex(cs2.Contains) < order.FindIndex(n => !cs2.Contains(n)), string.Join(",", order));
        }

        [Fact]
        public void While_a_recording_goes_the_listing_still_answers_and_the_work_waits_for_the_end() {
            using var h = new ListingHarness();
            h.Populate();
            h.AnyRecording = true;
            var list = h.IndexedFirst("All Games", "Latest");
            Assert.True(Until(() => h.Facade.Probes.Snapshot().Paused));
            h.Facade.Probes.Nudge();
            Thread.Sleep(30);
            Assert.Equal(0, h.Probe.DurationCalls);
            Assert.Equal(0, h.Thumbs.Made);
            Assert.NotEmpty(list.sessions);
            // asking again while it waits answers again
            Assert.NotEmpty(h.IndexedFirst("Valorant", "Largest").sessions);

            h.AnyRecording = false;
            h.Facade.Probes.Nudge();
            Assert.True(h.Facade.Probes.WaitUntilIdle(Patience));
            Assert.True(h.Probe.DurationCalls > 0);
            Assert.True(h.Thumbs.Made > 0);
        }

        [Fact]
        public void A_file_that_goes_while_it_waits_a_job_that_fails_and_a_picture_that_cannot_be_made_do_not_stop_the_rest() {
            using var h = new ListingHarness();
            var t = new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Local);
            h.Add("G/2026_01_10_10_00_00-ses.mp4", 100, t, duration: 10);
            string going = h.Add("G/2026_01_10_11_00_00-ses.mp4", 101, t.AddHours(1), duration: 10);
            h.Add("G/2026_01_10_12_00_00-ses.mp4", 102, t.AddHours(2), duration: 10);
            h.Add("G/2026_01_10_13_00_00-throws-ses.mp4", 103, t.AddHours(3), duration: 10);
            var gate = new ManualResetEventSlim();
            h.Probe.Gate = gate;
            h.IndexedFirst("All Games", "Latest");
            Assert.True(Until(() => h.Probe.DurationCalls == 1));
            File.Delete(going); // gone between the listing and its turn
            gate.Set();
            Assert.True(h.Facade.Probes.WaitUntilIdle(Patience));

            var list = h.IndexedFirst("All Games", "Latest");
            Assert.DoesNotContain(list.sessions, v => v.size == 101);
            Assert.Equal(3, list.sessions.Count);
            // the one whose picture tool threw is listed without a picture, the others have theirs
            Assert.Single(list.sessions, v => v.thumbnailPending);
            Assert.All(list.sessions.Where(v => !v.thumbnailPending), v => Assert.NotEmpty(v.thumbnail));
            lock (h.Log) Assert.Contains(h.Log, l => l.Contains("the picture tool failed"));
            Assert.Equal(ItemState.Missing, h.Facade.Store.Items.Single(i => i.Rel == "G/2026_01_10_11_00_00-ses.mp4").State);
        }

        [Fact]
        public void What_the_user_did_to_a_video_while_it_was_being_probed_is_not_undone_by_the_probe() {
            using var h = new ListingHarness();
            string path = h.Add("G/2026_01_10_10_00_00-ses.mp4", 100, new DateTime(2026, 1, 10, 10, 0, 0, DateTimeKind.Local), duration: 10);
            var gate = new ManualResetEventSlim();
            h.Probe.Gate = gate;
            h.IndexedFirst("All Games", "Latest");
            Assert.True(Until(() => h.Probe.DurationCalls == 1));
            string id = h.Facade.Store.Items.Single().Id;
            h.Facade.Store.Update(id, r => { r.Favorite = true; r.Tags = ["keep"]; return true; });
            gate.Set();
            Assert.True(h.Facade.Probes.WaitUntilIdle(Patience));

            var record = h.Facade.Store.Find(id);
            Assert.True(record.Favorite);
            Assert.Equal(["keep"], record.Tags);
            Assert.Equal(ProbeState.Done, record.Probe);
            Assert.Equal(10, record.DurationSec);
        }

        [Fact]
        public void After_the_queue_is_shut_down_the_listing_still_works_and_asks_for_nothing() {
            using var h = new ListingHarness();
            h.Populate();
            h.Facade.Probes.Dispose();
            var list = h.IndexedFirst("All Games", "Latest");
            Assert.NotEmpty(list.sessions);
            Assert.Equal(0, h.Probe.DurationCalls);
            Assert.Equal(0, h.Facade.Probes.Snapshot().Pending);
        }
    }
}
