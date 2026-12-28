using System;
using System.Threading;
using System.Threading.Tasks;

namespace Service
{
    // Liveness for the Govee session, split out of GoveeBleOutput so the test
    // suite can exercise it (no Tizen dependencies — same pattern as
    // GoveeCrypto).
    //
    // Why this exists (v1.7.0's silent death, 2026-12-28): the worker blocked
    // forever in WriteValueAsync(...).GetAwaiter().GetResult() when the link
    // dropped mid-write — the Tizen stack never completed the task — and
    // every recovery path (Drop, ScheduleReconnect, the lastError write, the
    // GoveeDisconnected log) lived on the far side of that call, in the
    // worker. The connection-state handler flipped the visible state, and
    // nothing else ever happened again. Two defences, both here:
    //
    //   * GoveeTaskWait — no wait in the Govee path is unbounded any more; a
    //     GATT operation that has not completed by its deadline is a failed
    //     operation, and the worker's normal Drop/reconnect handles it.
    //   * GoveeWatchdog — an independent thread watches for progress (a
    //     completed write, a notification from the lamp, a heartbeat sent)
    //     and, when a session that should be alive has made none for
    //     StallThresholdMs, forces the teardown + reconnect itself, loudly.
    //
    // The threshold is 10 s: the heartbeat cadence is 2 s, so 10 s is five
    // missed beats — and the lamp firmware itself drops a link with no write
    // for ~10–11 s (govee-ble-local), so a session with no progress for 10 s
    // is already dead, or the worker is stuck somewhere no single timeout
    // covers. Tripping sooner would fire on transient stack slowness;
    // tripping later would only delay the reconnect.
    sealed class GoveeWatchdog
    {
        public const int StallThresholdMs = 10000;

        private readonly object _gate = new object();
        private bool _active;
        private bool _tripped;          // the current stall episode was already reported
        private long _lastProgressTicks;
        private string _lastProgressKind = "none";

        public bool IsActive { get { lock (_gate) return _active; } }
        public string LastProgressKind { get { lock (_gate) return _lastProgressKind; } }

        // A GATT client exists / a session is being set up: progress is
        // measured from now, and a previous episode is forgotten.
        public void Activate(long nowTicks)
        {
            lock (_gate)
            {
                _active = true;
                _tripped = false;
                _lastProgressTicks = nowTicks;
                _lastProgressKind = "connect";
            }
        }

        // No client, no session: the watchdog has nothing to guard.
        public void Deactivate()
        {
            lock (_gate) { _active = false; _tripped = false; }
        }

        // Something the session did worked: a write completed ("write"), the
        // lamp answered ("ack"), a heartbeat went out ("heartbeat").
        public void Record(string kind, long nowTicks)
        {
            lock (_gate)
            {
                _lastProgressTicks = nowTicks;
                _lastProgressKind = kind;
                _tripped = false;
            }
        }

        // True exactly once per stall episode (the latch resets on the next
        // Record or Activate). stallMs / kind describe the stall for the log.
        public bool Evaluate(long nowTicks, out long stallMs, out string kind)
        {
            lock (_gate)
            {
                stallMs = nowTicks - _lastProgressTicks;
                kind = _lastProgressKind;
                if (!_active || _tripped || stallMs <= StallThresholdMs) return false;
                _tripped = true;
                return true;
            }
        }
    }

    // A bounded wait for a Task<bool>: the deadline replacement for
    // GetAwaiter().GetResult() on Tizen GATT calls. When the deadline passes
    // the wait throws TimeoutException and the caller abandons the task (it
    // belongs to a client that is being torn down anyway); a faulted task
    // surfaces its real exception, not an AggregateException.
    static class GoveeTaskWait
    {
        public static bool Result(Task<bool> task, int timeoutMs, CancellationToken token, string what)
        {
            bool completed;
            try { completed = task.Wait(timeoutMs, token); }
            catch (AggregateException ex) { throw ex.InnerException ?? ex; }
            if (!completed)
                throw new TimeoutException($"{what} did not complete within {timeoutMs} ms");
            // Already complete: GetResult returns (or throws the fault) at once.
            return task.GetAwaiter().GetResult();
        }
    }
}
