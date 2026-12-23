using Xunit;

namespace RePlays.Tests {
    // These integration tests run real-time encoding and disk I/O. Running them beside timing-sensitive
    // cancellation tests can starve the worker they are waiting for and make the suite fail spuriously.
    [CollectionDefinition("Real FFmpeg", DisableParallelization = true)]
    public sealed class RealFfmpegCollection { }
}
