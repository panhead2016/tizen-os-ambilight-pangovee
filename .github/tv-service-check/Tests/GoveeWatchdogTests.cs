// Tests for the Govee liveness pieces (GoveeWatchdog + GoveeTaskWait) — the
// v1.7.1 fix for the worker dying silently on the TV (2026-12-28): the
// worker blocked forever in an unbounded GetResult() on a GATT write whose
// task the Tizen stack never completed after the link dropped, and every
// error path lived behind that call. These pin the two properties the fix
// rests on: a stall is reported once, with its duration and last progress
// kind, and only while a session is supposed to be alive; and a bounded
// wait returns, times out, or surfaces the real exception — never blocks.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Service
{
    static partial class Program
    {
        private static void GoveeWatchdogTests()
        {
            const long t0 = 1_000_000;

            // Inactive (no client): never trips, however long the gap.
            var idle = new GoveeWatchdog();
            Check(!idle.Evaluate(t0 + 60_000, out _, out _), "watchdog: inactive never trips");

            // Fresh activation: no trip at exactly the threshold…
            var wd = new GoveeWatchdog();
            wd.Activate(t0);
            Check(!wd.Evaluate(t0 + GoveeWatchdog.StallThresholdMs, out _, out _),
                "watchdog: no trip at exactly the threshold");
            // …a trip past it, reporting the stall and the last progress kind.
            Check(wd.Evaluate(t0 + GoveeWatchdog.StallThresholdMs + 1, out long stall, out string kind)
                  && stall == GoveeWatchdog.StallThresholdMs + 1 && kind == "connect",
                "watchdog: trips past the threshold, reporting stall + last kind");
            // Latched: the same episode does not trip twice.
            Check(!wd.Evaluate(t0 + 99_000, out _, out _), "watchdog: trip latches once per episode");
            // Progress clears the latch and restarts the stall clock.
            wd.Record("ack", t0 + 100_000);
            Check(!wd.Evaluate(t0 + 100_000 + GoveeWatchdog.StallThresholdMs, out _, out _),
                "watchdog: progress restarts the stall clock");
            Check(wd.Evaluate(t0 + 100_000 + GoveeWatchdog.StallThresholdMs + 5, out _, out string kind2)
                  && kind2 == "ack",
                "watchdog: trips again after progress, with the new kind");
            // Deactivation silences it.
            wd.Deactivate();
            Check(!wd.Evaluate(t0 + 999_000, out _, out _), "watchdog: deactivated never trips");

            // The traffic definition (v1.11.0): progress is a lamp
            // notification ("ack") OR a completed write ("write") —
            // either one alone keeps the session judged alive, because
            // the lamp is answering or the stack is completing. What a
            // single wedged write used to do — kill the session at its
            // own 1.5 s bound — no longer exists; this watchdog is the
            // only traffic judge.
            var traffic = new GoveeWatchdog();
            traffic.Activate(t0);
            traffic.Record("write", t0 + 9_000);
            Check(!traffic.Evaluate(t0 + 9_000 + GoveeWatchdog.StallThresholdMs, out _, out _),
                "watchdog: a write completion alone is traffic (no trip at the threshold)");
            traffic.Record("ack", t0 + 19_000);
            Check(!traffic.Evaluate(t0 + 19_000 + GoveeWatchdog.StallThresholdMs, out _, out _),
                "watchdog: a lamp notification alone is traffic (no trip at the threshold)");
            Check(traffic.Evaluate(t0 + 19_000 + GoveeWatchdog.StallThresholdMs + 1, out _, out string kind3)
                  && kind3 == "ack",
                "watchdog: silence from both is the only trip");

            // Bounded wait: a completed task gives its result.
            Check(GoveeTaskWait.Result(Task.FromResult(true), 1000, CancellationToken.None, "test write"),
                "taskwait: completed task returns its result");
            Check(!GoveeTaskWait.Result(Task.FromResult(false), 1000, CancellationToken.None, "test write"),
                "taskwait: completed false returns false");
            // A task that never completes times out instead of blocking —
            // the exact shape of the v1.7.0 wedge.
            var never = new TaskCompletionSource<bool>();
            string timeoutMessage = null;
            try { GoveeTaskWait.Result(never.Task, 100, CancellationToken.None, "test write"); }
            catch (TimeoutException ex) { timeoutMessage = ex.Message; }
            Check(timeoutMessage != null && timeoutMessage.Contains("test write"),
                "taskwait: uncompleted task times out, naming the operation");
            // A faulted task surfaces the real exception, not an AggregateException.
            string faultMessage = null;
            try { GoveeTaskWait.Result(Task.FromException<bool>(new InvalidOperationException("boom")), 1000, CancellationToken.None, "test write"); }
            catch (InvalidOperationException ex) { faultMessage = ex.Message; }
            Check(faultMessage == "boom", "taskwait: faulted task unwraps the real exception");
        }
    }
}
