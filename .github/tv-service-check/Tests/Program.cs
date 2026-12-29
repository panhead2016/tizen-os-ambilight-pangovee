// Tests for the Tizen-independent parts of tv/service. No test framework on purpose:
// it runs as a plain console app in CI.
//
//   dotnet run                          unit tests; writes the service's status / command
//                                       JSON to ./out/contract
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Service
{
    static partial class Program
    {
        private static int _failures;

        static int Main(string[] args)
        {
            LazyLoadTests();
            GoveeCryptoTests();
            GoveeWatchdogTests();
            WatchdogPolicyTests();
            GoveeZonesTests();
            GoveePaintTests();
            GoveeColourTests();
            GoveeWriterTests();
            ConfigTests();
            CommandConfigTests();
            SavedConfigTests();
            StatusTests();
            ServiceStatusTests();
            CommandTests();
            CaptureSettingsTests();
            CaptureLoopTests();
            VideoPlaneTests();
            ParallelCaptureTests();
            GoveePanelTests();
            WriteContractSamples(Path.Combine("out", "contract"));

            Console.WriteLine(_failures == 0 ? "ALL TESTS PASSED" : $"{_failures} FAILURE(S)");
            return _failures == 0 ? 0 : 1;
        }

        private static void Check(bool ok, string what)
        {
            Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
            if (!ok) _failures++;
        }

        // ---------------------------------------------------------------- Lazy loading

        private static bool IsLoaded(string assemblyName)
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                if (a.GetName().Name == assemblyName) return true;
            return false;
        }

        // Config parsing and the status JSON work standalone (no Tizen, no outputs).
        private static void LazyLoadTests()
        {
            var cfg = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""brightness"": 90 } }");
            OutputConfig.ParseCommand(OutputsPanel, null, false, out _);
            var status = new CaptureStatus();
            status.Frame(DistinctFrame(), 140, 14, 0, 0);
            StatusJson.Build(w => StatusJson.WriteService(w, "1.0.0", status, null, cfg));
            Check(cfg.Govee.Enabled && cfg.Govee.Brightness == 90, "config parsing works standalone");
        }

        // h=4, v=3; every sample gets a unique color so orientation mistakes show up.
        private static EdgeFrame DistinctFrame()
        {
            int h = 4, v = 3, n = 2 * (h + v);
            var rgb = new byte[n * 3];
            for (int i = 0; i < n; i++) { rgb[i * 3] = (byte)(i * 18); rgb[i * 3 + 1] = (byte)(255 - i * 18); rgb[i * 3 + 2] = (byte)(i * 7); }
            return new EdgeFrame(h, v, rgb);
        }

        private static byte[] Px(byte[] img, int w, int x, int y) => new[] { img[(y * w + x) * 3], img[(y * w + x) * 3 + 1], img[(y * w + x) * 3 + 2] };
        private static byte[] Sample(EdgeFrame f, int offset, int i) => new[] { f.Rgb[offset + i * 3], f.Rgb[offset + i * 3 + 1], f.Rgb[offset + i * 3 + 2] };
        private static bool Same(byte[] a, byte[] b) => a[0] == b[0] && a[1] == b[1] && a[2] == b[2];
        private static int Dist(byte[] a, byte[] b) => Math.Abs(a[0] - b[0]) + Math.Abs(a[1] - b[1]) + Math.Abs(a[2] - b[2]);

        // The sample (by flat index) whose color is closest to the pixel.
        private static int Closest(EdgeFrame f, byte[] px)
        {
            int best = -1, bestD = int.MaxValue, n = 2 * (f.H + f.V);
            for (int i = 0; i < n; i++)
            {
                int d = Dist(px, new[] { f.Rgb[i * 3], f.Rgb[i * 3 + 1], f.Rgb[i * 3 + 2] });
                if (d < bestD) { bestD = d; best = i; }
            }
            return best;
        }


        // ---------------------------------------------------------------- Protocol

        // Reads a Request with a hand-written table walk (separate from flatc, which CI also runs).


        // ---------------------------------------------------------------- Config

        private static void ConfigTests()
        {
            var d = OutputConfig.Parse("{}");
            Check(!d.Govee.Enabled && d.Warnings.Count == 0, "empty config = Govee off, no warnings");

            var shipped = OutputConfig.Load(Path.Combine(AppContext.BaseDirectory, "../../../../../../tv/service/res/ambilight.json"));
            Check(shipped.Govee.Enabled && shipped.Govee.NamePrefix == "Govee_H6098" && shipped.Govee.SegmentCount == 14
                  && shipped.Govee.Encryption == GoveeSettings.EncryptionAesRc4Psk && shipped.Govee.SatBoost == 1.4
                  && shipped.Govee.SubtitleFilter && shipped.Govee.ZoneStart == 11 && !shipped.Govee.ZoneFlip
                  && shipped.Warnings.Count == 0, "shipped res/ambilight.json parses cleanly (comments allowed)");

            var ok = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""brightness"": 80, ""satBoost"": 2.0 } }");
            Check(ok.Govee.Enabled && ok.Govee.Brightness == 80 && ok.Govee.SatBoost == 2.0, "valid govee section is taken");

            var badJson = OutputConfig.Parse("{ not json");
            Check(!badJson.Govee.Enabled && badJson.Warnings.Count == 1, "invalid JSON → defaults with a warning");

            var notObject = OutputConfig.Parse(@"{ ""govee"": false }");
            Check(!notObject.Govee.Enabled && notObject.Warnings.Exists(w => w.Contains("govee must be an object")), "\"govee\": false (not an object) → warning, Govee left off");

            var badEncryption = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""encryption"": ""rot13"" } }");
            Check(!badEncryption.Govee.Enabled && badEncryption.Warnings.Exists(w => w.Contains("encryption")), "unknown encryption → disabled with a warning");

            var missing = OutputConfig.Load("/nonexistent/ambilight.json");
            Check(!missing.Govee.Enabled && missing.Warnings.Count == 1, "missing file → defaults with a warning");
        }

        // ---------------------------------------------------------------- set-outputs payload

        // A file of the repository (the tests run from Tests/bin/<config>/net8.0).
        private static string RepoPath(string relative) =>
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../..", relative));

        private const string OutputsPanel = @"{ ""govee"": { ""enabled"": true, ""brightness"": 80, ""satBoost"": 2.0, ""subtitleFilter"": false, ""zoneStart"": 3, ""zoneFlip"": true } }";

        private static void CommandConfigTests()
        {
            string error = OutputConfig.ParseCommand(OutputsPanel, null, false, out var cfg);
            Check(error == null && cfg.Govee.Enabled && cfg.Govee.Brightness == 80 && cfg.Govee.SatBoost == 2.0
                  && !cfg.Govee.SubtitleFilter && cfg.Govee.ZoneStart == 3 && cfg.Govee.ZoneFlip
                  && cfg.Govee.NamePrefix == "Govee_H6098" && cfg.Source == OutputSource.Saved && cfg.GoveePanelSaved
                  && cfg.Warnings.Count == 0,
                "set-outputs: a valid panel is taken over the default identity, source saved, panel flag set");

            error = OutputConfig.ParseCommand("{}", null, false, out cfg);
            Check(error == null && !cfg.Govee.Enabled && !cfg.GoveePanelSaved && cfg.Source == OutputSource.Saved,
                "set-outputs: no govee section changes nothing (older launchers)");

            error = OutputConfig.ParseCommand("{}", OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true } }").Govee, true, out cfg);
            Check(error == null && cfg.Govee.Enabled && cfg.GoveePanelSaved,
                "set-outputs: a section-less command preserves the settings and flag in effect");

            var rejected = new (string json, string expect, string what)[]
            {
                ("{ not json", "not valid JSON", "invalid JSON"),
                ("[]", "JSON object", "not an object"),
                (@"{ ""govee"": true }", "govee must be an object", "a section that isn't an object"),
                (@"{ ""govee"": { ""enabled"": true } }", "govee.brightness is missing", "missing panel keys"),
                (@"{ ""govee"": { ""enabled"": 1, ""brightness"": 80, ""satBoost"": 2.0, ""subtitleFilter"": true, ""zoneStart"": 3, ""zoneFlip"": false } }", "govee.enabled must be true or false", "a non-boolean enabled"),
                (@"{ ""govee"": { ""enabled"": true, ""brightness"": 101, ""satBoost"": 2.0, ""subtitleFilter"": true, ""zoneStart"": 3, ""zoneFlip"": false } }", "govee.brightness must be an integer 0..100", "brightness out of range"),
                (@"{ ""govee"": { ""enabled"": true, ""brightness"": 80, ""satBoost"": 0.9, ""subtitleFilter"": true, ""zoneStart"": 3, ""zoneFlip"": false } }", "govee.satBoost must be a number 1..3", "satBoost below the command range"),
                (@"{ ""govee"": { ""enabled"": true, ""brightness"": 80, ""satBoost"": 3.1, ""subtitleFilter"": true, ""zoneStart"": 3, ""zoneFlip"": false } }", "govee.satBoost must be a number 1..3", "satBoost above the command range"),
                (@"{ ""govee"": { ""enabled"": true, ""brightness"": 80, ""satBoost"": 2.0, ""subtitleFilter"": true, ""zoneStart"": 14, ""zoneFlip"": false } }", "govee.zoneStart must be an integer 0..13", "zoneStart out of range"),
                (@"{ ""govee"": { ""enabled"": true, ""brightness"": 80, ""satBoost"": 2.0, ""subtitleFilter"": true, ""zoneStart"": 3, ""zoneFlip"": false, ""namePrefix"": ""X"" } }", "unknown key govee.namePrefix", "an identity key in the panel section"),
                (@"{ ""govee"": { ""enabled"": true, ""brightness"": 80, ""satBoost"": 2.0, ""subtitleFilter"": true, ""zoneStart"": 3, ""zoneFlip"": false }, ""wled"": {} }", "unknown key wled", "an unknown section"),
                (@"{ ""esp32"": { ""enabled"": true } }", "unknown key esp32", "a removed output's section in a command"),
            };
            foreach (var (json, expect, what) in rejected)
            {
                error = OutputConfig.ParseCommand(json, null, false, out cfg);
                Check(error != null && error.Contains(expect) && cfg == null, $"set-outputs rejects {what} (\"{expect}\")");
            }

            // What protocol/ says is a valid payload, the service takes (the other direction of
            // the contract check in CI).
            foreach (var name in new[] { "outputs.json", "outputs.govee-off.json" })
            {
                error = OutputConfig.ParseCommand(File.ReadAllText(RepoPath($"protocol/fixtures/service/{name}")), null, false, out _);
                Check(error == null, $"protocol/fixtures/service/{name} is accepted ({error ?? "ok"})");
            }
            var request = JsonDocument.Parse(File.ReadAllText(RepoPath("protocol/fixtures/service/command-request.set-outputs.json"))).RootElement;
            var target = new FakeTarget();
            var reply = ServiceCommands.Handle(request.GetProperty("id").GetString(), request.GetProperty("command").GetString(),
                request.GetProperty("outputs").GetString(), target);
            Check(Result(reply.Result).ok && reply.Id == "7" && target.Calls.Contains("set-outputs"),
                "protocol/fixtures/service/command-request.set-outputs.json runs and echoes its id");
        }

        // ---------------------------------------------------------------- saved outputs

        private static string TempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "ambilight-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void SavedConfigTests()
        {
            string dir = TempDir();
            string package = RepoPath("tv/service/res/ambilight.json");
            string saved = Path.Combine(dir, "data", "outputs.json");

            var cfg = OutputConfig.LoadEffective(package, saved);
            Check(cfg.Source == OutputSource.Package && cfg.Govee.Enabled && !cfg.GoveePanelSaved && cfg.Warnings.Count == 0,
                "no saved outputs → res/ambilight.json, source package");

            OutputConfig.ParseCommand(OutputsPanel, null, false, out var set);
            set.Save(saved);   // creates the data directory
            Check(!File.Exists(saved + ".tmp"), "saving leaves no temp file behind");
            var savedKeys = new List<string>();
            foreach (var p in JsonDocument.Parse(File.ReadAllText(saved)).RootElement.GetProperty("govee").EnumerateObject()) savedKeys.Add(p.Name);
            Check(string.Join(",", savedKeys) == "enabled,brightness,satBoost,subtitleFilter,zoneStart,zoneFlip", "the saved file holds only the six panel keys");
            cfg = OutputConfig.LoadEffective(package, saved);
            Check(cfg.Source == OutputSource.Saved && cfg.Govee.Enabled && cfg.Govee.Brightness == 80 && cfg.Govee.SatBoost == 2.0
                  && !cfg.Govee.SubtitleFilter && cfg.Govee.ZoneStart == 3 && cfg.Govee.ZoneFlip && cfg.GoveePanelSaved
                  && cfg.Govee.NamePrefix == "Govee_H6098" && cfg.Govee.SegmentCount == 14 && cfg.Warnings.Count == 0,
                "saved panel wins over res/ambilight.json at the next start; identity keys come from the package");

            // A newer package with different baked panel defaults: the saved panel still wins,
            // and a package identity change applies.
            string newer = Path.Combine(dir, "ambilight.newer.json");
            File.WriteAllText(newer, @"{ ""govee"": { ""enabled"": false, ""brightness"": 55, ""address"": ""AA:BB:CC:DD:EE:FF"" } }");
            cfg = OutputConfig.LoadEffective(newer, saved);
            Check(cfg.Source == OutputSource.Saved && cfg.Govee.Enabled && cfg.Govee.Brightness == 80
                  && cfg.Govee.Address == "AA:BB:CC:DD:EE:FF" && cfg.Warnings.Count == 0,
                "a newer package's identity applies over saved outputs; the saved panel is kept");

            // An untouched config (no panel command yet) saves no govee section, and loading
            // then follows the package's panel values.
            var untouched = OutputConfig.Load(package);
            string untouchedPath = Path.Combine(dir, "outputs.untouched.json");
            untouched.Save(untouchedPath);
            Check(File.ReadAllText(untouchedPath) == "{}", "an untouched config saves an empty object (no panel section)");
            cfg = OutputConfig.LoadEffective(newer, untouchedPath);
            Check(!cfg.Govee.Enabled && cfg.Govee.Brightness == 55 && !cfg.GoveePanelSaved,
                "no saved panel → the package's panel values apply");

            // A saved file from before 1.15.0, with esp32 / hyperhdr sections: loads, those
            // sections ignored.
            string old = Path.Combine(dir, "outputs.old.json");
            File.WriteAllText(old, @"{ ""esp32"": { ""enabled"": false }, ""hyperhdr"": { ""enabled"": true, ""host"": ""10.0.0.7"", ""port"": 19401 } }");
            cfg = OutputConfig.LoadEffective(package, old);
            Check(cfg.Source == OutputSource.Saved && cfg.Govee.Enabled && cfg.Warnings.Count == 0,
                "a pre-1.15.0 saved file loads; the removed sections are ignored");

            OutputConfig.ParseCommand(@"{ ""govee"": { ""enabled"": false, ""brightness"": 10, ""satBoost"": 1.0, ""subtitleFilter"": true, ""zoneStart"": 0, ""zoneFlip"": false } }", null, false, out set);
            set.Save(saved);
            cfg = OutputConfig.LoadEffective(package, saved);
            Check(!cfg.Govee.Enabled && cfg.Govee.Brightness == 10 && cfg.Govee.SatBoost == 1.0,
                "saving again replaces the file (panel off, values kept for later)");

            File.WriteAllText(saved, "{\"govee\":{\"enabled\":tr");
            cfg = OutputConfig.LoadEffective(package, saved);
            Check(cfg.Source == OutputSource.Package && cfg.Govee.Enabled && cfg.Warnings.Count == 1
                  && cfg.Warnings[0].Contains("invalid") && cfg.Warnings[0].Contains("ambilight.json"),
                "a corrupt saved file → res/ambilight.json with a warning");

            File.WriteAllText(saved, @"{ ""govee"": { ""enabled"": true, ""brightness"": 700, ""satBoost"": 2.0, ""subtitleFilter"": true, ""zoneStart"": 3, ""zoneFlip"": false } }");
            cfg = OutputConfig.LoadEffective(package, saved);
            Check(cfg.Source == OutputSource.Package && cfg.Warnings.Count == 1 && cfg.Warnings[0].Contains("govee.brightness"),
                "an invalid saved file → res/ambilight.json with a warning naming the problem");

            cfg = OutputConfig.LoadEffective("/nonexistent/ambilight.json", saved);
            Check(cfg.Warnings.Count == 2 && !cfg.Govee.Enabled, "invalid saved file and no package file → defaults, both reported");

            Directory.Delete(dir, true);
        }

        // ---------------------------------------------------------------- Status panel JSON

        // The launcher (tv/ui/main.js) reads these field names; keep them in sync.
        private static void StatusTests()
        {
            var status = new CaptureStatus();
            JsonElement Json() => JsonDocument.Parse(StatusJson.Build(status.WriteJson)).RootElement;

            var j = Json();
            Check(j.GetProperty("state").GetString() == "waiting" && j.GetProperty("failure").ValueKind == JsonValueKind.Null,
                "status before capture starts: waiting, no failure");

            status.Starting();
            status.Failed(CaptureFailure.Library, "libvideoenhance.so: \"not found\"");
            status.RetryIn(5000);
            j = Json();
            Check(j.GetProperty("state").GetString() == "failed" && j.GetProperty("failure").GetString() == "library", "library failure → state failed, failure library");
            Check(j.GetProperty("error").GetString() == "libvideoenhance.so: \"not found\"", "error text survives JSON escaping");
            Check(j.GetProperty("retryInMs").GetInt64() is > 4000 and <= 5000, "retryInMs counts down from the scheduled retry");
            Check(!j.TryGetProperty("hw", out _) && !j.TryGetProperty("rgb", out _), "no hw / colors before the hardware answered");

            status.Starting();
            status.Hardware(0, 2, 16, 16, 3840, 2160, 20, 20);
            j = Json();
            Check(j.GetProperty("state").GetString() == "starting" && j.GetProperty("failure").ValueKind == JsonValueKind.Null
                  && !j.TryGetProperty("retryInMs", out _), "restart clears the previous failure");
            Check(j.GetProperty("hw").GetProperty("fullW").GetInt32() == 3840 && j.GetProperty("hw").GetProperty("blocks").GetInt32() == 2, "hw condition is reported");

            var frame = DistinctFrame();
            status.Frame(frame, 140, 14, 3, -1);
            j = Json();
            Check(j.GetProperty("state").GetString() == "running" && j.GetProperty("frames").GetInt64() == 1, "first frame → running");
            Check(j.GetProperty("frameMs").GetInt32() == 140 && j.GetProperty("badReads").GetInt32() == 3 && j.GetProperty("lastBadRet").GetInt32() == -1, "frame time and failed reads are reported");
            string rgb = j.GetProperty("rgb").GetString();
            Check(rgb.Length == frame.Rgb.Length * 2 && rgb.Substring(6, 6) == $"{frame.Rgb[3]:X2}{frame.Rgb[4]:X2}{frame.Rgb[5]:X2}", "colors are hex in EdgeFrame order");
            Check(j.GetProperty("h").GetInt32() == 4 && j.GetProperty("v").GetInt32() == 3, "edge counts are reported");

            status.Frame(frame, 140, 14, 0, 0);
            Check(Json().GetProperty("lastBadRet").GetInt32() == -1, "lastBadRet keeps the last error code after a clean frame");

            status.SetPaused(true);
            j = Json();
            Check(j.GetProperty("state").GetString() == "paused" && j.GetProperty("frames").GetInt64() == 2, "paused → state paused, last frame kept");
            status.Frame(frame, 140, 14, 0, 0);   // a frame still in flight when the pause came
            Check(Json().GetProperty("state").GetString() == "paused", "a late frame doesn't end the pause");
            status.Starting();
            status.Failed(CaptureFailure.Hardware, "invalid HW condition");
            status.RetryIn(5000);
            j = Json();
            Check(j.GetProperty("state").GetString() == "paused" && !j.TryGetProperty("retryInMs", out _), "paused hides a failure's retry countdown (no retries while paused)");
            status.SetPaused(false);
            j = Json();
            Check(j.GetProperty("state").GetString() == "failed" && j.TryGetProperty("retryInMs", out _), "unpaused → the real state again");

        }

        // ---------------------------------------------------------------- Whole status reply

        private static string ServiceText(string version, CaptureStatus capture, Action<Utf8JsonWriter> govee, OutputConfig outputs) =>
            StatusJson.Build(w => StatusJson.WriteService(w, version, capture, govee, outputs));

        private static JsonElement ServiceJson(string version, CaptureStatus capture, Action<Utf8JsonWriter> govee, OutputConfig outputs) =>
            JsonDocument.Parse(ServiceText(version, capture, govee, outputs)).RootElement;

        private static void ServiceStatusTests()
        {
            var capture = new CaptureStatus();
            capture.SetPaused(true);
            var badGovee = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""namePrefix"": 5 } }");
            var j = ServiceJson("1.2.3", capture, null, badGovee);
            Check(j.GetProperty("version").GetString() == "1.2.3", "status carries the package version");
            Check(j.GetProperty("capture").GetProperty("state").GetString() == "paused", "status capture.state is paused");
            Check(!j.GetProperty("govee").GetProperty("enabled").GetBoolean(), "a disabled output reports enabled: false");
            var warnings = j.GetProperty("configWarnings");
            Check(warnings.GetArrayLength() == 2 && warnings[0].GetString() == "govee.namePrefix must be a string", "config warnings are listed");
            var outputs = j.GetProperty("outputs");
            Check(outputs.GetProperty("source").GetString() == "package" && !outputs.GetProperty("govee").GetProperty("enabled").GetBoolean()
                  && outputs.GetProperty("govee").GetProperty("brightness").GetInt32() == 100,
                "outputs echoes the settings in effect: an invalid govee section shows as disabled");

            j = ServiceJson(null, new CaptureStatus(), null, OutputConfig.Parse("{}"));
            Check(j.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Null, "unknown version is null, not missing");
            Check(j.GetProperty("capture").GetProperty("state").GetString() == "waiting", "capture.state starts as waiting");

            OutputConfig.ParseCommand(OutputsPanel, null, false, out var saved);
            j = ServiceJson("1.2.3", new CaptureStatus(), null, saved);
            outputs = j.GetProperty("outputs");
            Check(outputs.GetProperty("source").GetString() == "saved" && outputs.GetProperty("govee").GetProperty("brightness").GetInt32() == 80
                  && outputs.GetProperty("govee").GetProperty("satBoost").GetDouble() == 2.0,
                "outputs after set-outputs: source saved, the panel's keys");
            var keys = new List<string>();
            foreach (var p in j.EnumerateObject()) keys.Add(p.Name);
            Check(string.Join(",", keys) == "version,capture,govee,outputs,configWarnings", "status sections in order, govee only");
        }

        // ---------------------------------------------------------------- Launcher commands

        private sealed class FakeTarget : ICommandTarget
        {
            public readonly List<string> Calls = new List<string>();
            public Exception Throw;
            public OutputConfig Outputs { get; set; } = OutputConfig.Parse("{}");
            public OutputConfig LastSet;
            private void Call(string name) { if (Throw != null) throw Throw; Calls.Add(name); }
            public void Pause() => Call("pause");
            public void Resume() => Call("resume");
            public void Rediscover() => Call("rediscover");
            public void SetOutputs(OutputConfig outputs) { Call("set-outputs"); LastSet = outputs; Outputs = outputs; }
            public GoveeModeRequest LastMode;
            public void SetGoveeMode(GoveeModeRequest mode) { Call("set-govee"); LastMode = mode; }
            public int? LastDelay = -1;   // -1: SetCaptureDelay not called
            public void SetCaptureDelay(int? delayMs) { Call("set-capture"); LastDelay = delayMs; }
        }

        private static (bool ok, JsonElement error) Result(string json)
        {
            var r = JsonDocument.Parse(json).RootElement;
            return (r.GetProperty("ok").GetBoolean(), r.GetProperty("error"));
        }

        private static void CommandTests()
        {
            foreach (var name in new[] { "pause", "resume", "rediscover" })
            {
                var t = new FakeTarget();
                var (ok, error) = Result(ServiceCommands.Execute(name, null, t));
                Check(ok && error.ValueKind == JsonValueKind.Null && t.Calls.Count == 1 && t.Calls[0] == name, $"command {name} → ok, error null, dispatched once");
            }

            var target = new FakeTarget();
            var r = Result(ServiceCommands.Execute("reboot", null, target));
            Check(!r.ok && r.error.GetString().Contains("reboot") && target.Calls.Count == 0, "unknown command → ok false with the name in the error, nothing called");
            r = Result(ServiceCommands.Execute("PAUSE", null, target));
            Check(!r.ok && target.Calls.Count == 0, "command names are case-sensitive");
            r = Result(ServiceCommands.Execute(null, null, target));
            Check(!r.ok && r.error.GetString().Contains("missing"), "missing command → ok false");
            r = Result(ServiceCommands.Execute("", null, target));
            Check(!r.ok && r.error.GetString().Contains("missing"), "empty command → ok false");
            r = Result(ServiceCommands.Execute("pause", OutputsPanel, target));
            Check(r.ok && target.Calls.Count == 1 && target.LastSet == null, "an outputs value on another command is ignored");

            // set-outputs
            target = new FakeTarget { Outputs = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""address"": ""AA:BB:CC:DD:EE:FF"" } }") };
            r = Result(ServiceCommands.Execute("set-outputs", OutputsPanel, target));
            Check(r.ok && target.Calls.Count == 1 && target.LastSet.Govee.Brightness == 80 && target.LastSet.Source == OutputSource.Saved,
                "set-outputs → ok, the parsed settings handed to the target");
            Check(target.LastSet.Govee.Address == "AA:BB:CC:DD:EE:FF", "set-outputs keeps the target's identity keys");
            target = new FakeTarget();
            r = Result(ServiceCommands.Execute("set-outputs", null, target));
            Check(!r.ok && r.error.GetString().Contains("needs \"outputs\"") && target.Calls.Count == 0, "set-outputs without outputs → ok false, nothing applied");
            r = Result(ServiceCommands.Execute("set-outputs", @"{ ""govee"": { ""enabled"": true, ""brightness"": 700, ""satBoost"": 2.0, ""subtitleFilter"": true, ""zoneStart"": 3, ""zoneFlip"": false } }", target));
            Check(!r.ok && r.error.GetString().StartsWith("invalid outputs: ") && r.error.GetString().Contains("govee.brightness") && target.Calls.Count == 0,
                "set-outputs with invalid outputs → ok false with the reason, nothing applied");
            target.Throw = new IOException("No space left on device");
            r = Result(ServiceCommands.Execute("set-outputs", OutputsPanel, target));
            Check(!r.ok && r.error.GetString() == "set-outputs failed: No space left on device", "set-outputs that can't be saved → ok false with the reason");

            // set-govee
            target = new FakeTarget();
            r = Result(ServiceCommands.Execute("set-govee", null, target, null, @"{ ""mode"": ""manual"", ""color"": ""#ff8800"" }"));
            Check(r.ok && target.Calls.Count == 1 && target.LastMode.Mode == GoveeMode.Manual && target.LastMode.ColorHex == "#FF8800",
                "set-govee manual → ok, the parsed mode handed to the target (colour normalised)");
            r = Result(ServiceCommands.Execute("set-govee", null, target, null, @"{ ""mode"": ""calibration"" }"));
            Check(r.ok && target.LastMode.Mode == GoveeMode.Calibration, "set-govee calibration → ok");
            r = Result(ServiceCommands.Execute("set-govee", null, target));
            Check(!r.ok && r.error.GetString().Contains("needs \"govee\"") && target.Calls.Count == 2, "set-govee without govee → ok false, nothing applied");
            r = Result(ServiceCommands.Execute("set-govee", null, target, null, @"{ ""mode"": ""manual"" }"));
            Check(!r.ok && r.error.GetString().StartsWith("invalid govee mode: ") && target.Calls.Count == 2,
                "set-govee manual without a colour → ok false with the reason, nothing applied");
            target.Throw = new InvalidOperationException("the Govee output is off");
            r = Result(ServiceCommands.Execute("set-govee", null, target, null, @"{ ""mode"": ""ambilight"" }"));
            Check(!r.ok && r.error.GetString() == "set-govee failed: the Govee output is off", "set-govee while the output is off → ok false with the reason");
            var goveeRequest = JsonDocument.Parse(File.ReadAllText(RepoPath("protocol/fixtures/service/command-request.set-govee.json"))).RootElement;
            target = new FakeTarget();
            var goveeReply = ServiceCommands.Handle(goveeRequest.GetProperty("id").GetString(), goveeRequest.GetProperty("command").GetString(), null, target, null,
                goveeRequest.GetProperty("govee").GetString());
            Check(Result(goveeReply.Result).ok && goveeReply.Id == "11" && target.LastMode.Mode == GoveeMode.Calibration,
                "protocol/fixtures/service/command-request.set-govee.json runs and echoes its id");

            // set-capture
            target = new FakeTarget();
            r = Result(ServiceCommands.Execute("set-capture", null, target, @"{ ""delayMs"": 35 }"));
            Check(r.ok && target.Calls.Count == 1 && target.LastDelay == 35, "set-capture → ok, the delay handed to the target");
            r = Result(ServiceCommands.Execute("set-capture", null, target, @"{ ""delayMs"": null }"));
            Check(r.ok && target.Calls.Count == 2 && target.LastDelay == null, "set-capture with delayMs null → back to the default");
            target = new FakeTarget();
            r = Result(ServiceCommands.Execute("set-capture", null, target));
            Check(!r.ok && r.error.GetString().Contains("needs \"capture\"") && target.Calls.Count == 0, "set-capture without capture → ok false, nothing applied");
            r = Result(ServiceCommands.Execute("set-capture", null, target, @"{ ""delayMs"": 5 }"));
            Check(!r.ok && r.error.GetString().StartsWith("invalid capture settings: ") && target.Calls.Count == 0,
                "set-capture with an invalid delay → ok false with the reason, nothing applied");
            r = Result(ServiceCommands.Execute("set-capture", OutputsPanel, target));
            Check(!r.ok && target.LastSet == null, "set-capture doesn't read the outputs value");
            r = Result(ServiceCommands.Execute("pause", null, target, @"{ ""delayMs"": 35 }"));
            Check(r.ok && target.LastDelay == -1, "a capture value on another command is ignored");
            target.Throw = new IOException("No space left on device");
            r = Result(ServiceCommands.Execute("set-capture", null, target, @"{ ""delayMs"": 35 }"));
            Check(!r.ok && r.error.GetString() == "set-capture failed: No space left on device", "set-capture that can't be saved → ok false with the reason");

            target = new FakeTarget { Throw = new InvalidOperationException("capture is not set up") };
            r = Result(ServiceCommands.Execute("pause", null, target));
            Check(!r.ok && r.error.GetString().Contains("capture is not set up"), "a failing command → ok false with the reason");

            Check(ServiceCommands.ResultJson(null) == "{\"ok\":true,\"error\":null}", "result JSON has exactly ok and error");

            // Request ids
            target = new FakeTarget();
            var reply = ServiceCommands.Handle("ui-42", "resume", null, target);
            Check(Result(reply.Result).ok && reply.Id == "ui-42" && target.Calls.Count == 1, "a request id is echoed");
            reply = ServiceCommands.Handle(null, "resume", null, target);
            Check(Result(reply.Result).ok && reply.Id == null && target.Calls.Count == 2, "no request id → none in the reply (older launchers)");
            reply = ServiceCommands.Handle("x", "reboot", null, target);
            Check(!Result(reply.Result).ok && reply.Id == "x", "the id is echoed for a failed command too");
            reply = ServiceCommands.Handle(new string('x', ServiceCommands.MaxIdLength), "resume", null, target);
            Check(Result(reply.Result).ok && reply.Id.Length == 64, "a 64-character id is fine");
            reply = ServiceCommands.Handle(new string('x', ServiceCommands.MaxIdLength + 1), "resume", null, target);
            Check(!Result(reply.Result).ok && reply.Id == null && target.Calls.Count == 3, "a longer id → ok false, not echoed, command not run");

            // What protocol/ says is a valid set-capture request, the service runs.
            var request = JsonDocument.Parse(File.ReadAllText(RepoPath("protocol/fixtures/service/command-request.set-capture.json"))).RootElement;
            target = new FakeTarget();
            reply = ServiceCommands.Handle(request.GetProperty("id").GetString(), request.GetProperty("command").GetString(), null, target,
                request.GetProperty("capture").GetString());
            Check(Result(reply.Result).ok && reply.Id == "9" && target.LastDelay == 35,
                "protocol/fixtures/service/command-request.set-capture.json runs and echoes its id");
        }

        // ---------------------------------------------------------------- Capture settings

        private static void CaptureSettingsTests()
        {
            // This TV's default: the model table, otherwise Config.CaptureDelayMs.
            foreach (var model in new[] { "QE65S90CATXXU", "QN77S90CAEXZA", "GQ55S90CATXZG", "QA83S90CAEXXY" })
            {
                int d = CaptureSettings.DefaultFor(model, out bool fromModel);
                Check(d == 35 && fromModel, $"{model} (S90C) defaults to 35 ms");
            }
            foreach (var model in new[] { "QE65S90HAEXXH", "GQ55S95HFTXZG", "QE55S95BATXXU", "QE50QN92DATXXU", "GQ75Q90TGTXZG", "S90C", "", null })
            {
                int d = CaptureSettings.DefaultFor(model, out bool fromModel);
                Check(d == Config.CaptureDelayMs && d == 20 && !fromModel, $"{model ?? "null"} defaults to 20 ms");
            }

            var s = CaptureSettings.ForModel("QE65S90CATXXU");
            Check(s.DelayMs == 35 && s.Source == CaptureDelaySource.Model && s.SavedDelayMs == null, "an S90C without a saved delay: 35 ms, source model");
            var saved = s.WithDelay(25);
            Check(saved.DelayMs == 25 && saved.Source == CaptureDelaySource.Saved && saved.DefaultDelayMs == 35 && saved.Model == "QE65S90CATXXU",
                "a saved delay wins, the model default stays known");
            Check(saved.WithDelay(null).DelayMs == 35 && saved.WithDelay(null).Source == CaptureDelaySource.Model, "delayMs null goes back to the model default");
            var other = CaptureSettings.ForModel(null);
            Check(other.DelayMs == 20 && other.Source == CaptureDelaySource.Default && other.Model == null, "unknown model: 20 ms, source default");

            // Parse: the command and the saved file.
            string error = CaptureSettings.Parse(@"{ ""delayMs"": 20 }", out int? delay);
            Check(error == null && delay == 20, "delayMs 20 is accepted");
            error = CaptureSettings.Parse(@"{ ""delayMs"": 100 }", out delay);
            Check(error == null && delay == 100, "delayMs 100 is accepted");
            error = CaptureSettings.Parse(@"{ ""delayMs"": null }", out delay);
            Check(error == null && delay == null, "delayMs null is accepted");
            var rejected = new (string json, string expect, string what)[]
            {
                (@"{ ""delayMs"": 19 }", "delayMs must be null or an integer 20..100", "a delay below 20"),
                (@"{ ""delayMs"": 101 }", "delayMs must be null or an integer 20..100", "a delay above 100"),
                (@"{ ""delayMs"": 25.5 }", "delayMs must be null or an integer", "a fractional delay"),
                (@"{ ""delayMs"": ""35"" }", "delayMs must be null or an integer", "a string delay"),
                (@"{}", "delayMs is missing", "a missing delay"),
                (@"{ ""delayMs"": 35, ""points"": 20 }", "unknown key points", "an unknown key"),
                (@"[35]", "must be a JSON object", "an array"),
                (@"{ ""delayMs"": ", "not valid JSON", "broken JSON"),
                (null, "not valid JSON", "no value"),
            };
            foreach (var (json, expect, what) in rejected)
            {
                error = CaptureSettings.Parse(json, out delay);
                Check(error != null && error.Contains(expect) && delay == null, $"set-capture rejects {what} (\"{expect}\")");
            }
            foreach (var name in new[] { "capture.json", "capture.default.json" })
            {
                error = CaptureSettings.Parse(File.ReadAllText(RepoPath($"protocol/fixtures/service/{name}")), out _);
                Check(error == null, $"protocol/fixtures/service/{name} is accepted ({error ?? "ok"})");
            }

            // Saved file: Save / Load round trip, a bad file falls back to the default.
            string dir = TempDir();
            string path = Path.Combine(dir, "capture.json");
            var loaded = CaptureSettings.Load("QE65S90CATXXU", path);
            Check(loaded.DelayMs == 35 && loaded.Source == CaptureDelaySource.Model && loaded.Warnings.Count == 0, "no saved file: the model default, no warning");
            loaded.WithDelay(45).Save(path);
            loaded = CaptureSettings.Load("QE65S90CATXXU", path);
            Check(loaded.DelayMs == 45 && loaded.Source == CaptureDelaySource.Saved && loaded.Warnings.Count == 0, "a saved delay is loaded at the next start");
            Check(!File.Exists(path + ".tmp"), "saving leaves no temp file");
            loaded.WithDelay(null).Save(path);
            Check(File.ReadAllText(path) == "{\"delayMs\":null}", "saving the default writes delayMs null");
            loaded = CaptureSettings.Load("QE65S90CATXXU", path);
            Check(loaded.DelayMs == 35 && loaded.Source == CaptureDelaySource.Model, "a saved null loads as the model default");
            File.WriteAllText(path, @"{ ""delayMs"": 5 }");
            loaded = CaptureSettings.Load(null, path);
            Check(loaded.DelayMs == 20 && loaded.Source == CaptureDelaySource.Default && loaded.Warnings.Count == 1
                  && loaded.Warnings[0].Contains("invalid") && loaded.Warnings[0].Contains("20 ms"), "an invalid saved file is ignored with a warning");
            Directory.Delete(dir, true);

            // Status section, and its warnings after the output ones.
            var j = JsonDocument.Parse(StatusJson.Build(saved.WriteJson)).RootElement;
            var keys = new List<string>();
            foreach (var p in j.EnumerateObject()) keys.Add(p.Name);
            Check(string.Join(",", keys) == "delayMs,source,defaultDelayMs,model", "captureSettings keys in order");
            Check(j.GetProperty("delayMs").GetInt32() == 25 && j.GetProperty("source").GetString() == "saved"
                  && j.GetProperty("defaultDelayMs").GetInt32() == 35 && j.GetProperty("model").GetString() == "QE65S90CATXXU", "captureSettings values");
            Check(JsonDocument.Parse(StatusJson.Build(other.WriteJson)).RootElement.GetProperty("model").ValueKind == JsonValueKind.Null, "unknown model is null");

            var bad = CaptureSettings.Load(null, RepoPath("protocol/fixtures/service/status.json"));
            var status = JsonDocument.Parse(StatusJson.Build(w => StatusJson.WriteService(w, "1.4.0", new CaptureStatus(), null,
                OutputConfig.Parse(@"{ ""govee"": { ""namePrefix"": 5 } }"), bad))).RootElement;
            keys.Clear();
            foreach (var p in status.EnumerateObject()) keys.Add(p.Name);
            Check(string.Join(",", keys) == "version,capture,captureSettings,govee,outputs,configWarnings", "status sections with captureSettings after capture");
            var warnings = status.GetProperty("configWarnings");
            Check(warnings.GetArrayLength() == 2 && warnings[0].GetString() == "govee.namePrefix must be a string" && warnings[1].GetString().Contains("capture settings"),
                "capture settings warnings follow the output ones");

            // A running capture switches to a new delay with its next frame.
            var cs = new CaptureStatus();
            cs.Hardware(0, 2, 16, 16, 3840, 2160, 20, 20);
            cs.Delay(35);
            Check(JsonDocument.Parse(StatusJson.Build(cs.WriteJson)).RootElement.GetProperty("hw").GetProperty("delayMs").GetInt32() == 35, "hw.delayMs follows a new delay");
        }

        // ---------------------------------------------------------------- Capture loop

        private static bool WaitFor(Func<bool> condition, int timeoutMs = 3000)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                if (condition()) return true;
                Thread.Sleep(10);
            }
            return condition();
        }

        private static void CaptureLoopTests()
        {
            var logs = new List<string>();
            Action<string, string> log = (e, d) => { lock (logs) logs.Add(e); };

            // A fake capture: runs until cancelled, or fails right away while fail != 0.
            var status = new CaptureStatus();
            string State() => JsonDocument.Parse(StatusJson.Build(status.WriteJson)).RootElement.GetProperty("state").GetString();
            int runs = 0, active = 0, fail = 0;
            CaptureLoop.RunCapture run = token =>
            {
                Interlocked.Increment(ref runs);
                status.Starting();
                if (Volatile.Read(ref fail) != 0) { status.Failed(CaptureFailure.Library, "no library"); return false; }
                Interlocked.Increment(ref active);
                token.WaitHandle.WaitOne();
                Interlocked.Decrement(ref active);
                return true;
            };

            using (var loop = new CaptureLoop(run, status, log, 50, new[] { 100 }))
            {
                loop.Start();
                Check(WaitFor(() => Volatile.Read(ref active) == 1) && Volatile.Read(ref runs) == 1, "capture starts after the start delay");

                loop.Pause();
                Check(loop.IsPaused && State() == "paused", "pause → state paused right away");
                Check(WaitFor(() => Volatile.Read(ref active) == 0), "pause stops the running capture");
                Thread.Sleep(300);
                Check(Volatile.Read(ref runs) == 1, "paused capture is not started again");

                loop.Restart();
                Check(WaitFor(() => Volatile.Read(ref active) == 1) && Volatile.Read(ref runs) == 2 && !loop.IsPaused && State() == "starting",
                    "resume starts capture again right away");

                Volatile.Write(ref fail, 1);
                loop.Restart();   // re-init: this run fails, then retries every 100 ms
                Check(WaitFor(() => Volatile.Read(ref runs) >= 5), "a failed capture is retried after the backoff");
                lock (logs) Check(logs.Contains("CaptureRetry"), "retries are logged");

                loop.Pause();
                Thread.Sleep(50);   // a retry that was already running finishes
                int pausedRuns = Volatile.Read(ref runs);
                Thread.Sleep(400);
                Check(Volatile.Read(ref runs) == pausedRuns && State() == "paused", "no retries while paused");

                Volatile.Write(ref fail, 0);
                loop.Restart();
                Check(WaitFor(() => Volatile.Read(ref active) == 1), "resume after failures starts capture");
            }
            Check(WaitFor(() => Volatile.Read(ref active) == 0), "Dispose stops capture");
            int disposedRuns = Volatile.Read(ref runs);
            Thread.Sleep(200);
            Check(Volatile.Read(ref runs) == disposedRuns, "nothing runs after Dispose");

            // Restart (AppControl start / resume) skips a pending retry delay.
            var status2 = new CaptureStatus();
            int runs2 = 0;
            using (var loop = new CaptureLoop(token => { Interlocked.Increment(ref runs2); return false; }, status2, log, 0, new[] { 60_000 }))
            {
                loop.Start();
                Check(WaitFor(() => Volatile.Read(ref runs2) == 1), "first run without start delay");
                Thread.Sleep(100);
                Check(Volatile.Read(ref runs2) == 1, "next retry waits for the backoff");
                loop.Restart();
                Check(WaitFor(() => Volatile.Read(ref runs2) == 2, 1000), "restart skips the retry delay");
            }

            // An exception from capture is treated like a failure: reported and retried.
            var status3 = new CaptureStatus();
            int runs3 = 0;
            using (var loop = new CaptureLoop(token =>
            {
                if (Interlocked.Increment(ref runs3) == 1) throw new InvalidOperationException("boom");
                token.WaitHandle.WaitOne();
                return true;
            }, status3, log, 0, new[] { 50 }))
            {
                loop.Start();
                Check(WaitFor(() => Volatile.Read(ref runs3) == 2), "a capture that throws is retried");
                var j = JsonDocument.Parse(StatusJson.Build(status3.WriteJson)).RootElement;
                Check(j.GetProperty("state").GetString() == "failed" && j.GetProperty("failure").ValueKind == JsonValueKind.Null
                      && j.GetProperty("error").GetString().Contains("boom"), "…and reported as failed with no failure kind");
            }
        }

        // ---------------------------------------------------------------- Samples for flatc


        // ---------------------------------------------------------------- Contract samples

        // The reply bundle StatusPort.OnMessage sends for a command, as JSON ({key: value}):
        // "result", plus "id" when ServiceCommands.Handle echoes one.
        private static string ReplyBundle((string Result, string Id) reply) => StatusJson.Build(w =>
        {
            w.WriteStartObject();
            w.WriteString("result", reply.Result);
            if (reply.Id != null) w.WriteString("id", reply.Id);
            w.WriteEndObject();
        });

        // The service's real JSON, built by the service's own code, for CI to validate against
        // protocol/schemas (protocol/scripts/validate.mjs; see .github/workflows/build.yml):
        //   status.*.json          service/status          (the "status" value of a status reply)
        //   command-result.*.json  service/command-result  (the "result" value of a command reply)
        //   command-reply.*.json   service/command-reply   (the whole command reply bundle)
        private static void WriteContractSamples(string dir)
        {
            Directory.CreateDirectory(dir);
            foreach (var old in Directory.GetFiles(dir, "*.json")) File.Delete(old);
            var written = new List<string>();
            void Write(string name, string json)
            {
                File.WriteAllText(Path.Combine(dir, name), json);
                written.Add(name);
            }

            var package = OutputConfig.Load(RepoPath("tv/service/res/ambilight.json"));
            OutputConfig.ParseCommand(OutputsPanel, package.Govee, false, out var saved);

            // ---- status (the Govee writer is null here: the output is off in the samples;
            // a running output's section is GoveeBleOutput.WriteStatus, Tizen-side only)
            Write("status.waiting.json", ServiceText("1.2.0", new CaptureStatus(), null, package));
            Write("status.version-null.json", ServiceText(null, new CaptureStatus(), null, package));
            foreach (var (name, settings) in new[] {
                ("status.capture-default.json", CaptureSettings.ForModel(null)),
                ("status.capture-model.json", CaptureSettings.ForModel("QE65S90CATXXU")),
                ("status.capture-saved.json", CaptureSettings.ForModel("QE50QN92DATXXU").WithDelay(30)),
                ("status.capture-bad-saved.json", CaptureSettings.Load("QE50QN92DATXXU", RepoPath("protocol/fixtures/service/status.json"))),
            })
                Write(name, StatusJson.Build(w => StatusJson.WriteService(w, "1.4.0", new CaptureStatus(), null, package, settings)));

            var running = new CaptureStatus();
            running.Starting();
            running.Hardware(0, 2, 16, 16, 3840, 2160, 20, 20);
            running.Frame(DistinctFrame(), 140, 14, 1, -5);
            Write("status.running.json", ServiceText("1.2.0", running, null, saved));

            running.SetPaused(true);
            var invalidPanel = OutputConfig.Parse(@"{ ""govee"": { ""enabled"": true, ""brightness"": 700 } }");
            Write("status.paused.json", ServiceText("1.2.0", running, null, invalidPanel));
            Write("status.sources.json", SourcesStatusSample(null, package));

            var failed = new CaptureStatus();
            failed.Starting();
            failed.Failed(CaptureFailure.Symbols, "ppi_ve_get_rgb_measure_condition: undefined symbol");
            failed.RetryIn(10_000);
            Write("status.failed.json", ServiceText("1.2.0", failed, null, package));

            // outputs: saved / package / package after a bad saved file, through LoadEffective
            string tmp = TempDir();
            string savedPath = Path.Combine(tmp, "outputs.json");
            string packagePath = RepoPath("tv/service/res/ambilight.json");
            Write("status.outputs-package.json", ServiceText("1.2.0", new CaptureStatus(), null, OutputConfig.LoadEffective(packagePath, savedPath)));
            saved.Save(savedPath);
            Write("status.outputs-saved.json", ServiceText("1.2.0", new CaptureStatus(), null, OutputConfig.LoadEffective(packagePath, savedPath)));
            File.WriteAllText(savedPath, "{ \"govee\": ");
            Write("status.outputs-package-fallback.json", ServiceText("1.2.0", new CaptureStatus(), null, OutputConfig.LoadEffective(packagePath, savedPath)));
            Directory.Delete(tmp, true);

            // ---- command results and replies
            var target = new FakeTarget();
            Write("command-result.ok.json", ServiceCommands.Execute("pause", null, target));
            Write("command-result.set-outputs.json", ServiceCommands.Execute("set-outputs", OutputsPanel, target));
            Write("command-result.set-govee.json", ServiceCommands.Execute("set-govee", null, target, null, "{\"mode\":\"manual\",\"color\":\"#FF8800\"}"));
            Write("command-result.unknown.json", ServiceCommands.Execute("reboot", null, target));
            Write("command-result.missing.json", ServiceCommands.Execute(null, null, target));
            Write("command-result.no-outputs.json", ServiceCommands.Execute("set-outputs", null, target));
            Write("command-result.invalid-outputs.json", ServiceCommands.Execute("set-outputs", "{\"govee\":{\"enabled\":\"yes\"}}", target));
            Write("command-result.set-capture.json", ServiceCommands.Execute("set-capture", null, target, "{\"delayMs\":35}"));
            Write("command-result.invalid-capture.json", ServiceCommands.Execute("set-capture", null, target, "{\"delayMs\":5}"));
            Write("command-result.failed.json", ServiceCommands.Execute("pause", null, new FakeTarget { Throw = new InvalidOperationException("capture is not set up") }));

            Write("command-reply.json", ReplyBundle(ServiceCommands.Handle(null, "resume", null, target)));
            Write("command-reply.with-id.json", ReplyBundle(ServiceCommands.Handle("ui-1730459000123-4", "resume", null, target)));
            Write("command-reply.set-outputs-with-id.json", ReplyBundle(ServiceCommands.Handle("7", "set-outputs", OutputsPanel, target)));
            Write("command-reply.set-capture-with-id.json", ReplyBundle(ServiceCommands.Handle("9", "set-capture", null, target, "{\"delayMs\":null}")));
            Write("command-reply.set-govee-with-id.json", ReplyBundle(ServiceCommands.Handle("11", "set-govee", null, target, null, "{\"mode\":\"calibration\"}")));
            Write("command-reply.error-with-id.json", ReplyBundle(ServiceCommands.Handle("8", "set-outputs", "[]", target)));
            Write("command-reply.id-too-long.json", ReplyBundle(ServiceCommands.Handle(new string('x', ServiceCommands.MaxIdLength + 1), "resume", null, target)));

            Console.WriteLine($"wrote {written.Count} contract samples to {dir}: {string.Join(", ", written)}");
        }

        // ---------------------------------------------------------------- End to end


    }
}
