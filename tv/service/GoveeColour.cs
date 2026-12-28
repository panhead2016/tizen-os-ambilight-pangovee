using System;

namespace Service
{
    // Colour treatment for the Govee output (v1.14.2), split out of
    // GoveeBleOutput so the test suite can exercise it (no Tizen
    // dependencies — same pattern as GoveeZones / GoveeCrypto). Two
    // independent treatments, applied by the worker in
    // GoveeBleOutput.PublishDesired to a private copy of each frame,
    // in this order:
    //
    //   1. GoveeSubtitleFilter — holds the bottom capture samples
    //      through subtitle flashes (raw picture values; its
    //      thresholds are calibrated on them, and the boost below
    //      would move every one of them).
    //   2. GoveeColourFinish — the saturation boost ported from
    //      theoryofchao/govee-tv-backlight-sync (see its comment
    //      for exactly what was ported and what was not).
    //
    // Both run before either planning path sees the frame, so the
    // paint planner, the masked fallback and the whole-strip average
    // are all treated identically — and neither touches the send
    // path's timing: they transform the plan INPUT, at capture rate,
    // on the worker thread. The paint path's speed (v1.14.x's whole
    // point) is downstream of here and unchanged.

    // The saturation boost, ported from theoryofchao's
    // govee-tv-backlight-sync, src/local/glowsync/Picture.java —
    // its finish() method, which both of that app's colour paths
    // end with ("Zone average, pushed away from grey, then dark
    // colours lifted the most. Near-black stays black."):
    //
    //   grey = (r + g + b) / 3
    //   c    = clamp(grey + (c − grey) × boost, 0, 255)   per channel
    //   gain = top < 5 ? 0 : sqrt(top / 255) × 255 / top   (top = max channel after the push)
    //   c    = c × gain                                    per channel
    //
    // The push scales each channel's distance from the colour's own
    // grey, which is what saturation means here: a channel equal to
    // the grey does not move, so pure white and pure grey keep their
    // hue exactly (they have none) — no tint on whites, ever. The
    // gain is a pure brightness scaling (one factor for all three
    // channels, so it cannot tint either): it lifts dark colours
    // toward visibility on the strip — a colour whose top channel
    // is 64 comes out ~2× brighter, one at 255 unchanged — and
    // sends near-black (top < 5) to true black.
    //
    // Their factors: finish() runs with 1.4 on their averaging path
    // (Picture.colors) and with 1.8 / 2.6 on their vivid path
    // (Picture.vivid, looks 1 / 2 — the app's default look is 2),
    // where the push follows a per-pixel STRONGEST-HUE selection:
    // pixels vote for their hue weighted by colourfulness, pixels
    // near the winning hue dominate the zone's average (computed in
    // linear space). That half is NOT ported and cannot be: our
    // samples arrive pre-averaged from the Samsung video processor
    // — one colour per edge point, the pixels already mixed by the
    // hardware — so there is nothing left to vote over. What is
    // ported is finish() itself, whole, and the default factor is
    // their averaging path's 1.4: the only factor they ever apply
    // to an averaged colour, which is the input we have. Their
    // findings (docs/findings.md, "Colours"): averaging alone left
    // mixed zones at 46–73% saturation; strongest-hue + boost
    // reached 75–100% in the same zones. Expect this port to land
    // below their vivid numbers on mixed zones — the gap is the
    // missing vote, not the factor — and the govee.satBoost knob
    // reaches their 1.8 / 2.6 if Dalton wants the push harder.
    //
    // One deliberate deviation: satBoost == 1.0 is a true OFF here
    // (the whole transform is skipped). Their finish(1.0) would
    // still apply the dark-lift gain; our knob defines 1.0 as off
    // so the treatment can be A/B'd against v1.14.1 exactly. Any
    // other value runs finish() as written, lift included.
    //
    // Rounding: their code carries doubles through a smoothing
    // stage and rounds at output; we round at the transform (our
    // planners consume bytes). Immaterial at byte precision.
    static class GoveeColourFinish
    {
        // Their averaging path's factor (Picture.colors → finish(rgb, 1.4)).
        public const double DefaultBoost = 1.4;

        // One colour (3 bytes at offset in rgb), in place.
        public static void Apply(byte[] rgb, int offset, double boost)
        {
            if (boost == 1.0) return;
            double r = rgb[offset], g = rgb[offset + 1], b = rgb[offset + 2];
            double grey = (r + g + b) / 3.0;
            r = Clamp(grey + (r - grey) * boost);
            g = Clamp(grey + (g - grey) * boost);
            b = Clamp(grey + (b - grey) * boost);
            double top = Math.Max(r, Math.Max(g, b));
            double gain = top < 5 ? 0 : Math.Sqrt(top / 255.0) * 255.0 / top;
            rgb[offset] = Round(r * gain);
            rgb[offset + 1] = Round(g * gain);
            rgb[offset + 2] = Round(b * gain);
        }

        // Every colour in a packed RGB array, in place.
        public static void ApplyToAll(byte[] rgb, double boost)
        {
            if (boost == 1.0) return;
            for (int i = 0; i + 2 < rgb.Length; i += 3) Apply(rgb, i, boost);
        }

        private static double Clamp(double v) => v < 0 ? 0 : v > 255 ? 255 : v;
        private static byte Round(double v) => (byte)Math.Round(Clamp(v));
    }

    // The subtitle filter (v1.14.2): subtitles are white text on the
    // bottom edge, and the bottom capture samples sit exactly where
    // they render — so every line of dialogue used to flash the
    // bottom of the strip bright white in the middle of dark scenes.
    // The filter watches the bottom samples — in CAPTURE space,
    // before the zone map: which samples are "bottom" is a property
    // of the capture walk (EdgeFrame.BottomOffset), independent of
    // how the strip is mapped — and holds a sample at its last
    // settled colour while the sample shows the subtitle SIGNATURE:
    //
    //   * bright: max channel ≥ 70 (FlashBrightnessMin), and
    //   * a leap: max channel ≥ 45 above the sample's settled
    //     baseline (FlashJumpMin) — a subtitle appears within one
    //     frame, it does not fade in, and
    //   * near-white: chroma (max − min channel) ≤ 35
    //     (FlashChromaMax) — subtitle text is white/grey; fire,
    //     brake lights and explosions are not, and pass untouched,
    //     and
    //   * in a dark scene: the mean max-channel of the NON-bottom
    //     samples ≤ 110 (ContextDarkMax) — a generally bright scene
    //     is not damped at all.
    //
    // While the signature holds, the sample's output is its frozen
    // baseline — an exact hold, no fade, no smear, and no other
    // sample is ever touched, so the filter adds zero latency to
    // anything it does not hold. The hold ends the moment the
    // signature breaks (the line disappears, the sample colours
    // up, the scene brightens) and the real colour passes that same
    // frame. If the signature holds CONTINUOUSLY for ReleaseMs
    // (3000) the brightness is judged genuine — a held white car, a
    // lit window low in frame — and released: it passes and becomes
    // the new baseline. A scene CUT is detected separately — mean
    // per-channel change across the non-bottom samples above
    // CutChangeMax (40) — and resets every baseline to the new
    // frame at once, so a decisive cut's colours pass whole and
    // immediately.
    //
    // Known limits, by construction: a cut that changes ONLY the
    // bottom edge is indistinguishable from a subtitle and is held
    // like one (≤ ReleaseMs); back-to-back dialogue with no dark
    // gap for a full ReleaseMs releases once and then passes (the
    // brightness has outlasted any single line, so it is treated
    // as the scene's); a lone sustained near-white object low in a
    // dark frame is held for up to ReleaseMs before it is believed.
    // Those are the price of never delaying a real change.
    //
    // Worker thread only (owned by GoveeBleOutput, called from
    // PublishDesired); not thread-safe by design, like the planners
    // it feeds.
    sealed class GoveeSubtitleFilter
    {
        public const int FlashBrightnessMin = 70;
        public const int FlashJumpMin = 45;
        public const int FlashChromaMax = 35;
        public const int ContextDarkMax = 110;
        public const int ReleaseMs = 3000;
        public const int CutChangeMax = 40;

        private int _bottomCount = -1;
        private byte[] _baseline;      // settled colour per bottom sample
        private bool[] _known;
        private long[] _flashSince;    // long.MinValue: not holding
        private byte[] _prevRaw;       // the previous frame, raw, for cut detection

        // Filters one frame in place: frameRgb is the frame's packed
        // samples (EdgeFrame layout: the bottom samples are the H
        // samples starting at sample index H+V). Only bottom samples
        // are ever rewritten, and only while they show the signature.
        public void Apply(byte[] frameRgb, int frameH, int frameV, long nowTicks)
        {
            int samples = 2 * (frameH + frameV);
            if (frameRgb == null || frameRgb.Length != samples * 3) return;
            int bottomStart = frameH + frameV;
            if (_bottomCount != frameH || _baseline == null)
            {
                _bottomCount = frameH;
                _baseline = new byte[frameH * 3];
                _known = new bool[frameH];
                _flashSince = new long[frameH];
                for (int i = 0; i < frameH; i++) _flashSince[i] = long.MinValue;
                _prevRaw = null;
            }
            if (_prevRaw != null && _prevRaw.Length != frameRgb.Length) _prevRaw = null;

            // Scene context + cut detection from the raw frame,
            // before anything is rewritten.
            var raw = (byte[])frameRgb.Clone();
            long contextSum = 0;
            int contextCount = 0;
            long changeSum = 0;
            for (int s = 0; s < samples; s++)
            {
                if (s >= bottomStart && s < bottomStart + frameH) continue;
                int o = s * 3;
                contextSum += Math.Max(raw[o], Math.Max(raw[o + 1], raw[o + 2]));
                contextCount++;
                if (_prevRaw != null)
                    changeSum += Math.Abs(raw[o] - _prevRaw[o]) + Math.Abs(raw[o + 1] - _prevRaw[o + 1]) + Math.Abs(raw[o + 2] - _prevRaw[o + 2]);
            }
            bool contextDark = contextCount == 0 || contextSum / contextCount <= ContextDarkMax;
            bool cut = _prevRaw != null && contextCount > 0 && changeSum / (contextCount * 3) > CutChangeMax;
            _prevRaw = raw;
            if (cut)
            {
                // New scene: every baseline becomes the new frame's,
                // and nothing is held — the cut passes whole.
                for (int i = 0; i < frameH; i++)
                {
                    int o = (bottomStart + i) * 3;
                    SetBaseline(i, raw[o], raw[o + 1], raw[o + 2]);
                    _flashSince[i] = long.MinValue;
                }
                return;
            }

            for (int i = 0; i < frameH; i++)
            {
                int o = (bottomStart + i) * 3;
                int r = raw[o], g = raw[o + 1], b = raw[o + 2];
                int max = Math.Max(r, Math.Max(g, b));
                int chroma = max - Math.Min(r, Math.Min(g, b));
                if (!_known[i])
                {
                    SetBaseline(i, r, g, b);
                    continue;
                }
                int baseMax = Math.Max(_baseline[3 * i], Math.Max(_baseline[3 * i + 1], _baseline[3 * i + 2]));
                bool signature = contextDark
                    && max >= FlashBrightnessMin
                    && max - baseMax >= FlashJumpMin
                    && chroma <= FlashChromaMax;
                if (_flashSince[i] == long.MinValue)
                {
                    if (!signature) { SetBaseline(i, r, g, b); continue; }
                    _flashSince[i] = nowTicks;
                }
                // Holding (just entered, or continuing): the real
                // colour passes — and becomes the baseline — when the
                // signature breaks, or when it has held continuously
                // past the subtitle window and is judged genuine.
                if (!signature || nowTicks - _flashSince[i] >= ReleaseMs)
                {
                    _flashSince[i] = long.MinValue;
                    SetBaseline(i, r, g, b);
                    continue;
                }
                frameRgb[o] = _baseline[3 * i];
                frameRgb[o + 1] = _baseline[3 * i + 1];
                frameRgb[o + 2] = _baseline[3 * i + 2];
            }
        }

        private void SetBaseline(int i, int r, int g, int b)
        {
            _baseline[3 * i] = (byte)r;
            _baseline[3 * i + 1] = (byte)g;
            _baseline[3 * i + 2] = (byte)b;
            _known[i] = true;
        }
    }
}
