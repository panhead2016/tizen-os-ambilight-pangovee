// Tests for the v1.15.0 Govee panel: the set-outputs panel bridge (persistence,
// precedence, bounds — the config side lives in Program.cs's Config / CommandConfig /
// SavedConfig sections; here: the mode payload, the calibration geometry, the
// live-apply split and the status outputs section), in Program.cs's style.
using System;
using System.Text.Json;

namespace Service
{
    static partial class Program
    {
        private static void GoveePanelTests()
        {
            ModeRequestTests();
            CalibrationTests();
            LiveApplyTests();
            PanelStatusTests();
        }

        // ---------------------------------------------------------------- set-govee payload

        private static void ModeRequestTests()
        {
            string error = GoveeModeRequest.Parse(@"{ ""mode"": ""ambilight"" }", out var req);
            Check(error == null && req.Mode == GoveeMode.Ambilight, "set-govee: ambilight needs no colour");

            error = GoveeModeRequest.Parse(@"{ ""mode"": ""manual"", ""color"": ""#0a1B2c"" }", out req);
            Check(error == null && req.Mode == GoveeMode.Manual && req.R == 0x0A && req.G == 0x1B && req.B == 0x2C
                  && req.ColorHex == "#0A1B2C", "set-govee: manual colour parses, hex is case-insensitive, reported upper-case");

            error = GoveeModeRequest.Parse(@"{ ""mode"": ""calibration"" }", out req);
            Check(error == null && req.Mode == GoveeMode.Calibration, "set-govee: calibration needs no colour");

            var rejected = new (string json, string expect, string what)[]
            {
                ("{ not json", "not valid JSON", "invalid JSON"),
                ("[]", "JSON object", "not an object"),
                (@"{}", "mode is missing", "a missing mode"),
                (@"{ ""mode"": 3 }", "mode must be a string", "a non-string mode"),
                (@"{ ""mode"": ""party"" }", "is not", "an unknown mode"),
                (@"{ ""mode"": ""manual"" }", "color is missing", "manual without a colour"),
                (@"{ ""mode"": ""manual"", ""color"": ""red"" }", "is not \"#RRGGBB\"", "a named colour"),
                (@"{ ""mode"": ""manual"", ""color"": ""#12345"" }", "is not \"#RRGGBB\"", "a short colour"),
                (@"{ ""mode"": ""manual"", ""color"": ""#GG0000"" }", "is not \"#RRGGBB\"", "a non-hex colour"),
                (@"{ ""mode"": ""manual"", ""color"": 5 }", "color must be a string", "a non-string colour"),
                (@"{ ""mode"": ""ambilight"", ""color"": ""#FF0000"" }", "only allowed with mode \"manual\"", "a colour outside manual"),
                (@"{ ""mode"": ""calibration"", ""speed"": 2 }", "unknown key speed", "an unknown key"),
            };
            foreach (var (json, expect, what) in rejected)
            {
                error = GoveeModeRequest.Parse(json, out req);
                Check(error != null && error.Contains(expect) && req == null, $"set-govee rejects {what} (\"{expect}\")");
            }
        }

        // ---------------------------------------------------------------- calibration geometry

        private static void CalibrationTests()
        {
            Check(GoveeCalibration.StepCount == 4 && GoveeCalibration.StepMs == 2000, "calibration: four steps of 2 s");
            Check(GoveeCalibration.StepAt(0, 0) == 0 && GoveeCalibration.StepAt(1999, 0) == 0
                  && GoveeCalibration.StepAt(2000, 0) == 1 && GoveeCalibration.StepAt(6000, 0) == 3
                  && GoveeCalibration.StepAt(8000, 0) == 0 && GoveeCalibration.StepAt(500, 1000) == 0,
                "calibration: steps advance every 2 s and loop; a clock before the start is step 0");
            Check(GoveeCalibration.StepName(0) == "top" && GoveeCalibration.StepName(1) == "right"
                  && GoveeCalibration.StepName(2) == "bottom" && GoveeCalibration.StepName(3) == "left",
                "calibration: step names are the four sides");

            // H=4, V=3 (Dalton's TV): the four sides are disjoint and cover all 14 walk
            // positions, each in its own colour.
            var seen = new bool[14];
            for (int step = 0; step < 4; step++)
            {
                var rgb = GoveeCalibration.FrameRgb(4, 3, step);
                var (r, g, b) = GoveeCalibration.StepColour(step);
                Check(rgb.Length == 14 * 3, $"calibration step {step}: frame is 14 samples");
                for (int i = 0; i < 14; i++)
                {
                    bool lit = rgb[i * 3] != 0 || rgb[i * 3 + 1] != 0 || rgb[i * 3 + 2] != 0;
                    if (lit)
                    {
                        Check(!seen[i], $"calibration step {step}: walk position {i} not lit by an earlier step");
                        seen[i] = true;
                        Check(rgb[i * 3] == r && rgb[i * 3 + 1] == g && rgb[i * 3 + 2] == b,
                            $"calibration step {step}: walk position {i} carries the step colour");
                    }
                }
            }
            bool all = true;
            foreach (var s in seen) all &= s;
            Check(all, "calibration: the four steps together cover every walk position");

            // Through the production zone map (default zoneStart 11, no flip): the top
            // step lights exactly the segments the map assigns to the top samples.
            var map = GoveeZoneMap.BuildMap(14, 4, 3, 11, false);
            Check(map != null, "calibration: the default zone map builds for 4×3");
            var topColours = GoveeZoneMap.SegmentColours(GoveeCalibration.FrameRgb(4, 3, 0), map);
            bool topOk = true;
            for (int seg = 0; seg < 14; seg++)
            {
                bool lit = topColours[seg * 3] == 0xFF && topColours[seg * 3 + 1] == 0 && topColours[seg * 3 + 2] == 0;
                // map[seg] is the walk position segment seg samples: lit exactly when
                // that position is one of the top side's (0..3 at H=4).
                if (lit != IsTopWalk(map[seg])) topOk = false;
            }
            Check(topOk, "calibration: the top step lights exactly the segments mapped from the top samples");
        }

        private static bool IsTopWalk(int walk) => walk >= 0 && walk < 4;

        // ---------------------------------------------------------------- live-apply split

        private static GoveeSettings PanelBase() => OutputConfig.Parse(
            @"{ ""govee"": { ""enabled"": true, ""brightness"": 100, ""satBoost"": 1.4, ""subtitleFilter"": true, ""zoneStart"": 11, ""zoneFlip"": false, ""encryption"": ""aes_rc4_psk"" } }").Govee;

        private static void LiveApplyTests()
        {
            var baseSettings = PanelBase();
            Check(baseSettings.SameLiveAs(baseSettings.Copy()) && baseSettings.SameAs(baseSettings.Copy()),
                "live-apply: identical settings are both SameAs and SameLiveAs");

            var live = baseSettings.Copy();
            live.Brightness = 40;
            live.SatBoost = 2.6;
            live.SubtitleFilter = false;
            Check(baseSettings.SameLiveAs(live) && !baseSettings.SameAs(live),
                "live-apply: brightness / satBoost / subtitleFilter alone differ → live, not a restart");

            foreach (var (change, what) in new (Action<GoveeSettings>, string)[]
            {
                (s => s.Enabled = false, "enabled"),
                (s => s.ZoneStart = 0, "zoneStart"),
                (s => s.ZoneFlip = true, "zoneFlip"),
                (s => s.Address = "AA:BB:CC:DD:EE:FF", "address"),
                (s => s.SegmentCount = 10, "segmentCount"),
                (s => s.Encryption = GoveeSettings.EncryptionNone, "encryption"),
            })
            {
                var changed = baseSettings.Copy();
                change(changed);
                Check(!baseSettings.SameLiveAs(changed), $"live-apply: a {what} change is not live-appliable (restart path)");
            }
        }

        // ---------------------------------------------------------------- status outputs section

        private static void PanelStatusTests()
        {
            OutputConfig.ParseCommand(OutputsPanel, null, false, out var cfg);
            var j = JsonDocument.Parse(StatusJson.Build(cfg.WriteJson)).RootElement;
            var keys = new System.Collections.Generic.List<string>();
            foreach (var p in j.EnumerateObject()) keys.Add(p.Name);
            Check(string.Join(",", keys) == "source,govee", "status outputs: source and govee only");
            var govee = j.GetProperty("govee");
            keys.Clear();
            foreach (var p in govee.EnumerateObject()) keys.Add(p.Name);
            Check(string.Join(",", keys) == "enabled,brightness,satBoost,subtitleFilter,zoneStart,zoneFlip",
                "status outputs.govee: the six panel keys in order");
            Check(govee.GetProperty("enabled").GetBoolean() && govee.GetProperty("brightness").GetInt32() == 80
                  && govee.GetProperty("satBoost").GetDouble() == 2.0 && !govee.GetProperty("subtitleFilter").GetBoolean()
                  && govee.GetProperty("zoneStart").GetInt32() == 3 && govee.GetProperty("zoneFlip").GetBoolean(),
                "status outputs.govee: the panel values in effect");
        }
    }
}
