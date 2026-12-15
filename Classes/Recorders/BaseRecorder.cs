using RePlays.Highlights;
using System.Threading.Tasks;

namespace RePlays.Recorders {
    public abstract class BaseRecorder {
        public abstract void Start();
        public abstract Task<bool> StartRecording();
        public abstract Task<bool> StopRecording();
        public abstract void LostFocus();
        public abstract void GainedFocus();
        public abstract bool? TrySaveReplayBufferAndBookmarks();
        // recorders without a replay buffer cannot make auto clips
        public virtual Task<ReplaySaveResult> SaveReplayBufferAsync() {
            return Task.FromResult(ReplaySaveResult.Fail("this recorder has no replay buffer"));
        }
    }
}