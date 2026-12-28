// Tests for the Govee per-segment zones (GoveeZones.cs) — the v1.8.0 change
// that replaces the whole-strip average with one masked static-colour frame
// per group of segments sharing a colour.
//
// The mapping vectors are derived, not invented: the capture perimeter is
// clockwise from the top-left corner (EdgeFrame), the H6098's app profile
// (govee-ble-local '203', ColorMode14Rect4ReverseSelect) groups the segments
// {0-2} / {3-6} / {7-9} / {10-13} — runs of 3, 4, 3, 4, the side lengths of
// this TV's H=4 / V=3 capture in walk order — and the frame check pins the
// planner's masks against GoveeProtocol's reference frame layout (mask
// LSB-first from byte 12, protocol/converters.py in ha-govee-led-ble).
using System;

namespace Service
{
    static partial class Program
    {
        private static byte[] ZoneTargets(Func<int, (byte R, byte G, byte B)> colourOf)
        {
            var targets = new byte[GoveeZoneMap.LayoutSegments * 3];
            for (int s = 0; s < GoveeZoneMap.LayoutSegments; s++)
            {
                var (r, g, b) = colourOf(s);
                targets[3 * s] = r;
                targets[3 * s + 1] = g;
                targets[3 * s + 2] = b;
            }
            return targets;
        }

        private static void CommitAll(GoveeZonePlanner planner, (ulong Mask, byte R, byte G, byte B)[] groups)
        {
            foreach (var grp in groups) planner.Commit(grp.Mask, grp.R, grp.G, grp.B);
        }

        private static void GoveeZonesTests()
        {
            // ---- the map: default walk (segment 0 at the bottom-left
            // corner, front view, running clockwise). Sample indices are
            // EdgeFrame positions: top 0-3, right 4-6, bottom 7-10,
            // left 11-13.
            var built = GoveeZoneMap.BuildMap(14, 4, 3, 11, false);
            Check(built != null, "zonemap: the 14-segment / 14-sample layout maps");
            var noMap = new int[14];
            Array.Fill(noMap, -99);   // a null map fails the checks below as FAILs, not as a crash
            var map = built ?? noMap;
            Check(string.Join(",", map) == "11,12,13,0,1,2,3,4,5,6,7,8,9,10",
                "zonemap: default walk is [11,12,13, 0,1,2,3, 4,5,6, 7,8,9,10]");
            // The profile's brightness groups land on whole sides, in order:
            // {0-2} left, {3-6} top, {7-9} right, {10-13} bottom.
            Check(map[0] >= 11 && map[1] >= 11 && map[2] >= 11, "zonemap: segments 0-2 are the left side");
            Check(map[3] <= 3 && map[4] <= 3 && map[5] <= 3 && map[6] <= 3, "zonemap: segments 3-6 are the top");
            Check(map[7] >= 4 && map[7] <= 6 && map[8] >= 4 && map[8] <= 6 && map[9] >= 4 && map[9] <= 6,
                "zonemap: segments 7-9 are the right side");
            Check(map[10] >= 7 && map[10] <= 10 && map[13] >= 7 && map[13] <= 10, "zonemap: segments 10-13 are the bottom");

            // ---- the flip: mirrored start corner, counter-clockwise walk.
            var flip = GoveeZoneMap.BuildMap(14, 4, 3, 11, true) ?? noMap;
            Check(string.Join(",", flip) == "6,5,4,3,2,1,0,13,12,11,10,9,8,7",
                "zonemap: flipped walk is [6,5,4, 3,2,1,0, 13,12,11, 10,9,8,7]");
            Check(flip[0] >= 4 && flip[0] <= 6 && flip[2] >= 4 && flip[2] <= 6, "zonemap: flipped segments 0-2 are the right side");

            // ---- rotation is just a different start position.
            var rotated = GoveeZoneMap.BuildMap(14, 4, 3, 0, false) ?? noMap;
            Check(string.Join(",", rotated) == "0,1,2,3,4,5,6,7,8,9,10,11,12,13", "zonemap: start 0 is the identity walk");
            var rotated13 = GoveeZoneMap.BuildMap(14, 4, 3, 13, false) ?? noMap;
            Check(rotated13[0] == 13 && rotated13[1] == 0 && rotated13[13] == 12, "zonemap: start 13 wraps around the corner");

            // ---- layouts without evidence keep the whole-strip average.
            Check(GoveeZoneMap.BuildMap(12, 4, 3, 11, false) == null, "zonemap: 12 segments do not map");
            Check(GoveeZoneMap.BuildMap(14, 6, 4, 11, false) == null, "zonemap: a 20-sample frame does not map");
            Check(GoveeZoneMap.BuildMap(14, 4, 3, 14, false) == null, "zonemap: start past the last position does not map");
            Check(GoveeZoneMap.BuildMap(14, 4, 3, -1, false) == null, "zonemap: a negative start does not map");

            // ---- per-segment colours follow the map.
            var frameRgb = new byte[14 * 3];
            for (int i = 0; i < 14; i++)
            {
                frameRgb[3 * i] = (byte)(i * 17);
                frameRgb[3 * i + 1] = (byte)(i * 11);
                frameRgb[3 * i + 2] = (byte)(i * 7);
            }
            var colours = GoveeZoneMap.SegmentColours(frameRgb, map);
            Check(colours[0] == 11 * 17 && colours[1] == 11 * 11 && colours[2] == 11 * 7,
                "zonemap: segment 0 takes sample 11 (bottom of the left side)");
            Check(colours[3 * 3] == 0 && colours[3 * 6 + 2] == 3 * 7,
                "zonemap: segments 3 and 6 take samples 0 and 3 (the top corners)");
            Check(colours[3 * 13] == 10 * 17 && colours[3 * 13 + 1] == 10 * 11,
                "zonemap: segment 13 takes sample 10 (bottom-left end of the bottom)");

            // ---- the planner: a first plan paints every segment, one
            // frame per distinct colour.
            const int tol = GoveeZonePlanner.ColourTolerance;   // 5
            var distinct = ZoneTargets(s => ((byte)(s * 18), (byte)0, (byte)0));   // neighbours 18 apart: never grouped
            var planner = new GoveeZonePlanner(14, tol, GoveeZonePlanner.FullRefreshMs);
            planner.Reset();
            var plan = planner.Plan(distinct, 1000);
            Check(plan.Length == 14, "planner: first plan is one frame per segment when all colours differ");
            bool singletons = plan.Length == 14;
            for (int s = 0; s < 14 && singletons; s++)
                singletons = plan[s].Mask == (1UL << s) && plan[s].R == (byte)(s * 18) && plan[s].G == 0 && plan[s].B == 0;
            Check(singletons, "planner: singleton groups carry their segment's bit and colour, in segment order");
            CommitAll(planner, plan);
            Check(planner.Plan(distinct, 1100).Length == 0, "planner: committed colours are not resent");

            // ---- delta boundary: a move of exactly the tolerance is
            // within; one count more is a change.
            var nudged = (byte[])distinct.Clone();
            nudged[3 * 5] = (byte)(5 * 18 + tol);
            Check(planner.Plan(nudged, 1200).Length == 0, "planner: a move of exactly the tolerance is not resent");
            nudged[3 * 5] = (byte)(5 * 18 + tol + 1);
            var delta = planner.Plan(nudged, 1300);
            Check(delta.Length == 1 && delta[0].Mask == (1UL << 5) && delta[0].R == (byte)(5 * 18 + tol + 1),
                "planner: a move past the tolerance resends only that segment");

            // ---- grouping: near-identical targets share one frame, whose
            // colour is the first member's; membership is judged against
            // that representative, not the previous member.
            var grouped = ZoneTargets(s =>
                s == 0 ? ((byte)100, (byte)100, (byte)100) :
                s == 1 ? ((byte)104, (byte)103, (byte)100) :   // within tol of segment 0 (diffs 4,3,0)
                s == 2 ? ((byte)120, (byte)100, (byte)100) :   // 20 from segment 0: its own group
                         ((byte)0, (byte)0, (byte)0));
            var gp = new GoveeZonePlanner(14, tol, GoveeZonePlanner.FullRefreshMs);
            gp.Reset();
            var gplan = gp.Plan(grouped, 2000);
            Check(gplan.Length == 3, "planner: near-identical segments group (3 groups for white-ish / brighter / black)");
            Check(gplan.Length == 3 && gplan[0].Mask == 0x3UL && gplan[0].R == 100 && gplan[0].G == 100,
                "planner: the group takes its first member's colour and mask");
            Check(gplan.Length == 3 && gplan[1].Mask == 0x4UL && gplan[1].R == 120,
                "planner: a target past the tolerance from the representative starts a new group");
            Check(gplan.Length == 3 && gplan[2].Mask == 0x3FF8UL && gplan[2].R == 0,
                "planner: the remaining segments share the black group");
            CommitAll(gp, gplan);
            // Segment 1's lamp colour is now the representative (100,…);
            // its target (104,…) is within the tolerance of that, so a
            // replan sends nothing — the grouping is stable, not a flicker.
            Check(gp.Plan(grouped, 2100).Length == 0, "planner: grouped colours are stable on replan");

            // ---- a gradual sweep streams (the v1.9.0 point): each step
            // that carries a segment past the tolerance from its
            // COMMITTED colour resends exactly that segment, so a hue
            // sweeping a few counts per frame updates near-continuously
            // instead of lurching in >tolerance steps.
            var sp = new GoveeZonePlanner(14, tol, GoveeZonePlanner.FullRefreshMs);
            sp.Reset();
            var sweep = ZoneTargets(s => ((byte)40, (byte)40, (byte)40));
            CommitAll(sp, sp.Plan(sweep, 4000));
            for (int step = 1; step <= 3; step++)
            {
                sweep[3 * 7] = (byte)(40 + step * (tol + 1));
                var splan = sp.Plan(sweep, 4000 + step * 100);
                Check(splan.Length == 1 && splan[0].Mask == (1UL << 7),
                    $"planner: sweep step {step} past the tolerance resends the swept segment");
                CommitAll(sp, splan);
            }

            // ---- a partial commit leaves the rest dirty (the worker drops
            // the connection on a failed write and resets, but the planner
            // contract stands on its own).
            var pp = new GoveeZonePlanner(14, tol, GoveeZonePlanner.FullRefreshMs);
            pp.Reset();
            var pplan = pp.Plan(distinct, 3000);
            pp.Commit(pplan[0].Mask, pplan[0].R, pplan[0].G, pplan[0].B);
            var rest = pp.Plan(distinct, 3100);
            Check(rest.Length == 13 && rest[0].Mask == (1UL << 1), "planner: an uncommitted group stays dirty");

            // ---- Uncommit (v1.11.0): an abandoned write's commit rolls
            // back to unknown, so exactly its segments are replanned —
            // no others, and the rollback alone does not force a full
            // repaint.
            var up = new GoveeZonePlanner(14, tol, GoveeZonePlanner.FullRefreshMs);
            up.Reset();
            CommitAll(up, up.Plan(distinct, 5000));
            Check(up.Plan(distinct, 5100).Length == 0, "planner: committed colours are stable before the rollback");
            up.Uncommit(0x07UL);   // segments {0,1,2}
            var replan = up.Plan(distinct, 5200);
            Check(replan.Length == 3 && replan[0].Mask == 0x01UL && replan[1].Mask == 0x02UL && replan[2].Mask == 0x04UL,
                "planner: an uncommitted group is replanned, exactly its segments");
            CommitAll(up, replan);
            Check(up.Plan(distinct, 5300).Length == 0, "planner: a recommitted group is stable again");
            up.Uncommit(GoveeProtocol.AllSegmentsMask(14));
            Check(up.Plan(distinct, 5400).Length == 14, "planner: uncommitting everything repaints everything");

            // ---- full refresh: due on the cadence, not before.
            var fp = new GoveeZonePlanner(14, tol, 5000);
            var uniform = ZoneTargets(s => ((byte)50, (byte)60, (byte)70));
            fp.Reset();
            var first = fp.Plan(uniform, 1000);
            Check(first.Length == 1 && first[0].Mask == GoveeProtocol.AllSegmentsMask(14),
                "planner: a uniform first plan is one all-segments frame");
            CommitAll(fp, first);
            Check(fp.Plan(uniform, 5999).Length == 0, "planner: no full refresh before the cadence");
            var refresh = fp.Plan(uniform, 6000);
            Check(refresh.Length == 1 && refresh[0].Mask == GoveeProtocol.AllSegmentsMask(14),
                "planner: the full refresh repaints everything on the cadence");

            // ---- the planner's masks land in the reference frame layout:
            // segments {0,1,2} in one colour = mask byte 0x07 at byte 12.
            var frame = GoveeProtocol.StaticColour(0x11, 0x22, 0x33, 0x7UL);
            Check(frame[0] == 0x33 && frame[1] == 0x05 && frame[2] == 0x15 && frame[3] == 0x01
                  && frame[4] == 0x11 && frame[5] == 0x22 && frame[6] == 0x33,
                "zones: the static-colour frame header and colour bytes are the reference layout");
            Check(frame[12] == 0x07 && frame[13] == 0 && frame[18] == 0,
                "zones: segments {0,1,2} are mask byte 0x07 at byte 12, LSB-first");
            Check(frame[19] == 0x25, "zones: the frame checksum is the XOR of bytes 0-18");

            // ---- config: the knobs parse, default, and take part in
            // SameAs; a bad start disables the output like any bad value.
            var defaults = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""encryption"": ""aes_rc4_psk"" } }");
            Check(defaults.Govee.Enabled && defaults.Govee.ZoneStart == 11 && !defaults.Govee.ZoneFlip,
                "config: zone knobs default to start 11, no flip");
            var tuned = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""zoneStart"": 3, ""zoneFlip"": true } }");
            Check(tuned.Govee.Enabled && tuned.Govee.ZoneStart == 3 && tuned.Govee.ZoneFlip,
                "config: zoneStart / zoneFlip parse from the govee section");
            var tunedNoFlip = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""zoneStart"": 3, ""zoneFlip"": false } }");
            Check(!tuned.Govee.SameAs(tunedNoFlip.Govee), "config: the zone knobs take part in SameAs");
            var copied = tuned.Govee.Copy();
            Check(copied.ZoneStart == 3 && copied.ZoneFlip && tuned.Govee.SameAs(copied), "config: Copy carries the zone knobs");
            var bad = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""zoneStart"": 14 } }");
            Check(!bad.Govee.Enabled && bad.Warnings.Exists(w => w.Contains("govee.zoneStart")),
                "config: a zoneStart past the perimeter disables the output with a warning");
        }
    }
}
