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
}
