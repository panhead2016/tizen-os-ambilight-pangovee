using System;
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
    // First-cut colour mapping: one static-colour frame per EdgeFrame, using
    // the average of all edge samples and a mask covering every configured
    // segment. BuildColourFrames() is the seam for per-segment colour: when
    // the H6098's real segment count/layout is confirmed on hardware, return
    // one (mask, colour) pair per segment group there instead of one pair for
    // the whole strip. The H6099/H6097 family value of 14 segments is only a
    // configurable starting point for the H6098 — see GOVEE_NOTES.md.
    sealed class GoveeBleOutput : IDisposable
    {
        private const int ConnectTimeoutMs = 10000;
        private const int ScanTimeoutMs = 10000;
        private const int MaxBackoffMs = 5000;

        private readonly GoveeSettings _settings;
        private readonly Action<string, string> _log;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private Thread _worker;

        private EdgeFrame _pending;                 // mailbox, swapped atomically
        private BluetoothGattClient _client;        // owned by the worker thread
        private BluetoothGattCharacteristic _write; // resolved after each connect
        private volatile string _dropReason;        // set by the connection-state event
        private volatile string _foundAddress;      // scan result (worker + scan event)
        private volatile string _foundName;
        private volatile string _deviceAddress;     // address of the current/last connection
        private volatile string _deviceName;
        private long _nextConnectTicks;
        private int _backoffMs = 1000;
        private int _consecutiveFailures;           // reset by the first successful colour write
        private long _framesSent;
        private long _writeErrors;
        private volatile string _lastError;

        public GoveeBleOutput(GoveeSettings settings, Action<string, string> log)
        {
            _settings = settings;
            _log = log;
        }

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
            w.WriteNumber("framesSent", Interlocked.Read(ref _framesSent));
            w.WriteNumber("writeErrors", Interlocked.Read(ref _writeErrors));
            w.WriteString("lastError", _lastError);
            w.WriteEndObject();
        }

        public void Start()
        {
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "Govee BLE sender" };
            _worker.Start();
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
            CloseClient();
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

                    var next = Interlocked.Exchange(ref _pending, null);
                    if (next == null) continue;

                    foreach (var (mask, r, g, b) in BuildColourFrames(next))
                        WritePacket(GoveeProtocol.StaticColour(r, g, b, mask));
                    Interlocked.Increment(ref _framesSent);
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

        // The whole-strip mapping, structured for segments: yield one
        // (segment mask, colour) entry per GATT static-colour frame to write.
        private (ulong Mask, byte R, byte G, byte B)[] BuildColourFrames(EdgeFrame frame)
        {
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

                Volatile.Write(ref _client, client);
                _write = write;
                _dropReason = null;
                _deviceAddress = address;
                _deviceName = name;

                // Power on and apply the configured brightness cap once per
                // connection; colour frames then follow at capture rate.
                WritePacket(GoveeProtocol.Power(true));
                WritePacket(GoveeProtocol.Brightness(_settings.Brightness));
                _log("GoveeConnected", Invariant($"{name} ({address}) segments={_settings.SegmentCount} brightness={_settings.Brightness}"));
            }
            catch
            {
                try { client.ConnectionStateChanged -= OnConnectionStateChanged; } catch { }
                try { client.Dispose(); } catch { }
                Volatile.Write(ref _client, null);
                _write = null;
                throw;
            }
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
            EventHandler<AdapterLeScanResultChangedEventArgs> handler = (sender, e) =>
            {
                if (_foundAddress != null || e.DeviceData == null) return;
                string deviceName = DeviceNameOf(e.DeviceData);
                if (deviceName == null) return;
                if (!deviceName.StartsWith(_settings.NamePrefix, StringComparison.OrdinalIgnoreCase)) return;
                _foundName = deviceName;
                _foundAddress = e.DeviceData.RemoteAddress;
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
            if (e.IsConnected) return;
            if (!ReferenceEquals(sender, Volatile.Read(ref _client))) return;   // a stale client
            _dropReason = "Bluetooth connection lost";
            _wake.Set();
        }

        private void WritePacket(byte[] packet)
        {
            var client = Volatile.Read(ref _client) ?? throw new ObjectDisposedException("govee client");
            var write = _write ?? throw new ObjectDisposedException("govee characteristic");
            write.Value = packet;
            if (!client.WriteValueAsync(write).GetAwaiter().GetResult())
                throw new InvalidOperationException("GATT write returned false");
        }

        private void Drop(string reason)
        {
            _dropReason = null;
            CloseClient();
            ScheduleReconnect(reason);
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
            _write = null;
            if (client == null) return;
            try { client.ConnectionStateChanged -= OnConnectionStateChanged; } catch { }
            try { client.DisconnectAsync().Wait(1000); } catch { }
            try { client.Dispose(); } catch { }
        }
    }
}
