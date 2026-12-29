using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Tizen.Applications;
using static System.FormattableString;

namespace Service
{
    class App : ServiceApplication, ICommandTarget
    {
        private Discovery _discovery;
        // Swapped by ApplyOutputs (main thread), read by OnFrame (capture thread).
        private volatile GoveeBleOutput _govee;
        private OutputConfig _config;   // in effect; main thread only
        // Swapped by set-capture (main thread), read by the capture thread before every frame.
        private volatile CaptureSettings _captureSettings;
        private CaptureSources _capture;
        private System.Threading.Timer _resources;
        // Wall-clock gap detector for the resources timer: a gap means the process
        // was frozen while the TV slept (see WatchdogPolicy).
        private readonly WakeGapDetector _wakeGap = new WakeGapDetector();
        private ProcessStats.Sample _lastStats;
        private Dictionary<string, long> _lastThreads = new Dictionary<string, long>();
        // The software capture (TVs without the hardware one); loaded on its first run, capture thread only.
        private StatusPort _statusPort;
        private string _version;   // package version, null if it could not be read
        private static GCLatencyMode _initialGcLatency;

        // Events logged before any log host is known (startup: config, capture init) are
        // kept here and sent once discovery finds one, instead of being dropped.
        private const int MaxPendingLogs = 100;
        private readonly Queue<string> _pendingLogs = new Queue<string>();

        #region Logging

        // Event log: HTTP POST to port 9000 of every discovered host. Only tools/server.py
        // listens there (Dalton's Mac log receiver is one); requests to hosts that don't
        // fail silently. Since v1.15.0 discovery exists for this log feed alone — the
        // ESP32 light output that also used it is gone (see GOVEE_NOTES.md).
        private void SendLog(string eventName, string extra = null)
        {
            var json = $"{{\"event\":\"{eventName}\",\"app\":\"Service\",\"timestamp\":\"{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)}\"" +
                       (extra != null ? $",\"data\":{Escape(extra)}" : "") + "}";
            var hosts = _discovery?.Hosts;
            if (hosts == null || hosts.Length == 0)
            {
                lock (_pendingLogs)
                {
                    if (_pendingLogs.Count == MaxPendingLogs) _pendingLogs.Dequeue();
                    _pendingLogs.Enqueue(json);
                }
                return;
            }
            Post(hosts, json);
        }

        private void FlushPendingLogs(string[] hosts)
        {
            if (hosts.Length == 0) return;
            string[] pending;
            lock (_pendingLogs)
            {
                pending = _pendingLogs.ToArray();
                _pendingLogs.Clear();
            }
            foreach (var json in pending) Post(hosts, json);
        }

        // Only called once a host is known, so a TV with no ESP32 or tools/server.py on the
        // network never creates the HttpClient (nor loads System.Net.Http). NoInlining keeps
        // the HTTP types out of the callers.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static async void Post(string[] hosts, string json)
        {
            foreach (var host in hosts)
            {
                try
                {
                    using var content = new StringContent(json, Encoding.UTF8, "application/json");
                    await EventLogHttp.Client.PostAsync(Invariant($"http://{host}:{Config.HttpPort}"), content);
                }
                catch (Exception ex) { Console.Error.WriteLine($"[SendLog] {host}: {ex.Message}"); }
            }
        }

        // Created on first use, by the (thread-safe) type initializer.
        private static class EventLogHttp
        {
            public static readonly HttpClient Client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        }

        private static string Escape(string s)
        {
            return "\"" + s
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\n", "\\n")
                .Replace("\r", "\\r")
                .Replace("\t", "\\t")
                + "\"";
        }

        #endregion

        #region Lifecycle

        protected override void OnCreate()
        {
            base.OnCreate();
            _createdTickMs = Environment.TickCount64;
            _version = ReadVersion();

            // The launcher's saved outputs (set-outputs) if there are valid ones, otherwise
            // res/ambilight.json from the package.
            var config = OutputConfig.LoadEffective(Path.Combine(DirectoryInfo.Resource, Config.OutputConfigFile), SavedOutputsPath);
            // The delay saved with set-capture, otherwise this TV model's default.
            _captureSettings = CaptureSettings.Load(ReadModel(), SavedCapturePath);

            // Discovery always runs: it finds tools/server.py instances to send the event
            // log to (the Mac log receiver). It never blocks capture.
            _discovery = new Discovery(hosts =>
            {
                Console.WriteLine($"[Discovery] hosts={string.Join(",", hosts)}");
                FlushPendingLogs(hosts);
                SendLog("DiscoveryHosts", $"hosts={string.Join(",", hosts)}");
            });
            _discovery.Start();

            // Queued until a log host is known (see SendLog), so these aren't lost.
            SendLog("Runtime", Invariant($"version={_version ?? "unknown"} dotnet={Environment.Version} serverGc={GCSettings.IsServerGC} gcLatency={_initialGcLatency}->{GCSettings.LatencyMode} culture={CultureInfo.CurrentCulture.Name} heap={GC.GetTotalMemory(false)}"));
            ApplyOutputs(config);
            LogCaptureSettings(_captureSettings);

            // The launcher's status panel asks here whether capture and the outputs work, and
            // sends its commands (pause / resume / rediscover / set-outputs).
            _statusPort = StatusPort.TryStart(BuildStatusJson, this, (e, d) => SendLog(e, d));

            // The captures of the mode, each on its own thread; FrameArbiter picks whose frames reach
            // the outputs (CaptureSources). In auto the video plane joins only when the hardware
            // capture has no picture. First run after 2 s. Right after the TV boots the video
            // processor often isn't ready yet, so failures are retried quickly at first (1, 2, 3, 5,
            // 10 s), then every 30 s; a capture the TV lacks is not retried.
            var modeWarnings = new List<string>();
            var mode = CaptureSources.ReadMode(Path.Combine(DirectoryInfo.Resource, Config.OutputConfigFile), modeWarnings);
            foreach (var w in modeWarnings) SendLog("ConfigWarning", w);
            SendLog("CaptureBackend", $"mode={mode}");
            Action<string, string> log = (e, d) => SendLog(e, d);
            var sources = CaptureSources.ForMode(mode,
                new PpiSource((e, d) => SendLog(e, $"source={CaptureSources.Ppi} {d}"), () => _captureSettings.DelayMs),
                new VideoPlaneSource(DirectoryInfo.Resource, new CrashGuard(Path.Combine(DirectoryInfo.Data, Config.VideoPlaneGuardFile), _version),
                    null,
                    (e, d) => SendLog(e, $"source={CaptureSources.VideoPlane} {d}")),
                new ScreenSource(new CrashGuard(Path.Combine(DirectoryInfo.Data, Config.ScreenCaptureGuardFile), _version),
                    null,
                    (e, d) => SendLog(e, $"source={CaptureSources.Screen} {d}")));
            _capture = new CaptureSources(sources, OnFrame, log, 2000, new[] { 1_000, 2_000, 3_000, 5_000, 10_000, 30_000 });
            _capture.Start();

            // What the captures cost: memory and CPU of the whole process every 30 s.
            _lastStats = ProcessStats.Read();
            _lastThreads = ProcessStats.ReadThreads();
            _resources = new System.Threading.Timer(_ => LogResources(), null, 30_000, 30_000);

            // The wake watchdog: a recurring system alarm that relaunches this
            // service if standby killed it (see WatchdogPolicy).
            RegisterWatchdogAlarm();
        }

        private void LogResources()
        {
            // A wall-clock gap since the previous tick means the process was
            // frozen while the TV slept (the monotonic clock the stats below
            // use cannot see it). The health check decides what to repair.
            long gapMs = _wakeGap.Feed(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (gapMs > 0)
            {
                SendLog("WakeGap", Invariant($"gapMs={gapMs}"));
                WatchdogTick("wake-gap");
            }

            var now = ProcessStats.Read();
            var threads = ProcessStats.ReadThreads();
            double cpu = ProcessStats.CpuPercent(_lastStats, now);
            string busiest = ProcessStats.BusiestThreads(_lastThreads, threads, now.AtMs - _lastStats.AtMs);
            _lastStats = now;
            _lastThreads = threads;
            var capture = _capture;
            SendLog("Resources", Invariant($"rssKb={now.RssKb} cpu={(cpu < 0 ? "?" : cpu.ToString("0.0", CultureInfo.InvariantCulture))}% heap={GC.GetTotalMemory(false)} chosen={capture?.Chosen ?? "none"} videoPlane={(capture?.IsActive(CaptureSources.VideoPlane) == true ? "active" : "waiting")} threads=[{busiest}]"));
        }

        // The package version from tizen-manifest.xml / config.xml (synced from package.json
        // by scripts/sync-versions.mjs), via app_get_version — needs no privilege.
        private string ReadVersion()
        {
            try
            {
                string version = this.Version;
                if (!string.IsNullOrEmpty(version)) return version;
                SendLog("VersionUnknown", "app_get_version returned no version");
            }
            catch (Exception ex) { SendLog("VersionUnknown", ex.Message); }
            return null;
        }

        // The TV model code (e.g. QE65S90CATXXU), for the model's capture defaults; null if the
        // system info has none.
        private string ReadModel()
        {
            try
            {
                if (Tizen.System.Information.TryGetValue("http://tizen.org/system/model_name", out string model) && !string.IsNullOrEmpty(model))
                    return model;
                SendLog("ModelUnknown", "system info has no model_name");
            }
            catch (Exception ex) { SendLog("ModelUnknown", ex.Message); }
            return null;
        }

        // Reply for the launcher's status panel (StatusPort). Runs on the main thread.
        private string BuildStatusJson()
        {
            var govee = _govee;
            var capture = _capture;
            return StatusJson.Build(w => StatusJson.WriteService(w, _version, capture != null ? (Action<Utf8JsonWriter>)capture.WriteJson : null,
                govee != null ? (Action<Utf8JsonWriter>)govee.WriteStatus : null,
                _config, _captureSettings));
        }

        // The frames FrameArbiter lets through, one at a time, on a capture or timer thread; must
        // not block. The outputs can be swapped by set-outputs meanwhile (main thread), hence one
        // read of each field.
        private void OnFrame(EdgeFrame frame)
        {
            _govee?.Offer(frame);       // BLE: a mailbox, written on its own thread
        }

        #endregion

        #region Outputs

        // Where set-outputs saves the outputs; read at the next start (OutputConfig.LoadEffective).
        private string SavedOutputsPath => Path.Combine(DirectoryInfo.Data, Config.SavedOutputsFile);

        // Starts and stops the outputs to match next, without restarting the service: at
        // startup and for set-outputs, on the main thread. An output whose settings don't
        // change keeps running (and keeps its counters and connection).
        private void ApplyOutputs(OutputConfig next)
        {
            Action<string, string> log = (e, d) => SendLog(e, d);

            var oldGovee = _govee;
            if (next.Govee.Enabled && oldGovee != null && oldGovee.Settings.SameAs(next.Govee))
            {
                // Unchanged: the running output (and its session) is kept as it is.
            }
            else if (next.Govee.Enabled && oldGovee != null && oldGovee.Settings.SameLiveAs(next.Govee))
            {
                // Only live-appliable panel values changed (brightness / satBoost /
                // subtitleFilter): hand them to the running output — no reconnect.
                oldGovee.UpdateLiveSettings(next.Govee);
            }
            else
            {
                // Enabled, the zone layout or an identity key changed (or the output is
                // starting / stopping): (re)start the output. A restart drops and
                // reopens the BLE session, so the lamp reconnects over a few seconds.
                GoveeBleOutput started = null;
                if (next.Govee.Enabled)
                {
                    started = new GoveeBleOutput(next.Govee, log);
                    started.Start();
                }
                _govee = started;
                // Dispose can wait out a scan or a connect attempt, so not on the main thread:
                // the command's reply must not wait for it.
                if (oldGovee != null)
                {
                    Task.Run(() =>
                    {
                        try { oldGovee.Dispose(); }
                        catch (Exception ex) { SendLog("GoveeStopError", ex.Message); }
                    });
                }
            }

            _config = next;
            var govee = _govee;
            SendLog("Config", $"source={(next.Source == OutputSource.Saved ? "saved" : "package")} govee={(govee != null ? govee.Target : "off")}");
            foreach (var warning in next.Warnings) SendLog("ConfigWarning", warning);
        }

        // set-govee: the runtime mode of the running output. Modes are never saved; a
        // restart of the output (settings change, service restart) returns to ambilight.
        void ICommandTarget.SetGoveeMode(GoveeModeRequest mode)
        {
            var govee = _govee ?? throw new InvalidOperationException("the Govee output is off");
            govee.SetMode(mode);
            SendLog("GoveeMode", mode.Mode == GoveeMode.Manual ? $"mode=manual color={mode.ColorHex}" : $"mode={mode.Mode}");
        }

        OutputConfig ICommandTarget.Outputs => _config;

        // set-outputs: saved first, so ok:true means both applied and kept for the next start;
        // if saving fails, nothing changes.
        void ICommandTarget.SetOutputs(OutputConfig outputs)
        {
            outputs.Save(SavedOutputsPath);
            ApplyOutputs(outputs);
        }

        #endregion

        #region Capture settings

        // Where set-capture saves the delay; read at the next start (CaptureSettings.Load).
        private string SavedCapturePath => Path.Combine(DirectoryInfo.Data, Config.SavedCaptureFile);

        private void LogCaptureSettings(CaptureSettings s)
        {
            SendLog("CaptureSettings", Invariant($"model={s.Model ?? "unknown"} delay={s.DelayMs}ms source={s.Source.ToString().ToLowerInvariant()} default={s.DefaultDelayMs}ms"));
            foreach (var warning in s.Warnings) SendLog("ConfigWarning", warning);
        }

        // set-capture: saved first, so ok:true means both applied and kept for the next start;
        // if saving fails, nothing changes. The capture thread picks the delay up with its next
        // frame; a pause stays a pause.
        void ICommandTarget.SetCaptureDelay(int? delayMs)
        {
            var next = _captureSettings.WithDelay(delayMs);
            next.Save(SavedCapturePath);
            _captureSettings = next;
            LogCaptureSettings(next);
        }

        #endregion

        #region Watchdog (wake / rejoin)

        // This service's own appid (tizen-manifest.xml): the watchdog alarm's
        // AppControl targets it explicitly — the alarm API only accepts an
        // explicit app_control for a service application, and only because the
        // manifest declares a background category.
        private const string ServiceAppId = "fCAYP0k0uD.Service";
        private const string WatchdogCommand = "watchdog";
        // How long after a start "no chosen source yet" is still just starting.
        private const long CaptureSettleMs = 30_000;
        private long _createdTickMs;

        // Registers the recurring alarm that keeps this service alive across
        // standby (WatchdogPolicy has the reasoning). Alarms are held by the
        // system alarm manager, not by this process: they survive the process
        // being killed, but an install/update cancels them, so every start
        // re-registers — CancelAll first, so there is always exactly one.
        // Deliberately NOT cancelled in OnTerminate: a graceful termination is
        // exactly what the alarm exists to undo. (The one visible consequence:
        // the launcher's diagnostic "stop" is also undone, within one period.)
        // Fully guarded: if the alarm API refuses on this TV the service must
        // still start and run exactly as before — the failure is in the log.
        private void RegisterWatchdogAlarm()
        {
            try
            {
                AlarmManager.CancelAll();
                var control = new AppControl
                {
                    ApplicationId = ServiceAppId,
                    Operation = AppControlOperations.Default,
                };
                control.ExtraData.Add("command", WatchdogCommand);
                var alarm = AlarmManager.CreateAlarm(WatchdogPolicy.AlarmPeriodSec, WatchdogPolicy.AlarmPeriodSec, control);
                SendLog("WatchdogAlarm", Invariant($"registered id={alarm.AlarmId} period={WatchdogPolicy.AlarmPeriodSec}s"));
            }
            catch (Exception ex)
            {
                SendLog("WatchdogAlarmError", ex.Message);
            }
        }

        // The health check behind every watchdog tick (alarm delivery, or a
        // wake gap on the resources timer): repair only what is broken and
        // leave a healthy service — and a user's pause — exactly as it is
        // (WatchdogPolicy). Runs on the main thread for alarm deliveries and
        // on a timer thread for wake gaps; everything it touches (capture
        // Restart, the output's ReconnectNow, the log) is thread-safe.
        private void WatchdogTick(string source)
        {
            var did = new List<string>();
            var capture = _capture;
            bool settled = Environment.TickCount64 - _createdTickMs >= CaptureSettleMs;
            if (WatchdogPolicy.ShouldRestartCapture(capture != null, capture?.IsPaused ?? false, capture?.Chosen != null, settled))
            {
                capture.Restart();
                did.Add("capture-restart");
            }
            var govee = _govee;
            if (WatchdogPolicy.ShouldReconnectGovee(govee != null, govee?.IsConnected ?? false))
            {
                govee.ReconnectNow();
                did.Add("govee-reconnect");
            }
            SendLog("WatchdogTick", $"source={source} {(did.Count == 0 ? "healthy" : string.Join("+", did))}");
        }

        #endregion

        #region Commands and app control

        // Launcher commands (StatusPort → ServiceCommands), on the main thread.
        void ICommandTarget.Pause() => (_capture ?? throw new InvalidOperationException("capture is not set up")).Pause();
        void ICommandTarget.Resume() => (_capture ?? throw new InvalidOperationException("capture is not set up")).Restart();
        void ICommandTarget.Rediscover() => (_discovery ?? throw new InvalidOperationException("discovery is not running")).TriggerNow();

        protected override void OnAppControlReceived(AppControlReceivedEventArgs e)
        {
            base.OnAppControlReceived(e);
            string command = "unknown";
            try { if (e.ReceivedAppControl.ExtraData.TryGet("command", out string c)) command = c; } catch { }

            if (command == "stop") { _resources?.Dispose(); _capture?.Dispose(); Exit(); }
            else if (command == WatchdogCommand) WatchdogTick("alarm");
            else if (command == "start")
            {
                // The service is already running (it starts with the TV, or this launch just
                // created it). Refresh everything instead of waiting for scheduled retries:
                // probe for log hosts, reconnect the Govee output, and
                // re-initialise capture so it re-reads the hardware condition. Also ends a pause.
                _discovery?.TriggerNow();
                _govee?.ReconnectNow();
                _capture?.Restart();
            }
        }

        protected override void OnTerminate()
        {
            _resources?.Dispose();
            _capture?.Dispose();
            _statusPort?.Dispose();
            _govee?.Dispose();
            _discovery?.Dispose();
            base.OnTerminate();
        }

        static void Main(string[] args)
        {
            // Blocking instead of background (concurrent) full GCs: no background GC thread and
            // no extra memory while one runs; the heap is tiny, so the pauses don't matter.
            // Set here rather than in Service.csproj: Tizen's dotnet-launcher starts the runtime
            // itself and does not read Service.runtimeconfig.json (docs/ARCHITECTURE.md, Memory).
            _initialGcLatency = GCSettings.LatencyMode;
            GCSettings.LatencyMode = GCLatencyMode.Batch;
            new App().Run(args);
        }

        #endregion
    }
}
