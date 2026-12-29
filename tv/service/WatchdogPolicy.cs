using System;

namespace Service
{
    // The wake/rejoin policy (v1.15.1), split out of Service_App so the test
    // suite can exercise it (no Tizen dependencies — same pattern as
    // GoveeWatchdog).
    //
    // Why this exists (2026-12-28, log-verified on Dalton's S90F): the
    // service starts at TV boot via the manifest's on-boot="true", but a
    // wake from standby is not a boot. When the TV slept at 22:34 the
    // service process was terminated with it (the log stops mid-flow; on
    // wake the launcher's status port threw NotFoundError — the process
    // was gone, not wedged), and nothing relaunched it: Dalton had to
    // open the launcher and press Start. Three layers now cover the wake,
    // and this file holds the decisions two of them share:
    //
    //   * A recurring system alarm (AlarmManager, registered in OnCreate)
    //     delivers an AppControl with command=watchdog every
    //     AlarmPeriodSec. Alarms live in the system alarm manager, not in
    //     the process, so a tick that finds the service dead LAUNCHES it
    //     (the same AppControl path as the launcher's Start); a tick that
    //     finds it alive lands in OnAppControlReceived and is answered by
    //     the health check below — a healthy service is left exactly as
    //     it is, so the ticks are invisible while watching.
    //   * If a standby mode freezes the process instead of killing it
    //     (Tizen service apps can be suspended since 2.4), no alarm is
    //     needed: the 30 s resources timer wakes up late, the wall-clock
    //     gap gives the freeze away (WakeGapDetector), and the same
    //     health check runs.
    //   * The launcher also auto-starts the service when it finds the
    //     status port missing (tv/app/src/data/service.ts), so opening
    //     the app heals it even if both service-side layers fail.
    //
    // The health check is deliberately conservative — the same reason the
    // "start" AppControl is NOT simply replayed on a timer: a full
    // refresh restarts capture (a visible frame gap) and ends a pause.
    // A watchdog may only fix what is actually broken:
    //
    //   * capture paused by the user is left alone (a pause is a choice,
    //     not an outage);
    //   * capture with no chosen source is wedged or dead — Restart is
    //     its designed recovery (it skips final failures itself);
    //   * a Govee output that is not connected gets ReconnectNow, which
    //     only brings its next retry forward (the output's own backoff
    //     machinery keeps ownership of the session).
    static class WatchdogPolicy
    {
        // The alarm's period, and its first delay after registration.
        // 180 s bounds the worst case between the TV waking and the
        // service being relaunched to one period, averages half that,
        // and is far above the platform's inexact-alarm batching scale,
        // so the ticks cost nothing while the service is healthy.
        public const int AlarmPeriodSec = 180;

        // `settled`: false during the first seconds after a start, when no
        // chosen source yet is the normal state of a capture still starting
        // (an alarm tick can be the very control that launched the service,
        // and is then delivered to its fresh OnCreate). Restarting a
        // starting capture would be noise, not repair.
        public static bool ShouldRestartCapture(bool present, bool paused, bool hasChosenSource, bool settled)
            => present && settled && !paused && !hasChosenSource;

        public static bool ShouldReconnectGovee(bool present, bool connected)
            => present && !connected;
    }

    // Detects that time jumped while a periodic timer was supposed to be
    // running — the signature of the process (or the whole SoC) having
    // been suspended. Fed with WALL-CLOCK milliseconds: the monotonic
    // clock (Environment.TickCount64) stops during suspend-to-RAM on
    // Linux, so it cannot see the gap; the wall clock runs on.
    //
    // A false positive needs a >threshold forward wall-clock step while
    // the service runs normally (a large NTP correction); the cost of
    // one is a single health check that finds everything healthy and
    // does nothing. Backward steps (clock set back) are ignored.
    sealed class WakeGapDetector
    {
        public const long GapThresholdMs = 120_000;   // 4 missed 30 s ticks

        private long _lastMs;
        private bool _hasLast;

        // Returns the gap in ms when this feed reveals a suspension
        // (gap > GapThresholdMs), otherwise 0. The first feed only
        // establishes the baseline.
        public long Feed(long nowMs)
        {
            if (!_hasLast) { _hasLast = true; _lastMs = nowMs; return 0; }
            long gap = nowMs - _lastMs;
            _lastMs = nowMs;
            return gap > GapThresholdMs ? gap : 0;
        }
    }
}
