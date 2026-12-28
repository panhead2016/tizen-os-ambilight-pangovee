// Tests for the Govee PAINT frames and the paint planner (v1.14.0) —
// the 0x15 sub-op 4 frame that carries four segments' exact colours
// per message, paged, and the page-level delta planner that feeds it
// (GoveeProtocol.PaintPage / GoveePaintPlanner).
//
// The frame vectors are derived from the external source the build is
// based on — theoryofchao/govee-tv-backlight-sync (MIT),
// src/local/glowsync/Protocol.java paint(): 33 05 15 04 <page+1>,
// the page's RGB triples from byte 5, zero padding, XOR checksum at
// byte 19 — and the checksums below were computed independently of
// the implementation (by hand / by an independent script) so the
// checks pin the format, not the code's current behaviour.
using System;

namespace Service
{
    static partial class Program
    {
        private static void CommitAllPages(GoveePaintPlanner planner, (int Page, byte[] Rgb)[] pages)
        {
            foreach (var (page, rgb) in pages) planner.Commit(page, rgb);
        }

        private static void GoveePaintTests()
        {
            // ---- the frame: page 0 (frame page byte 1), four segments.
            var rgb = new byte[]
            {
                0x11, 0x22, 0x33,   // segment 0
                0x44, 0x55, 0x66,   // segment 1
                0x77, 0x88, 0x99,   // segment 2
                0xAA, 0xBB, 0xCC,   // segment 3
            };
            var f0 = GoveeProtocol.PaintPage(0, rgb);
            Check(f0.Length == GoveeProtocol.FrameSize, "paint: the frame is 20 bytes");
            Check(f0[0] == 0x33 && f0[1] == 0x05 && f0[2] == 0x15 && f0[3] == 0x04,
                "paint: the header is 33 05 15 04 (multi / static family / paint sub-op)");
            Check(f0[4] == 1, "paint: page 0 is carried 1-based (frame byte 1)");
            bool packed = true;
            for (int i = 0; i < rgb.Length; i++) packed &= f0[5 + i] == rgb[i];
            Check(packed, "paint: the four segments' RGB triples pack from byte 5, in segment order");
            Check(f0[17] == 0 && f0[18] == 0, "paint: the bytes past the colours are zero padding");
            Check(f0[19] == 0xEA, "paint: the checksum is the XOR of bytes 0-18 (independent vector)");

            // ---- the last page of a 14-segment strip: page 3, two
            // segments, the rest padding.
            var last = GoveeProtocol.PaintPage(3, new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05, 0x06 });
            Check(last[4] == 4, "paint: page 3 is carried as frame byte 4");
            Check(last[5] == 0x01 && last[10] == 0x06 && last[11] == 0 && last[18] == 0,
                "paint: a short last page carries its segments and zero-pads the rest");
            Check(last[19] == 0x24, "paint: the short page's checksum (independent vector)");

            // ---- the builder refuses what cannot be a page.
            bool threw = false;
            try { GoveeProtocol.PaintPage(0, new byte[0]); } catch (ArgumentException) { threw = true; }
            Check(threw, "paint: an empty page is refused");
            threw = false;
            try { GoveeProtocol.PaintPage(0, new byte[15]); } catch (ArgumentException) { threw = true; }
            Check(threw, "paint: a five-segment page is refused");
            threw = false;
            try { GoveeProtocol.PaintPage(0, new byte[4]); } catch (ArgumentException) { threw = true; }
            Check(threw, "paint: a non-multiple-of-3 payload is refused");
            threw = false;
            try { GoveeProtocol.PaintPage(-1, rgb); } catch (ArgumentOutOfRangeException) { threw = true; }
            Check(threw, "paint: a negative page is refused");

            // ---- the planner's partition: pages cover consecutive
            // segments in strip order — page 0 = 0-3, 1 = 4-7,
            // 2 = 8-11, 3 = 12-13 on the 14-segment layout.
            const int tol = GoveePaintPlanner.ColourTolerance;   // 5
            var planner = new GoveePaintPlanner(14, tol, GoveePaintPlanner.FullRefreshMs);
            Check(planner.PageCount == 4, "paintplanner: 14 segments are 4 pages");
            Check(planner.PageMask(0) == 0x000FUL && planner.PageMask(1) == 0x00F0UL
                  && planner.PageMask(2) == 0x0F00UL && planner.PageMask(3) == 0x3000UL,
                "paintplanner: page masks are the consecutive segment runs 0-3 / 4-7 / 8-11 / 12-13");
            var ten = new GoveePaintPlanner(10, tol, GoveePaintPlanner.FullRefreshMs);
            Check(ten.PageCount == 3 && ten.PageMask(2) == 0x300UL,
                "paintplanner: 10 segments are 3 pages, the last carrying segments 8-9");

            // ---- a first plan paints every page, each carrying its
            // own segments' exact colours from the target array.
            var distinct = ZoneTargets(s => ((byte)(s * 18), (byte)(250 - s * 7), (byte)(s * 3)));
            planner.Reset();
            var plan = planner.Plan(distinct, 1000);
            Check(plan.Length == 4, "paintplanner: the first plan is all 4 pages");
            bool slices = plan.Length == 4;
            for (int p = 0; p < 4 && slices; p++)
            {
                slices &= plan[p].Page == p;
                int count = Math.Min(4, 14 - 4 * p);
                slices &= plan[p].Rgb.Length == count * 3;
                for (int i = 0; i < count * 3 && slices; i++)
                    slices &= plan[p].Rgb[i] == distinct[4 * p * 3 + i];
            }
            Check(slices, "paintplanner: each page carries its own segments' exact target colours, in page order");
            CommitAllPages(planner, plan);
            Check(planner.Plan(distinct, 1100).Length == 0, "paintplanner: committed pages are not resent");

            // ---- page-level delta: ONE segment's change dirties only
            // its page, and the resent page carries the CURRENT targets
            // of all its segments (the page is the unit on the wire).
            var moved = (byte[])distinct.Clone();
            moved[3 * 6] = (byte)(6 * 18 + tol + 1);   // segment 6 lives on page 1
            var onePage = planner.Plan(moved, 1200);
            Check(onePage.Length == 1 && onePage[0].Page == 1,
                "paintplanner: one segment's change resends only its page");
            Check(onePage.Length == 1 && onePage[0].Rgb[3 * 2] == (byte)(6 * 18 + tol + 1)
                  && onePage[0].Rgb[0] == distinct[3 * 4],
                "paintplanner: the resent page carries the current targets of all four of its segments");
            CommitAllPages(planner, onePage);

            // ---- the tolerance boundary is the masked planner's: a
            // move of exactly the tolerance stays home, one more goes.
            var nudged = (byte[])moved.Clone();
            nudged[3 * 9] = (byte)(nudged[3 * 9] + tol);   // segment 9, page 2
            Check(planner.Plan(nudged, 1300).Length == 0, "paintplanner: a move of exactly the tolerance is not resent");
            nudged[3 * 9] = (byte)(nudged[3 * 9] + 1);
            var past = planner.Plan(nudged, 1400);
            Check(past.Length == 1 && past[0].Page == 2, "paintplanner: a move past the tolerance resends that segment's page");
            CommitAllPages(planner, past);

            // ---- a partial commit leaves the other pages dirty.
            var pp = new GoveePaintPlanner(14, tol, GoveePaintPlanner.FullRefreshMs);
            pp.Reset();
            var all = pp.Plan(distinct, 2000);
            pp.Commit(all[0].Page, all[0].Rgb);
            pp.Commit(all[1].Page, all[1].Rgb);
            var rest = pp.Plan(distinct, 2100);
            Check(rest.Length == 2 && rest[0].Page == 2 && rest[1].Page == 3,
                "paintplanner: uncommitted pages stay dirty, in page order");

            // ---- Uncommit (the abandon rollback): exactly the page's
            // segments are replanned, no others.
            var up = new GoveePaintPlanner(14, tol, GoveePaintPlanner.FullRefreshMs);
            up.Reset();
            CommitAllPages(up, up.Plan(distinct, 3000));
            Check(up.Plan(distinct, 3100).Length == 0, "paintplanner: committed pages are stable before the rollback");
            up.Uncommit(up.PageMask(2));
            var replan = up.Plan(distinct, 3200);
            Check(replan.Length == 1 && replan[0].Page == 2,
                "paintplanner: an abandoned page resends whole, and only that page");
            CommitAllPages(up, replan);
            Check(up.Plan(distinct, 3300).Length == 0, "paintplanner: a recommitted page is stable again");
            up.Uncommit(GoveeProtocol.AllSegmentsMask(14));
            Check(up.Plan(distinct, 3400).Length == 4, "paintplanner: uncommitting everything repaints every page");

            // ---- full refresh: due on the cadence, not before — and
            // every page is genuinely repainted across the passes it
            // takes (the pending-refresh bits survive a partial
            // commit, unlike a pure delta plan).
            var fp = new GoveePaintPlanner(14, tol, 5000);
            var uniform = ZoneTargets(s => ((byte)50, (byte)60, (byte)70));
            fp.Reset();
            CommitAllPages(fp, fp.Plan(uniform, 1000));
            Check(fp.Plan(uniform, 5999).Length == 0, "paintplanner: no full refresh before the cadence");
            var refresh = fp.Plan(uniform, 6000);
            Check(refresh.Length == 4, "paintplanner: the full refresh repaints all 4 pages on the cadence");
            fp.Commit(refresh[0].Page, refresh[0].Rgb);
            var owed = fp.Plan(uniform, 6100);
            Check(owed.Length == 3 && owed[0].Page == 1 && owed[2].Page == 3,
                "paintplanner: an interrupted refresh still owes the pages it has not repainted");
            CommitAllPages(fp, owed);
            Check(fp.Plan(uniform, 6200).Length == 0, "paintplanner: a completed refresh settles until the next cadence");

            // ---- CommitUniform: a whole-strip paint (the fallback's
            // frame) is every segment's committed colour in this
            // planner's books too.
            var cp = new GoveePaintPlanner(14, tol, GoveePaintPlanner.FullRefreshMs);
            cp.Reset();
            CommitAllPages(cp, cp.Plan(distinct, 4000));
            cp.CommitUniform(50, 60, 70);
            Check(cp.Plan(uniform, 4100).Length == 0,
                "paintplanner: after a uniform paint, the uniform target is already committed");
            var oneOff = (byte[])uniform.Clone();
            oneOff[3 * 12] = 120;   // segment 12, page 3
            var offPlan = cp.Plan(oneOff, 4200);
            Check(offPlan.Length == 1 && offPlan[0].Page == 3,
                "paintplanner: after a uniform paint, one segment's change dirties only its page");
        }
    }
}
