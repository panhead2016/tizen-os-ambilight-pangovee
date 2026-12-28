using System;
using System.Text.Json;

namespace Service
{
    // The Govee output's runtime modes (v1.15.0, the set-govee command). Modes are
    // runtime-only: they are never saved, and an output restart (a settings change that
    // reconnects the lamp, or the service restarting) returns the output to Ambilight.
    static class GoveeMode
    {
        public const string Ambilight = "ambilight";
        public const string Manual = "manual";
        public const string Calibration = "calibration";
    }

    // A parsed set-govee payload (protocol/schemas/service/govee.schema.json):
    //   {"mode": "ambilight"} | {"mode": "calibration"} | {"mode": "manual", "color": "#RRGGBB"}
    // Strict, in CaptureSettings.Parse's style: no unknown keys, "color" required exactly
    // when the mode is manual. Tizen-independent, so it is unit-tested in CI.
    sealed class GoveeModeRequest
    {
        public string Mode { get; private set; }
        public byte R { get; private set; }
        public byte G { get; private set; }
        public byte B { get; private set; }

        // "#RRGGBB", upper-case — the form the status reports as manualColor.
        public string ColorHex => $"#{R:X2}{G:X2}{B:X2}";

        // Returns null and the request, or the errors, "; "-separated.
        public static string Parse(string json, out GoveeModeRequest request)
        {
            request = null;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(json ?? ""); }
            catch (JsonException ex) { return $"not valid JSON: {ex.Message}"; }

            var errors = new System.Collections.Generic.List<string>();
            var result = new GoveeModeRequest();
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return "must be a JSON object with \"mode\"";
                foreach (var p in root.EnumerateObject())
                    if (p.Name != "mode" && p.Name != "color") errors.Add($"unknown key {p.Name}");

                string mode = null;
                if (!root.TryGetProperty("mode", out var modeEl)) errors.Add("mode is missing");
                else if (modeEl.ValueKind != JsonValueKind.String) errors.Add("mode must be a string");
                else mode = modeEl.GetString();
                if (mode != null && mode != GoveeMode.Ambilight && mode != GoveeMode.Manual && mode != GoveeMode.Calibration)
                    errors.Add($"mode \"{mode}\" is not \"{GoveeMode.Ambilight}\", \"{GoveeMode.Manual}\" or \"{GoveeMode.Calibration}\"");
                result.Mode = mode;

                bool hasColor = root.TryGetProperty("color", out var colorEl);
                if (mode == GoveeMode.Manual)
                {
                    if (!hasColor) errors.Add("color is missing (manual mode needs a \"#RRGGBB\" color)");
                    else if (colorEl.ValueKind != JsonValueKind.String) errors.Add("color must be a string \"#RRGGBB\"");
                    else if (!TryParseColor(colorEl.GetString(), out byte r, out byte g, out byte b))
                        errors.Add($"color \"{colorEl.GetString()}\" is not \"#RRGGBB\"");
                    else { result.R = r; result.G = g; result.B = b; }
                }
                else if (hasColor) errors.Add("color is only allowed with mode \"manual\"");
            }
            if (errors.Count > 0) return string.Join("; ", errors);
            request = result;
            return null;
        }

        private static bool TryParseColor(string text, out byte r, out byte g, out byte b)
        {
            r = g = b = 0;
            if (text == null || text.Length != 7 || text[0] != '#') return false;
            return TryHex(text, 1, out r) && TryHex(text, 3, out g) && TryHex(text, 5, out b);
        }

        private static bool TryHex(string text, int at, out byte value)
        {
            value = 0;
            int hi = HexValue(text[at]), lo = HexValue(text[at + 1]);
            if (hi < 0 || lo < 0) return false;
            value = (byte)(hi * 16 + lo);
            return true;
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }
    }

    // The calibration pattern (v1.15.0): one side of the capture walk at a time, in a
    // distinct colour, StepMs per step, looping — Top red, Right green, Bottom blue,
    // Left amber. Built in walk space (EdgeFrame order: top L→R, right T→B, bottom R→L,
    // left B→T, clockwise from the top-left corner) and converted to segment colours by
    // the production zone map, so what lights up on the wall is exactly the mapping the
    // ambilight feed uses — the couch check for zoneStart / zoneFlip.
    static class GoveeCalibration
    {
        public const int StepMs = 2000;
        public const int StepCount = 4;

        public static int StepAt(long nowTicks, long startTicks)
        {
            long elapsed = nowTicks - startTicks;
            if (elapsed < 0) elapsed = 0;
            return (int)(elapsed / StepMs % StepCount);
        }

        public static (byte R, byte G, byte B) StepColour(int step)
        {
            switch (step)
            {
                case 0: return (0xFF, 0x00, 0x00);   // top: red
                case 1: return (0x00, 0xFF, 0x00);   // right: green
                case 2: return (0x00, 0x00, 0xFF);   // bottom: blue
                default: return (0xFF, 0xBF, 0x00);  // left: amber
            }
        }

        public static string StepName(int step)
        {
            switch (step)
            {
                case 0: return "top";
                case 1: return "right";
                case 2: return "bottom";
                default: return "left";
            }
        }

        // Walk-space RGB for one step: that side's samples in the step colour, the rest
        // black. The four sides are disjoint and together cover all 2*(h+v) positions.
        public static byte[] FrameRgb(int h, int v, int step)
        {
            var rgb = new byte[2 * (h + v) * 3];
            var (r, g, b) = StepColour(step);
            int first, count;
            switch (step)
            {
                case 0: first = 0; count = h; break;                 // top
                case 1: first = h; count = v; break;                 // right
                case 2: first = h + v; count = h; break;             // bottom
                default: first = 2 * h + v; count = v; break;        // left
            }
            for (int i = first; i < first + count; i++)
            {
                rgb[i * 3] = r;
                rgb[i * 3 + 1] = g;
                rgb[i * 3 + 2] = b;
            }
            return rgb;
        }
    }
}
