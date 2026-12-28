using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Tizen.Network.Bluetooth;
using static System.FormattableString;

namespace Service
{
    // Streams frames to a Govee TV backlight over Bluetooth LE, directly from
    // the TV (no camera, bridge or phone in the path).
    //
    // Threading (v1.10.0): three threads, one job each.
    //   * The worker owns the session lifecycle — scan, connect, handshake —
    //     and the planner side of the colour path: Offer() only swaps the
    //     newest frame into a one-slot mailbox and never blocks, and the
    //     worker turns each taken frame into a desired strip state
    //     (GoveeDesiredState) published to the writer. It never waits on a
    //     GATT write.
    //   * The writer owns every steady-state GATT write (power, brightness,
    //     colour, heartbeat). It re-plans from the newest desired state as
    //     each write slot frees, with a bounded number of writes in flight,
    //     so planning can never be blocked by the stack — see WriterLoop.
    //   * The watchdog (GoveeWatchdog.cs) watches for lamp traffic and
    //     forces the teardown + reconnect if a live session shows none.
    // Until v1.9.0 the worker also wrote, waiting for each write task to
    // complete before issuing the next; a zone tick's writes therefore
    // drained serially (waits, pacing from completion, mailbox
    // turnaround) and the strip trailed the picture by up to a tick.
    // That wait was the lag the writer thread exists to remove.
    // GOVEE_NOTES.md has the story.
    //
    // Colour mapping: on the 14-segment layout (the H6098's, confirmed on
    // hardware 2026-12-28) the output sends per-segment zones — since
    // v1.14.0 as PAINT frames (0x15 sub-op 4: four segments' exact colours
    // per frame, paged — a repaint is always 4 writes; GoveeZones.cs's
    // GoveePaintPlanner and GoveeProtocol.PaintPage). Since v1.14.1 a
    // repaint is emitted as a COMPLETE SET — all pages, in order, from
    // one latched snapshot, whenever any segment moved past tolerance —
    // where v1.14.0's page-level delta emitted partial sets and the
    // later sessions degenerated (see the planner's comment and
    // GOVEE_NOTES v1.14.1). v1.8.0–v1.13.0 sent one masked static-colour
    // frame per group of segments sharing a colour instead; that planner
    // (GoveeZonePlanner) stays in the tree as the documented fallback if
    // the lamp rejects paint. Any other segment count keeps the first-cut
    // mapping: one frame per EdgeFrame with the average of all edge
    // samples and a mask covering every configured segment. Since v1.13.0
    // both paths plan from the newest frame's EXACT colours, and colour
    // writes are rate-capped (GoveeColourCap, GoveeWriter.cs — since
    // v1.14.0 in repaint bursts: up to 4 colour writes per 100 ms slot):
    // the v1.12.0 easer that chased each target on a 25 ms tick is out of
    // the send path — its in-between stream flooded this lamp into
    // smeared, dim mud while settled colours displayed perfectly. See
    // GOVEE_NOTES.md.
    //
    // Colour treatment (v1.14.2, GoveeColour.cs): each frame is treated
    // once, on the worker, before planning — the subtitle filter holds
    // the bottom capture samples through subtitle flashes, and the
    // saturation finish (ported from theoryofchao's Picture.finish())
    // pushes colours away from grey and lifts dark ones. Both act on
    // the plan INPUT at capture rate; the send path's timing, the
    // planners and the cap are untouched.
    sealed class GoveeBleOutput : IDisposable
    {
        private const int ConnectTimeoutMs = 10000;
        private const int ScanTimeoutMs = 10000;
        private const int MaxBackoffMs = 5000;
        // Encrypted-session pacing, from govee-ble-local's const.py: the app
        // waits 6 s for the session-key reply and 1 s for the confirm (a
        // missing confirm is not fatal); the lamp retransmits its handshake
        // replies for ~1.2 s, filtered for 2 s; the heartbeat goes out every
        // 2 s because the firmware drops a link with no write for ~10 s.
        private const int HandshakeTimeoutMs = 6000;
        private const int HandshakeConfirmTimeoutMs = 1000;
        private const int EchoFilterWindowMs = 2000;
        private const int HeartbeatIntervalMs = 2000;
        private const int ModePublishMs = 400;   // v1.15.0: mode-state republish cadence (manual hold / calibration steps)
        private const int MaxQueuedNotifications = 64;
        // Liveness (v1.7.1, see GoveeWatchdog.cs): no GATT wait is unbounded.
        // A CONNECT-TIME write that has not completed by WriteTimeoutMs is
        // a failed write (the exception routes through Drop/reconnect, the
        // abandoned task belongs to a client being torn down anyway); a
        // STEADY-STATE write past AbandonBoundMs is abandoned in place
        // (since v1.11.0; the two bounds were one until v1.12.1 split
        // them — see the comments on both constants below); and an
        // independent watchdog thread, checked every second, tears a
        // session with no lamp traffic down loudly. While connected, a
        // GoveeStatus line is logged every 30 s so a stall is visible in
        // the log timeline, not only in the thread list.
        //
        // The bound was 6 s in v1.8.1, doubled from 3 s as a measured
        // experiment: v1.7.1/v1.8.0 dropped about one write a minute at
        // the 3 s bound, and it was never known whether those writes
        // were lost or merely late. The v1.8.1 retest falsified the
        // "merely late" hypothesis — across the whole session the
        // GoveeSlowWrite telemetry logged ZERO completions in the 1–6 s
        // window before a write finally failed at the 6 s bound. On
        // this stack a write completes in milliseconds or never; there
        // is no late-completion population to wait for. So since
        // v1.8.2 the bound is 1.5 s: far above any observed healthy
        // completion (the 1 s slow-write threshold has still never
        // logged a completion), so false positives are not a realistic
        // risk, and a doomed write now freezes the session for 1.5 s
        // instead of 3 s (v1.8.0) or 6 s (v1.8.1 — Dalton felt that one
        // as "terrible lag": the worker sat blocked the full 6 s while
        // no colour frames flowed). The telemetry stays at its 1 s
        // threshold, so with the 1.5 s bound it would also catch any
        // 1–1.5 s completion if one ever existed.
        //
        // From v1.10.0 to v1.12.0 the bound did double duty: it was the
        // blocking-wait deadline for the connect-time synchronous writes
        // (subscribe, handshake — a session that cannot be ESTABLISHED is
        // still fatal there) and the writer's ABANDON bound for
        // steady-state writes. v1.12.1 splits the two (AbandonBoundMs
        // below): WriteTimeoutMs keeps the connect-time semantics here,
        // unchanged.
        //
        // v1.11.0 — the abandon. Through v1.10.1 a steady-state write
        // outstanding past this bound was declared wedged and the
        // SESSION was dropped for it (the writer signalled, the worker
        // tore down, ~1.5 s frozen + ~2 s reconnect + re-handshake).
        // A full night's logs across every build (2026-12-28) measured
        // what the wedge actually is: per-write roulette on this stack.
        // Drops per build — v1.7.1: 5, v1.8.0: 3, v1.8.1: 3, v1.8.2: 1,
        // v1.9.0: 2, v1.10.0: 6, v1.10.1: 4 in 44 s — and every one is
        // the same event, a single colour write not completing within
        // the bound, at a rate that tracks the WRITE count (~1 per
        // 300–900 writes) through every scheduling change: overlapped
        // (v1.10.0), serial (v1.10.1), paced, unpaced, 1.5 s bound,
        // 6 s bound. Writes that complete do so in ~3 ms (v1.10.0's
        // telemetry), and the lamp keeps acking around a wedged write
        // (ack ages stay in the tens of ms mid-session) — the lamp only
        // drops the link when traffic STOPS entirely for ~10 s. Every
        // reconnect of the encrypted era was self-inflicted.
        //
        // So a wedged steady-state write is now ABANDONED, not avenged:
        // the writer's reap frees its slot, logs GoveeWriteAbandoned,
        // rolls its planner commit back to unknown (the next pass
        // resends those segments) and carries on — a wedge costs one
        // missed frame-group. The session is judged only by the lamp:
        // the traffic watchdog (no notification and no write completion
        // for 10 s) and the connection-state event end it, plus the
        // abandon cluster guard (GoveeAbandonGuard) for the queue-jam
        // signature the watchdog would catch more slowly.
        private const int WriteTimeoutMs = 1500;
        // The steady-state ABANDON bound (v1.12.1): a writer write
        // outstanding past this is reaped — freed, rolled back, logged
        // (GoveeWriteAbandoned), resent next pass. It was WriteTimeoutMs
        // (1500 ms) through v1.12.0, a figure inherited from the drop
        // era, when the same constant also timed the wait before a
        // reconnect and caution was warranted. Under the abandon design
        // the bound IS the stale window: a wedged write's segment group
        // holds its last colour until the reap fires. The v1.12.0 TV
        // test measured what that costs — interpolation's constant
        // write stream drew 26 abandons in ~2 min of sweeping, and
        // frame-sampled video showed the strip trailing the screen by
        // a variable ~0 to ~1.5 s, worst early in fast motion: on a
        // gradient rotating a full rainbow in ~2.5 s, a group held the
        // full 1.5 s displays a colour ~216° wrong, groups taking
        // turns in the penalty box. Dalton: "Horrible. Literally so
        // off sync."
        //
        // 200 ms against the measured latency distribution (v1.10.0–
        // v1.12.0 telemetry): healthy writes complete at a 3–8 ms mean
        // with a typical interval max of 24–80 ms, so the bound sits
        // ~25–60× the mean — a write silent at 200 ms is not slow, it
        // is wedged. The one outlier on record (a single 352 ms
        // completion in v1.12.0's busiest early window) does not argue
        // for a larger bound: 300 ms would still falsely abandon it
        // while charging every true wedge 50% more stale time, and
        // covering it (~400 ms) would double the stale window to save
        // one redundant resend. The asymmetry decides — a false
        // abandon costs almost nothing (the late completion is
        // swallowed by design since v1.11.0, and the rollback resends
        // the CURRENT working colour, which by reap time is what the
        // lamp should show anyway), while a true wedge's cost is
        // exactly the stale window this bound sets. At 200 ms a
        // wedged group is stale for ~200 ms + one reap cadence
        // (~25 ms mid-glide, ≤100 ms settled) instead of ~1.5 s.
        private const int AbandonBoundMs = 200;
        private const int SlowWriteLogMs = 1000;
        private const int WatchdogIntervalMs = 1000;
        private const int StatusLogIntervalMs = 30000;
        // The writer's in-flight budget: at most this many GATT write
        // tasks outstanding at once. v1.10.0 shipped 4, on the reasoning
        // that a typical zone tick plans 3–6 groups and 4 would put a
        // whole tick in the stack's hands at once. The TV test falsified
        // the assumption that made 4 safe (see TryIssue): overlapped
        // WriteValueAsync calls on the same characteristic interfere on
        // this stack — the v1.10.0 session wedged five colour writes in
        // its first ~70 s (drops at 02:36:40/51/55 and 02:37:31/49 CST,
        // each healed by a ~2 s reconnect), against the serial builds'
        // ~1 wedge/min. Since v1.10.1 the budget is 1: a write is always
        // the only one outstanding for the characteristic, so writes
        // cannot overlap. The throughput cost is provably nil —
        // v1.10.0's telemetry measured the real distribution
        // (writeAvgMs=3; max 192 ms in the busiest window, 24/48 ms
        // after), so with the 25 ms pacing floor a serial writer still
        // issues ~35 writes/s, far above the zone planner's needs; the
        // speed the overlap was bought for was never needed. The budget
        // still bounds the blast radius of a wedge: at most 1 task is
        // ever outstanding, the writer issues nothing more until it
        // completes or is abandoned, so tasks cannot accumulate — and
        // since v1.11.0 the wedge's cost is the abandon itself (one
        // missed frame-group), not a teardown.
        private const int MaxWritesInFlight = 1;
        // How often the writer wakes to reap completions, run the
        // abandon reap and notice a due heartbeat / full refresh when
        // nothing else woke it first. Bounds the abandon delay
        // to AbandonBoundMs + ~this.
        private const int WriterReapMs = 100;
        // Zone cadence and write pacing. v1.8.0 paced zone updates to a
        // 200 ms tick (5 Hz) and rationed writes behind a >16/channel
        // delta tolerance; on the TV that read as the strip trailing
        // and stepping behind a moving picture (v1.8.2 log: ~1.3–1.7
        // zone frames/s during a sweeping-colour test video). v1.9.0
        // removed the tick and dropped the tolerance to 5: every offered
        // capture frame (~7 Hz) is planned, the mailbox keeping only the
        // newest, so coalescing is latest-only and nothing stale is ever
        // queued. The delta tolerance lives in GoveeZones.cs (5 since
        // v1.9.0). The write stall proved load-independent across all
        // three write profiles (sustained ~7.5 writes/s in v1.7.1,
        // sparse delta-only in v1.8.0, paced in v1.8.2 — ~1 stall/min
        // each), so writes are no longer rationed for stability; they
        // are spent on smoothness, and the abandon bound + watchdog above
        // remain the stall safety net.
        //
        // Writes are still spaced at least WritePacingMs apart — a
        // floor, not a ration — but since v1.10.0 it is measured between
        // ISSUE times on the writer thread (the old code measured from
        // the previous write's completion, which only made sense when
        // the same thread waited for both). 25 ms ≈ one BLE connection
        // interval on TV stacks, a 40 writes/s cap: above a fast sweep's
        // legitimate demand (~20–40 writes/s at 3–6 groups × ~7 plans/s),
        // so pacing does not throttle real sweeps, and a pathological
        // 14-singleton plan spreads over ≥350 ms while newer states
        // coalesce in the mailbox — the plan rate self-throttles instead
        // of queueing stale colours.
        //
        // v1.12.0 set the interpolation tick to this same 25 ms and the
        // writer planned from the easer's working colours. v1.13.0
        // takes the easer OUT of the send path (see GOVEE_NOTES): the
        // writer plans from the newest desired state's exact colours
        // again, and colour writes pass through a harder gate than this
        // floor — GoveeColourCap's repaint bursts (up to 4 colour
        // writes per 100 ms slot, GoveeWriter.cs; the burst form is
        // v1.14.0's, the per-write slot was v1.13.0's). This 25 ms
        // floor still spaces ALL writes (heartbeats and one-shots
        // included; they are exempt from the cap, not from pacing).
        private const int WritePacingMs = 25;

        // Swapped by UpdateLiveSettings (main thread) with a settings snapshot whose
        // live-appliable values changed; read as a snapshot wherever it is used.
        private volatile GoveeSettings _settings;
        private readonly Action<string, string> _log;
        // Live one-shots queued by UpdateLiveSettings (a brightness change): the writer
        // drains them ahead of its session one-shots, with the abandoned-write retry.
        private readonly ConcurrentQueue<(byte[] Plain, string Kind)> _liveOneShots = new ConcurrentQueue<(byte[] Plain, string Kind)>();
        // The runtime mode (v1.15.0): GoveeMode.Ambilight follows the capture feed;
        // Manual holds one exact colour; Calibration runs GoveeCalibration. Runtime
        // only — never saved; a new output starts in Ambilight.
        private volatile string _mode = GoveeMode.Ambilight;
        private byte _manualR, _manualG, _manualB;   // written before _mode flips to Manual
        private long _modeStartTicks;                // when the current mode began (calibration steps)
        private long _nextModePublishTicks;          // worker-owned: next mode-state publish
        private int _lastH = Config.TargetCaptureW;  // geometry of the newest offered frame,
        private int _lastV = Config.TargetCaptureH;  // for the calibration pattern's walk
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly AutoResetEvent _writerWake = new AutoResetEvent(false);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly GoveeWatchdog _watchdog = new GoveeWatchdog();
        private readonly GoveeStateMailbox _desired = new GoveeStateMailbox();
        // The subtitle filter (v1.14.2): worker-owned like the rest of
        // the publish path (PublishDesired is its only caller).
        private readonly GoveeSubtitleFilter _subtitleFilter = new GoveeSubtitleFilter();
        private readonly GoveeWriteStats _writeStats = new GoveeWriteStats();
        private readonly object _teardownLock = new object();
        private readonly bool _zonesEnabled;
        private Thread _worker;
        private Thread _writerThread;
        private Thread _watchdogThread;

        private EdgeFrame _pending;                 // mailbox, swapped atomically
        private BluetoothGattClient _client;        // owned by the worker thread
        private BluetoothGattCharacteristic _write; // resolved after each connect
        private BluetoothGattCharacteristic _read;  // ditto; notifications counted from it
        private WriterSession _writerSession;       // the live session the writer writes for (Volatile access)
        private string _writeFailure;               // first writer-reported failure (Interlocked/Volatile access)
        private volatile string _dropReason;        // set by the connection-state event
        private volatile string _foundAddress;      // scan result (worker + scan event)
        private volatile string _foundName;
        private volatile string _deviceAddress;     // address of the current/last connection
        private volatile string _deviceName;
        private long _nextConnectTicks;
        // Encrypted-session state (aes_rc4_psk only; all null/false on the
        // plaintext path). _cipher is written by the worker thread at
        // handshake time and read by the notification handler and the
        // writer — always via Volatile. (FrameCipher is safe for
        // concurrent use: its RC4 schedule is cloned per call.) The queue
        // + signal exist only so Connect() can await handshake replies;
        // after the handshake the handler decrypts and drains acks itself.
        private GoveeCrypto.FrameCipher _cipher;
        private volatile bool _handshakePending;
        private readonly Queue<byte[]> _rxQueue = new Queue<byte[]>();
        private readonly object _rxLock = new object();
        private readonly ManualResetEventSlim _rxSignal = new ManualResetEventSlim(false);
        private HashSet<string> _handshakeEchoes;   // raw wire hex of the handshake frames
        private long _echoFilterUntilTicks;
        private long _lastNotificationTicks;        // last lamp reply (handler thread writes)
        private long _nextStatusLogTicks;           // worker-owned
        // Zone mapping (v1.8.0): built by the worker from the first frame
        // with the layout geometry. The planner itself is per-session and
        // lives in the WriterSession — the writer is its only user now.
        private int[] _zoneMap;
        private long _publishGeneration;            // worker-owned (whole-strip publish counter)
        private int _scanErrorLogged;               // scan handler logs at most once per scan
        private int _backoffMs = 1000;
        private int _consecutiveFailures;           // reset by the first successful colour write
        private long _framesSent;
        private long _colourCapped;                 // colour groups the rate cap turned away (v1.13.0; writer increments, the status line drains)
        private long _writeErrors;
        private long _notifications;
        private volatile string _lastError;
        private long _stateSinceMs;                 // epoch ms of the last connection-state change (see MarkStateChanged)

        public GoveeBleOutput(GoveeSettings settings, Action<string, string> log)
        {
            _settings = settings;
            _log = log;
            _zonesEnabled = settings.SegmentCount == GoveeZoneMap.LayoutSegments;
        }

        // Per-segment zones in use: the segment count, or 0 when the output
        // sends the whole-strip average (any non-14 segment count).
        public int Zones => _zonesEnabled ? _settings.SegmentCount : 0;

        public GoveeSettings Settings => _settings;

        public bool IsConnected => Volatile.Read(ref _client) != null && _write != null && _dropReason == null;

        public string Target =>
            !string.IsNullOrEmpty(_settings.Address) ? _settings.Address :
            !string.IsNullOrEmpty(_settings.NamePrefix) ? $"{_settings.NamePrefix}*" : "(unset)";

        // Status panel section. "connected" means the GATT connection is open
        // and the write characteristic was resolved; framesSent counts colour
        // frames the writer has handed to the stack.
        public void WriteStatus(Utf8JsonWriter w)
        {
            w.WriteStartObject();
            w.WriteBoolean("enabled", true);
            w.WriteString("target", Target);
            w.WriteString("deviceName", _deviceName);
            w.WriteString("deviceAddress", _deviceAddress);
            w.WriteBoolean("connected", IsConnected);
            w.WriteString("session", _settings.UseEncryption ? GoveeSettings.EncryptionAesRc4Psk : GoveeSettings.EncryptionNone);
            w.WriteNumber("zones", Zones);
            w.WriteNumber("stateSince", Interlocked.Read(ref _stateSinceMs));
            w.WriteNumber("framesSent", Interlocked.Read(ref _framesSent));
            w.WriteNumber("writeErrors", Interlocked.Read(ref _writeErrors));
            w.WriteNumber("notifications", Interlocked.Read(ref _notifications));
            w.WriteString("lastError", _lastError);
            string mode = _mode;
            w.WriteString("mode", mode);
            if (mode == GoveeMode.Manual)
                w.WriteString("manualColor", $"#{_manualR:X2}{_manualG:X2}{_manualB:X2}");
            else
                w.WriteString("manualColor", (string)null);
            w.WriteEndObject();
        }

        public void Start()
        {
            // The output enters its (searching) state now; until the first
            // transition the app measures the state's age from here.
            MarkStateChanged();
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "Govee BLE sender" };
            _worker.Start();
            _writerThread = new Thread(WriterLoop) { IsBackground = true, Name = "Govee BLE writer" };
            _writerThread.Start();
            _watchdogThread = new Thread(WatchdogLoop) { IsBackground = true, Name = "Govee watchdog" };
            _watchdogThread.Start();
        }

        // An EdgeFrame for the lamp. Never blocks: the newest frame wins.
        public void Offer(EdgeFrame frame)
        {
            _lastH = frame.H;
            _lastV = frame.V;
            Interlocked.Exchange(ref _pending, frame);
            _wake.Set();
        }

        // The live-appliable half of a settings change (v1.15.0): brightness, satBoost
        // and subtitleFilter only (App.ApplyOutputs checks SameLiveAs first). The new
        // snapshot is swapped in at once — the colour path reads it on its next frame —
        // and a brightness change is queued as a one-shot for the live session, so the
        // lamp's brightness moves without a reconnect. Safe on the main thread.
        public void UpdateLiveSettings(GoveeSettings next)
        {
            var old = _settings;
            _settings = next;
            if (old == null || old.Brightness != next.Brightness)
                _liveOneShots.Enqueue((GoveeProtocol.Brightness(next.Brightness), "brightness"));
            _log("GoveeSettings", Invariant($"live brightness={next.Brightness} satBoost={next.SatBoost.ToString("0.0", CultureInfo.InvariantCulture)} subtitleFilter={next.SubtitleFilter}"));
            _writerWake.Set();
        }

        // Switch the runtime mode (v1.15.0, set-govee). Manual and calibration states
        // are published by the worker on its wake cadence until the mode returns to
        // ambilight, when the capture feed takes over again with its next frame.
        public void SetMode(GoveeModeRequest request)
        {
            if (request.Mode == GoveeMode.Manual)
            {
                _manualR = request.R;
                _manualG = request.G;
                _manualB = request.B;
            }
            _modeStartTicks = Environment.TickCount64;
            _nextModePublishTicks = 0;
            _mode = request.Mode;
            _wake.Set();
        }

        public string Mode => _mode;

        // Skip the current backoff and try to connect right away (e.g. user pressed Start).
        public void ReconnectNow()
        {
            Interlocked.Exchange(ref _nextConnectTicks, 0);
            _wake.Set();
        }

        public void Dispose()
        {
            _cts.Cancel();
            _wake.Set();
            _writerWake.Set();
            // The writer stops issuing at once; its in-flight tasks belong
            // to a client being torn down, and their completions check the
            // session before touching anything (see OnWriteCompleted).
            EndSession();
            // A scan can run for ScanTimeoutMs; give the worker time to leave it
            // cleanly before the client is closed from here.
            _worker?.Join(ScanTimeoutMs + ConnectTimeoutMs + 1000);
            _writerThread?.Join(2000);
            _watchdogThread?.Join(2000);
            CloseClient();
        }

        // The watchdog: an independent thread, because the thing it guards
        // against is the worker itself being stuck. Once a second it asks the
        // (pure, unit-tested) GoveeWatchdog whether a live session has made
        // no progress for the stall threshold; on a trip it records the error
        // and forces the same teardown + reconnect the worker's own error
        // paths use, so the session self-heals and the stall is in the log
        // (GoveeWatchdog event) instead of being inferable only from silence.
        private void WatchdogLoop()
        {
            var token = _cts.Token;
            while (!token.IsCancellationRequested)
            {
                if (token.WaitHandle.WaitOne(WatchdogIntervalMs)) break;   // cancelled
                try
                {
                    if (Volatile.Read(ref _client) == null) continue;
                    if (!_watchdog.Evaluate(Environment.TickCount64, out long stallMs, out string kind)) continue;
                    // Since v1.11.0 this is the session's only traffic
                    // judge: progress means a notification from the lamp
                    // or a completed write (the only two things Record is
                    // ever called for), so a trip means the lamp has gone
                    // silent — not that one write wedged, which the
                    // writer now abandons on its own.
                    string reason = Invariant($"no lamp traffic for {stallMs} ms (last progress: {kind})");
                    _lastError = reason;
                    _log("GoveeWatchdog", Invariant($"{reason}; frames={Interlocked.Read(ref _framesSent)} notifications={Interlocked.Read(ref _notifications)} — forcing teardown and reconnect"));
                    Drop(reason);
                }
                catch (Exception ex)
                {
                    try { _log("GoveeWatchdog", Invariant($"watchdog check failed: {ex.Message}")); } catch { }
                }
            }
        }

        private void WorkerLoop()
        {
            var token = _cts.Token;
            var wakeOrStop = new[] { _wake, token.WaitHandle };
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (_client == null)
                    {
                        long wait = Interlocked.Read(ref _nextConnectTicks) - Environment.TickCount64;
                        if (wait > 0) { WaitHandle.WaitAny(wakeOrStop, (int)Math.Min(wait, 1000)); continue; }
                        Connect();
                        continue;
                    }

                    WaitHandle.WaitAny(wakeOrStop, 500);
                    if (token.IsCancellationRequested) break;

                    string reason = _dropReason;
                    if (reason != null) { Drop(reason); continue; }

                    // A steady-state write failed ACTIVELY (faulted,
                    // returned false) or the abandon cluster guard
                    // declared a queue jam — the writer detects, the
                    // worker tears down. A single wedged write is not
                    // here: since v1.11.0 the writer abandons those
                    // itself and the session carries on.
                    string writeFailure = Volatile.Read(ref _writeFailure);
                    if (writeFailure != null) { Drop(writeFailure); continue; }

                    // Periodic liveness line while connected: a future stall
                    // shows up as this line stopping, with the last-ack age
                    // already large in the final one. Since v1.10.0 it also
                    // carries the interval's write-latency measurement
                    // (writes completed / mean / max, drained from
                    // GoveeWriteStats): the per-write latency the serial
                    // path never let us observe directly. Since v1.11.0 it
                    // also carries the interval's ABANDONED writes — the
                    // count that replaces the drop count as the wedge
                    // metric, now that a wedge costs a frame-group rather
                    // than the session. Since v1.13.0 it also carries the
                    // interval's rate-cap deferrals (capped=): drain
                    // passes that found a colour group ready to send but
                    // the cap's slot closed — the cap's fingerprint, read
                    // against writes= (it replaces v1.12.0's interp=,
                    // whose stream no longer exists). Since v1.14.1 it
                    // also carries the interval's paint SETS (sets=):
                    // complete repaints the planner latched — read
                    // against writes=, a clean interval sits near
                    // sets×4 writes on the 14-segment layout.
                    long statusNow = Environment.TickCount64;
                    if (statusNow >= _nextStatusLogTicks)
                    {
                        _nextStatusLogTicks = statusNow + StatusLogIntervalMs;
                        long lastNotification = Interlocked.Read(ref _lastNotificationTicks);
                        _writeStats.Drain(out long writeCount, out long writeAvgMs, out long writeMaxMs, out long abandons);
                        long sets = _writeStats.DrainSets();
                        long capped = Interlocked.Exchange(ref _colourCapped, 0);
                        _log("GoveeStatus", Invariant($"frames={Interlocked.Read(ref _framesSent)} notifications={Interlocked.Read(ref _notifications)} lastAckAgeMs={(lastNotification == 0 ? -1 : statusNow - lastNotification)} writes={writeCount} writeAvgMs={writeAvgMs} writeMaxMs={writeMaxMs} abandons={abandons} capped={capped} sets={sets} session={(_settings.UseEncryption ? GoveeSettings.EncryptionAesRc4Psk : GoveeSettings.EncryptionNone)}"));
                    }

                    // In a runtime mode (v1.15.0) the worker publishes the mode's
                    // state on a cadence instead of the capture feed: manual holds
                    // its colour, calibration steps its pattern. Returning to
                    // ambilight hands control back to the feed with its next frame.
                    if (_mode != GoveeMode.Ambilight)
                    {
                        if (statusNow >= _nextModePublishTicks)
                        {
                            _nextModePublishTicks = statusNow + ModePublishMs;
                            PublishModeState(statusNow);
                        }
                        continue;
                    }

                    // Every offered frame becomes the newest desired state
                    // for the writer (v1.10.0). The EdgeFrame mailbox holds
                    // only the newest frame and the state mailbox only the
                    // newest state, so publishing here is latest-only
                    // coalescing at both hops: the writer plans from this
                    // state, never from a queue of stale ones.
                    var next = Interlocked.Exchange(ref _pending, null);
                    if (next == null) continue;
                    PublishDesired(next);
                }
                catch (Exception ex)
                {
                    // After Dispose() the client is closed under us — just leave.
                    if (token.IsCancellationRequested) break;
                    if (_client != null)
                    {
                        Interlocked.Increment(ref _writeErrors);
                        Drop(ex.Message);
                    }
                    else ScheduleReconnect(ex.Message);
                }
            }
        }

        // The worker's half of the colour path: turn one captured frame
        // into the desired strip state and hand it to the writer. On the
        // 14-segment layout that is the per-segment target colours (the
        // writer's planner diffs them); any other geometry publishes the
        // whole-strip average with a fresh generation, preserving the
        // fallback's resend-per-publish behaviour.
        // The worker's mode-state publisher (v1.15.0): manual publishes its exact
        // colour (no subtitle filter, no saturation finish — a picked colour stays
        // the picked colour); calibration publishes the current step's walk-space
        // frame through the production zone map, so the segments that light are
        // the mapping the feed itself uses. Without zones, both fall back to the
        // whole-strip state.
        private void PublishModeState(long nowTicks)
        {
            var settings = _settings;
            if (_mode == GoveeMode.Manual)
            {
                PublishUniform(_manualR, _manualG, _manualB, settings);
                return;
            }
            int step = GoveeCalibration.StepAt(nowTicks, _modeStartTicks);
            var (r, g, b) = GoveeCalibration.StepColour(step);
            if (_zonesEnabled)
            {
                int h = _lastH, v = _lastV;
                var map = GoveeZoneMap.BuildMap(settings.SegmentCount, h, v, settings.ZoneStart, settings.ZoneFlip);
                if (map != null)
                {
                    var colours = GoveeZoneMap.SegmentColours(GoveeCalibration.FrameRgb(h, v, step), map);
                    _desired.Publish(GoveeDesiredState.ForSegments(colours));
                    _writerWake.Set();
                    return;
                }
            }
            _desired.Publish(GoveeDesiredState.ForStrip(r, g, b, Interlocked.Increment(ref _publishGeneration)));
            _writerWake.Set();
        }

        private void PublishUniform(byte r, byte g, byte b, GoveeSettings settings)
        {
            if (_zonesEnabled)
            {
                var colours = new byte[settings.SegmentCount * 3];
                for (int i = 0; i < colours.Length; i += 3)
                {
                    colours[i] = r;
                    colours[i + 1] = g;
                    colours[i + 2] = b;
                }
                _desired.Publish(GoveeDesiredState.ForSegments(colours));
            }
            else
            {
                _desired.Publish(GoveeDesiredState.ForStrip(r, g, b, Interlocked.Increment(ref _publishGeneration)));
            }
            _writerWake.Set();
        }

        private void PublishDesired(EdgeFrame frame)
        {
            // One settings snapshot for the whole publish: a live swap
            // (UpdateLiveSettings) applies from the next frame, never half-way
            // through this one.
            var settings = _settings;
            // Colour treatment (v1.14.2, GoveeColour.cs) works on a
            // private copy of the frame: the frame itself may be
            // shared with the other outputs, and the treatment is
            // this output's alone. The subtitle filter runs first,
            // on raw picture values (its thresholds are calibrated
            // on them; the boost would move them); the saturation
            // finish is applied per colour below, on whichever
            // colours the planning path consumes — so zones and the
            // whole-strip fallback are treated identically, and the
            // session-start reset (which averages the published
            // targets) inherits the treated colours.
            var rgb = (byte[])frame.Rgb.Clone();
            if (settings.SubtitleFilter)
                _subtitleFilter.Apply(rgb, frame.H, frame.V, Environment.TickCount64);

            if (_zonesEnabled && rgb.Length == GoveeZoneMap.LayoutSegments * 3)
            {
                var map = _zoneMap ??= GoveeZoneMap.BuildMap(
                    settings.SegmentCount, frame.H, frame.V, settings.ZoneStart, settings.ZoneFlip);
                if (map != null)
                {
                    var colours = GoveeZoneMap.SegmentColours(rgb, map);
                    GoveeColourFinish.ApplyToAll(colours, settings.SatBoost);
                    _desired.Publish(GoveeDesiredState.ForSegments(colours));
                    _writerWake.Set();
                    return;
                }
            }

            long r = 0, g = 0, b = 0;
            int samples = rgb.Length / 3;
            if (samples == 0) return;
            for (int i = 0; i < rgb.Length; i += 3)
            {
                r += rgb[i];
                g += rgb[i + 1];
                b += rgb[i + 2];
            }
            var average = new[] { (byte)(r / samples), (byte)(g / samples), (byte)(b / samples) };
            GoveeColourFinish.Apply(average, 0, settings.SatBoost);
            _desired.Publish(GoveeDesiredState.ForStrip(
                average[0], average[1], average[2],
                Interlocked.Increment(ref _publishGeneration)));
            _writerWake.Set();
        }

        // ----------------------------------------------------------------
        // The writer (v1.10.0)
        //
        // A WriterSession is everything one connection's steady-state
        // writing needs, created fresh by Connect() and discarded whole at
        // teardown: the GATT endpoints, the session cipher, a NEW zone
        // planner (so "planner reset on (re)connect" is the object's
        // lifetime, not a method — the writer's committed state can never
        // leak into a new session), the in-flight tracker, and the
        // queue of session one-shots (power, brightness) that open the
        // session.
        // The output publishes the live session with a Volatile write;
        // every write completion captures its session and checks it is
        // still the live one before touching shared state, so a task
        // abandoned by a teardown finishes — whenever the stack gets
        // round to it — into a no-op.
        private sealed class WriterSession
        {
            public readonly BluetoothGattClient Client;
            public readonly BluetoothGattCharacteristic WriteChar;
            public readonly GoveeCrypto.FrameCipher Cipher;   // null: plaintext session
            public readonly GoveeZonePlanner Planner;          // null: whole-strip output (or paint zones)
            // The paint planner (v1.14.0): the zone planner a zones
            // session actually plans with — paint pages instead of
            // masked groups. Exactly one of Planner / PaintPlanner is
            // non-null in a zones session (BeginSession chooses);
            // both are null in a whole-strip session. The commit /
            // uncommit call sites consult whichever is live, and the
            // masked Planner path remains as the documented fallback
            // (GoveeZones.cs).
            public readonly GoveePaintPlanner PaintPlanner;    // null: masked zones or whole-strip output
            public readonly GoveeWriteTracker Tracker = new GoveeWriteTracker(MaxWritesInFlight);
            // The abandon cluster guard (v1.11.0), per session like the
            // tracker and planner: a fresh session starts with a clean
            // run of consecutive abandons.
            public readonly GoveeAbandonGuard AbandonGuard = new GoveeAbandonGuard();
            // Filled by Connect() BEFORE the session is published; only
            // the writer dequeues afterwards, so it needs no lock.
            public readonly Queue<(byte[] Plain, string Kind)> OneShots = new Queue<(byte[] Plain, string Kind)>();
            // A one-shot whose write was abandoned (v1.11.0): re-issued
            // ahead of the queue and of colour, because a lost power or
            // brightness frame breaks the session invisibly where a lost
            // colour frame self-corrects. A single slot suffices: with
            // MaxWritesInFlight = 1 at most one write is outstanding, so
            // at most one one-shot can be awaiting retry, and it is
            // re-issued before any other one-shot can begin.
            public byte[] RetryPlain;                          // writer-owned; null: none pending
            public string RetryKind;                           // writer-owned
            public GoveeDesiredState Current;                  // writer-owned: newest state taken
            public long NextHeartbeatTicks;                    // writer-owned
            public long LastIssueTicks;                        // writer-owned (pacing)
            // The colour-rate cap (v1.13.0), per session like the
            // planner: a fresh session's gate starts open, so its first
            // colour write is immediate.
            public readonly GoveeColourCap ColourCap = new GoveeColourCap();
            // A colour write was planned and ready at the last colour
            // step but has not been sent (the cap's gate was closed, or
            // the pass ended behind an in-flight write): WriterWaitMs
            // wakes the writer for the slot instead of the reap cadence
            // when no burst is open. Cleared when a plan finds the lamp
            // already current.
            public bool ColourOwed;                            // writer-owned
            // Whole-strip paint bookkeeping (v1.11.0 semantics, restored
            // in v1.13.0 when the easer came out of the path): the
            // generation of the newest state the writer has painted.
            // A state whose generation differs gets painted, exactly;
            // an abandoned paint unmarks it (back to -1) so the current
            // state repaints.
            public long LastStripGeneration = -1;              // writer-owned

            public WriterSession(BluetoothGattClient client, BluetoothGattCharacteristic writeChar,
                GoveeCrypto.FrameCipher cipher, GoveeZonePlanner planner, GoveePaintPlanner paintPlanner)
            {
                Client = client;
                WriteChar = writeChar;
                Cipher = cipher;
                Planner = planner;
                PaintPlanner = paintPlanner;
            }
        }

        // Opens the writer's side of a freshly handshaken connection:
        // power + brightness become the session's first one-shot writes
        // (ahead of any colour), the heartbeat schedule starts, and the
        // writer is woken. Called by Connect() on the worker thread.
        private void BeginSession(BluetoothGattClient client, BluetoothGattCharacteristic writeChar)
        {
            // Zones plan with PAINT since v1.14.0 (the paint planner);
            // the masked planner argument is null — reverting to
            // masked groups if the lamp rejects paint is constructing
            // the GoveeZonePlanner here instead (NextColourWrite keys
            // off whichever planner the session carries).
            var session = new WriterSession(client, writeChar, Volatile.Read(ref _cipher),
                null,
                _zonesEnabled
                    ? new GoveePaintPlanner(_settings.SegmentCount, GoveePaintPlanner.ColourTolerance, GoveePaintPlanner.FullRefreshMs)
                    : null);
            session.OneShots.Enqueue((GoveeProtocol.Power(true), "power"));
            session.OneShots.Enqueue((GoveeProtocol.Brightness(_settings.Brightness), "brightness"));
            session.NextHeartbeatTicks = Environment.TickCount64 + HeartbeatIntervalMs;
            Volatile.Write(ref _writeFailure, null);
            Volatile.Write(ref _writerSession, session);
            _writerWake.Set();
        }

        // Closes the writer's side: the writer stops issuing at once (its
        // loop checks the live session before every step), any desired
        // state from the dying session is dropped, and in-flight tasks
        // become stale — their completions will find a different (or no)
        // live session and swallow themselves.
        private void EndSession()
        {
            Volatile.Write(ref _writerSession, null);
            _desired.Clear();
            _writerWake.Set();
        }

        // How a write-path failure reaches the worker, which owns every
        // teardown: the first failure wins, is counted once, and wakes
        // the worker to Drop. Later failures in the same episode find
        // the field already set and are the same news.
        private void SignalWriteFailure(string reason)
        {
            if (Interlocked.CompareExchange(ref _writeFailure, reason, null) == null)
            {
                Interlocked.Increment(ref _writeErrors);
                _wake.Set();
            }
        }

        private void WriterLoop()
        {
            var token = _cts.Token;
            var waits = new WaitHandle[] { _writerWake, token.WaitHandle };
            int waitMs = WriterReapMs;
            while (!token.IsCancellationRequested)
            {
                var session = Volatile.Read(ref _writerSession);
                // Woken by: a published state, a write completion, a
                // session change — or the wait, whose length the last
                // drain pass set (WriterWaitMs): the reap cadence at
                // rest, the colour cap's next slot while a colour write
                // is owed (v1.13.0).
                WaitHandle.WaitAny(waits, session == null ? 200 : waitMs);
                if (token.IsCancellationRequested) break;
                session = Volatile.Read(ref _writerSession);
                if (session == null) { waitMs = WriterReapMs; continue; }
                try { WriterDrain(session); }
                catch (Exception ex) { SignalWriteFailure(ex.Message); }
                waitMs = WriterWaitMs(session);
            }
        }

        // How long the writer may sleep after a drain pass (writer
        // thread only). While a colour write is owed and the rate cap's
        // next slot opens before the reap cadence, the slot is the
        // deadline — sleep until it, so the write issues on its slot
        // rather than up to a cadence late; otherwise the reap cadence
        // bounds how late the abandon reap, a due heartbeat and a due
        // full refresh can be noticed when nothing else stirs. Mid-
        // burst (v1.14.0) the slot is not the deadline — the burst is
        // already open and its remaining writes are driven by write
        // completions, which wake the writer themselves — so the reap
        // cadence is the backstop, as at rest.
        private int WriterWaitMs(WriterSession session)
        {
            if (session.ColourOwed && !session.ColourCap.InBurst)
            {
                long remain = session.ColourCap.NextSlotTicks - Environment.TickCount64;
                if (remain < 5) return 5;
                if (remain < WriterReapMs) return (int)remain;
            }
            return WriterReapMs;
        }

        // Issues everything currently issuable for the session, then
        // returns. The order within a pass is the session's priorities:
        // abandoned writes are reaped before anything new is sent (see
        // HandleAbandoned); the newest desired state is taken; a due
        // heartbeat goes before colour (it must never queue behind a
        // colour drain — the lamp drops a link with no write for ~10 s,
        // and with completions at ~3 ms on average (v1.10.0's measured
        // distribution) a heartbeat waits at most for the one in-flight
        // write, three orders of magnitude inside that patience); an
        // abandoned one-shot is retried, then the session's remaining
        // one-shots precede colour; then ONE colour group is planned
        // and issued, and the pass loops to plan the next group from
        // whatever is newest by then. That re-plan per group is the
        // point of the restructure: no group on the wire is ever older
        // than the plan that produced the previous group plus one write.
        //
        // Since v1.13.0 the plan input is the newest desired state's
        // EXACT colours again — the v1.12.0 easer is out of the send
        // path (see GOVEE_NOTES) — and a colour write issues only when
        // the rate cap allows (GoveeColourCap). v1.13.0's cap was one
        // write per 100 ms slot; since v1.14.0 the cap works in
        // repaint bursts (up to MaxBurst colour writes per slot),
        // because the zone path's unit of work is now a PAINT page
        // and a repaint is a fixed 4 of them: a burst carries a whole
        // repaint, the pages re-planned between writes (in v1.14.0
        // from whatever state was newest; since v1.14.1 from the
        // repaint's latched set — see below). A plan that comes back
        // empty ends the burst early (EndBurst): the repaint is done,
        // and its leftover room does not leak into the next one.
        //
        // v1.14.1 changes what "the next page" means: the paint
        // planner latches a repaint as a SET (see GoveePaintPlanner),
        // so the per-pass re-plan returns the set's remaining pages
        // from its snapshot — the newest state is judged at set
        // boundaries, not between a set's pages, and a set that finds
        // the burst spent mid-way resumes at the next slot with the
        // SAME pages, so a repaint's page sequence is never mixed
        // with a newer picture's. (An abandon mid-set aborts it: the
        // next plan is a fresh complete set, never a resumption.)
        // Two orderings in the pass below serve the same discipline:
        // the session-start paint reset — one masked whole-strip
        // frame, issued after the one-shots and before the first set;
        // the planner emits no pages until it is recorded — and the
        // heartbeat's mid-set deferral: a beat falling due while a
        // set is being emitted waits for the set boundary, unless it
        // is a full interval overdue, in which case the link's ~10 s
        // patience outranks the set.
        //
        // Nothing here waits for a write to complete. When the in-flight
        // budget is exhausted the pass simply ends; the next completion
        // (or the reap cadence, if the outstanding write is abandoned)
        // runs it again.
        private void WriterDrain(WriterSession session)
        {
            while (!_cts.IsCancellationRequested && ReferenceEquals(Volatile.Read(ref _writerSession), session))
            {
                long now = Environment.TickCount64;

                // The reap: a write outstanding past the abandon bound
                // is disposed of before anything new is sent (see
                // HandleAbandoned) — freed, rolled back, logged, and
                // the session carries on. Only a cluster of abandons
                // ends the pass (and the session) here.
                while (session.Tracker.TryAbandon(now, AbandonBoundMs, out var abandoned))
                {
                    if (HandleAbandoned(session, abandoned, now)) return;
                }

                var fresh = _desired.Take();
                if (fresh != null)
                {
                    // The state IS the plan input (v1.13.0): the colour
                    // step below plans from its exact colours. (v1.12.0
                    // aimed an easer here instead; the easer is out of
                    // the send path — see WriterDrain's header.)
                    session.Current = fresh;
                }

                if (session.Cipher != null && now >= session.NextHeartbeatTicks)
                {
                    // Mid-set deferral (v1.14.1): while a paint set is
                    // being emitted, its pages go out uninterrupted —
                    // a heartbeat that falls due waits for the set
                    // boundary. A beat a full interval overdue is
                    // served anyway: the link's ~10 s patience
                    // outranks any set, and a set is four writes.
                    bool setInProgress = session.PaintPlanner != null && session.PaintPlanner.SetInProgress;
                    if (!setInProgress || now - session.NextHeartbeatTicks >= HeartbeatIntervalMs)
                    {
                        if (!TryIssue(session, GoveeProtocol.Heartbeat(), "heartbeat")) return;
                        session.NextHeartbeatTicks = Environment.TickCount64 + HeartbeatIntervalMs;
                        continue;
                    }
                }

                // An abandoned one-shot is retried ahead of the queue
                // and of colour: a lost power/brightness frame breaks
                // the session invisibly, where a lost colour frame
                // self-corrects on the next plan.
                if (session.RetryPlain != null)
                {
                    byte[] retryPlain = session.RetryPlain;
                    string retryKind = session.RetryKind;
                    if (!TryIssue(session, retryPlain, retryKind, retryPlain: retryPlain)) return;
                    session.RetryPlain = null;
                    session.RetryKind = null;
                    continue;
                }

                // A live brightness change (v1.15.0, UpdateLiveSettings) goes out
                // ahead of the session's remaining one-shots and of colour, with
                // the same abandoned-write retry as a session one-shot.
                if (_liveOneShots.TryDequeue(out var live))
                {
                    if (!TryIssue(session, live.Plain, live.Kind, retryPlain: live.Plain)) return;
                    continue;
                }

                if (session.OneShots.Count > 0)
                {
                    var (plain, kind) = session.OneShots.Peek();
                    if (!TryIssue(session, plain, kind, retryPlain: plain)) return;
                    session.OneShots.Dequeue();
                    continue;
                }

                // The session-start paint reset (v1.14.1): before the
                // session's first paint set, one masked whole-strip
                // frame carrying the current state's average colour,
                // so the lamp's segment state starts the session from
                // the masked path and any page-sequence state a
                // previous session left behind is superseded by a
                // frame outside the page protocol (see
                // GoveePaintPlanner's reset contract — its Plan emits
                // nothing until this is recorded, so the ordering is
                // enforced by the planner, not by this step's place in
                // the pass). A session one-shot in kind: ahead of
                // colour, exempt from the rate cap, and retried via
                // its plain frame if the stack abandons it (the retry
                // step above re-issues it; the commit below is the
                // house optimistic commit-at-issue, so the books stay
                // the lamp's truth once the retry lands). Committed
                // as a uniform paint — the frame tells every segment
                // the average colour, which is exactly what
                // CommitUniform records.
                if (session.PaintPlanner != null && session.PaintPlanner.ResetOwed
                    && session.Current != null && session.Current.IsZones)
                {
                    var targets = session.Current.SegmentTargets;
                    long sumR = 0, sumG = 0, sumB = 0;
                    int segments = targets.Length / 3;
                    for (int i = 0; i < targets.Length; i += 3)
                    {
                        sumR += targets[i];
                        sumG += targets[i + 1];
                        sumB += targets[i + 2];
                    }
                    byte avgR = (byte)(sumR / segments), avgG = (byte)(sumG / segments), avgB = (byte)(sumB / segments);
                    var reset = GoveeProtocol.StaticColour(avgR, avgG, avgB, GoveeProtocol.AllSegmentsMask(_settings.SegmentCount));
                    if (!TryIssue(session, reset, "colour", retryPlain: reset)) return;
                    session.PaintPlanner.CommitUniform(avgR, avgG, avgB);
                    Interlocked.Increment(ref _framesSent);
                    continue;
                }

                var step = NextColourWrite(session, now);
                if (step == null)
                {
                    // The lamp is current: the repaint is over, so the
                    // cap's burst closes with it (v1.14.0) — its room
                    // does not carry into the next repaint.
                    session.ColourCap.EndBurst();
                    session.ColourOwed = false;
                    return;
                }
                session.ColourOwed = true;
                // The rate cap (v1.13.0; repaint bursts since
                // v1.14.0): the write issues only while the gate is
                // open — mid-burst, or on an arrived slot. A closed
                // gate ends the pass WITHOUT consuming anything — the
                // write is re-planned at the next slot from the newest
                // state, never queued — and the deferral is counted
                // for the status line.
                if (!session.ColourCap.IsOpen(now))
                {
                    Interlocked.Increment(ref _colourCapped);
                    return;
                }
                var write = step.Value;
                if (!TryIssue(session, write.Plain, "colour", write.Mask, write.Generation)) return;
                session.ColourCap.Consume(Environment.TickCount64);
                // Committed at issue, not at completion: the planner's
                // record is "what the lamp was last told". If the write
                // is later ABANDONED, the reap rolls this commit back
                // (Uncommit / unmarked generation) and the write is
                // resent — the optimistic commit never persists into a
                // state the lamp isn't in. If the write FAULTS instead,
                // the session is torn down and the planner discarded
                // with it. The 5 s full refresh bounds the one remaining
                // gap, a frame the stack accepts but the lamp drops.
                if (write.StripPaint)
                {
                    session.LastStripGeneration = write.Generation;
                    // The paint handed the lamp this colour on EVERY
                    // segment (its mask is all-segments), so a zone
                    // planner in the same session records the same —
                    // its books stay the lamp's truth.
                    session.Planner?.Commit(write.Mask, write.R, write.G, write.B);
                    session.PaintPlanner?.CommitUniform(write.R, write.G, write.B);
                }
                else if (write.Page >= 0)
                {
                    session.PaintPlanner.Commit(write.Page, write.PageRgb);
                }
                else if (session.Planner != null) session.Planner.Commit(write.Mask, write.R, write.G, write.B);
                Interlocked.Increment(ref _framesSent);
            }
        }

        // Disposes of one abandoned write (v1.11.0). The stack never
        // completed it within the abandon bound; the reap has already
        // freed its slot, and the task is never awaited again — if the
        // stack ever does finish it, the completion finds no tracker
        // entry and swallows itself (see OnWriteCompleted). What remains
        // here is undoing the write's optimistic effects and keeping the
        // books:
        //   * it is logged (GoveeWriteAbandoned) and counted in the
        //     interval stats — the log line, not a reconnect, is now
        //     where a wedge shows up;
        //   * a colour write's commit is rolled back: zones segments go
        //     back to unknown so the next plan resends them (with the
        //     newest desired state's exact colour, v1.13.0); a
        //     whole-strip paint's generation is unmarked so the current
        //     state repaints;
        //   * a one-shot (power/brightness) is re-queued for retry —
        //     losing one would leave the lamp off or dim all session;
        //   * a heartbeat needs nothing: the next beat is due on its
        //     own 2 s schedule regardless (NextHeartbeatTicks was set
        //     at issue), and wedging beats are the cluster guard's and
        //     the traffic watchdog's business, below;
        //   * the cluster guard counts it: consecutive abandons with
        //     no completion between them are a jammed stack, and only
        //     then is the session dropped — the Drop/reconnect the
        //     wedge used to cause on its own.
        // Returns true when the guard fired and the pass must stop.
        private bool HandleAbandoned(WriterSession session, GoveeAbandonedWrite abandoned, long now)
        {
            _writeStats.RecordAbandon();
            bool jam = session.AbandonGuard.RecordAbandon(now, out int consecutive, out int windowCount);
            _log("GoveeWriteAbandoned", Invariant($"kind={abandoned.Kind} outstandingMs={abandoned.OutstandingMs} consecutive={consecutive} windowAbandons={windowCount}"));
            if (abandoned.RetryPlain != null)
            {
                session.RetryPlain = abandoned.RetryPlain;
                session.RetryKind = abandoned.Kind;
            }
            else if (abandoned.Kind == "colour")
            {
                // The descriptor's generation discriminates (see
                // NextColourWrite): a zone write carries -1, a strip
                // paint carries the generation of the state it painted.
                if (abandoned.Generation < 0)
                {
                    // Zones: the carried segments go back to unknown,
                    // so the next plan resends them — with the newest
                    // desired state's exact colour (v1.13.0), not the
                    // colour the abandoned write carried: by the time a
                    // wedge is reaped the picture has moved on, and the
                    // resend takes the strip to where it should be now.
                    // For a paint write (v1.14.0) the mask is the page's
                    // segment mask, so the whole page resends; for a
                    // masked group it is the group's. Whichever planner
                    // the session carries keeps the books.
                    session.Planner?.Uncommit(abandoned.Mask);
                    session.PaintPlanner?.Uncommit(abandoned.Mask);
                }
                else if (session.LastStripGeneration == abandoned.Generation)
                {
                    // Strip: unmark the painted generation; the current
                    // state repaints next pass. (A zone planner in the
                    // same session also recorded the paint — its mask
                    // is all-segments — so its segments go back to
                    // unknown with it.)
                    session.LastStripGeneration = -1;
                    session.Planner?.Uncommit(abandoned.Mask);
                    session.PaintPlanner?.Uncommit(abandoned.Mask);
                }
            }
            if (!jam) return false;
            SignalWriteFailure(Invariant($"Govee write queue jam: {consecutive} consecutive writes abandoned without a completion (last kind {abandoned.Kind}; {windowCount} abandons in the last {GoveeAbandonGuard.WindowMs / 1000} s) — the stack is not completing writes"));
            return true;
        }

        // One colour write the writer is about to issue, fully formed:
        // the frame bytes, the rollback descriptor the tracker records
        // for it (Mask / Generation — see GoveeAbandonedWrite), and the
        // bookkeeping the commit at issue time needs. Three shapes:
        //   * a PAINT page (zones, v1.14.0): Page >= 0 and PageRgb is
        //     the page's segment bytes; Mask is the page's segment
        //     mask; the commit goes to the paint planner per page.
        //   * a masked GROUP (zones, the pre-v1.14.0 fallback): Page
        //     is -1, Generation is -1, and R/G/B + Mask describe the
        //     group the masked planner formed.
        //   * a whole-strip PAINT (the fallback path — the name is
        //     older than the paint frame and means "paint the strip
        //     one colour"): StripPaint is set and Generation is the
        //     painted state's generation.
        private struct ColourWrite
        {
            public byte[] Plain;
            public ulong Mask;
            public long Generation;
            public bool StripPaint;
            public int Page;
            public byte[] PageRgb;
            public byte R, G, B;
        }

        // The next colour write for the session's current desired
        // state, or null when the lamp is already showing it.
        // Zones: the live planner's first unit of work, planned from
        // the state's EXACT per-segment colours — a paint page when
        // the session carries the paint planner (v1.14.0), a masked
        // group when it carries the masked one. For a masked group
        // the rest are re-planned after this one is issued (see
        // WriterDrain); for a paint page the rest are the latched
        // SET's remaining pages, returned by the next Plan from the
        // set's snapshot (v1.14.1 — the state is re-judged only once
        // the set completes). A Plan that latches a set is counted
        // here (the status line's sets=). Paint pages are
        // planned from the segment array as GoveeZoneMap produced it:
        // capture points already translated into strip order, so page
        // p covers strip segments 4p..4p+3 exactly as the frame layout
        // expects (the split test verifies the partition on hardware).
        // Whole-strip: the state's colour, painted on every fresh
        // publish — a generation the writer has not painted yet gets
        // painted, exactly; a state already painted does not repaint
        // until a newer one lands. That is the fallback's historic
        // resend-per-publish rule (v1.11.0), restored in v1.13.0 when
        // the easer came out of the path; the rate cap, not a tolerance
        // gate, is what now keeps the strip path's send rate at the
        // lamp's measured pace.
        private ColourWrite? NextColourWrite(WriterSession session, long nowTicks)
        {
            var current = session.Current;
            if (current == null) return null;
            if (current.IsZones)
            {
                if (session.PaintPlanner != null)
                {
                    var pages = session.PaintPlanner.Plan(current.SegmentTargets, nowTicks);
                    if (session.PaintPlanner.TakeSetStarted()) _writeStats.RecordSet();
                    if (pages.Length == 0) return null;
                    var (page, rgb) = pages[0];
                    return new ColourWrite
                    {
                        Plain = GoveeProtocol.PaintPage(page, rgb),
                        Mask = session.PaintPlanner.PageMask(page),
                        Generation = -1,
                        StripPaint = false,
                        Page = page,
                        PageRgb = rgb,
                    };
                }
                var planner = session.Planner;
                if (planner == null) return null;
                var groups = planner.Plan(current.SegmentTargets, nowTicks);
                if (groups.Length == 0) return null;
                var group = groups[0];
                return new ColourWrite
                {
                    Plain = GoveeProtocol.StaticColour(group.R, group.G, group.B, group.Mask),
                    Mask = group.Mask,
                    Generation = -1,
                    StripPaint = false,
                    Page = -1,
                    R = group.R, G = group.G, B = group.B,
                };
            }
            if (current.Generation == session.LastStripGeneration) return null;
            ulong allMask = GoveeProtocol.AllSegmentsMask(_settings.SegmentCount);
            return new ColourWrite
            {
                Plain = GoveeProtocol.StaticColour(current.R, current.G, current.B, allMask),
                Mask = allMask,
                Generation = current.Generation,
                StripPaint = true,
                Page = -1,
                R = current.R, G = current.G, B = current.B,
            };
        }

        // Hands one frame to the stack WITHOUT waiting for it: reserves
        // a budget slot, applies the pacing floor, encrypts, sets the
        // characteristic value and starts the write task, whose
        // completion is observed asynchronously (OnWriteCompleted).
        // Returns false when the budget is exhausted — the caller ends
        // its pass and the next completion (or abandon) re-runs it. A
        // synchronous failure to even start the write is signalled as a
        // write failure (the worker will Drop) and also returns false.
        //
        // commitMask / commitGeneration / retryPlain are the write's
        // rollback descriptor (see GoveeAbandonedWrite): what the reap
        // needs to undo this write's optimistic commit if the stack
        // never completes it. Colour writes pass their unit's segment
        // mask and the generation NextColourWrite assigned (-1 for a
        // zone write — a paint page or a masked group — the painted
        // state's generation for a strip paint); one-shots pass their
        // own plain frame as the retry; heartbeats pass nothing
        // (the next beat is the retry).
        //
        // The characteristic's Value is set immediately before the
        // WriteValueAsync call that consumes it; the Tizen API takes the
        // characteristic (not a byte array), so the value must be read
        // by the stack during the call. v1.10.0 assumed each call
        // snapshots the value it is handed and ran up to 4 writes
        // concurrently; the TV test answered otherwise — overlapped
        // writes on this characteristic interfere and some never
        // complete (five wedged colour writes in the v1.10.0 session's
        // first ~70 s). Since v1.10.1 MaxWritesInFlight = 1: a write is
        // always the only one in flight, so the snapshot question never
        // arises and no write can be stranded by a sibling.
        private bool TryIssue(WriterSession session, byte[] plain, string kind,
            ulong commitMask = 0, long commitGeneration = -1, byte[] retryPlain = null)
        {
            long now = Environment.TickCount64;
            long id = session.Tracker.Begin(kind, now, commitMask, commitGeneration, retryPlain);
            if (id < 0) return false;
            // The pacing floor, between issue times, on the writer
            // thread: sleeping here delays only the writer's next issue,
            // never the planner or the capture.
            long last = session.LastIssueTicks;
            if (last != 0)
            {
                long waitMs = WritePacingMs - (Environment.TickCount64 - last);
                if (waitMs > 0) Thread.Sleep((int)waitMs);
            }
            session.LastIssueTicks = Environment.TickCount64;
            byte[] packet = session.Cipher != null ? session.Cipher.Encrypt(plain) : plain;
            Task<bool> task;
            long start = Environment.TickCount64;
            try
            {
                session.WriteChar.Value = packet;
                task = session.Client.WriteValueAsync(session.WriteChar);
                if (task == null) throw new InvalidOperationException("GATT write returned no task");
            }
            catch (Exception ex)
            {
                session.Tracker.Complete(id);
                SignalWriteFailure(ex.Message);
                return false;
            }
            task.ContinueWith(t => OnWriteCompleted(session, id, kind, start, t),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return true;
        }

        // A write task finished — on whatever thread the stack completed
        // it (ExecuteSynchronously). This is where the old serial path's
        // wait used to unblock; now it just keeps the books: free the
        // budget slot, record the latency (the measurement v1.10.0
        // exists to finally take), feed the watchdog's notion of
        // progress, reset the reconnect backoff on colour success (the
        // old worker did this after a successful write batch), reset
        // the abandon cluster guard's run, and wake the writer to issue
        // whatever is next. A faulted / cancelled / false write is
        // signalled for the worker's Drop path.
        //
        // Three guards make the edges safe: everything is wrapped (a
        // framework-thread callback must never throw back into the
        // stack); a completion whose session is no longer the live one
        // is swallowed whole — no stats, no progress, no failure —
        // because its client is already gone and its news is about a
        // session that no longer exists; and a completion whose tracker
        // entry is already gone belongs to an ABANDONED write (v1.11.0)
        // finishing late — its fault is observed (so it cannot surface
        // as an unobserved-task exception) and then ignored: no stats
        // (its latency would be fiction), no progress, no failure, and
        // it must not free a slot in anyone's budget — the reap already
        // freed its own.
        private void OnWriteCompleted(WriterSession session, long id, string kind, long startTicks, Task<bool> task)
        {
            try
            {
                if (!ReferenceEquals(Volatile.Read(ref _writerSession), session)) return;
                if (!session.Tracker.Complete(id))
                {
                    // An abandoned write finishing late (see the method
                    // comment): observe any fault so it stays silent,
                    // then swallow the completion whole.
                    var ignored = task.Exception;
                    return;
                }
                long now = Environment.TickCount64;
                if (task.IsFaulted)
                {
                    var ex = task.Exception?.InnerException ?? task.Exception;
                    SignalWriteFailure(ex?.Message ?? "GATT write faulted");
                    return;
                }
                if (task.IsCanceled)
                {
                    SignalWriteFailure("GATT write was cancelled");
                    return;
                }
                if (!task.Result)
                {
                    SignalWriteFailure("GATT write returned false");
                    return;
                }
                long latencyMs = now - startTicks;
                _writeStats.Record(latencyMs);
                session.AbandonGuard.RecordCompletion();
                if (latencyMs > SlowWriteLogMs)
                    _log("GoveeSlowWrite", Invariant($"latencyMs={latencyMs} kind={kind}"));
                _watchdog.Record(kind == "heartbeat" ? "heartbeat" : "write", now);
                if (kind == "colour")
                {
                    Interlocked.Exchange(ref _backoffMs, 1000);
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                }
                _writerWake.Set();
            }
            catch { }
        }

        private void Connect()
        {
            string address = _settings.Address;
            string name = _settings.NamePrefix;
            if (string.IsNullOrEmpty(address))
            {
                if (!ScanForDevice(out address, out name))
                    throw new TimeoutException(Invariant($"no Govee device matching \"{_settings.NamePrefix}\" found in {ScanTimeoutMs} ms"));
            }

            var client = BluetoothGattClient.CreateClient(address);
            try
            {
                client.ConnectionStateChanged += OnConnectionStateChanged;
                if (!client.ConnectAsync(false).Wait(ConnectTimeoutMs, _cts.Token))
                    throw new TimeoutException(Invariant($"connect to {address} timed out after {ConnectTimeoutMs} ms"));

                var service = client.GetService(GoveeProtocol.ServiceUuid)
                    ?? throw new InvalidOperationException($"Govee service {GoveeProtocol.ServiceUuid} not found on {address}");
                var write = service.GetCharacteristic(GoveeProtocol.WriteUuid)
                    ?? throw new InvalidOperationException($"Govee write characteristic {GoveeProtocol.WriteUuid} not found on {address}");
                // The reference implementation writes without response
                // (runtime/link.py:33 in ha-govee-led-ble).
                write.WriteType = BluetoothGattWriteType.NoResponse;
                // The reference's _prepare (runtime/link.py:131-136) also
                // resolves the READ characteristic and fails the connect
                // without it: every lamp reply arrives on it.
                var read = service.GetCharacteristic(GoveeProtocol.ReadUuid)
                    ?? throw new InvalidOperationException($"Govee read characteristic {GoveeProtocol.ReadUuid} not found on {address}");

                Volatile.Write(ref _client, client);
                _watchdog.Activate(Environment.TickCount64);
                _write = write;
                _read = read;
                _dropReason = null;
                _deviceAddress = address;
                _deviceName = name;

                // The reference's post-connect ritual, before any control
                // frame (runtime/link.py:138-185): read the encryption
                // marker if the lamp carries one, then subscribe to
                // notifications on the read characteristic. v1.6.1 skipped
                // both and the lamp dropped the link within seconds.
                //
                // The encrypted path skips the marker read: an aes_rc4_psk
                // lamp selects its session from its advertisement, not from
                // …2b12 (absent on the H6098), and its session is set up by
                // the handshake after the subscription instead.
                string markerLabel = _settings.UseEncryption ? null : ReadEncryptionMarker(client, service);

                read.ValueChanged += OnReadValueChanged;
                var cccd = read.GetDescriptor(GoveeProtocol.CccdUuid)
                    ?? throw new InvalidOperationException($"Govee notification descriptor {GoveeProtocol.CccdUuid} not found on {address}");
                cccd.Value = new byte[] { 0x01, 0x00 };
                // Bounded like every write (GoveeTaskWait): the same
                // unbounded GetResult() pattern that wedged the old
                // WritePacket. It shares WriteTimeoutMs and the slow-write
                // telemetry, and its latency joins the write stats.
                long subscribeStart = Environment.TickCount64;
                if (!GoveeTaskWait.Result(client.WriteValueAsync(cccd), WriteTimeoutMs, _cts.Token, "enabling Govee notifications (subscribe)"))
                    throw new InvalidOperationException("enabling Govee notifications returned false");
                long subscribeMs = Environment.TickCount64 - subscribeStart;
                _writeStats.Record(subscribeMs);
                if (subscribeMs > SlowWriteLogMs)
                    _log("GoveeSlowWrite", Invariant($"latencyMs={subscribeMs} kind=subscribe"));
                _watchdog.Record("subscribe", Environment.TickCount64);

                // The encrypted session's handshake, before any control
                // frame; on success _cipher is set and every later frame —
                // starting with Power/Brightness below — goes out encrypted.
                if (_settings.UseEncryption) RunHandshake();

                // The session is live: hand it to the writer, whose first
                // one-shot writes are Power on and the configured
                // brightness cap (they precede any colour; the lamp is lit
                // a few hundred ms after this log line rather than before
                // it, the one visible difference from the old serial path,
                // which wrote them synchronously here). The writer's fresh
                // planner repaints every segment from its first plan.
                BeginSession(client, write);
                _nextStatusLogTicks = Environment.TickCount64 + StatusLogIntervalMs;
                MarkStateChanged();
                _log("GoveeConnected", _settings.UseEncryption
                    ? Invariant($"{name} ({address}) segments={_settings.SegmentCount} brightness={_settings.Brightness} session={GoveeSettings.EncryptionAesRc4Psk}")
                    : Invariant($"{name} ({address}) segments={_settings.SegmentCount} brightness={_settings.Brightness} marker={markerLabel}"));
            }
            catch
            {
                try { client.ConnectionStateChanged -= OnConnectionStateChanged; } catch { }
                DetachRead();
                EndSession();
                ClearSession();
                try { client.Dispose(); } catch { }
                Volatile.Write(ref _client, null);
                _watchdog.Deactivate();
                _write = null;
                throw;
            }
        }

        // The aes_rc4_psk handshake (govee-ble-local's transport/handshake.py
        // driven as in connection.py's _handshake): write the e7 01 request,
        // wait for the reply carrying the device-chosen session key, then
        // write the e7 02 confirm and wait briefly for its ack — a missing
        // confirm ack is not fatal, but nothing else may be sent while it is
        // in flight. Runs on the worker thread, after the notification
        // subscription, before any control frame. A fresh handshake runs on
        // every connection: the session key is per-link, so a reconnect
        // re-negotiates it (the reference never re-handshakes mid-session;
        // its second handshake in the 2026-12-28 frames log is a fresh link
        // after an idle disconnect).
        //
        // The raw wire bytes of every handshake frame seen (plus our step-2
        // request) are remembered: the lamp retransmits its replies ~1 s
        // later, and a retransmit decrypted under the session key is noise —
        // the handler drops raw matches inside the echo window, as the
        // reference does (HANDSHAKE_ECHO_WINDOW).
        private void RunHandshake()
        {
            lock (_rxLock) _rxQueue.Clear();
            _rxSignal.Reset();
            _handshakePending = true;
            try
            {
                var echoes = new HashSet<string>();

                WritePacket(GoveeCrypto.BuildHandshakeRequest(GoveeCrypto.StepRequestSessionKey), "handshake");
                byte[] sessionKey = null;
                long deadline = Environment.TickCount64 + HandshakeTimeoutMs;
                while (sessionKey == null)
                {
                    long remain = deadline - Environment.TickCount64;
                    var raw = remain > 0 ? TakeNotification((int)remain) : null;
                    if (raw == null)
                        throw new TimeoutException(Invariant($"Govee handshake: no session-key reply within {HandshakeTimeoutMs} ms"));
                    echoes.Add(ToHex(raw));
                    sessionKey = GoveeCrypto.ParseSessionKey(raw);
                }

                var confirm = GoveeCrypto.BuildHandshakeRequest(GoveeCrypto.StepConfirm);
                echoes.Add(ToHex(confirm));
                WritePacket(confirm, "handshake");
                long ackDeadline = Environment.TickCount64 + HandshakeConfirmTimeoutMs;
                while (Environment.TickCount64 < ackDeadline)
                {
                    var raw = TakeNotification((int)(ackDeadline - Environment.TickCount64));
                    if (raw == null) break;
                    echoes.Add(ToHex(raw));
                    if (GoveeCrypto.IsConfirmAck(raw)) break;
                }

                _handshakeEchoes = echoes;
                _echoFilterUntilTicks = Environment.TickCount64 + EchoFilterWindowMs;
                Volatile.Write(ref _cipher, new GoveeCrypto.FrameCipher(sessionKey));
            }
            finally
            {
                _handshakePending = false;
            }
        }

        // The next queued notification, or null when the timeout passes.
        // Only the handshake consumes the queue; see OnReadValueChanged.
        private byte[] TakeNotification(int timeoutMs)
        {
            long deadline = Environment.TickCount64 + timeoutMs;
            while (!_cts.IsCancellationRequested)
            {
                lock (_rxLock) { if (_rxQueue.Count > 0) return _rxQueue.Dequeue(); }
                long remain = deadline - Environment.TickCount64;
                if (remain <= 0) return null;
                _rxSignal.Reset();
                lock (_rxLock) { if (_rxQueue.Count > 0) return _rxQueue.Dequeue(); }
                _rxSignal.Wait((int)Math.Min(remain, 500), _cts.Token);
            }
            return null;
        }

        // Forgets the negotiated session (key, cipher, echo filter). The
        // next connection handshakes afresh.
        private void ClearSession()
        {
            Volatile.Write(ref _cipher, null);
            _handshakeEchoes = null;
            _echoFilterUntilTicks = 0;
        }

        // Reads the encryption-marker characteristic (…2b12) when the lamp
        // has one and logs what it declares, as a "GoveeMarker" event. Runs
        // BEFORE any write, like the reference's _prepare
        // (runtime/link.py:138-142 feeding EncryptionSession.select).
        //
        // This build proceeds with plaintext control frames whatever the
        // marker says — the logged classification is the discriminating
        // evidence. If a lamp's marker proves to be v1 or v2, the follow-up
        // is porting the reference's handshake for that scheme; plaintext
        // frames must never silently stand in for it.
        //
        // A failed read is not fatal: the reference's case #651 is a lamp
        // whose 2b12 carries unrelated OTA data, so the value is only ever
        // classified, never trusted. Returns the label for GoveeConnected.
        private string ReadEncryptionMarker(BluetoothGattClient client, BluetoothGattService service)
        {
            var markerChar = service.GetCharacteristic(GoveeProtocol.EncryptionUuid);
            if (markerChar == null) return "none";
            try
            {
                var readTask = client.ReadValueAsync(markerChar);
                if (!readTask.Wait(ConnectTimeoutMs, _cts.Token))
                {
                    _log("GoveeMarker", Invariant($"read of {GoveeProtocol.EncryptionUuid} timed out; continuing without the marker"));
                    return "read-failed";
                }
                if (!readTask.Result)
                {
                    _log("GoveeMarker", Invariant($"read of {GoveeProtocol.EncryptionUuid} returned false; continuing without the marker"));
                    return "read-failed";
                }
                byte[] raw = markerChar.Value ?? Array.Empty<byte>();
                var marker = GoveeMarkerParser.ParseMarker(raw);
                _log("GoveeMarker", Invariant($"raw={ToHex(raw)} session={marker.Label} version={marker.Version}"));
                return marker.Label;
            }
            catch (Exception ex)
            {
                if (_cts.IsCancellationRequested) throw;
                _log("GoveeMarker", Invariant($"read of {GoveeProtocol.EncryptionUuid} failed: {ex.Message}; continuing without the marker"));
                return "read-failed";
            }
        }

        private static string ToHex(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "";
            var chars = new char[bytes.Length * 2];
            const string digits = "0123456789abcdef";
            for (int i = 0; i < bytes.Length; i++)
            {
                chars[2 * i] = digits[bytes[i] >> 4];
                chars[2 * i + 1] = digits[bytes[i] & 0xF];
            }
            return new string(chars);
        }

        // Lamp replies (handshake answers, query answers, command acks, the
        // heartbeat echo) arrive as notifications on the read characteristic.
        // They are counted (the count is exposed in the status); during the
        // handshake they are also queued raw for RunHandshake to consume,
        // and on an encrypted session they are decrypted and drained here —
        // the per-command acks need no other handling at this driver's
        // fire-and-forget write rate.
        private void OnReadValueChanged(object sender, ValueChangedEventArgs e)
        {
            Interlocked.Increment(ref _notifications);
            // A framework callback must never throw back into the stack: a
            // lost notification is recoverable, a faulting handler is how a
            // session corrupts quietly. Everything is wrapped; decrypt
            // failures are logged with the frame's length and leading bytes
            // (v1.7.0 swallowed them silently).
            try
            {
                byte[] raw = e?.Value;
                if (raw == null || raw.Length == 0) return;
                long now = Environment.TickCount64;
                Interlocked.Exchange(ref _lastNotificationTicks, now);
                _watchdog.Record("ack", now);
                if (_handshakePending)
                {
                    lock (_rxLock)
                    {
                        while (_rxQueue.Count >= MaxQueuedNotifications) _rxQueue.Dequeue();
                        _rxQueue.Enqueue((byte[])raw.Clone());
                    }
                    _rxSignal.Set();
                    return;
                }
                var cipher = Volatile.Read(ref _cipher);
                if (cipher != null)
                {
                    var echoes = _handshakeEchoes;
                    if (echoes != null && Environment.TickCount64 < _echoFilterUntilTicks && echoes.Contains(ToHex(raw)))
                        return;   // a retransmitted handshake reply: noise under the session key
                    try { cipher.Decrypt(raw); }
                    catch (Exception dex)
                    {
                        _log("GoveeNotifyError", Invariant($"decrypt of a {raw.Length}-byte notification ({LeadingHex(raw)}) failed: {dex.Message}"));
                    }
                }
            }
            catch (Exception ex)
            {
                try { _log("GoveeNotifyError", Invariant($"notification handler failed: {ex.Message}")); } catch { }
            }
        }

        private static string LeadingHex(byte[] bytes)
        {
            int n = Math.Min(bytes.Length, 4);
            var head = new byte[n];
            Array.Copy(bytes, head, n);
            return ToHex(head) + (bytes.Length > n ? "…" : "");
        }

        private void DetachRead()
        {
            var read = _read;
            _read = null;
            if (read == null) return;
            try { read.ValueChanged -= OnReadValueChanged; } catch { }
        }

        // Scans until a device whose advertised name starts with the configured
        // prefix (e.g. "Govee_H6098") answers, or the timeout passes.
        private bool ScanForDevice(out string address, out string name)
        {
            address = null;
            name = null;
            if (!BluetoothAdapter.IsBluetoothEnabled)
                throw new InvalidOperationException("Bluetooth is not enabled on the TV");

            _foundAddress = null;
            _foundName = null;
            Interlocked.Exchange(ref _scanErrorLogged, 0);
            EventHandler<AdapterLeScanResultChangedEventArgs> handler = (sender, e) =>
            {
                // Framework callback: armored like the notification handler,
                // and logged at most once per scan (results arrive in a flood).
                try
                {
                    if (_foundAddress != null || e.DeviceData == null) return;
                    string deviceName = DeviceNameOf(e.DeviceData);
                    if (deviceName == null) return;
                    if (!deviceName.StartsWith(_settings.NamePrefix, StringComparison.OrdinalIgnoreCase)) return;
                    _foundName = deviceName;
                    _foundAddress = e.DeviceData.RemoteAddress;
                }
                catch (Exception ex)
                {
                    if (Interlocked.Exchange(ref _scanErrorLogged, 1) == 0)
                    {
                        try { _log("GoveeScan", Invariant($"scan result handler failed: {ex.Message}")); } catch { }
                    }
                }
            };

            BluetoothAdapter.ScanResultChanged += handler;
            try
            {
                BluetoothAdapter.StartLeScan();
                long deadline = Environment.TickCount64 + ScanTimeoutMs;
                while (_foundAddress == null && Environment.TickCount64 < deadline && !_cts.IsCancellationRequested)
                    Thread.Sleep(50);
            }
            finally
            {
                BluetoothAdapter.ScanResultChanged -= handler;
                try { BluetoothAdapter.StopLeScan(); } catch { }
            }

            address = _foundAddress;
            name = _foundName;
            return address != null;
        }

        private static string DeviceNameOf(BluetoothLeDevice device)
        {
            foreach (var packet in new[] { BluetoothLePacketType.BluetoothLeAdvertisingPacket, BluetoothLePacketType.BluetoothLeScanResponsePacket })
            {
                try
                {
                    string name = device.GetDeviceName(packet);
                    if (!string.IsNullOrEmpty(name)) return name;
                }
                catch { }
            }
            return null;
        }

        private void OnConnectionStateChanged(object sender, GattConnectionStateChangedEventArgs e)
        {
            // Runs on a framework thread. Every transition is logged and a
            // disconnect is recorded in the status HERE — not only when the
            // worker gets around to it: in v1.7.0 the worker was blocked in
            // an unbounded write when the link dropped, so this handler was
            // the only witness and it kept the state change to itself (the
            // app showed "Not connected" with no error and the log showed
            // nothing at all).
            try
            {
                bool current = ReferenceEquals(sender, Volatile.Read(ref _client));
                _log("GoveeLink", Invariant($"state={(e.IsConnected ? "connected" : "disconnected")} address={e.RemoteAddress} result={e.Result}{(current ? "" : " (stale client, ignored)")}"));
                if (e.IsConnected || !current) return;
                MarkStateChanged();
                _lastError = "Bluetooth connection lost";
                _dropReason = "Bluetooth connection lost";
                _wake.Set();
            }
            catch (Exception ex)
            {
                try { _log("GoveeLink", Invariant($"connection-state handler failed: {ex.Message}")); } catch { }
            }
        }

        // One raw GATT write, synchronously, exactly as given. Since
        // v1.10.0 this serves ONLY the connect-time handshake (the frames
        // are already wire-ready: BuildHandshakeRequest PSK-encrypts
        // them): the handshake is a request/response exchange the worker
        // must drive step by step, so it keeps the bounded blocking wait.
        // Every steady-state write after the handshake goes through the
        // writer (TryIssue) and never blocks anyone.
        private void WritePacket(byte[] packet, string kind = "other")
        {
            var client = Volatile.Read(ref _client) ?? throw new ObjectDisposedException("govee client");
            var write = _write ?? throw new ObjectDisposedException("govee characteristic");
            write.Value = packet;
            // Bounded on purpose: the unbounded GetResult() here is what
            // killed v1.7.0 — when the link dropped mid-write the Tizen
            // stack never completed the task (no result, no fault), so the
            // worker never came back to observe the drop, and no error,
            // disconnect or reconnect was ever recorded. A write that has
            // not completed within WriteTimeoutMs is a failed write: the
            // exception routes through the worker's Drop/reconnect, the
            // abandoned task belongs to a client being torn down anyway,
            // and the watchdog backstops anything this still misses. The
            // timeout names the packet kind (v1.8.2, the same
            // classification the slow-write telemetry uses) so the
            // GoveeDisconnected line says WHICH packet died — heartbeat,
            // colour or everything alike decides the next fix.
            long writeStart = Environment.TickCount64;
            if (!GoveeTaskWait.Result(client.WriteValueAsync(write), WriteTimeoutMs, _cts.Token, Invariant($"GATT write ({kind})")))
                throw new InvalidOperationException("GATT write returned false");
            // Latency telemetry (v1.8.1's slow-write log; the stats
            // accumulator is v1.10.0's): every completed write's latency
            // is recorded, and a completion over the 1 s threshold is
            // logged with its kind. Across the v1.8.x sessions no
            // completion ever landed over that threshold.
            long writeMs = Environment.TickCount64 - writeStart;
            _writeStats.Record(writeMs);
            if (writeMs > SlowWriteLogMs)
                _log("GoveeSlowWrite", Invariant($"latencyMs={writeMs} kind={kind}"));
            _watchdog.Record("write", Environment.TickCount64);
        }

        // The status' stateSince: when the output last changed connection
        // state (output start, session established, session lost). The app
        // measures the current state's age from it and shows a fresh outage
        // as a reconnect in flight, escalating to an error only once the
        // outage persists — the self-healing stall/reconnect blips
        // otherwise present as constant errors while the system works.
        // Deliberately NOT refreshed by ScheduleReconnect: a retry while
        // already disconnected is not a state change, and refreshing it
        // would keep a real outage inside the grace window forever.
        private void MarkStateChanged() =>
            Interlocked.Exchange(ref _stateSinceMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        private void Drop(string reason)
        {
            // The worker and the watchdog can both arrive here (the watchdog
            // precisely when the worker cannot); the lock keeps the two
            // teardowns from interleaving.
            lock (_teardownLock)
            {
                MarkStateChanged();
                _dropReason = null;
                CloseClient();
                ScheduleReconnect(reason);
            }
        }

        private void ScheduleReconnect(string reason)
        {
            _lastError = reason;
            int backoff = Volatile.Read(ref _backoffMs);
            Interlocked.Exchange(ref _nextConnectTicks, Environment.TickCount64 + backoff);
            Interlocked.Exchange(ref _backoffMs, Math.Min(backoff * 2, MaxBackoffMs));
            // While the lamp stays away this repeats — log the first failure
            // and then about once a minute at the 5 s cap.
            int n = Interlocked.Increment(ref _consecutiveFailures);
            if (n == 1 || n % 12 == 0)
                _log("GoveeDisconnected", Invariant($"{Target}: {reason}; retry in {backoff} ms (failure #{n})"));
        }

        private void CloseClient()
        {
            // The writer stops first: no new writes are issued against a
            // client that is about to disconnect, and the writes already
            // in flight become stale (their completions swallow
            // themselves — see OnWriteCompleted).
            EndSession();
            var client = Interlocked.Exchange(ref _client, null);
            _watchdog.Deactivate();
            _write = null;
            ClearSession();
            DetachRead();
            if (client == null) return;
            try { client.ConnectionStateChanged -= OnConnectionStateChanged; } catch { }
            try { client.DisconnectAsync().Wait(1000); } catch { }
            try { client.Dispose(); } catch { }
        }
    }
}
