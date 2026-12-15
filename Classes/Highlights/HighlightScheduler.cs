using System;
using System.Collections.Generic;
using System.Linq;

namespace RePlays.Highlights {
    // events that end up in the same clip
    public sealed class EventGroup {
        private readonly List<HighlightEvent> events = new();

        public IReadOnlyList<HighlightEvent> Events => events;
        public ClipWindow Window { get; }
        public double FirstR { get; private set; }
        public double LastR { get; private set; }
        public double Deadline { get; private set; }
        // a sealed group takes no more events (the match phase changed) but is still saved at its deadline
        public bool Sealed { get; internal set; }

        internal EventGroup(HighlightEvent first, ClipWindow window) {
            Window = window;
            FirstR = LastR = first.R;
            events.Add(first);
            Deadline = ClipPlanner.Deadline(FirstR, LastR, window);
        }

        internal void Add(HighlightEvent ev) {
            events.Add(ev);
            FirstR = Math.Min(FirstR, ev.R);
            LastR = Math.Max(LastR, ev.R);
            Deadline = ClipPlanner.Deadline(FirstR, LastR, Window);
        }

        // one group holding the events of all of them, for a save that happens now
        public static EventGroup Combine(IReadOnlyList<EventGroup> groups) {
            var merged = new EventGroup(groups[0].events[0], groups[0].Window);
            foreach (var ev in groups.SelectMany(g => g.events).Skip(1)) merged.Add(ev);
            return merged;
        }
    }

    public enum OfferResult {
        Duplicate,
        OpenedGroup,
        JoinedGroup,
    }

    // decides which events share a clip and when it is due. Only logic, no clock and no IO: the
    // caller passes the current "r" and does the saving
    public sealed class HighlightScheduler {
        private readonly HashSet<string> seen = new();
        private readonly List<EventGroup> pending = new();

        public bool HasPending => pending.Count > 0;
        public int PendingCount => pending.Count;

        public double? NextDeadline => pending.Count == 0 ? null : pending.Min(g => g.Deadline);

        // an event joins the open group when it arrives before the group's join limit (see
        // ClipPlanner.JoinLimit): its window overlaps the group's and the union fits the buffer.
        // Otherwise it starts a new group, and the old one is saved at its own deadline
        public OfferResult Offer(HighlightEvent ev, ClipWindow window) {
            if (!TryMarkSeen(ev.EventId)) return OfferResult.Duplicate;

            var open = pending.Count > 0 ? pending[^1] : null;
            if (open != null && !open.Sealed && ClipPlanner.CanJoin(open.FirstR, open.LastR, ev.R, open.Window)) {
                open.Add(ev);
                return OfferResult.JoinedGroup;
            }

            pending.Add(new EventGroup(ev, window));
            return OfferResult.OpenedGroup;
        }

        // false when the id was already seen (a repeated post of the same event)
        public bool TryMarkSeen(string eventId) {
            return seen.Add(eventId);
        }

        // groups whose deadline has been reached, oldest first
        public IReadOnlyList<EventGroup> TakeDue(double r) {
            var due = pending.Where(g => g.Deadline <= r).ToList();
            pending.RemoveAll(g => g.Deadline <= r);
            return due;
        }

        // every group that is waiting, oldest first, for a save that happens now (the manual
        // hotkey, a game that closed, a recording restart). They are NOT merged here: groups can
        // be further apart than the buffer holds, which is for the caller to sort out
        public IReadOnlyList<EventGroup> TakeAllGroups() {
            var all = pending.ToList();
            pending.Clear();
            return all;
        }

        // no more events join the group that is open now
        public void SealOpen() {
            if (pending.Count > 0) pending[^1].Sealed = true;
        }

        // forgets the ids seen so far: a new session file starts counting from scratch
        public void ResetDedup() {
            seen.Clear();
        }
    }
}
