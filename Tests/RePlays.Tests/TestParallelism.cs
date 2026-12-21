using Xunit;

// This assembly includes real-time FFmpeg, disk, and worker-cancellation integration tests.
// Keep some parallel coverage without starving the workers that their timeouts observe.
[assembly: CollectionBehavior(MaxParallelThreads = 4)]
