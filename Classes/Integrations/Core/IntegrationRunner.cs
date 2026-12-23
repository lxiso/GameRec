using System;
using System.Threading;
using System.Threading.Tasks;

namespace RePlays.Integrations {
    // one integration at a time, and never an exception for the recorder: what goes wrong in an integration goes to the log.
    // Starting and stopping wait for each other, in the order they were asked for
    public sealed class IntegrationRunner {
        readonly SemaphoreSlim gate = new(1, 1);
        readonly Action<string> log;
        volatile Integration active;

        public IntegrationRunner(Action<string> log) {
            this.log = log ?? (_ => { });
        }

        public Integration Active => active;

        // null from the factory: a game without an integration. The one that was running is stopped either way.
        // Start is not waited for: it may last the whole recording (CS2 listens in it)
        public async Task StartAsync(Func<Integration> factory) {
            await gate.WaitAsync();
            try {
                if (active != null) {
                    log("Active game integration already exists! Shutting down before starting");
                    await StopActive();
                }
                Integration next = null;
                try {
                    next = factory();
                }
                catch (Exception e) {
                    log($"The game integration could not be created: {e.Message}");
                }
                if (next == null) return;
                log("Starting game integration");
                active = next;
                _ = Run(next);
            }
            finally {
                gate.Release();
            }
        }

        // the integration that was stopped, for what it knows of the recording; null when there was none
        public async Task<Integration> StopAsync() {
            await gate.WaitAsync();
            try {
                return await StopActive();
            }
            finally {
                gate.Release();
            }
        }

        async Task<Integration> StopActive() {
            var stopping = active;
            if (stopping == null) return null;
            log("Shutting down game integration");
            try {
                await stopping.Shutdown();
            }
            catch (Exception e) {
                log($"The game integration failed to shut down: {e.Message}");
            }
            active = null;
            return stopping;
        }

        // one that failed to start stays the active one: it is still shut down at the end, which frees what it had taken
        async Task Run(Integration integration) {
            try {
                await integration.Start();
            }
            catch (Exception e) {
                log($"The game integration failed: {e}");
            }
        }
    }
}
