// Tests for the v1.14.2 colour treatment (GoveeColour.cs): the
// saturation finish ported from theoryofchao/govee-tv-backlight-sync's
// Picture.finish(), and the subtitle filter.
//
// The finish() pins are computed from the reference transform by hand
// (grey-push, then the sqrt dark-lift), not sampled from the code:
//   grey = (r+g+b)/3;  c = clamp(grey + (c-grey)*boost);
//   gain = top < 5 ? 0 : sqrt(top/255)*255/top;  c *= gain.
// The filter scenarios run the H=4, V=3 capture layout (14 samples:
// top 0-3, right 4-6, bottom 7-10, left 11-13) at a 150 ms frame
// cadence (~7 fps capture) through a dark scene.
using System;

namespace Service
{
    static partial class Program
    {
        private static void SetSample(byte[] rgb, int i, int r, int g, int b)
        {
            rgb[3 * i] = (byte)r;
            rgb[3 * i + 1] = (byte)g;
            rgb[3 * i + 2] = (byte)b;
        }

        private static bool SampleIs(byte[] rgb, int i, int r, int g, int b) =>
            rgb[3 * i] == r && rgb[3 * i + 1] == g && rgb[3 * i + 2] == b;

        // A dark scene: every sample (14,12,16) except top sample 1,
        // a saturated witness (40,60,90) the filter must never touch.
        private static byte[] DarkScene()
        {
            var rgb = new byte[14 * 3];
            for (int i = 0; i < 14; i++) SetSample(rgb, i, 14, 12, 16);
            SetSample(rgb, 1, 40, 60, 90);
            return rgb;
        }

        private static void GoveeColourTests()
        {
            // ------------------------------------------------ finish()

            var c = new byte[3];
            void Finish(int r, int g, int b, double boost)
            {
                c[0] = (byte)r; c[1] = (byte)g; c[2] = (byte)b;
                GoveeColourFinish.Apply(c, 0, boost);
            }

            Finish(255, 255, 255, 1.4);
            Check(c[0] == 255 && c[1] == 255 && c[2] == 255, "finish: pure white is unchanged (no tint on whites)");
            Finish(128, 128, 128, 1.4);
            Check(c[0] == c[1] && c[1] == c[2] && c[0] == 181, "finish: mid grey stays neutral and is lifted (128 → 181 by the sqrt gain)");
            Finish(64, 64, 64, 1.4);
            Check(c[0] == 128 && c[1] == 128 && c[2] == 128, "finish: dark grey lifts the most (64 → 128, gain ~2x)");
            Finish(3, 3, 3, 1.4);
            Check(c[0] == 0 && c[1] == 0 && c[2] == 0, "finish: near-black (top < 5) goes to true black");
            Finish(255, 0, 0, 1.4);
            Check(c[0] == 255 && c[1] == 0 && c[2] == 0, "finish: a fully saturated colour is unchanged");
            Finish(100, 90, 60, 1.4);
            Check(c[0] == 165 && c[1] == 143 && c[2] == 78, "finish: a muted average is pushed from grey and lifted (100,90,60) → (165,143,78)");
            Check((c[0] - c[2]) > (100 - 60) * 2, "finish: the muted colour's chroma more than doubles (40 → 87)");
            Finish(120, 30, 30, 1.4);
            Check(c[0] == 192 && c[1] == 24 && c[2] == 24, "finish: a dull red comes out richer and brighter (120,30,30) → (192,24,24)");
            Finish(250, 200, 200, 2.6);
            Check(c[0] == 255 && c[1] == 173 && c[2] == 173, "finish: at their 2.6 factor the push clamps at the rail, never wraps (250,200,200) → (255,173,173)");

            // 1.0 is a true off in our knob (their finish(1.0) would
            // still lift): nothing moves, not even a dark grey.
            Finish(30, 30, 30, 1.0);
            Check(c[0] == 30 && c[1] == 30 && c[2] == 30, "finish: boost 1.0 is off — a dark grey is NOT lifted");
            Finish(200, 80, 40, 1.0);
            Check(c[0] == 200 && c[1] == 80 && c[2] == 40, "finish: boost 1.0 is off — a colour is unchanged");

            var all = new byte[] { 255, 255, 255, 100, 90, 60 };
            GoveeColourFinish.ApplyToAll(all, 1.4);
            Check(all[0] == 255 && all[1] == 255 && all[2] == 255 && all[3] == 165 && all[4] == 143 && all[5] == 78,
                "finish: ApplyToAll treats every colour in the array");

            // ------------------------------------------------ subtitle filter

            // A subtitle line flashes the bottom-centre samples for
            // ~1 s in a dark scene: the output never leaves the
            // baseline, and the frame after the line is the new
            // picture immediately (no residue, no smear).
            var filter = new GoveeSubtitleFilter();
            var frame = DarkScene();
            filter.Apply(frame, 4, 3, 0);
            Check(SampleIs(frame, 8, 14, 12, 16), "subtitle: the first frame passes (baselines are learned from it)");
            bool held = true, witness = true;
            for (long t = 150; t <= 900; t += 150)
            {
                frame = DarkScene();
                SetSample(frame, 8, 150, 148, 152);
                SetSample(frame, 9, 150, 148, 152);
                filter.Apply(frame, 4, 3, t);
                held &= SampleIs(frame, 8, 14, 12, 16) && SampleIs(frame, 9, 14, 12, 16);
                witness &= SampleIs(frame, 1, 40, 60, 90);
            }
            Check(held, "subtitle: a 1 s near-white flash on the bottom-centre samples is held at the baseline throughout");
            Check(witness, "subtitle: non-bottom samples are never touched");
            frame = DarkScene();
            SetSample(frame, 8, 20, 18, 22);
            SetSample(frame, 9, 20, 18, 22);
            filter.Apply(frame, 4, 3, 1050);
            Check(SampleIs(frame, 8, 20, 18, 22) && SampleIs(frame, 9, 20, 18, 22),
                "subtitle: when the line ends, the new (dark) colour passes that same frame — no sticking, no fade");

            // The hold is per-sample: while the centre is held, a
            // saturated change and a dark change on the neighbouring
            // bottom samples pass on their own merits.
            filter = new GoveeSubtitleFilter();
            frame = DarkScene();
            filter.Apply(frame, 4, 3, 0);
            frame = DarkScene();
            SetSample(frame, 8, 150, 148, 152);
            SetSample(frame, 9, 150, 148, 152);
            SetSample(frame, 7, 240, 120, 20);   // saturated: not a subtitle
            SetSample(frame, 10, 30, 28, 30);    // a different dark: not a leap
            filter.Apply(frame, 4, 3, 150);
            Check(SampleIs(frame, 8, 14, 12, 16) && SampleIs(frame, 7, 240, 120, 20) && SampleIs(frame, 10, 30, 28, 30),
                "subtitle: the hold is per-sample — a saturated neighbour and a dark neighbour pass while the centre is held");

            // Sustained brightness is genuine: held through the
            // subtitle window, released once it has been continuous
            // for ReleaseMs, and the baseline moves to it.
            filter = new GoveeSubtitleFilter();
            frame = DarkScene();
            filter.Apply(frame, 4, 3, 0);
            bool heldUntilRelease = true;
            for (long t = 150; t <= 3000; t += 150)
            {
                frame = DarkScene();
                SetSample(frame, 8, 150, 148, 152);
                filter.Apply(frame, 4, 3, t);
                heldUntilRelease &= SampleIs(frame, 8, 14, 12, 16);
            }
            Check(heldUntilRelease, "subtitle: continuous brightness is still held just inside the 3000 ms window");
            frame = DarkScene();
            SetSample(frame, 8, 150, 148, 152);
            filter.Apply(frame, 4, 3, 3150);
            Check(SampleIs(frame, 8, 150, 148, 152), "subtitle: at 3000 ms continuous the brightness is released and passes");
            frame = DarkScene();
            SetSample(frame, 8, 150, 148, 152);
            filter.Apply(frame, 4, 3, 3300);
            Check(SampleIs(frame, 8, 150, 148, 152), "subtitle: after release the bright colour is the baseline and keeps passing");

            // A scene cut passes immediately, bottom included: the
            // whole frame changes at once, which no subtitle does.
            filter = new GoveeSubtitleFilter();
            frame = DarkScene();
            filter.Apply(frame, 4, 3, 0);
            frame = new byte[14 * 3];
            for (int i = 0; i < 14; i++) SetSample(frame, i, 170, 140, 90);
            filter.Apply(frame, 4, 3, 150);
            Check(SampleIs(frame, 8, 170, 140, 90) && SampleIs(frame, 0, 170, 140, 90),
                "subtitle: a scene cut passes whole on the first frame, bottom included");

            // An explosion on the bottom edge is saturated, not
            // near-white: it is picture, and passes at once.
            filter = new GoveeSubtitleFilter();
            frame = DarkScene();
            filter.Apply(frame, 4, 3, 0);
            frame = DarkScene();
            SetSample(frame, 8, 240, 120, 20);
            SetSample(frame, 9, 240, 120, 20);
            filter.Apply(frame, 4, 3, 150);
            Check(SampleIs(frame, 8, 240, 120, 20), "subtitle: a saturated bottom flash (explosion) passes immediately");

            // In a generally bright scene nothing is damped, even a
            // near-white leap on the bottom samples.
            filter = new GoveeSubtitleFilter();
            frame = new byte[14 * 3];
            for (int i = 0; i < 14; i++) SetSample(frame, i, 150, 150, 150);
            SetSample(frame, 8, 14, 12, 16);
            SetSample(frame, 9, 14, 12, 16);
            filter.Apply(frame, 4, 3, 0);
            frame = new byte[14 * 3];
            for (int i = 0; i < 14; i++) SetSample(frame, i, 150, 150, 150);
            SetSample(frame, 8, 230, 228, 230);
            SetSample(frame, 9, 230, 228, 230);
            filter.Apply(frame, 4, 3, 150);
            Check(SampleIs(frame, 8, 230, 228, 230), "subtitle: a bright scene is never damped (context check)");

            // A malformed frame is ignored, not an exception.
            var junk = new byte[10];
            new GoveeSubtitleFilter().Apply(junk, 4, 3, 0);
            Check(junk[0] == 0 && junk[9] == 0, "subtitle: a wrong-length frame is ignored");

            // ------------------------------------------------ config

            var dflt = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""namePrefix"": ""Govee_H6098"", ""encryption"": ""aes_rc4_psk"" } }");
            Check(dflt.Govee.Enabled && dflt.Govee.SatBoost == 1.4 && dflt.Govee.SubtitleFilter,
                "config: satBoost defaults to their 1.4 and subtitleFilter to on");
            var expl = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""namePrefix"": ""Govee_H6098"", ""satBoost"": 2.6, ""subtitleFilter"": false } }");
            Check(expl.Govee.Enabled && expl.Govee.SatBoost == 2.6 && !expl.Govee.SubtitleFilter,
                "config: explicit satBoost 2.6 and subtitleFilter false are honoured");
            var off = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""namePrefix"": ""Govee_H6098"", ""satBoost"": 1.0 } }");
            Check(off.Govee.Enabled && off.Govee.SatBoost == 1.0, "config: satBoost 1.0 (off) is a valid value");
            var bad = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""namePrefix"": ""Govee_H6098"", ""satBoost"": 9 } }");
            Check(!bad.Govee.Enabled && bad.Warnings.Exists(w => w.Contains("satBoost")),
                "config: satBoost outside 0.5..3.0 disables the Govee output with a warning");
        }
    }
}
