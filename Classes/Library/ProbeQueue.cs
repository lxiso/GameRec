using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RePlays.Library {
    // who is waiting: what the user can see is done before what is only in the library
    public enum ProbePriority { Background = 0, Visible = 1 }

    public enum ProbeJobResult {
        // the work was done and the media is now whole (probed, picture made)
        Done,
        // the file is not there any more: nothing to retry
        Missing,
        // it was tried and could not be done (a file that cannot be read, no picture): not tried again in this run
        Failed,
        // not now (the file is still being written): left for the next time the library is listed
        Skipped,
    }

    // what the queue tells whoever shows it. Pending counts the ones waiting and the one being worked on
    public readonly record struct ProbeProgress(int Pending, int Completed, bool Paused, bool Cancelled, int Updated);

    // the background work of the library: the probe of a video's length and the pictures. One at a time, on one thread of
    // low priority, the ones the user can see before the others, and none while a recording is going (it would compete
    // with the encoder for disk and processor). Listing the library only puts names in here and goes on; the answers come
    // later through Progress. Everything outside (the work itself, whether a recording is going, the clock, the waiting) is
    // given, so that it can be tested without a thread that sleeps
    public sealed class ProbeQueue : IDisposable {
        sealed class Entry {
            public string Key;
            public ProbePriority Priority;
            public long Order;
            public int Attempts;
        }

        readonly Func<string, CancellationToken, ProbeJobResult> work;
        readonly Func<bool> isRecording;
        readonly Func<DateTime> utcNow;
        readonly TimeSpan pollWhilePaused;
        readonly TimeSpan notifyEvery;
        readonly Action<string> log;
        readonly object gate = new();
        readonly Dictionary<string, Entry> waiting = new(StringComparer.Ordinal);
        // what was tried and gave up in this run, with how many times: a video that cannot be read is not asked again at every listing
        readonly Dictionary<string, int> attempts = new(StringComparer.Ordinal);
        readonly CancellationTokenSource stop = new();
        readonly ManualResetEventSlim wake = new(false);
        Thread worker;
        string running;
        long order;
        int completed;
        int updatedSinceNotice;
        bool paused;
        bool disposed;
        DateTime lastNotice = DateTime.MinValue;

        public const int MaxAttempts = 2;

        // called from the worker thread, never while a lock of the queue is held; set before the first Enqueue
        public Action<ProbeProgress> Progress { get; set; } = _ => { };

        public ProbeQueue(Func<string, CancellationToken, ProbeJobResult> work, Func<bool> isRecording = null, Func<DateTime> utcNow = null,
            TimeSpan? pollWhilePaused = null, TimeSpan? notifyEvery = null, Action<string> log = null) {
            this.work = work;
            this.isRecording = isRecording ?? (() => false);
            this.utcNow = utcNow ?? (() => DateTime.UtcNow);
            this.pollWhilePaused = pollWhilePaused ?? TimeSpan.FromSeconds(2);
            this.notifyEvery = notifyEvery ?? TimeSpan.FromMilliseconds(250);
            this.log = log ?? (_ => { });
        }

        // asks for the work on a media. Already waiting: it is not doubled, but it may be moved up (the user opened the list
        // it is in). Being worked on, or given up on in this run: nothing. Returns whether it is, or now will be, in the queue
        public bool Enqueue(string key, ProbePriority priority) {
            lock (gate) {
                if (disposed || stop.IsCancellationRequested) return false;
                if (key == running) return true;
                if (waiting.TryGetValue(key, out var existing)) {
                    if (priority > existing.Priority) {
                        existing.Priority = priority;
                        existing.Order = ++order;
                    }
                    return true;
                }
                if (attempts.TryGetValue(key, out int tried) && tried >= MaxAttempts) return false;
                waiting[key] = new Entry { Key = key, Priority = priority, Order = ++order, Attempts = tried };
                EnsureWorker();
            }
            wake.Set();
            return true;
        }

        // the order of the listing is kept: the first one named is the first worked on, within its priority
        public int EnqueueRange(IEnumerable<string> keys, ProbePriority priority) {
            int count = 0;
            foreach (string key in keys) if (Enqueue(key, priority)) count++;
            return count;
        }

        public ProbeProgress Snapshot() {
            lock (gate) return Make();
        }

        ProbeProgress Make() => new(waiting.Count + (running != null ? 1 : 0), completed, paused, stop.IsCancellationRequested, updatedSinceNotice);

        // drops what is waiting. What is being worked on is told to stop (its token) and finishes or gives up by itself;
        // the queue takes new work again right away
        public void Cancel() {
            CancellationTokenSource old;
            lock (gate) {
                waiting.Clear();
            }
            // only the one running is told, through a token of its own: the queue itself stays usable
            old = currentJob;
            try { old?.Cancel(); } catch (ObjectDisposedException) { }
            wake.Set();
            Notify(force: true);
        }

        CancellationTokenSource currentJob;

        // shuts it down for good: nothing new is accepted, what is waiting is dropped, the job in hand is told to stop and the
        // thread is waited for (at most `wait`). Safe to call more than once and from any thread
        public bool Dispose(TimeSpan wait) {
            Thread thread;
            lock (gate) {
                if (disposed) return true;
                disposed = true;
                waiting.Clear();
                thread = worker;
            }
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
            wake.Set();
            bool joined = thread == null || thread == Thread.CurrentThread || thread.Join(wait);
            if (!joined) log("The library probe queue did not stop in time; the thread is a background one and goes with the process");
            return joined;
        }

        public void Dispose() => Dispose(TimeSpan.FromSeconds(5));

        // something changed outside (a recording ended): look again now and not at the next poll
        public void Nudge() => wake.Set();

        void EnsureWorker() {
            if (worker != null) return;
            worker = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "library-probe-queue" };
            worker.Start();
        }

        Entry TakeNext() {
            lock (gate) {
                Entry best = null;
                foreach (var e in waiting.Values) {
                    if (best == null || e.Priority > best.Priority || (e.Priority == best.Priority && e.Order < best.Order)) best = e;
                }
                if (best != null) {
                    waiting.Remove(best.Key);
                    running = best.Key;
                }
                return best;
            }
        }

        void Run() {
            try {
                RunLoop();
            }
            catch (OperationCanceledException) {
                // shut down while waiting
            }
            lock (gate) paused = false;
        }

        void RunLoop() {
            while (!stop.IsCancellationRequested) {
                bool anyWaiting;
                lock (gate) anyWaiting = waiting.Count > 0;
                if (!anyWaiting) {
                    Notify(force: true);
                    wake.Wait(stop.Token);
                    wake.Reset();
                    continue;
                }
                // a recording is going: nothing is started. A job already started is not cut: a probe is short
                if (SafeIsRecording()) {
                    SetPaused(true);
                    wake.Wait(pollWhilePaused, stop.Token);
                    wake.Reset();
                    continue;
                }
                SetPaused(false);
                var entry = TakeNext();
                if (entry == null) continue;
                Execute(entry);
            }
        }

        bool SafeIsRecording() {
            try { return isRecording(); }
            catch (Exception e) {
                log($"The probe queue could not tell whether a recording is going: {e.Message}");
                return false;
            }
        }

        void SetPaused(bool value) {
            bool changed;
            lock (gate) {
                changed = paused != value;
                paused = value;
            }
            if (changed) Notify(force: true);
        }

        void Execute(Entry entry) {
            ProbeJobResult result;
            using (var job = CancellationTokenSource.CreateLinkedTokenSource(stop.Token)) {
                lock (gate) currentJob = job;
                try {
                    result = work(entry.Key, job.Token);
                }
                catch (OperationCanceledException) {
                    result = ProbeJobResult.Skipped;
                }
                catch (Exception e) {
                    // one file that cannot be handled does not take the queue down
                    log($"The background work on '{entry.Key}' failed: {e.Message}");
                    result = ProbeJobResult.Failed;
                }
                lock (gate) currentJob = null;
            }

            lock (gate) {
                running = null;
                completed++;
                if (result == ProbeJobResult.Done || result == ProbeJobResult.Missing) {
                    attempts.Remove(entry.Key);
                    if (result == ProbeJobResult.Done) updatedSinceNotice++;
                }
                else if (result == ProbeJobResult.Failed) attempts[entry.Key] = entry.Attempts + 1;
                // Skipped (still being written, or cancelled): not counted against it, it will be put in again
            }
            Notify(force: false);
        }

        // at most one notice in `notifyEvery` while there is work, and always one when the queue goes idle or stops/starts waiting
        void Notify(bool force) {
            ProbeProgress snapshot;
            lock (gate) {
                var now = utcNow();
                if (!force && waiting.Count > 0 && now - lastNotice < notifyEvery) return;
                lastNotice = now;
                snapshot = Make();
                updatedSinceNotice = 0;
            }
            try { Progress(snapshot); }
            catch (Exception e) { log($"A listener of the probe queue failed: {e.Message}"); }
        }

        // for the tests and for a caller that needs to wait: true when nothing is waiting or running, or false after `timeout`
        public bool WaitUntilIdle(TimeSpan timeout) {
            var until = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < until) {
                lock (gate) if (waiting.Count == 0 && running == null) return true;
                Thread.Sleep(2);
            }
            return false;
        }
    }
}
