using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using static System.FormattableString;

namespace Service
{
    // Where the settings in effect came from: res/ambilight.json in the package, or the file
    // the launcher's set-outputs command saved in the app's data directory (merged over
    // res/ambilight.json, see LoadEffective).
    enum OutputSource { Package, Saved }

    // Output settings — since v1.15.0 the Govee BLE output is the only output.
    //
    //   - res/ambilight.json, bundled into the package (Load / Parse): lenient. A missing file
    //     means the defaults below. Invalid sections are disabled and reported in Warnings.
    //     Its govee section carries every key, including the identity keys (namePrefix,
    //     address, segmentCount, encryption) that only a package build may set.
    //   - the set-outputs command (ParseCommand) and the file it saves (Save / LoadEffective):
    //     strict. Anything invalid rejects the whole thing — the command answers ok:false, a
    //     bad saved file is ignored in favour of res/ambilight.json, with a warning.
    //
    // The command carries only the Govee panel section (all six panel keys: enabled,
    // brightness, satBoost, subtitleFilter, zoneStart, zoneFlip), and the section is
    // optional: a command without it changes nothing (older launchers). The panel keys are
    // merged over the identity keys in effect, which always come from res/ambilight.json.
    // The saved file holds the panel section only once a panel command has set it
    // (GoveePanelSaved); before that, LoadEffective follows the package's panel values, so
    // a newer package's defaults still apply to an untouched install. Saved files written
    // by versions before 1.15.0 also carry esp32 / hyperhdr sections: those are accepted
    // and ignored, so an upgrade keeps the file valid.
    // Tizen-independent, so it is unit-tested in CI.
    sealed class OutputConfig
    {
        public GoveeSettings Govee { get; private set; } = new GoveeSettings();
        public List<string> Warnings { get; } = new List<string>();
        public OutputSource Source { get; private set; } = OutputSource.Package;

        // A panel section was parsed (from a set-outputs command or the saved file): the
        // panel values are the user's, and Save writes them back. Without it the panel
        // follows res/ambilight.json.
        public bool GoveePanelSaved { get; private set; }

        public static OutputConfig Load(string path)
        {
            if (!File.Exists(path))
            {
                var defaults = new OutputConfig();
                defaults.Warnings.Add($"{path} not found — using defaults (Govee off)");
                return defaults;
            }
            return Parse(File.ReadAllText(path));
        }

        // The settings to start with: res/ambilight.json (packagePath) with the saved panel
        // (savedPath, written by Save) over it if that file exists and is valid. The saved
        // file sets only the six panel keys (Source = Saved); the identity keys always come
        // from the package. A saved file that can't be read or is invalid is ignored and
        // reported as the first warning; the result is then res/ambilight.json alone.
        public static OutputConfig LoadEffective(string packagePath, string savedPath)
        {
            var package = Load(packagePath);
            if (!File.Exists(savedPath)) return package;

            string problem;
            try
            {
                string error = ParseStrict(File.ReadAllText(savedPath), true, package.Govee, false, out var saved);
                if (error == null) return saved;
                problem = $"saved outputs {savedPath} are invalid ({error})";
            }
            catch (Exception ex)
            {
                problem = $"saved outputs {savedPath} could not be read ({ex.Message})";
            }
            package.Warnings.Insert(0, $"{problem} — using {Path.GetFileName(packagePath)} from the package");
            return package;
        }

        public static OutputConfig Parse(string json)
        {
            var cfg = new OutputConfig();
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            }
            catch (JsonException ex)
            {
                cfg.Warnings.Add($"config is not valid JSON ({ex.Message}) — using defaults (Govee off)");
                return cfg;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    cfg.Warnings.Add("config root must be an object — using defaults (Govee off)");
                    return cfg;
                }

                if (root.TryGetProperty("govee", out var govee))
                    cfg.Govee = GoveeSettings.Parse(govee, cfg.Warnings);
            }
            return cfg;
        }

        // The "outputs" value of the set-outputs command (protocol/schemas/service/outputs.schema.json):
        //   {} or {"govee": {"enabled": bool, "brightness": int, "satBoost": number,
        //                    "subtitleFilter": bool, "zoneStart": int, "zoneFlip": bool}}
        // Returns null and the new settings (Source = Saved), or the errors, "; "-separated.
        // preserveGovee supplies the identity keys (and, without a govee section, the panel
        // values too); preservePanelSaved carries the saved flag over a section-less command.
        public static string ParseCommand(string json, GoveeSettings preserveGovee, bool preservePanelSaved, out OutputConfig cfg) =>
            ParseStrict(json, false, preserveGovee, preservePanelSaved, out cfg);

        // Strict parse (see the class comment). baseGovee is the settings the panel keys are
        // merged over (the package's for the saved file, the ones in effect for the command);
        // null means the defaults.
        private static string ParseStrict(string json, bool savedFile, GoveeSettings baseGovee, bool basePanelSaved, out OutputConfig cfg)
        {
            cfg = null;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(json ?? ""); }
            catch (JsonException ex) { return $"not valid JSON: {ex.Message}"; }

            var errors = new List<string>();
            var result = new OutputConfig { Source = OutputSource.Saved, GoveePanelSaved = basePanelSaved };
            result.Govee = (baseGovee ?? new GoveeSettings()).Copy();
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return "must be a JSON object with an optional \"govee\" section";
                if (savedFile) OnlyKeys(root, "", errors, "govee", "esp32", "hyperhdr");   // pre-1.15.0 sections: accepted, ignored
                else OnlyKeys(root, "", errors, "govee");

                if (root.TryGetProperty("govee", out var govee))
                {
                    if (govee.ValueKind != JsonValueKind.Object) errors.Add("govee must be an object");
                    else
                    {
                        OnlyKeys(govee, "govee.", errors, "enabled", "brightness", "satBoost", "subtitleFilter", "zoneStart", "zoneFlip");
                        var s = result.Govee;
                        s.Enabled = StrictBool(govee, "enabled", "govee", errors);
                        s.Brightness = StrictInt(govee, "brightness", "govee", 0, 100, errors);
                        s.SatBoost = StrictDouble(govee, "satBoost", "govee", 1.0, 3.0, errors);
                        s.SubtitleFilter = StrictBool(govee, "subtitleFilter", "govee", errors);
                        s.ZoneStart = StrictInt(govee, "zoneStart", "govee", 0, GoveeZoneMap.LayoutSegments - 1, errors);
                        s.ZoneFlip = StrictBool(govee, "zoneFlip", "govee", errors);
                        result.GoveePanelSaved = true;
                    }
                }
            }
            if (errors.Count > 0) return string.Join("; ", errors);
            cfg = result;
            return null;
        }

        // Writes the settings for LoadEffective (SettingsFile.WriteAtomic: never half a file).
        public void Save(string path) => SettingsFile.WriteAtomic(path, StatusJson.Build(WriteSaved));

        // The saved file: the panel section, and only once a panel command set it — an
        // untouched install writes an empty object and keeps following the package's panel
        // defaults. The identity keys are never saved: they are the package's.
        private void WriteSaved(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            if (GoveePanelSaved)
            {
                w.WriteStartObject("govee");
                WritePanel(w, Govee);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }

        private static void WritePanel(Utf8JsonWriter w, GoveeSettings s)
        {
            w.WriteBoolean("enabled", s.Enabled);
            w.WriteNumber("brightness", s.Brightness);
            w.WriteNumber("satBoost", s.SatBoost);
            w.WriteBoolean("subtitleFilter", s.SubtitleFilter);
            w.WriteNumber("zoneStart", s.ZoneStart);
            w.WriteBoolean("zoneFlip", s.ZoneFlip);
        }

        // The status "outputs" section: the settings in effect and where they came from.
        public void WriteJson(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteString("source", Source == OutputSource.Saved ? "saved" : "package");
            w.WriteStartObject("govee");
            WritePanel(w, Govee);
            w.WriteEndObject();
            w.WriteEndObject();
        }

        internal static bool GetBool(JsonElement obj, string name, bool fallback, string section, List<string> warnings)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return fallback;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            warnings.Add($"{section}.{name} must be true or false");
            return fallback;
        }

        internal static int GetInt(JsonElement obj, string name, int fallback, int min, int max, string section, List<string> warnings, ref bool valid)
        {
            if (!obj.TryGetProperty(name, out var v)) return fallback;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n >= min && n <= max) return n;
            warnings.Add(Invariant($"{section}.{name} must be an integer {min}..{max}"));
            valid = false;
            return fallback;
        }

        internal static double GetDouble(JsonElement obj, string name, double fallback, double min, double max, string section, List<string> warnings, ref bool valid)
        {
            if (!obj.TryGetProperty(name, out var v)) return fallback;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double n) && n >= min && n <= max) return n;
            warnings.Add(Invariant($"{section}.{name} must be a number {min}..{max}"));
            valid = false;
            return fallback;
        }

        internal static string GetString(JsonElement obj, string name, string fallback, string section, List<string> warnings, ref bool valid)
        {
            if (!obj.TryGetProperty(name, out var v)) return fallback;
            if (v.ValueKind == JsonValueKind.String) return v.GetString().Trim();
            warnings.Add($"{section}.{name} must be a string");
            valid = false;
            return fallback;
        }

        // ------------------------------------------------------------------ strict helpers

        private static void OnlyKeys(JsonElement obj, string prefix, List<string> errors, params string[] allowed)
        {
            foreach (var p in obj.EnumerateObject())
                if (Array.IndexOf(allowed, p.Name) < 0) errors.Add($"unknown key {prefix}{p.Name}");
        }

        private static bool StrictBool(JsonElement obj, string name, string section, List<string> errors)
        {
            if (!obj.TryGetProperty(name, out var v)) { errors.Add($"{section}.{name} is missing"); return false; }
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            errors.Add($"{section}.{name} must be true or false");
            return false;
        }

        private static int StrictInt(JsonElement obj, string name, string section, int min, int max, List<string> errors)
        {
            if (!obj.TryGetProperty(name, out var v)) { errors.Add($"{section}.{name} is missing"); return 0; }
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) && n >= min && n <= max) return n;
            errors.Add(Invariant($"{section}.{name} must be an integer {min}..{max}"));
            return 0;
        }

        private static double StrictDouble(JsonElement obj, string name, string section, double min, double max, List<string> errors)
        {
            if (!obj.TryGetProperty(name, out var v)) { errors.Add($"{section}.{name} is missing"); return 0; }
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double n) && n >= min && n <= max) return n;
            errors.Add(Invariant($"{section}.{name} must be a number {min}..{max}"));
            return 0;
        }
    }

    sealed class GoveeSettings
    {
        public bool Enabled { get; internal set; }
        // The lamp is found by the prefix of its advertised BLE name (a real
        // unit appends a suffix, e.g. "Govee_H6098_1A2B"). H6098 is Dalton's
        // confirmed model; the prefix is config because the reference project
        // does not list H6098 (see GOVEE_NOTES.md).
        public string NamePrefix { get; internal set; } = "Govee_H6098";
        // A BLE address ("AA:BB:CC:DD:EE:FF") pins the lamp and skips the scan.
        public string Address { get; internal set; } = "";
        // Master brightness sent once per connection, as a cap: the colour
        // frames themselves are not scaled.
        public int Brightness { get; internal set; } = 100;
        // Segments covered by the whole-strip colour mask. 14 is the H6097 /
        // H6099 family value from ha-govee-led-ble, NOT a verified H6098
        // parameter — it is config precisely so it can be corrected.
        public int SegmentCount { get; internal set; } = 14;

        // The BLE session type: "none" (plaintext frames, the v1.6.x path) or
        // "aes_rc4_psk" (the encrypted session the Govee Home app runs —
        // GoveeCrypto). Dalton's H6098 selects the encrypted session from its
        // advertisement and silently ignores plaintext centrals, so the baked
        // config names it explicitly; an unknown value is a config error,
        // never a silent plaintext fallback (see GOVEE_NOTES.md).
        public const string EncryptionNone = "none";
        public const string EncryptionAesRc4Psk = "aes_rc4_psk";
        public string Encryption { get; internal set; } = EncryptionNone;
        public bool UseEncryption => Encryption == EncryptionAesRc4Psk;

        // Per-segment zones (v1.8.0, GoveeZones.cs): the capture perimeter is
        // walked clockwise from the top-left corner (EdgeFrame), and
        // ZoneStart is the walk position of segment 0 — the default 11 is
        // the left side's bottom sample, i.e. segment 0 at the bottom-left
        // corner (front view) with the walk running clockwise from there.
        // ZoneFlip mirrors the walk (segment 0 at the mirrored corner,
        // running counter-clockwise) for a strip installed the other way
        // round. Both only take effect on the 14-segment layout; any other
        // SegmentCount keeps the whole-strip average.
        public int ZoneStart { get; internal set; } = 11;
        public bool ZoneFlip { get; internal set; }

        // Colour treatment (v1.14.2, GoveeColour.cs). SatBoost is the
        // push factor of the saturation transform ported from
        // theoryofchao/govee-tv-backlight-sync's Picture.finish():
        // the default 1.4 is the factor their averaging path runs;
        // their vivid path runs 1.8 / 2.6 after a per-pixel
        // strongest-hue selection our pre-averaged samples cannot
        // reproduce (see GoveeColour.cs). 1.0 is a true off (no
        // push, no dark-lift); below 1 pulls colours toward grey.
        public double SatBoost { get; internal set; } = GoveeColourFinish.DefaultBoost;
        // The subtitle filter (v1.14.2, GoveeColour.cs): hold the
        // bottom capture samples at their settled colour through a
        // subtitle flash (brief, near-white, in a dark scene) so
        // dialogue stops flashing the bottom of the strip. On by
        // default; false restores the raw samples exactly.
        public bool SubtitleFilter { get; internal set; } = true;

        public bool SameAs(GoveeSettings other) =>
            other != null && Enabled == other.Enabled && NamePrefix == other.NamePrefix
            && Address == other.Address && Brightness == other.Brightness && SegmentCount == other.SegmentCount
            && Encryption == other.Encryption && ZoneStart == other.ZoneStart && ZoneFlip == other.ZoneFlip
            && SatBoost == other.SatBoost && SubtitleFilter == other.SubtitleFilter;

        // Everything except the three live-appliable panel values (Brightness,
        // SatBoost, SubtitleFilter) is the same: a settings change that differs
        // only in those can be handed to a running output (UpdateLiveSettings)
        // instead of restarting its BLE session.
        public bool SameLiveAs(GoveeSettings other) =>
            other != null && Enabled == other.Enabled && NamePrefix == other.NamePrefix
            && Address == other.Address && SegmentCount == other.SegmentCount
            && Encryption == other.Encryption && ZoneStart == other.ZoneStart && ZoneFlip == other.ZoneFlip;

        internal GoveeSettings Copy() => new GoveeSettings
        {
            Enabled = Enabled,
            NamePrefix = NamePrefix,
            Address = Address,
            Brightness = Brightness,
            SegmentCount = SegmentCount,
            Encryption = Encryption,
            ZoneStart = ZoneStart,
            ZoneFlip = ZoneFlip,
            SatBoost = SatBoost,
            SubtitleFilter = SubtitleFilter,
        };

        // Lenient parse of res/ambilight.json's govee section.
        internal static GoveeSettings Parse(JsonElement obj, List<string> warnings)
        {
            var s = new GoveeSettings();
            if (obj.ValueKind != JsonValueKind.Object)
            {
                warnings.Add("govee must be an object — Govee output disabled");
                return s;
            }

            bool valid = true;
            bool enabled = OutputConfig.GetBool(obj, "enabled", false, "govee", warnings);
            s.NamePrefix = OutputConfig.GetString(obj, "namePrefix", s.NamePrefix, "govee", warnings, ref valid);
            s.Address = OutputConfig.GetString(obj, "address", s.Address, "govee", warnings, ref valid);
            s.Brightness = OutputConfig.GetInt(obj, "brightness", s.Brightness, 0, 100, "govee", warnings, ref valid);
            s.SegmentCount = OutputConfig.GetInt(obj, "segmentCount", s.SegmentCount, 1, GoveeProtocol.MaxSegmentsInColourMask, "govee", warnings, ref valid);
            s.ZoneStart = OutputConfig.GetInt(obj, "zoneStart", s.ZoneStart, 0, GoveeZoneMap.LayoutSegments - 1, "govee", warnings, ref valid);
            s.ZoneFlip = OutputConfig.GetBool(obj, "zoneFlip", false, "govee", warnings);
            s.SatBoost = OutputConfig.GetDouble(obj, "satBoost", s.SatBoost, 0.5, 3.0, "govee", warnings, ref valid);
            s.SubtitleFilter = OutputConfig.GetBool(obj, "subtitleFilter", true, "govee", warnings);
            string encryption = OutputConfig.GetString(obj, "encryption", "", "govee", warnings, ref valid);
            switch ((encryption ?? "").Trim().ToLowerInvariant())
            {
                case "":
                case EncryptionNone:
                    s.Encryption = EncryptionNone;
                    break;
                case EncryptionAesRc4Psk:
                    s.Encryption = EncryptionAesRc4Psk;
                    break;
                default:
                    warnings.Add($"govee.encryption \"{encryption}\" is not \"{EncryptionNone}\" or \"{EncryptionAesRc4Psk}\"");
                    valid = false;
                    break;
            }

            if (enabled && string.IsNullOrEmpty(s.Address) && string.IsNullOrEmpty(s.NamePrefix))
            {
                warnings.Add("govee.enabled is true but govee.address and govee.namePrefix are both empty");
                valid = false;
            }
            s.Enabled = enabled && valid;
            if (enabled && !valid) warnings.Add("Govee output disabled because of the errors above");
            return s;
        }
    }
}
