using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using Tizen.Network.Bluetooth;
using static System.FormattableString;

namespace Service
{
    // Streams frames to a Govee TV backlight over Bluetooth LE, directly from
    // the TV (no camera, bridge or phone in the path).
    //
    // Threading mirrors HyperHdrOutput: Offer() only swaps the newest frame
    // into a one-slot mailbox and never blocks, so a lamp that is off, out of
    // range or slow to connect cannot stall capture. A worker thread owns the
    // scan/connect/write cycle and reconnects with the same 1 s -> 2 s -> 4 s
    // -> 5 s (cap) backoff HyperHdrOutput uses.
    //
    // Colour mapping: on the 14-segment layout (the H6098's, confirmed on
    // hardware 2026-12-28) the output sends per-segment zones — one masked
    // static-colour frame per group of segments sharing a colour, delta-only
    // with a periodic full refresh (GoveeZones.cs has the mapping and the
    // planner). Any other segment count keeps the first-cut mapping: one
    // frame per EdgeFrame with the average of all edge samples and a mask
    // covering every configured segment. See GOVEE_NOTES.md.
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
        private const int MaxQueuedNotifications = 64;
        // Liveness (v1.7.1, see GoveeWatchdog.cs): no GATT wait is unbounded —
        // a write that has not completed by WriteTimeoutMs is a failed write
        // (the exception routes through Drop/reconnect, the abandoned task
        // belongs to a client being torn down anyway, and the watchdog
        // backstops anything a single timeout misses) — and an independent
        // watchdog thread, checked every second, tears a stalled session
        // down loudly. While connected, a GoveeStatus line is logged every
        // 30 s so a stall is visible in the log timeline, not only in the
        // thread list.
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
        private const int WriteTimeoutMs = 1500;
        private const int SlowWriteLogMs = 1000;
        private const int WatchdogIntervalMs = 1000;
        private const int StatusLogIntervalMs = 30000;
        // Zone cadence and write pacing. v1.8.0 paced zone updates to a
        // 200 ms tick (5 Hz) and rationed writes behind a >16/channel
        // delta tolerance; on the TV that read as the strip trailing
        // and stepping behind a moving picture (v1.8.2 log: ~1.3–1.7
        // zone frames/s during a sweeping-colour test video). v1.9.0
        // removes the tick: every offered capture frame (~7 Hz) is
        // planned, the mailbox keeping only the newest, so coalescing
        // is latest-only and nothing stale is ever queued. The delta
        // tolerance lives in GoveeZones.cs (5 since v1.9.0). The write
        // stall proved load-independent across all three write
        // profiles (sustained ~7.5 writes/s in v1.7.1, sparse delta-only
        // in v1.8.0, paced in v1.8.2 — ~1 stall/min each), so writes
        // are no longer rationed for stability; they are spent on
        // smoothness, and the 1.5 s bound + watchdog above remain the
        // stall safety net.
        //
        // Writes are still spaced at least WritePacingMs apart
        // (measured from the previous write's completion) — a floor,
        // not a ration. The budget: a fast sweep plans ~3–6 groups per
        // tick at ~7 ticks/s ≈ 20–40 writes/s; at the old 40 ms pacing
        // (25 writes/s cap) the pacing itself would throttle that and
        // add lag, so v1.9.0 uses 25 ms (40 writes/s cap) — above the
        // sweep load, still on the order of one BLE connection
        // interval between operations. A pathological tick (14
        // singleton groups) spreads over ≥350 ms; while it drains,
        // newer frames coalesce in the mailbox, so the plan rate
        // self-throttles instead of queueing stale colours.
        private const int WritePacingMs = 25;

        private readonly GoveeSettings _settings;
        private readonly Action<string, string> _log;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly GoveeWatchdog _watchdog = new GoveeWatchdog();
        private readonly object _teardownLock = new object();
        private Thread _worker;
        private Thread _watchdogThread;

        private EdgeFrame _pending;                 // mailbox, swapped atomically
        private BluetoothGattClient _client;        // owned by the worker thread
        private BluetoothGattCharacteristic _write; // resolved after each connect
        private BluetoothGattCharacteristic _read;  // ditto; notifications counted from it
        private volatile string _dropReason;        // set by the connection-state event
        private volatile string _foundAddress;      // scan result (worker + scan event)
        private volatile string _foundName;
        private volatile string _deviceAddress;     // address of the current/last connection
        private volatile string _deviceName;
        private long _nextConnectTicks;
        // Encrypted-session state (aes_rc4_psk only; all null/false on the
        // plaintext path). _cipher is written by the worker thread at
        // handshake time and read by the notification handler — always via
        // Volatile. The queue + signal exist only so Connect() can await
        // handshake replies; after the handshake the handler decrypts and
        // drains acks itself.
        private GoveeCrypto.FrameCipher _cipher;
        private volatile bool _handshakePending;
        private readonly Queue<byte[]> _rxQueue = new Queue<byte[]>();
        private readonly object _rxLock = new object();
        private readonly ManualResetEventSlim _rxSignal = new ManualResetEventSlim(false);
        private HashSet<string> _handshakeEchoes;   // raw wire hex of the handshake frames
        private long _echoFilterUntilTicks;
        private long _nextHeartbeatTicks;           // worker-owned
        private long _lastNotificationTicks;        // last lamp reply (handler thread writes)
        private long _nextStatusLogTicks;           // worker-owned
        // Zone state (v1.8.0): the planner exists only on the 14-segment
        // layout; the map is built from the first frame with that geometry.
        // Both are worker-thread only, like the rest of the send path.
        private readonly GoveeZonePlanner _zonePlanner;
        private int[] _zoneMap;
        private long _lastWriteTicks;               // worker-owned (WritePacket pacing)
        private int _scanErrorLogged;               // scan handler logs at most once per scan
        private int _backoffMs = 1000;
        private int _consecutiveFailures;           // reset by the first successful colour write
        private long _framesSent;
        private long _writeErrors;
        private long _notifications;
        private volatile string _lastError;
        private long _stateSinceMs;                 // epoch ms of the last connection-state change (see MarkStateChanged)

        public GoveeBleOutput(GoveeSettings settings, Action<string, string> log)
        {
            _settings = settings;
            _log = log;
            if (settings.SegmentCount == GoveeZoneMap.LayoutSegments)
                _zonePlanner = new GoveeZonePlanner(settings.SegmentCount, GoveeZonePlanner.ColourTolerance, GoveeZonePlanner.FullRefreshMs);
        }

        // Per-segment zones in use: the segment count, or 0 when the output
        // sends the whole-strip average (any non-14 segment count).
        public int Zones => _zonePlanner != null ? _settings.SegmentCount : 0;

        public GoveeSettings Settings => _settings;

        public bool IsConnected => Volatile.Read(ref _client) != null && _write != null && _dropReason == null;

        public string Target =>
            !string.IsNullOrEmpty(_settings.Address) ? _settings.Address :
            !string.IsNullOrEmpty(_settings.NamePrefix) ? $"{_settings.NamePrefix}*" : "(unset)";

        // Status panel section. "connected" means the GATT connection is open
        // and the write characteristic was resolved; framesSent counts colour
        // frames the lamp accepted a write for.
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
            w.WriteEndObject();
        }

        public void Start()
        {
            // The output enters its (searching) state now; until the first
            // transition the app measures the state's age from here.
            MarkStateChanged();
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "Govee BLE sender" };
            _worker.Start();
            _watchdogThread = new Thread(WatchdogLoop) { IsBackground = true, Name = "Govee watchdog" };
            _watchdogThread.Start();
        }

        // An EdgeFrame for the lamp. Never blocks: the newest frame wins.
        public void Offer(EdgeFrame frame)
        {
            Interlocked.Exchange(ref _pending, frame);
            _wake.Set();
        }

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
            // A scan can run for ScanTimeoutMs; give the worker time to leave it
            // cleanly before the client is closed from here.
            _worker?.Join(ScanTimeoutMs + ConnectTimeoutMs + 1000);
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
                    string reason = Invariant($"watchdog: no Govee progress for {stallMs} ms (last progress: {kind})");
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

                    // Periodic liveness line while connected: a future stall
                    // shows up as this line stopping, with the last-ack age
                    // already large in the final one.
                    long statusNow = Environment.TickCount64;
                    if (statusNow >= _nextStatusLogTicks)
                    {
                        _nextStatusLogTicks = statusNow + StatusLogIntervalMs;
                        long lastNotification = Interlocked.Read(ref _lastNotificationTicks);
                        _log("GoveeStatus", Invariant($"frames={Interlocked.Read(ref _framesSent)} notifications={Interlocked.Read(ref _notifications)} lastAckAgeMs={(lastNotification == 0 ? -1 : statusNow - lastNotification)} session={(_settings.UseEncryption ? GoveeSettings.EncryptionAesRc4Psk : GoveeSettings.EncryptionNone)}"));
                    }

                    // The encrypted session's heartbeat: fixed-rate every
                    // 2 s while connected, whether or not a colour frame is
                    // pending — the lamp drops a quiet link (see the pacing
                    // constants). A failed beat write drops the connection
                    // like any other failed write (the catch below).
                    if (Volatile.Read(ref _cipher) != null && Environment.TickCount64 >= _nextHeartbeatTicks)
                    {
                        WriteSessionFrame(GoveeProtocol.Heartbeat());
                        _watchdog.Record("heartbeat", Environment.TickCount64);
                        _nextHeartbeatTicks = Environment.TickCount64 + HeartbeatIntervalMs;
                    }

                    // Every offered frame is planned (v1.9.0 — the v1.8.0
                    // 200 ms zone tick is gone). The mailbox holds only
                    // the newest frame, so taking it here is latest-only
                    // coalescing: if writes are still draining an earlier
                    // frame's groups, the frames offered meanwhile have
                    // already collapsed into this one — nothing stale is
                    // ever queued behind them.
                    var next = Interlocked.Exchange(ref _pending, null);
                    if (next == null) continue;

                    var writes = BuildColourFrames(next, Environment.TickCount64, out bool planned);
                    foreach (var (mask, r, g, b) in writes)
                    {
                        WriteSessionFrame(GoveeProtocol.StaticColour(r, g, b, mask));
                        if (planned) _zonePlanner.Commit(mask, r, g, b);
                    }
                    // framesSent counts frames the lamp was actually written:
                    // a zone tick whose colours all match the last sent ones
                    // writes nothing and is not counted (the heartbeat above
                    // still proves the link on those ticks).
                    if (writes.Length > 0) Interlocked.Increment(ref _framesSent);
                    Interlocked.Exchange(ref _backoffMs, 1000);
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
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

        // The frames to write for one captured frame: one (segment mask,
        // colour) entry per GATT static-colour frame. On the 14-segment
        // layout the zone planner decides (planned = true; the caller
        // commits each group it manages to write). Any other geometry
        // falls back to the whole-strip mapping: the average of all edge
        // samples under a mask covering every configured segment.
        private (ulong Mask, byte R, byte G, byte B)[] BuildColourFrames(EdgeFrame frame, long nowTicks, out bool planned)
        {
            planned = false;
            var planner = _zonePlanner;
            if (planner != null && frame.Rgb.Length == GoveeZoneMap.LayoutSegments * 3)
            {
                var map = _zoneMap ??= GoveeZoneMap.BuildMap(
                    _settings.SegmentCount, frame.H, frame.V, _settings.ZoneStart, _settings.ZoneFlip);
                if (map != null)
                {
                    planned = true;
                    return planner.Plan(GoveeZoneMap.SegmentColours(frame.Rgb, map), nowTicks);
                }
            }

            long r = 0, g = 0, b = 0;
            int samples = frame.Rgb.Length / 3;
            if (samples == 0) return Array.Empty<(ulong, byte, byte, byte)>();
            for (int i = 0; i < frame.Rgb.Length; i += 3)
            {
                r += frame.Rgb[i];
                g += frame.Rgb[i + 1];
                b += frame.Rgb[i + 2];
            }
            return new[]
            {
                (GoveeProtocol.AllSegmentsMask(_settings.SegmentCount),
                 (byte)(r / samples), (byte)(g / samples), (byte)(b / samples)),
            };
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
                // unbounded GetResult() pattern that wedged WritePacket.
                // It shares WriteTimeoutMs and the slow-write telemetry.
                long subscribeStart = Environment.TickCount64;
                if (!GoveeTaskWait.Result(client.WriteValueAsync(cccd), WriteTimeoutMs, _cts.Token, "enabling Govee notifications (subscribe)"))
                    throw new InvalidOperationException("enabling Govee notifications returned false");
                long subscribeMs = Environment.TickCount64 - subscribeStart;
                if (subscribeMs > SlowWriteLogMs)
                    _log("GoveeSlowWrite", Invariant($"latencyMs={subscribeMs} kind=subscribe"));
                _watchdog.Record("subscribe", Environment.TickCount64);

                // The encrypted session's handshake, before any control
                // frame; on success _cipher is set and every later frame —
                // starting with Power/Brightness below — goes out encrypted.
                if (_settings.UseEncryption) RunHandshake();

                // Power on and apply the configured brightness cap once per
                // connection; colour frames then follow at capture rate.
                WriteSessionFrame(GoveeProtocol.Power(true));
                WriteSessionFrame(GoveeProtocol.Brightness(_settings.Brightness));
                // A new session starts from an unknown strip state: the
                // zone planner forgets what it last sent, so its first
                // frame repaints every segment and goes out at once.
                _zonePlanner?.Reset();
                _nextHeartbeatTicks = Environment.TickCount64 + HeartbeatIntervalMs;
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

        // A control frame, encrypted under the session key when the session
        // is encrypted (Power/Brightness/colour/heartbeat after the
        // handshake); the plaintext session sends it as-is.
        private void WriteSessionFrame(byte[] plain)
        {
            var cipher = Volatile.Read(ref _cipher);
            WritePacket(cipher != null ? cipher.Encrypt(plain) : plain, PacketKind(plain));
        }

        // What a plaintext frame is, for the slow-write log — classified
        // from the frame layouts in GoveeProtocol, before encryption.
        private static string PacketKind(byte[] plain)
        {
            if (plain.Length >= 2 && plain[0] == 0xAA) return "heartbeat";
            if (plain.Length >= 2 && plain[0] == 0x33)
            {
                switch (plain[1])
                {
                    case 0x01: return "power";
                    case 0x04: return "brightness";
                    case 0x05: return "colour";
                }
            }
            return "other";
        }

        // One raw GATT write, exactly as given (handshake requests, and the
        // plaintext session's frames via WriteSessionFrame).
        private void WritePacket(byte[] packet, string kind = "other")
        {
            var client = Volatile.Read(ref _client) ?? throw new ObjectDisposedException("govee client");
            var write = _write ?? throw new ObjectDisposedException("govee characteristic");
            // Paced: at least WritePacingMs between writes, measured
            // from the previous write's completion. The writes are
            // already without response (set in Connect, matching the
            // reference). Pacing began in v1.8.0 as stall protection;
            // the stall has since proven load-independent (see the
            // constants), so the gap survives only as a floor that
            // guarantees the stack a beat between operations, enforced
            // here, in the one place every packet goes through (colour,
            // heartbeat, handshake, power). Worker thread only, like
            // the rest of the send path.
            long lastWrite = _lastWriteTicks;
            if (lastWrite != 0)
            {
                long waitMs = WritePacingMs - (Environment.TickCount64 - lastWrite);
                if (waitMs > 0) Thread.Sleep((int)waitMs);
            }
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
            try
            {
                if (!GoveeTaskWait.Result(client.WriteValueAsync(write), WriteTimeoutMs, _cts.Token, Invariant($"GATT write ({kind})")))
                    throw new InvalidOperationException("GATT write returned false");
            }
            finally
            {
                _lastWriteTicks = Environment.TickCount64;
            }
            // Slow-write telemetry (v1.8.1): a write that completes but
            // took over a second is the stack struggling. Logging the
            // completion latency (and the packet kind) turned the timeout
            // question into a measurement — and the measurement came back
            // empty (see WriteTimeoutMs above): no completion has ever
            // landed over the 1 s threshold. The telemetry stays; with
            // the 1.5 s bound it would now catch a 1–1.5 s completion if
            // one ever existed.
            long writeMs = Environment.TickCount64 - writeStart;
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
