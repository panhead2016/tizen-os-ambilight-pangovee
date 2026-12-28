using System;
using System.Collections.Generic;

namespace Service
{
    // Per-segment colour zones for the Govee output (v1.8.0), split out of
    // GoveeBleOutput so the test suite can exercise it (no Tizen
    // dependencies — same pattern as GoveeCrypto / GoveeWatchdog).
    //
    // Until v1.7.1 the output averaged every edge sample of an EdgeFrame
    // into one static-colour frame for the whole strip. The protocol family
    // has always supported better: the static-colour frame carries a 7-byte
    // segment mask (protocol/blocks/standard_commands.ksy; the mask is
    // LSB-first, segment n is bit n-1 — GoveeProtocol.StaticColour), so one
    // frame paints any subset of segments one colour. Zones = one frame per
    // group of segments that share (nearly) a colour.
    //
    // The mapping (GoveeZoneMap): the capture perimeter and the strip are
    // both walks around the same rectangle. EdgeFrame.Rgb is clockwise from
    // the top-left corner, front view (see EdgeFrame): top H samples
    // left→right, right V top→bottom, bottom H right→left, left V
    // bottom→top — so a sample's index IS its clockwise position from the
    // top-left corner. The strip's segments are numbered along the strip;
    // the H6098's app profile (govee-ble-local, profile '203', from the
    // app's ColorMode14Rect4ReverseSelect) groups them
    // {0-2} / {3-6} / {7-9} / {10-13} — runs of 3, 4, 3, 4, which on this
    // TV's capture geometry (H=4, V=3) are exactly side lengths in walk
    // order: a vertical side (3), a horizontal side (4), a vertical (3), a
    // horizontal (4). So segments run consecutively around the perimeter,
    // starting at one end of a vertical side.
    //
    // The default walk puts segment 0 at the bottom-left corner (front
    // view), running clockwise: segments 0-2 up the left side
    // (bottom→top), 3-6 across the top (left→right), 7-9 down the right
    // side, 10-13 across the bottom (right→left). The strip's powered end
    // sits at a bottom corner on the 3S (the control-box lead), so the
    // start is a bottom corner; which bottom corner, and the run
    // direction, are the two things only the hardware test can settle —
    // hence the knobs, both in the govee config section:
    //
    //   zoneStart — the capture-walk position (clockwise from top-left,
    //               0..13) of segment 0. Default 11 (the left side's
    //               bottom sample). Rotating the mapping by one side is
    //               a zoneStart change of ±3/±4.
    //   zoneFlip  — mirror the walk: segment 0 starts at the mirrored
    //               position and the walk runs counter-clockwise. This is
    //               the fix when the strip turns out to start at the
    //               bottom-RIGHT corner (front view) instead.
    //
    // Zones engage only for the layout there is evidence for: 14 segments
    // and a 14-sample frame. Anything else (a different segmentCount in
    // config, a capture backend with another point count) keeps the
    // whole-strip average — BuildMap returns null and the caller falls
    // back, so other SKUs and the plaintext path are untouched.
    static class GoveeZoneMap
    {
        public const int LayoutSegments = 14;

        // Segment index → capture sample index, or null when the zone
        // layout does not apply (see the class comment). frameH / frameV
        // are the frame's edge counts (EdgeFrame.H / .V); the mirror
        // formula needs frameH because mirroring a clockwise walk maps
        // position p to (N + frameH − 1 − p) mod N.
        public static int[] BuildMap(int segmentCount, int frameH, int frameV, int zoneStart, bool zoneFlip)
        {
            int samples = 2 * (frameH + frameV);
            if (segmentCount != LayoutSegments || samples != segmentCount) return null;
            if (zoneStart < 0 || zoneStart >= samples) return null;
            var map = new int[segmentCount];
            for (int s = 0; s < segmentCount; s++)
            {
                int p = zoneFlip
                    ? Mod(samples + frameH - 1 - zoneStart - s, samples)
                    : Mod(zoneStart + s, samples);
                map[s] = p;
            }
            return map;
        }

        // The frame's per-segment colours, in segment order: segment s
        // takes the colour of capture sample map[s].
        public static byte[] SegmentColours(byte[] frameRgb, int[] map)
        {
            var colours = new byte[map.Length * 3];
            for (int s = 0; s < map.Length; s++)
            {
                int src = map[s] * 3;
                colours[3 * s] = frameRgb[src];
                colours[3 * s + 1] = frameRgb[src + 1];
                colours[3 * s + 2] = frameRgb[src + 2];
            }
            return colours;
        }

        private static int Mod(int a, int n) => ((a % n) + n) % n;
    }

    // Turns per-segment target colours into the smallest set of masked
    // static-colour frames worth writing, and remembers what the lamp was
    // last told so unchanged segments are not rewritten every tick.
    //
    //   * Delta: a segment is planned only when its target differs from
    //     the colour last committed for it by more than the tolerance on
    //     some channel (or it was never sent). The tolerance is 5
    //     (~2% of full scale). v1.8.0 shipped 16 (~6%): on Dalton's TV a
    //     smooth hue sweep then moved each segment in coarse >16-count
    //     steps a few times a second, and the strip visibly trailed and
    //     stepped behind the picture ("horrible lag", v1.8.2 log). The
    //     capture's block means jitter by only a few counts on a still
    //     picture (a few counts peak-to-peak, under the tolerance), so
    //     5 still sits above the noise floor — a still scene settles to
    //     near-zero writes — while a sweep crosses 5 counts early and
    //     often, so each segment streams near-continuously instead of
    //     lurching. v1.9.0 spends the writes on smoothness on purpose:
    //     the write stall proved load-independent across three write
    //     profiles (see GOVEE_NOTES), so rationing bought no stability.
    //   * Grouping: planned segments whose targets lie within the same
    //     tolerance of a group's first member share one frame (the
    //     member's colour is the representative; every member's lamp
    //     error stays within the tolerance). At the v1.9.0 tolerance a
    //     smooth gradient around the strip is a handful of groups per
    //     tick, not 14 frames — and a full-screen colour change is
    //     still exactly one frame.
    //   * Full refresh: every FullRefreshMs the whole strip is replanned
    //     regardless of deltas. The writes are without response — a frame
    //     the stack drops leaves no trace — and the lamp can be poked
    //     from the Govee app behind our back; the refresh bounds how
    //     long either can leave a segment showing a stale colour.
    //
    // Commit protocol: Plan() computes, the caller hands each returned
    // group to the stack and calls Commit(mask, r, g, b) for the ones it
    // issued, recording the colour actually sent (the representative),
    // not the per-segment target — the lamp shows the representative, so
    // the delta test must compare against it or a grouped segment could
    // sit a full tolerance away from its target forever. Since v1.10.0
    // the caller is the writer thread and commits at ISSUE time. Since
    // v1.11.0 a write the stack never completes is ABANDONED, not fatal:
    // the writer calls Uncommit(mask) for the group it carried, rolling
    // those segments back to unknown so the next Plan resends them, and
    // the session (and this planner) lives on. A write whose fate is an
    // active refusal — faulted, cancelled, returned false — still fails
    // the whole session, and the planner is discarded with it. The 5 s
    // full refresh bounds the remaining gap — a frame the stack accepts
    // but the lamp drops.
    sealed class GoveeZonePlanner
    {
        public const int ColourTolerance = 16;
        public const int FullRefreshMs = 5000;

        private readonly int _segmentCount;
        private readonly int _tolerance;
        private readonly int _fullRefreshMs;
        private readonly byte[] _lastSent;   // the colour the lamp was last told, per segment
        private readonly bool[] _known;      // false until a segment's first committed write
        private long _lastFullTicks = long.MinValue;
        private int _cursor;          // segment the next plan starts from (round-robin)

        public GoveeZonePlanner(int segmentCount, int tolerance, int fullRefreshMs)
        {
            if (segmentCount < 1 || segmentCount > GoveeProtocol.MaxSegmentsInColourMask)
                throw new ArgumentOutOfRangeException(nameof(segmentCount));
            _segmentCount = segmentCount;
            _tolerance = tolerance;
            _fullRefreshMs = fullRefreshMs;
            _lastSent = new byte[segmentCount * 3];
            _known = new bool[segmentCount];
        }

        public int SegmentCount => _segmentCount;

        // Forget everything sent: the next Plan repaints every segment.
        // Called on every (re)connect — a new session starts from an
        // unknown strip state.
        public void Reset()
        {
            Array.Clear(_known, 0, _known.Length);
            _lastFullTicks = long.MinValue;
            _cursor = 0;
        }

        // The masked colour frames to write for these per-segment target
        // colours (segment order, 3 bytes each), starting after the last
        // committed group so a busy low segment cannot starve the others.
        // Empty when nothing changed and no full refresh is due.
        public (ulong Mask, byte R, byte G, byte B)[] Plan(byte[] targetRgb, long nowTicks)
        {
            if (targetRgb == null || targetRgb.Length != _segmentCount * 3)
                throw new ArgumentException($"expected {_segmentCount * 3} target bytes", nameof(targetRgb));
            bool full = _lastFullTicks == long.MinValue || nowTicks - _lastFullTicks >= _fullRefreshMs;
            var groups = new List<(ulong Mask, byte R, byte G, byte B)>();
            for (int k = 0; k < _segmentCount; k++)
            {
                int s = (_cursor + k) % _segmentCount;
                byte r = targetRgb[3 * s], g = targetRgb[3 * s + 1], b = targetRgb[3 * s + 2];
                if (!full && _known[s] && !Differs(s, r, g, b)) continue;
                int gi = -1;
                for (int i = 0; i < groups.Count; i++)
                {
                    var grp = groups[i];
                    if (Within(grp.R, grp.G, grp.B, r, g, b)) { gi = i; break; }
                }
                if (gi < 0) groups.Add((1UL << s, r, g, b));
                else groups[gi] = (groups[gi].Mask | (1UL << s), groups[gi].R, groups[gi].G, groups[gi].B);
            }
            if (full) _lastFullTicks = nowTicks;
            return groups.ToArray();
        }

        private int _page;            // page the next search starts from

        // The segments of the next four-segment page that needs sending,
        // or 0 when the lamp is up to date. Pages take turns.
        public ulong NextPage(byte[] targetRgb, long nowTicks)
        {
            if (_lastFullTicks == long.MinValue || nowTicks - _lastFullTicks >= _fullRefreshMs)
            {
                Array.Clear(_known, 0, _known.Length);
                _lastFullTicks = nowTicks;
            }
            int size = GoveeProtocol.SegmentsPerPage;
            int pages = (_segmentCount + size - 1) / size;
            for (int k = 0; k < pages; k++)
            {
                int page = (_page + k) % pages;
                ulong mask = 0;
                bool dirty = false;
                for (int s = page * size; s < Math.Min((page + 1) * size, _segmentCount); s++)
                {
                    mask |= 1UL << s;
                    dirty |= !_known[s] || Differs(s, targetRgb[3 * s], targetRgb[3 * s + 1], targetRgb[3 * s + 2]);
                }
                if (dirty) return mask;
            }
            return 0;
        }

        // Record that a page was handed to the stack.
        public void CommitPage(ulong mask, byte[] targetRgb)
        {
            for (int s = 0; s < _segmentCount; s++)
            {
                if ((mask & (1UL << s)) == 0) continue;
                Commit(1UL << s, targetRgb[3 * s], targetRgb[3 * s + 1], targetRgb[3 * s + 2]);
            }
            int last = 0;
            for (int s = 0; s < _segmentCount; s++)
                if ((mask & (1UL << s)) != 0) last = s;
            int pages = (_segmentCount + GoveeProtocol.SegmentsPerPage - 1) / GoveeProtocol.SegmentsPerPage;
            _page = (last / GoveeProtocol.SegmentsPerPage + 1) % pages;
        }

        // Record that a frame with this mask and colour was handed to
        // the stack: the masked segments now show exactly this colour.
        public void Commit(ulong mask, byte r, byte g, byte b)
        {
            // Move past the group's first segment in rotation order.
            for (int k = 0; k < _segmentCount; k++)
            {
                int s = (_cursor + k) % _segmentCount;
                if ((mask & (1UL << s)) == 0) continue;
                _cursor = (s + 1) % _segmentCount;
                break;
            }
            for (int s = 0; s < _segmentCount; s++)
            {
                if ((mask & (1UL << s)) == 0) continue;
                _lastSent[3 * s] = r;
                _lastSent[3 * s + 1] = g;
                _lastSent[3 * s + 2] = b;
                _known[s] = true;
            }
        }

        // Roll a Commit back to unknown (v1.11.0): the write that carried
        // this mask was abandoned — the stack never completed it, so the
        // lamp may never have seen the frame — and the masked segments
        // must be planned again. The last-sent colours are kept (they are
        // only consulted for known segments); the full-refresh clock is
        // untouched, so an abandon late in the refresh cycle is still
        // bounded by the refresh as well.
        public void Uncommit(ulong mask)
        {
            for (int s = 0; s < _segmentCount; s++)
            {
                if ((mask & (1UL << s)) == 0) continue;
                _known[s] = false;
            }
        }

        private bool Differs(int segment, byte r, byte g, byte b) =>
            Math.Abs(_lastSent[3 * segment] - r) > _tolerance
            || Math.Abs(_lastSent[3 * segment + 1] - g) > _tolerance
            || Math.Abs(_lastSent[3 * segment + 2] - b) > _tolerance;

        private bool Within(byte ar, byte ag, byte ab, byte r, byte g, byte b) =>
            Math.Abs(ar - r) <= _tolerance
            && Math.Abs(ag - g) <= _tolerance
            && Math.Abs(ab - b) <= _tolerance;
    }

    // The paint planner (v1.14.0): the zone planner for the protocol's
    // PAINT frames (GoveeProtocol.PaintPage — 0x15 sub-op 4, four
    // segments' exact colours per frame, paged). It replaces the masked
    // planner above in the writer's zone path; the masked planner stays
    // in the tree, tested, as the documented fallback if the H6098's
    // firmware rejects or misreads sub-op 4 (reverting is one
    // construction site: GoveeBleOutput.BeginSession).
    //
    // Why paint: a masked repaint costs one frame per colour GROUP —
    // a handful on a gradient, up to 14 on a busy frame — and under
    // the v1.13.0 rate cap those frames spread across slots, so a full
    // repaint took ~a second at the achieved rate and Dalton's wheel
    // test "doesnt even change colors now": the strip showed a
    // smeared average of where the picture had been. A paint repaint
    // is ALWAYS PageCount frames (4 for 14 segments), whatever the
    // picture, so a repaint's cost is fixed and small. The external
    // evidence (theoryofchao/govee-tv-backlight-sync, findings.md,
    // H2A41): one paint command per four segments updates the whole
    // strip in 4 messages, and sending one colour at a time was
    // slower.
    //
    // The delta discipline is the masked planner's, at PAGE level: a
    // page is planned only when one of its segments is unknown or
    // differs from its committed colour by more than the tolerance
    // (the same 5 — the capture noise floor argument in GoveeZonePlanner
    // is unchanged), and a committed page records the exact per-segment
    // colours it carried (paint has no representative colour: every
    // segment gets its own target, so the commit is the page's slice
    // of the target array). Commit protocol matches: Plan() computes,
    // the caller commits each page it issued, and an abandoned page is
    // Uncommit()ed back to unknown so the next Plan resends it whole.
    //
    // Full refresh: every FullRefreshMs every page is replanned. The
    // masked planner approximates this (its refresh groups can lose
    // unchanged members to a replan's delta test); this planner keeps
    // a pending-refresh bit per page instead — set for all pages when
    // the refresh falls due, cleared per page as it commits — so a
    // refresh genuinely repaints every page across the passes it
    // takes, which is the repair the refresh exists for (a frame the
    // stack accepts but the lamp drops, a poke from the Govee app).
    //
    // Pages partition the strip-order segment array consecutively:
    // page 0 = segments 0–3, page 1 = 4–7, page 2 = 8–11, page 3 =
    // 12–13 on the 14-segment layout — the partition PaintPage's frame
    // layout assumes, applied to the array AFTER GoveeZoneMap has
    // translated capture points into strip segments (the same array
    // the masked planner consumes). The hardware split test (left
    // red / right blue) is what verifies the partition on the lamp.
    sealed class GoveePaintPlanner
    {
        public const int ColourTolerance = GoveeZonePlanner.ColourTolerance;
        public const int FullRefreshMs = GoveeZonePlanner.FullRefreshMs;
        public const int SegmentsPerPage = GoveeProtocol.SegmentsPerPaintPage;

        private readonly int _segmentCount;
        private readonly int _tolerance;
        private readonly int _fullRefreshMs;
        private readonly byte[] _lastSent;   // the colour the lamp was last told, per segment
        private readonly bool[] _known;      // false until a segment's first committed write
        private long _lastFullTicks = long.MinValue;
        private ulong _refreshPending;       // one bit per page still owed by the current full refresh

        public GoveePaintPlanner(int segmentCount, int tolerance, int fullRefreshMs)
        {
            if (segmentCount < 1 || segmentCount > GoveeProtocol.MaxSegmentsInColourMask)
                throw new ArgumentOutOfRangeException(nameof(segmentCount));
            _segmentCount = segmentCount;
            _tolerance = tolerance;
            _fullRefreshMs = fullRefreshMs;
            _lastSent = new byte[segmentCount * 3];
            _known = new bool[segmentCount];
        }

        public int SegmentCount => _segmentCount;

        public int PageCount => (_segmentCount + SegmentsPerPage - 1) / SegmentsPerPage;

        // The segment bitmask a page paints — the rollback descriptor
        // the writer records for a paint write (see GoveeBleOutput's
        // TryIssue): Uncommit of exactly these bits resends the page.
        public ulong PageMask(int page)
        {
            if (page < 0 || page >= PageCount) throw new ArgumentOutOfRangeException(nameof(page));
            int first = page * SegmentsPerPage;
            int count = Math.Min(SegmentsPerPage, _segmentCount - first);
            ulong mask = 0;
            for (int i = 0; i < count; i++) mask |= 1UL << (first + i);
            return mask;
        }

        // Forget everything sent: the next Plan repaints every page.
        // Called on every (re)connect — a new session starts from an
        // unknown strip state (the planner is per-session; Reset is
        // the contract parity point with GoveeZonePlanner).
        public void Reset()
        {
            Array.Clear(_known, 0, _known.Length);
            _refreshPending = 0;
            _lastFullTicks = long.MinValue;
        }

        // The paint pages to write for these per-segment target colours
        // (segment order, 3 bytes each), in page order. Each entry is a
        // page index and that page's slice of the target array (its
        // segments' exact colours — SegmentsPerPage × 3 bytes, fewer
        // on the last page). Empty when nothing changed and no full
        // refresh is owed.
        public (int Page, byte[] Rgb)[] Plan(byte[] targetRgb, long nowTicks)
        {
            if (targetRgb == null || targetRgb.Length != _segmentCount * 3)
                throw new ArgumentException($"expected {_segmentCount * 3} target bytes", nameof(targetRgb));
            if (_lastFullTicks == long.MinValue || nowTicks - _lastFullTicks >= _fullRefreshMs)
            {
                _lastFullTicks = nowTicks;
                _refreshPending = (1UL << PageCount) - 1UL;   // PageCount ≤ 14 (56 segments max)
            }
            var pages = new List<(int Page, byte[] Rgb)>();
            for (int p = 0; p < PageCount; p++)
            {
                bool owed = (_refreshPending & (1UL << p)) != 0;
                if (!owed && !PageDiffers(p, targetRgb)) continue;
                int first = p * SegmentsPerPage;
                int count = Math.Min(SegmentsPerPage, _segmentCount - first);
                var rgb = new byte[count * 3];
                Array.Copy(targetRgb, first * 3, rgb, 0, rgb.Length);
                pages.Add((p, rgb));
            }
            return pages.ToArray();
        }

        // Record that a paint frame for this page was handed to the
        // stack carrying exactly these segment colours (the page's
        // slice of the target array, as Plan returned it): the page's
        // segments now show them, and the page's refresh debt is paid.
        public void Commit(int page, byte[] rgb)
        {
            if (page < 0 || page >= PageCount) throw new ArgumentOutOfRangeException(nameof(page));
            int first = page * SegmentsPerPage;
            int count = Math.Min(SegmentsPerPage, _segmentCount - first);
            if (rgb == null || rgb.Length != count * 3)
                throw new ArgumentException($"expected {count * 3} target bytes for page {page}", nameof(rgb));
            for (int i = 0; i < count; i++)
            {
                int s = first + i;
                _lastSent[3 * s] = rgb[3 * i];
                _lastSent[3 * s + 1] = rgb[3 * i + 1];
                _lastSent[3 * s + 2] = rgb[3 * i + 2];
                _known[s] = true;
            }
            _refreshPending &= ~(1UL << page);
        }

        // Record a whole-strip paint (the fallback path's frame, which
        // tells every segment one colour) in this planner's books — the
        // parity of GoveeZonePlanner.Commit with an all-segments mask:
        // every segment now shows (r, g, b), and no page owes a refresh
        // it has not been given the chance to need again.
        public void CommitUniform(byte r, byte g, byte b)
        {
            for (int s = 0; s < _segmentCount; s++)
            {
                _lastSent[3 * s] = r;
                _lastSent[3 * s + 1] = g;
                _lastSent[3 * s + 2] = b;
                _known[s] = true;
            }
            _refreshPending = 0;
        }

        // Roll a commit back to unknown (v1.11.0 semantics, shared with
        // the masked planner): the write that carried these segments
        // was abandoned, so they must be planned again. The writer
        // passes a paint write's PageMask (the whole page resends) or,
        // for an abandoned whole-strip paint, the all-segments mask.
        public void Uncommit(ulong segmentMask)
        {
            for (int s = 0; s < _segmentCount; s++)
            {
                if ((segmentMask & (1UL << s)) == 0) continue;
                _known[s] = false;
            }
        }

        private bool PageDiffers(int page, byte[] targetRgb)
        {
            int first = page * SegmentsPerPage;
            int count = Math.Min(SegmentsPerPage, _segmentCount - first);
            for (int i = 0; i < count; i++)
            {
                int s = first + i;
                if (!_known[s]) return true;
                if (Math.Abs(_lastSent[3 * s] - targetRgb[3 * s]) > _tolerance
                    || Math.Abs(_lastSent[3 * s + 1] - targetRgb[3 * s + 1]) > _tolerance
                    || Math.Abs(_lastSent[3 * s + 2] - targetRgb[3 * s + 2]) > _tolerance)
                    return true;
            }
            return false;
        }
    }
}
