// Tests for the Govee writer's pure pieces (GoveeWriter.cs) — the v1.10.0
// split of planning from writing: the worker publishes desired strip
// states, a dedicated writer thread owns the GATT writes with a bounded
// in-flight budget, and every completed write's latency is recorded.
// These pin the properties the design rests on: the mailbox keeps only
// the newest state (stale colours are dropped, never drained); the
// latency stats drain per interval with an honest mean/max; the tracker
// enforces the budget; and — since v1.11.0 — the reap ABANDONS a write
// outstanding past the bound (freeing its slot and handing back the
// descriptor the caller rolls its commit back with), while the cluster
// guard tells a jammed stack (consecutive abandons, no completions)
// from the background per-write roulette (isolated abandons). The
// threading itself — continuations, teardown with writes in flight —
// is hardware-proven only; what is tested here is the bookkeeping it
// relies on.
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
            stats.Drain(out long c0, out long a0, out long m0, out long ab0);
            Check(c0 == 0 && a0 == 0 && m0 == 0 && ab0 == 0, "stats: an empty interval drains as zeros");
            stats.Record(100);
            stats.Record(300);
            stats.Record(200);
            stats.Drain(out long c1, out long a1, out long m1, out long ab1);
            Check(c1 == 3 && a1 == 200 && m1 == 300 && ab1 == 0,
                "stats: drain reports count / mean / max for the interval");
            stats.Drain(out long c2, out long a2, out long m2, out long ab2);
            Check(c2 == 0 && a2 == 0 && m2 == 0 && ab2 == 0, "stats: drain resets the accumulator");
            stats.Record(-50);
            stats.Drain(out long c3, out long a3, out long m3, out long ab3);
            Check(c3 == 1 && a3 == 0 && m3 == 0 && ab3 == 0, "stats: a negative latency is clamped to zero");
            // Abandons are counted per interval, separately from the
            // completions (an abandoned write has no latency to record).
            stats.RecordAbandon();
            stats.RecordAbandon();
            stats.Record(50);
            stats.Drain(out long c4, out long a4, out long m4, out long ab4);
            Check(c4 == 1 && ab4 == 2, "stats: abandons drain with the interval and reset with it");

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

            // ---- the tracker: the reap abandons the OLDEST write past
            // the bound, frees its slot, and hands back its descriptor.
            var reap = new GoveeWriteTracker(4);
            long old = reap.Begin("colour", t0, 0x07UL, -1, null);
            long young = reap.Begin("heartbeat", t0 + 500);
            Check(!reap.TryAbandon(t0 + 1500, 1500, out _),
                "tracker: no abandon at exactly the bound (a write has that long)");
            Check(reap.TryAbandon(t0 + 1501, 1500, out var abOld)
                  && abOld.Id == old && abOld.Kind == "colour" && abOld.Mask == 0x07UL
                  && abOld.OutstandingMs == 1501 && abOld.RetryPlain == null,
                "tracker: past the bound the oldest write is abandoned, with its rollback descriptor");
            Check(reap.InFlight == 1, "tracker: the abandon frees the slot");
            Check(!reap.Complete(old),
                "tracker: an abandoned write's late completion finds no entry (it is swallowed)");
            Check(!reap.TryAbandon(t0 + 1501, 1500, out _),
                "tracker: one abandon per reap call, and the younger write is not past the bound yet");
            Check(reap.TryAbandon(t0 + 2001, 1500, out var abYoung)
                  && abYoung.Id == young && abYoung.Kind == "heartbeat",
                "tracker: the next-oldest write is abandoned in its turn");
            Check(reap.InFlight == 0, "tracker: both abandons drained the tracker");

            // A write that completed in time can never be abandoned.
            var done = new GoveeWriteTracker(1);
            long dw = done.Begin("colour", t0);
            Check(done.Complete(dw) && !done.TryAbandon(t0 + 99_000, 1500, out _),
                "tracker: a completed write cannot be abandoned");

            // The descriptor carries a one-shot's retry frame and a
            // strip paint's generation through to the reap.
            var carry = new GoveeWriteTracker(1);
            var powerFrame = new byte[] { 0x33, 0x01, 0x01 };
            long shot = carry.Begin("power", t0, 0, -1, powerFrame);
            Check(carry.TryAbandon(t0 + 2000, 1500, out var abShot)
                  && abShot.Id == shot && ReferenceEquals(abShot.RetryPlain, powerFrame),
                "tracker: a one-shot's abandon carries its retry frame");
            long paint = carry.Begin("colour", t0, GoveeProtocol.AllSegmentsMask(14), 42, null);
            Check(carry.TryAbandon(t0 + 2000, 1500, out var abPaint)
                  && abPaint.Id == paint && abPaint.Generation == 42 && abPaint.Mask == GoveeProtocol.AllSegmentsMask(14),
                "tracker: a strip paint's abandon carries its generation and mask");

            reap.Clear();
            Check(reap.InFlight == 0 && !reap.TryAbandon(t0 + 99_000, 1500, out _)
                  && reap.Begin("colour", t0) > 0,
                "tracker: clear forgets everything (a torn-down session's writes are gone)");

            // ---- the cluster guard: consecutive abandons are a jam,
            // isolated ones are the roulette.
            var guard = new GoveeAbandonGuard();
            Check(!guard.RecordAbandon(t0, out int cons1, out int win1) && cons1 == 1 && win1 == 1,
                "guard: a first abandon is counted, not a jam");
            Check(!guard.RecordAbandon(t0 + 1500, out int cons2, out _) && cons2 == 2,
                "guard: consecutive abandons accumulate");
            guard.RecordCompletion();
            Check(guard.Consecutive == 0, "guard: a completion ends the run of abandons");
            Check(!guard.RecordAbandon(t0 + 3000, out int cons3, out _) && cons3 == 1,
                "guard: after a completion the run restarts from one");
            Check(!guard.RecordAbandon(t0 + 4500, out _, out _)
                  && !guard.RecordAbandon(t0 + 6000, out _, out _),
                "guard: three consecutive abandons are still not a jam");
            Check(guard.RecordAbandon(t0 + 7500, out int cons4, out _) && cons4 == GoveeAbandonGuard.ClusterLimit,
                "guard: the fourth consecutive abandon is the jam");
            // The window is a trailing rate record: old abandons age out.
            var window = new GoveeAbandonGuard();
            window.RecordAbandon(t0, out _, out _);
            window.RecordAbandon(t0 + 10_000, out _, out int winMid);
            Check(winMid == 2, "guard: the window counts the abandons inside it");
            window.RecordAbandon(t0 + GoveeAbandonGuard.WindowMs + 1, out _, out int winLate);
            Check(winLate == 2, "guard: an abandon older than the window ages out of the count");
        }
    }
}
