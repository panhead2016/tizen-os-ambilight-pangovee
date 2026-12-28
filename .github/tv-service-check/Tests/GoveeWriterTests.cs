// Tests for the Govee writer's pure pieces (GoveeWriter.cs) — the v1.10.0
// split of planning from writing: the worker publishes desired strip
// states, a dedicated writer thread owns the GATT writes with a bounded
// in-flight budget, and every completed write's latency is recorded.
// These pin the three properties the restructure rests on: the mailbox
// keeps only the newest state (stale colours are dropped, never drained);
// the latency stats drain per interval with an honest mean/max; and the
// tracker enforces the budget and names a write that has been outstanding
// past the bound (the wedge the session must be torn down for). The
// threading itself — continuations, teardown with writes in flight — is
// hardware-proven only; what is tested here is the bookkeeping it relies
// on.
using System;

namespace Service
{
    static partial class Program
    {
        private static void GoveeWriterTests()
        {
            const long t0 = 1_000_000;

            // ---- the desired state: two shapes, immutable facts.
            var targets = new byte[GoveeZoneMap.LayoutSegments * 3];
            var zoneState = GoveeDesiredState.ForSegments(targets);
            Check(zoneState.IsZones && ReferenceEquals(zoneState.SegmentTargets, targets),
                "writer state: segment state carries its targets");
            var stripState = GoveeDesiredState.ForStrip(10, 20, 30, 7);
            Check(!stripState.IsZones && stripState.R == 10 && stripState.G == 20 && stripState.B == 30
                  && stripState.Generation == 7,
                "writer state: strip state carries colour + generation");

            // ---- the mailbox: newest wins, take empties, clear drops.
            var box = new GoveeStateMailbox();
            Check(box.Take() == null, "mailbox: empty take is null");
            box.Publish(stripState);
            Check(ReferenceEquals(box.Take(), stripState) && box.Take() == null,
                "mailbox: take returns the state and empties the slot");
            box.Publish(stripState);
            box.Publish(zoneState);
            Check(ReferenceEquals(box.Take(), zoneState),
                "mailbox: a second publish replaces the first (newest wins, nothing queues)");
            box.Publish(stripState);
            box.Clear();
            Check(box.Take() == null, "mailbox: clear drops a pending state");

            // ---- the stats: drain reports the interval and resets.
            var stats = new GoveeWriteStats();
            stats.Drain(out long c0, out long a0, out long m0);
            Check(c0 == 0 && a0 == 0 && m0 == 0, "stats: an empty interval drains as zeros");
            stats.Record(100);
            stats.Record(300);
            stats.Record(200);
            stats.Drain(out long c1, out long a1, out long m1);
            Check(c1 == 3 && a1 == 200 && m1 == 300,
                "stats: drain reports count / mean / max for the interval");
            stats.Drain(out long c2, out long a2, out long m2);
            Check(c2 == 0 && a2 == 0 && m2 == 0, "stats: drain resets the accumulator");
            stats.Record(-50);
            stats.Drain(out long c3, out long a3, out long m3);
            Check(c3 == 1 && a3 == 0 && m3 == 0, "stats: a negative latency is clamped to zero");

            // ---- the tracker: the budget is a hard cap.
            var tracker = new GoveeWriteTracker(2);
            long w1 = tracker.Begin("colour", t0);
            long w2 = tracker.Begin("heartbeat", t0 + 10);
            Check(w1 > 0 && w2 > 0 && w1 != w2 && tracker.InFlight == 2,
                "tracker: writes begin up to the budget, each with its own id");
            Check(tracker.Begin("colour", t0 + 20) == -1,
                "tracker: a begin past the budget is refused (nothing accumulates)");
            Check(tracker.Complete(w1) && tracker.InFlight == 1,
                "tracker: a completion frees its slot");
            Check(!tracker.Complete(w1), "tracker: completing the same id twice is a no-op");
            long w3 = tracker.Begin("colour", t0 + 30);
            Check(w3 > 0 && tracker.InFlight == 2, "tracker: a freed slot can be begun again");

            // ---- the tracker: the wedge is the OLDEST write past the bound.
            var wedge = new GoveeWriteTracker(4);
            long old = wedge.Begin("colour", t0);
            long young = wedge.Begin("heartbeat", t0 + 500);
            Check(!wedge.TryWedge(t0 + 1500, 1500, out _, out _),
                "tracker: no wedge at exactly the bound (a write has that long)");
            Check(wedge.TryWedge(t0 + 1501, 1500, out long wedgeId, out string wedgeKind)
                  && wedgeId == old && wedgeKind == "colour",
                "tracker: past the bound the oldest outstanding write is the wedge, with its kind");
            wedge.Complete(old);
            Check(!wedge.TryWedge(t0 + 1501, 1500, out _, out _),
                "tracker: completing the wedged write clears the wedge");
            Check(wedge.TryWedge(t0 + 2001, 1500, out long wedgeId2, out string wedgeKind2)
                  && wedgeId2 == young && wedgeKind2 == "heartbeat",
                "tracker: the next-oldest write wedges in its turn");
            wedge.Clear();
            Check(wedge.InFlight == 0 && !wedge.TryWedge(t0 + 99_000, 1500, out _, out _)
                  && wedge.Begin("colour", t0) > 0,
                "tracker: clear forgets everything (a torn-down session's writes are gone)");
        }
    }
}
