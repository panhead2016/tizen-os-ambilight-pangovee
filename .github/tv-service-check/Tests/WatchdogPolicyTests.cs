// Tests for the wake/rejoin policy (tv/service/WatchdogPolicy.cs) — the
// v1.15.1 fix for the service not coming back after the TV sleeps
// (2026-12-28): on-boot starts the service at a real boot, but a wake from
// standby is not a boot, and the killed process had no way back except the
// launcher's Start button. These pin the two properties the fix rests on:
// the health check behind every watchdog tick repairs only what is broken
// (never a healthy capture, never a user's pause, never a capture still
// starting), and the wake-gap detector fires on a suspension-sized
// wall-clock jump and on nothing else.
using System;

namespace Service
{
    static partial class Program
    {
        private static void WatchdogPolicyTests()
        {
            // ---- the health check's truth table

            // Healthy: capture running with a chosen source, lamp connected.
            Check(!WatchdogPolicy.ShouldRestartCapture(true, false, true, true),
                "watchdog: healthy capture is left alone");
            Check(!WatchdogPolicy.ShouldReconnectGovee(true, true),
                "watchdog: connected lamp is left alone");

            // The outage the tick exists for: no chosen source, lamp down.
            Check(WatchdogPolicy.ShouldRestartCapture(true, false, false, true),
                "watchdog: capture with no chosen source is restarted");
            Check(WatchdogPolicy.ShouldReconnectGovee(true, false),
                "watchdog: disconnected lamp is reconnected");

            // A pause is a choice, not an outage — even with nothing chosen.
            Check(!WatchdogPolicy.ShouldRestartCapture(true, true, false, true),
                "watchdog: paused capture is never restarted");

            // Still starting (an alarm tick can be the control that launched
            // the service): no chosen source yet is normal, not a wedge.
            Check(!WatchdogPolicy.ShouldRestartCapture(true, false, false, false),
                "watchdog: a capture still starting is left alone");

            // Nothing there (not constructed yet / output off): nothing to do.
            Check(!WatchdogPolicy.ShouldRestartCapture(false, false, false, true),
                "watchdog: no capture, no restart");
            Check(!WatchdogPolicy.ShouldReconnectGovee(false, false),
                "watchdog: no output, no reconnect");

            // ---- the wake-gap detector

            const long t0 = 1_700_000_000_000; // wall-clock ms, value irrelevant

            // The first feed only baselines, however late it comes.
            var gap = new WakeGapDetector();
            Check(gap.Feed(t0) == 0, "wake-gap: first feed baselines");

            // Ordinary 30 s ticks: no gap, at and below the threshold.
            Check(gap.Feed(t0 + 30_000) == 0, "wake-gap: a normal tick is no gap");
            Check(gap.Feed(t0 + 30_000 + WakeGapDetector.GapThresholdMs) == 0,
                "wake-gap: exactly the threshold is no gap");

            // A suspension: the next tick lands threshold+ late and reports
            // the full gap; the tick after that is ordinary again.
            var slept = new WakeGapDetector();
            slept.Feed(t0);
            slept.Feed(t0 + 30_000);
            long g = slept.Feed(t0 + 30_000 + 3_600_000);
            Check(g == 3_600_000, "wake-gap: an hour's suspension reports its gap");
            Check(slept.Feed(t0 + 30_000 + 3_600_000 + 30_000) == 0,
                "wake-gap: the tick after a suspension is ordinary");

            // A backward clock step (NTP set-back) is not a wake.
            var back = new WakeGapDetector();
            back.Feed(t0 + 10_000_000);
            Check(back.Feed(t0) == 0, "wake-gap: a backward step is ignored");
        }
    }
}
