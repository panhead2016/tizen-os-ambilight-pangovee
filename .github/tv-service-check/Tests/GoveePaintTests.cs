// Tests for the Govee PAINT frames and the paint planner (v1.14.0;
// COMPLETE SETS since v1.14.1) — the 0x15 sub-op 4 frame that carries
// four segments' exact colours per message, paged, and the planner
// that feeds it (GoveeProtocol.PaintPage / GoveePaintPlanner). Since
// v1.14.1 the planner emits repaints as complete sets — all pages, in
// order, from one latched snapshot — where v1.14.0's page-level delta
// emitted partial sets; the planner-semantics checks below pin the
// set discipline (and the session-start reset contract), and the
// frame checks pin the wire format.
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

            // ---- the session-start reset precedes the first set
            // (v1.14.1): a fresh planner owes the reset — Plan emits
            // nothing, however different the targets are — until the
            // writer records the masked reset frame's commit
            // (CommitUniform with the colour it carried).
            // GoveeBleOutput is Tizen-bound and not in this compile
            // set, so the ordering contract is pinned here, at the
            // planner: no paint page of a session can precede its
            // reset.
            var distinct = ZoneTargets(s => ((byte)(s * 18), (byte)(250 - s * 7), (byte)(s * 3)));
            Check(planner.ResetOwed, "paintplanner: a fresh planner owes the session-start reset");
            Check(planner.Plan(distinct, 1000).Length == 0,
                "paintplanner: no paint page is planned before the reset is recorded");
            Check(!planner.TakeSetStarted(), "paintplanner: no set latches before the reset");
            planner.CommitUniform(50, 60, 70);
            Check(!planner.ResetOwed, "paintplanner: recording the reset's uniform commit clears the debt");

            // ---- the first plan after the reset is a complete set:
            // all 4 pages, in order, each carrying its own segments'
            // exact colours from the target array.
            var plan = planner.Plan(distinct, 1100);
            Check(plan.Length == 4, "paintplanner: the first plan is a complete set of all 4 pages");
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
            Check(planner.SetInProgress, "paintplanner: a latched set is in progress until its pages commit");
            Check(planner.TakeSetStarted() && !planner.TakeSetStarted(),
                "paintplanner: a latched set reports started exactly once");
            CommitAllPages(planner, plan);
            Check(!planner.SetInProgress, "paintplanner: committing the last owed page completes the set");
            Check(planner.Plan(distinct, 1200).Length == 0, "paintplanner: a completed set is not resent");

            // ---- repaint-level delta (v1.14.1): ONE segment's change
            // past the tolerance emits the COMPLETE set — all 4 pages,
            // in order, carrying the current targets. (v1.14.0 resent
            // only the changed segment's page; partial sets are the
            // defect this build removes.)
            var moved = (byte[])distinct.Clone();
            moved[3 * 6] = (byte)(6 * 18 + tol + 1);   // segment 6 lives on page 1
            var fullSet = planner.Plan(moved, 1300);
            Check(fullSet.Length == 4 && fullSet[0].Page == 0 && fullSet[1].Page == 1
                  && fullSet[2].Page == 2 && fullSet[3].Page == 3,
                "paintplanner: one segment's change emits the complete set, pages 0-3 in order");
            Check(fullSet.Length == 4 && fullSet[1].Rgb[3 * 2] == (byte)(6 * 18 + tol + 1)
                  && fullSet[0].Rgb[0] == distinct[0] && fullSet[3].Rgb[0] == distinct[3 * 12],
                "paintplanner: the set carries the current targets, changed and unchanged alike");
            CommitAllPages(planner, fullSet);

            // ---- the tolerance boundary is the masked planner's: a
            // move of exactly the tolerance stays home; one more emits
            // a set.
            var nudged = (byte[])moved.Clone();
            nudged[3 * 9] = (byte)(nudged[3 * 9] + tol);   // segment 9, page 2
            Check(planner.Plan(nudged, 1400).Length == 0, "paintplanner: a move of exactly the tolerance is not resent");
            nudged[3 * 9] = (byte)(nudged[3 * 9] + 1);
            var past = planner.Plan(nudged, 1500);
            Check(past.Length == 4, "paintplanner: a move past the tolerance emits a complete set");
            CommitAllPages(planner, past);

            // ---- a set is LATCHED: mid-set, Plan returns the set's
            // remaining pages from its snapshot — a newer target does
            // not rewrite the set being emitted; it is judged once the
            // set completes.
            var sp = new GoveePaintPlanner(14, tol, GoveePaintPlanner.FullRefreshMs);
            sp.CommitUniform(50, 60, 70);
            var setA = sp.Plan(distinct, 2000);
            sp.Commit(setA[0].Page, setA[0].Rgb);
            sp.Commit(setA[1].Page, setA[1].Rgb);
            var shifted = ZoneTargets(s => ((byte)(200 - s * 9), (byte)(s * 11), (byte)(90 + s)));
            var rest = sp.Plan(shifted, 2100);
            Check(rest.Length == 2 && rest[0].Page == 2 && rest[1].Page == 3,
                "paintplanner: mid-set, the remaining pages are still owed, in page order");
            bool fromSnapshot = rest.Length == 2;
            if (fromSnapshot)
                for (int i = 0; i < rest[0].Rgb.Length; i++)
                    fromSnapshot &= rest[0].Rgb[i] == distinct[4 * 2 * 3 + i];
            Check(fromSnapshot, "paintplanner: mid-set pages carry the latched snapshot, not the newer targets");
            CommitAllPages(sp, rest);
            var setB = sp.Plan(shifted, 2200);
            Check(setB.Length == 4 && setB[0].Rgb[0] == shifted[0],
                "paintplanner: once the set completes, the newer targets latch a fresh complete set");
            CommitAllPages(sp, setB);

            // ---- an abandoned page ABORTS the set (v1.14.1): the
            // next plan is a fresh complete set from the newest
            // targets, never a resumption — a partial sequence is
            // never the last thing the lamp is left holding.
            var ap = new GoveePaintPlanner(14, tol, GoveePaintPlanner.FullRefreshMs);
            ap.CommitUniform(50, 60, 70);
            var aborted = ap.Plan(distinct, 3000);
            ap.Commit(aborted[0].Page, aborted[0].Rgb);
            ap.Uncommit(ap.PageMask(1));
            Check(!ap.SetInProgress, "paintplanner: an abandon aborts the set being emitted");
            var freshSet = ap.Plan(distinct, 3100);
            Check(freshSet.Length == 4 && freshSet[0].Page == 0 && freshSet[3].Page == 3,
                "paintplanner: after a mid-set abandon, the next plan is a fresh complete set");
            CommitAllPages(ap, freshSet);
            Check(ap.Plan(distinct, 3200).Length == 0, "paintplanner: the fresh set settles once committed");

            // ---- the post-set rollback (a completed set's page
            // abandoned, the v1.11.0 reap path): the resend is a
            // complete set too — the regression pin for the v1.14.0
            // defect, which resent the lone page.
            ap.Uncommit(ap.PageMask(2));
            var resend = ap.Plan(distinct, 3300);
            Check(resend.Length == 4, "paintplanner: an abandoned page resends as a complete set, never a lone page");
            CommitAllPages(ap, resend);
            Check(ap.Plan(distinct, 3400).Length == 0, "paintplanner: a recommitted set is stable again");
            ap.Uncommit(GoveeProtocol.AllSegmentsMask(14));
            Check(ap.Plan(distinct, 3500).Length == 4, "paintplanner: uncommitting everything repaints a complete set");

            // ---- full refresh: a set at least every FullRefreshMs —
            // due on the cadence, not before. The refresh IS a set:
            // it latches complete and settles like any other. (The
            // first plan after the reset always latches: the refresh
            // clock starts unset, so the session's baseline repaint
            // is a set too.)
            var fp = new GoveePaintPlanner(14, tol, 5000);
            var uniform = ZoneTargets(s => ((byte)50, (byte)60, (byte)70));
            fp.CommitUniform(50, 60, 70);
            var baseline = fp.Plan(uniform, 1000);
            Check(baseline.Length == 4, "paintplanner: the first plan after the reset is a complete baseline set");
            CommitAllPages(fp, baseline);
            Check(fp.Plan(uniform, 5999).Length == 0, "paintplanner: no full refresh before the cadence");
            var refresh = fp.Plan(uniform, 6000);
            Check(refresh.Length == 4, "paintplanner: the full refresh is a complete set on the cadence");
            CommitAllPages(fp, refresh);
            Check(fp.Plan(uniform, 6200).Length == 0, "paintplanner: a completed refresh settles until the next cadence");

            // ---- CommitUniform: a whole-strip paint (the fallback's
            // frame — and the session-start reset's shape) is every
            // segment's committed colour in this planner's books too.
            var cp = new GoveePaintPlanner(14, tol, GoveePaintPlanner.FullRefreshMs);
            cp.CommitUniform(50, 60, 70);
            CommitAllPages(cp, cp.Plan(distinct, 4000));
            cp.CommitUniform(50, 60, 70);
            Check(cp.Plan(uniform, 4100).Length == 0,
                "paintplanner: after a uniform paint, the uniform target is already committed");
            var oneOff = (byte[])uniform.Clone();
            oneOff[3 * 12] = 120;   // segment 12, page 3
            var offPlan = cp.Plan(oneOff, 4200);
            Check(offPlan.Length == 4,
                "paintplanner: after a uniform paint, one segment's change emits a complete set");

            // ---- Reset() starts a new session's books: the reset is
            // owed again, and nothing plans until it is recorded.
            cp.Reset();
            Check(cp.ResetOwed && cp.Plan(distinct, 5000).Length == 0,
                "paintplanner: Reset re-arms the session-start reset");
            cp.CommitUniform(50, 60, 70);
            Check(cp.Plan(distinct, 5100).Length == 4,
                "paintplanner: after Reset and the recorded reset, planning resumes with a complete set");

            // ---- set emission is layout-general: 10 segments latch
            // a 3-page set, in order, the last page short.
            ten.CommitUniform(50, 60, 70);
            var tenTargets = new byte[30];
            for (int i = 0; i < tenTargets.Length; i++) tenTargets[i] = (byte)(i * 5 + 10);
            var tenSet = ten.Plan(tenTargets, 6000);
            Check(tenSet.Length == 3 && tenSet[0].Page == 0 && tenSet[1].Page == 1
                  && tenSet[2].Page == 2 && tenSet[2].Rgb.Length == 6,
                "paintplanner: 10 segments latch a complete 3-page set, in order");
        }
    }
}
