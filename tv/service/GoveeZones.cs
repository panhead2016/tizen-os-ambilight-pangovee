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
        public const int ColourTolerance = 5;
        public const int FullRefreshMs = 5000;

        private readonly int _segmentCount;
        private readonly int _tolerance;
        private readonly int _fullRefreshMs;
        private readonly byte[] _lastSent;   // the colour the lamp was last told, per segment
        private readonly bool[] _known;      // false until a segment's first committed write
        private long _lastFullTicks = long.MinValue;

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
        }

        // The masked colour frames to write for these per-segment target
        // colours (segment order, 3 bytes each), in segment order.
        // Empty when nothing changed and no full refresh is due.
        public (ulong Mask, byte R, byte G, byte B)[] Plan(byte[] targetRgb, long nowTicks)
        {
            if (targetRgb == null || targetRgb.Length != _segmentCount * 3)
                throw new ArgumentException($"expected {_segmentCount * 3} target bytes", nameof(targetRgb));
            bool full = _lastFullTicks == long.MinValue || nowTicks - _lastFullTicks >= _fullRefreshMs;
            var groups = new List<(ulong Mask, byte R, byte G, byte B)>();
            for (int s = 0; s < _segmentCount; s++)
            {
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

        // Record that a frame with this mask and colour was handed to
        // the stack: the masked segments now show exactly this colour.
        public void Commit(ulong mask, byte r, byte g, byte b)
        {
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

    // The paint planner (v1.14.0; COMPLETE SETS since v1.14.1): the
    // zone planner for the protocol's PAINT frames
    // (GoveeProtocol.PaintPage — 0x15 sub-op 4, four segments' exact
    // colours per frame, paged). It replaced the masked planner above
    // in the writer's zone path; the masked planner stays in the
    // tree, tested, as the documented fallback if the H6098's
    // firmware rejects or misreads sub-op 4 (reverting is one
    // construction site: GoveeBleOutput.BeginSession).
    //
    // Why paint: a masked repaint costs one frame per colour GROUP —
    // a handful on a gradient, up to 14 on a busy frame — and under
    // the v1.13.0 rate cap those frames spread across slots, so a
    // full repaint took ~a second at the achieved rate and Dalton's
    // wheel test "doesnt even change colors now": the strip showed a
    // smeared average of where the picture had been. A paint repaint
    // is always PageCount frames (4 for 14 segments), whatever the
    // picture, so a repaint's cost is fixed and small. The external
    // evidence (theoryofchao/govee-tv-backlight-sync, findings.md,
    // H2A41): one paint command per four segments updates the whole
    // strip in 4 messages, and sending one colour at a time was
    // slower.
    //
    // v1.14.1 — complete sets only. v1.14.0 planned at PAGE level: a
    // page was resent when one of its segments moved past the
    // tolerance, so on near-static content the lamp received partial
    // sequences — a lone page, two pages, pages drawn from different
    // snapshots across passes, a heartbeat able to land between two
    // pages of one repaint, and sessions that ended mid-set. The
    // first night's sessions split on exactly that line (Dalton's
    // log, 2026-12-28): the 04:33 session ran a hue sweep — every
    // page dirty every repaint, so every emission happened to be a
    // complete set — and was flawless (~1,470 writes, writeAvgMs 2,
    // zero disconnects, Dalton: "almost 1:1"); the later sessions
    // ran on near-static content and degenerated (a silent process
    // death at 04:52:05; from 04:54:04 a wedge storm — colour AND
    // heartbeat writes abandoning every few seconds, writeAvgMs 25 —
    // that reconnects did not cure), while a masked build (v1.13.0)
    // against the same lamp minutes later was clean. The reference
    // implementation's paint loop (theoryofchao's SyncService.follow)
    // never emits a partial sequence either: its dirty pages go out
    // back-to-back in one pass, in page order, each write awaited to
    // completion, nothing interleaved inside a repaint — and its
    // failure path (drop, reconnect, repaint everything) treats an
    // interrupted sequence as a dead link. The model that fits every
    // observation: the lamp assembles a repaint from a page SEQUENCE,
    // and a sequence left incomplete — by a partial plan or an
    // ungraceful session end — leaves the assembler waiting, which
    // poisons the next session's paint writes (they stop completing:
    // the abandon storm, heartbeats included, because the write
    // queue is shared), while masked frames never engage the
    // assembler. GOVEE_NOTES (v1.14.1) has the full investigation,
    // including what the crash audit did NOT find.
    //
    // So the unit of emission is the SET:
    //   * Trigger: any segment unknown, or differing from its
    //     committed colour by more than the tolerance (the same 5 —
    //     the capture noise floor argument in GoveeZonePlanner is
    //     unchanged), or the full-refresh cadence falling due. When
    //     nothing changed, nothing is emitted: the delta test moved
    //     from page level to REPAINT level, so a still scene still
    //     settles to zero writes.
    //   * A triggered plan LATCHES a set: a snapshot of the current
    //     targets with every page owed. Plan returns the set's
    //     remaining pages in page order, always from the snapshot —
    //     a newer target arriving mid-set does not rewrite the set
    //     being emitted; it is judged again once the set completes.
    //   * An abandoned page ABORTS the set (Uncommit): the next plan
    //     starts a fresh, complete set from the newest targets, so
    //     after any mid-set failure the next thing the lamp sees is
    //     a whole sequence, never a resumption.
    //   * Full refresh: a set IS a full repaint, so the cadence is
    //     simply "a set at least every FullRefreshMs" — a set
    //     latched for any reason restarts the clock.
    //
    // The session-start reset: a fresh planner owes a reset
    // (ResetOwed) — one masked whole-strip frame the WRITER sends
    // before the session's first set (see GoveeBleOutput's drain),
    // so the lamp's segment state starts every session from the
    // masked path and any assembler state a previous session left
    // behind is superseded by a frame outside the page protocol.
    // Plan returns nothing while the reset is owed, which makes
    // "the reset precedes the first set" a property of this class,
    // not a hope about the writer. The writer records the reset by
    // calling CommitUniform with the colour it carried: the frame
    // paints every segment that colour, so the reset IS a uniform
    // commit, and it clears the debt.
    //
    // Commit protocol, as with the masked planner: Plan() computes,
    // the caller commits each page it issued (Commit records the
    // exact per-segment colours the page carried — paint has no
    // representative colour), and an abandoned page is Uncommit()ed
    // back to unknown so the next Plan resends it — as part of a
    // fresh set, per the abort rule above.
    //
    // Pages partition the strip-order segment array consecutively:
    // page 0 = segments 0–3, page 1 = 4–7, page 2 = 8–11, page 3 =
    // 12–13 on the 14-segment layout — the partition PaintPage's
    // frame layout assumes, applied to the array AFTER GoveeZoneMap
    // has translated capture points into strip segments (the same
    // array the masked planner consumes). The hardware split test
    // (left red / right blue) is what verifies the partition on the
    // lamp.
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
        private byte[] _setSnapshot;         // the latched set's target array; null: no set being emitted
        private ulong _setOwed;              // one bit per page of the latched set not yet committed
        private bool _setStarted;            // a set latched since the last TakeSetStarted
        private bool _resetOwed = true;      // the session-start masked reset has not been recorded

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

        // True from construction (and from Reset) until the writer
        // records the session-start masked reset via CommitUniform.
        // While it is set, Plan emits nothing: no paint page of a
        // session can precede its reset.
        public bool ResetOwed => _resetOwed;

        // True while a latched set still has pages to emit. The
        // writer keeps a set's pages uninterrupted (the heartbeat
        // waits for the set boundary) while this holds.
        public bool SetInProgress => _setSnapshot != null;

        // True exactly once per latched set: the writer counts
        // session repaints for the status line from this.
        public bool TakeSetStarted()
        {
            bool started = _setStarted;
            _setStarted = false;
            return started;
        }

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

        // Forget everything sent: the next Plan repaints every page —
        // once the reset is recorded again. Called on every
        // (re)connect — a new session starts from an unknown strip
        // state (the planner is per-session; Reset is the contract
        // parity point with GoveeZonePlanner).
        public void Reset()
        {
            Array.Clear(_known, 0, _known.Length);
            _lastFullTicks = long.MinValue;
            _setSnapshot = null;
            _setOwed = 0;
            _setStarted = false;
            _resetOwed = true;
        }

        // The paint pages to write for these per-segment target
        // colours (segment order, 3 bytes each): either the remaining
        // pages of the set being emitted (from its latched snapshot,
        // in page order), a freshly latched set (every page, in page
        // order), or nothing — when the session-start reset is still
        // owed, or when no segment differs past the tolerance and no
        // full refresh is due. A set's pages are never mixed with a
        // newer target array: mid-set, the targets argument is not
        // consulted at all.
        public (int Page, byte[] Rgb)[] Plan(byte[] targetRgb, long nowTicks)
        {
            if (targetRgb == null || targetRgb.Length != _segmentCount * 3)
                throw new ArgumentException($"expected {_segmentCount * 3} target bytes", nameof(targetRgb));
            if (_resetOwed) return Array.Empty<(int Page, byte[] Rgb)>();
            if (_setSnapshot != null) return RemainingPages();
            bool refreshDue = _lastFullTicks == long.MinValue || nowTicks - _lastFullTicks >= _fullRefreshMs;
            if (!refreshDue && !AnyPageDiffers(targetRgb)) return Array.Empty<(int Page, byte[] Rgb)>();
            _setSnapshot = (byte[])targetRgb.Clone();
            _setOwed = (1UL << PageCount) - 1UL;   // PageCount ≤ 14 (56 segments max)
            _lastFullTicks = nowTicks;
            _setStarted = true;
            return RemainingPages();
        }

        // Record that a paint frame for this page was handed to the
        // stack carrying exactly these segment colours (the page's
        // slice of the latched set, as Plan returned it): the page's
        // segments now show them, and the page is no longer owed by
        // the set being emitted — whose last owed page completing
        // ends the set.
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
            if (_setSnapshot != null)
            {
                _setOwed &= ~(1UL << page);
                if (_setOwed == 0) _setSnapshot = null;
            }
        }

        // Record a whole-strip paint (the fallback path's frame, which
        // tells every segment one colour) in this planner's books — the
        // parity of GoveeZonePlanner.Commit with an all-segments mask:
        // every segment now shows (r, g, b). A uniform frame also ends
        // any set being emitted (the lamp no longer shows the set's
        // snapshot anywhere) and records the session-start reset when
        // it is the reset's frame: the reset IS a whole-strip masked
        // frame, so its commit is this call with the colour it carried.
        public void CommitUniform(byte r, byte g, byte b)
        {
            for (int s = 0; s < _segmentCount; s++)
            {
                _lastSent[3 * s] = r;
                _lastSent[3 * s + 1] = g;
                _lastSent[3 * s + 2] = b;
                _known[s] = true;
            }
            _setSnapshot = null;
            _setOwed = 0;
            _resetOwed = false;
        }

        // Roll a commit back to unknown (v1.11.0 semantics, shared with
        // the masked planner): the write that carried these segments
        // was abandoned, so they must be planned again. The writer
        // passes a paint write's PageMask or, for an abandoned
        // whole-strip paint, the all-segments mask. An abandon also
        // ABORTS any set being emitted: the lamp may be holding a
        // partial sequence, and the next plan must be a fresh complete
        // set from the newest targets, never a resumption of the
        // aborted one.
        public void Uncommit(ulong segmentMask)
        {
            for (int s = 0; s < _segmentCount; s++)
            {
                if ((segmentMask & (1UL << s)) == 0) continue;
                _known[s] = false;
            }
            _setSnapshot = null;
            _setOwed = 0;
        }

        private (int Page, byte[] Rgb)[] RemainingPages()
        {
            var pages = new List<(int Page, byte[] Rgb)>();
            for (int p = 0; p < PageCount; p++)
            {
                if ((_setOwed & (1UL << p)) == 0) continue;
                int first = p * SegmentsPerPage;
                int count = Math.Min(SegmentsPerPage, _segmentCount - first);
                var rgb = new byte[count * 3];
                Array.Copy(_setSnapshot, first * 3, rgb, 0, rgb.Length);
                pages.Add((p, rgb));
            }
            return pages.ToArray();
        }

        private bool AnyPageDiffers(byte[] targetRgb)
        {
            for (int p = 0; p < PageCount; p++)
                if (PageDiffers(p, targetRgb)) return true;
            return false;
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
