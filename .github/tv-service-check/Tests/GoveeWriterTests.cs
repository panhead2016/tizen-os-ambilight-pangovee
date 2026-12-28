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
// from the background per-write roulette (isolated abandons); and —
// since v1.12.0 — the colour interpolator's easing arithmetic: the
// convergence the design promises (within the send tolerance in 5
// steps from the largest gliding gap, exact in 8), the scene-cut snap
// boundary at SnapDelta, and per-segment / per-channel independence;
// and — since v1.13.0 — the colour-rate cap's slot arithmetic (the
// gate that replaced the easer in the send path: open/closed at the
// slot boundary, slots spent never banked). The interpolator checks
// stay because the class is retained in the tree, unwired — they pin
// its arithmetic, not the send path, which no longer consults it.
// The threading itself — continuations, teardown with writes in
// flight — is hardware-proven only; what is tested here is the
// bookkeeping it relies on.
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
            // Paint sets (v1.14.1) are counted on their own drain, so
            // the status line can read repaints against writes without
            // the write drain's shape changing.
            Check(stats.DrainSets() == 0, "stats: an interval with no sets drains as zero sets");
            stats.RecordSet();
            stats.RecordSet();
            stats.RecordSet();
            Check(stats.DrainSets() == 3, "stats: latched sets drain with the interval");
            Check(stats.DrainSets() == 0, "stats: the set drain resets the counter");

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
            // (The bound is a TryAbandon parameter; the production
            // caller passes AbandonBoundMs — 200 ms since v1.12.1 —
            // and these checks run at that value.)
            var reap = new GoveeWriteTracker(4);
            long old = reap.Begin("colour", t0, 0x07UL, -1, null);
            long young = reap.Begin("heartbeat", t0 + 500);
            Check(!reap.TryAbandon(t0 + 200, 200, out _),
                "tracker: no abandon at exactly the bound (a write has that long)");
            Check(reap.TryAbandon(t0 + 201, 200, out var abOld)
                  && abOld.Id == old && abOld.Kind == "colour" && abOld.Mask == 0x07UL
                  && abOld.OutstandingMs == 201 && abOld.RetryPlain == null,
                "tracker: past the bound the oldest write is abandoned, with its rollback descriptor");
            Check(reap.InFlight == 1, "tracker: the abandon frees the slot");
            Check(!reap.Complete(old),
                "tracker: an abandoned write's late completion finds no entry (it is swallowed)");
            Check(!reap.TryAbandon(t0 + 201, 200, out _),
                "tracker: one abandon per reap call, and the younger write is not past the bound yet");
            Check(reap.TryAbandon(t0 + 701, 200, out var abYoung)
                  && abYoung.Id == young && abYoung.Kind == "heartbeat",
                "tracker: the next-oldest write is abandoned in its turn");
            Check(reap.InFlight == 0, "tracker: both abandons drained the tracker");

            // A write that completed in time can never be abandoned.
            var done = new GoveeWriteTracker(1);
            long dw = done.Begin("colour", t0);
            Check(done.Complete(dw) && !done.TryAbandon(t0 + 99_000, 200, out _),
                "tracker: a completed write cannot be abandoned");

            // The descriptor carries a one-shot's retry frame and a
            // strip paint's generation through to the reap.
            var carry = new GoveeWriteTracker(1);
            var powerFrame = new byte[] { 0x33, 0x01, 0x01 };
            long shot = carry.Begin("power", t0, 0, -1, powerFrame);
            Check(carry.TryAbandon(t0 + 2000, 200, out var abShot)
                  && abShot.Id == shot && ReferenceEquals(abShot.RetryPlain, powerFrame),
                "tracker: a one-shot's abandon carries its retry frame");
            long paint = carry.Begin("colour", t0, GoveeProtocol.AllSegmentsMask(14), 42, null);
            Check(carry.TryAbandon(t0 + 2000, 200, out var abPaint)
                  && abPaint.Id == paint && abPaint.Generation == 42 && abPaint.Mask == GoveeProtocol.AllSegmentsMask(14),
                "tracker: a strip paint's abandon carries its generation and mask");

            reap.Clear();
            Check(reap.InFlight == 0 && !reap.TryAbandon(t0 + 99_000, 200, out _)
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

            // ---- the colour-rate cap (v1.13.0; repaint bursts since
            // v1.14.0): the gate works in repaints, not writes — a
            // burst of up to MaxBurst colour writes per slot, the slot
            // measured from the burst's first write, slots spent never
            // banked. The writer peeks with IsOpen, records a
            // successful issue with Consume, and closes a finished
            // repaint early with EndBurst; the arithmetic below is the
            // whole contract.
            var cap = new GoveeColourCap();
            Check(GoveeColourCap.SlotMs == 100, "cap: the slot is 100 ms (10 repaint bursts/second)");
            Check(GoveeColourCap.MaxBurst == 4, "cap: a burst is 4 colour writes (one full paint repaint)");
            Check(cap.IsOpen(t0) && cap.NextSlotTicks == 0 && !cap.InBurst,
                "cap: a fresh gate is open (a session's first burst is immediate)");
            Check(cap.IsOpen(t0) && cap.NextSlotTicks == 0 && !cap.InBurst,
                "cap: asking does not consume anything");
            cap.Consume(t0);
            Check(cap.InBurst && cap.NextSlotTicks == t0 + GoveeColourCap.SlotMs,
                "cap: a burst's first write opens the burst and sets the slot from its start");
            Check(cap.IsOpen(t0 + 1), "cap: mid-burst the gate stays open (the repaint's other writes may follow)");
            cap.Consume(t0 + 25);
            cap.Consume(t0 + 50);
            Check(cap.NextSlotTicks == t0 + 100,
                "cap: later writes of a burst do not move its slot (bursts are measured from their start)");
            cap.Consume(t0 + 75);
            Check(!cap.InBurst && !cap.IsOpen(t0 + 99) && cap.IsOpen(t0 + 100),
                "cap: the MaxBurst-th write closes the burst until one slot after the burst started");
            cap.Consume(t0 + 100);
            Check(cap.NextSlotTicks == t0 + 200 && cap.InBurst,
                "cap: bursts chain from each burst's start, not from a fixed grid");
            // EndBurst: a repaint that finishes early (the plan ran
            // out) closes its burst — but buys no rate: the next burst
            // still waits for the slot the finished one opened.
            var early = new GoveeColourCap();
            early.Consume(t0);
            early.EndBurst();
            Check(!early.InBurst && !early.IsOpen(t0 + 50) && early.IsOpen(t0 + 100),
                "cap: an early-closed burst still holds its slot (no extra rate for finishing fast)");
            // No banking: after a long quiet stretch the gate is open
            // ONCE — the next issue opens a fresh burst with a normal
            // slot, so pent-up repaints cannot drain back-to-back.
            var idle = new GoveeColourCap();
            idle.Consume(t0);
            idle.EndBurst();
            Check(idle.IsOpen(t0 + 60_000), "cap: after a quiet stretch the gate is open");
            idle.Consume(t0 + 60_000);
            Check(idle.NextSlotTicks == t0 + 60_100 && idle.IsOpen(t0 + 60_000),
                "cap: an idle gate banks nothing (the post-idle burst opens a normal slot, with its full room)");
            idle.Consume(t0 + 60_000);
            idle.Consume(t0 + 60_000);
            idle.Consume(t0 + 60_000);
            Check(!idle.InBurst && !idle.IsOpen(t0 + 60_050),
                "cap: the post-idle burst is a normal burst — its fourth write closes it like any other");

            // ---- the interpolator (v1.12.0; RETAINED BUT UNWIRED
            // since v1.13.0 — these checks pin the class's arithmetic,
            // which stays in the tree under the nothing-deleted
            // convention; the send path no longer consults it): the
            // working colours chase the target on a fixed tick — half
            // the remaining gap per
            // step, minimum one count, never overshooting — so the lamp
            // is sent in-between colours instead of stepping between
            // capture snapshots; a per-segment jump past SnapDelta is a
            // scene cut and snaps. The vectors below are the arithmetic
            // the GOVEE_NOTES design states, pinned exactly.

            // No target yet: settled at nothing, a step is a no-op.
            var fresh = new GoveeInterpolator(3, 3);
            Check(fresh.Settled && !fresh.Step() && fresh.Work[0] == 0 && fresh.Work[1] == 0 && fresh.Work[2] == 0,
                "interp: a fresh easer is settled and does not move");

            // The first target snaps wholesale — a session's first paint
            // is the target itself, never a glide in from black.
            fresh.SetTargets(new byte[] { 10, 200, 30 });
            Check(fresh.Work[0] == 10 && fresh.Work[1] == 200 && fresh.Work[2] == 30 && fresh.Settled && !fresh.Step(),
                "interp: the first target snaps (work == target, settled)");

            // Convergence from the largest gap that glides (SnapDelta
            // itself does NOT snap — the test is strictly greater):
            // 0 → 96 closes 48, 24, 12, 6, 3, 1, 1, 1 — within the
            // planner's tolerance (5) after 5 steps, exact after 8.
            var glide = new GoveeInterpolator(3, 3);
            glide.SetTargets(new byte[] { 0, 0, 0 });
            glide.SetTargets(new byte[] { 96, 0, 0 });
            Check(glide.Work[0] == 0 && !glide.Settled,
                "interp: a jump of exactly SnapDelta glides (no snap)");
            Check(glide.Step() && glide.Work[0] == 48, "interp: the first step closes half the gap");
            glide.Step(); glide.Step(); glide.Step(); glide.Step();
            Check(glide.Work[0] == 93 && Math.Abs(glide.Work[0] - 96) <= GoveeZonePlanner.ColourTolerance,
                "interp: within the send tolerance after 5 steps (125 ms)");
            glide.Step(); glide.Step(); glide.Step();
            Check(glide.Work[0] == 96 && glide.Settled && !glide.Step(),
                "interp: exact after 8 steps (200 ms), then settled and still");

            // Downward glides mirror upward ones and never overshoot:
            // 200 → 120 closes -40, -20, -10, -5, -2, -1, -1, -1.
            var down = new GoveeInterpolator(3, 3);
            down.SetTargets(new byte[] { 200, 0, 0 });
            down.SetTargets(new byte[] { 120, 0, 0 });
            bool monotone = true;
            int previous = 200;
            for (int i = 0; i < 8; i++)
            {
                down.Step();
                if (down.Work[0] > previous || down.Work[0] < 120) monotone = false;
                previous = down.Work[0];
            }
            Check(monotone && down.Work[0] == 120 && down.Settled,
                "interp: a downward glide is monotone, never overshoots, and lands exact");

            // The snap boundary: one count past SnapDelta snaps.
            var cut = new GoveeInterpolator(3, 3);
            cut.SetTargets(new byte[] { 10, 10, 10 });
            cut.SetTargets(new byte[] { 106, 10, 10 });
            Check(cut.Work[0] == 10 && !cut.Settled, "interp: a 96-count jump still glides");
            cut.SetTargets(new byte[] { 107, 10, 10 });
            Check(cut.Work[0] == 107 && cut.Settled, "interp: a 97-count jump snaps straight to the target");

            // Per-SEGMENT independence: in one SetTargets, the segment
            // whose target jumped past the threshold snaps while its
            // neighbour glides from where it was.
            var segments = new GoveeInterpolator(6, 3);
            segments.SetTargets(new byte[] { 0, 0, 0, 0, 0, 0 });
            segments.SetTargets(new byte[] { 200, 0, 0, 40, 0, 0 });
            Check(segments.Work[0] == 200 && segments.Work[3] == 0,
                "interp: the snap is per segment (segment 0 snapped, segment 1 still at its working colour)");
            segments.Step();
            Check(segments.Work[0] == 200 && segments.Work[3] == 20,
                "interp: the gliding segment steps toward its target, the snapped one stays");

            // Per-CHANNEL independence: channels chase on their own
            // schedules; a channel already at target never moves.
            // (0,50,90) → (90,50,30): steps give (45,50,60), (67,50,45),
            // and all three land exact by step 8.
            var channels = new GoveeInterpolator(3, 3);
            channels.SetTargets(new byte[] { 0, 50, 90 });
            channels.SetTargets(new byte[] { 90, 50, 30 });
            channels.Step();
            Check(channels.Work[0] == 45 && channels.Work[1] == 50 && channels.Work[2] == 60,
                "interp: channels step independently (the at-target channel does not move)");
            channels.Step();
            Check(channels.Work[0] == 67 && channels.Work[1] == 50 && channels.Work[2] == 45 && !channels.Settled,
                "interp: each channel closes half its own remaining gap");
            for (int i = 0; i < 6; i++) channels.Step();
            Check(channels.Work[0] == 90 && channels.Work[1] == 50 && channels.Work[2] == 30 && channels.Settled,
                "interp: all channels land exact and the easer settles");

            // A retarget mid-glide redirects from the working colour —
            // no teleport — unless the new target is a scene cut away.
            var redirect = new GoveeInterpolator(3, 3);
            redirect.SetTargets(new byte[] { 0, 0, 0 });
            redirect.SetTargets(new byte[] { 90, 0, 0 });
            redirect.Step(); redirect.Step();
            Check(redirect.Work[0] == 67, "interp: mid-glide the working colour is between the old colours");
            redirect.SetTargets(new byte[] { 20, 0, 0 });
            Check(redirect.Work[0] == 67, "interp: a mid-glide retarget does not teleport the working colour");
            redirect.Step();
            Check(redirect.Work[0] == 44, "interp: the glide reverses from where it was");
            redirect.SetTargets(new byte[] { 200, 0, 0 });
            Check(redirect.Work[0] == 200 && redirect.Settled,
                "interp: a mid-glide retarget past SnapDelta snaps (a cut is a cut, even mid-glide)");

            // The zones-size easer (14 segments × 3) constructs and its
            // first target snaps, like the strip-size one.
            var zones = new GoveeInterpolator(GoveeZoneMap.LayoutSegments * 3, 3);
            var ramp = new byte[GoveeZoneMap.LayoutSegments * 3];
            for (int i = 0; i < ramp.Length; i++) ramp[i] = (byte)(i * 5);
            zones.SetTargets(ramp);
            bool rampOk = zones.Settled;
            for (int i = 0; i < ramp.Length; i++) if (zones.Work[i] != ramp[i]) rampOk = false;
            Check(rampOk, "interp: the 14-segment easer takes its first target whole");
        }
    }
}
