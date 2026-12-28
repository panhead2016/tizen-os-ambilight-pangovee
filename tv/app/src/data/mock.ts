// In-memory backend for a desktop browser (window.tizen is undefined there). Values like the
// design mockup: a QE50QN92D, 3840×2160, 2 slots, 20 ms, ~7.1 fps, the Govee H6098 connected
// over the encrypted session with 14 zones.
//
// ?state=ok           everything works (default)
// ?state=off          the service is not running ("Start" starts it)
// ?state=unsupported  the TV has no capture API (libvideoenhance.so missing)
// ?service=old        a service older than 1.15.0: no outputs.govee and no govee mode fields
// ?model=s90c         a QE65S90CATXXU, whose default delay is 35 ms (Config.ModelCaptureDelays)
//
// Capture source, on top of any state but unsupported:
// ?capture=videoPlane  the software capture of the video plane (a TV without the hardware one)
// ?capture=noPicture   the same with no video on screen (ret -1: a menu or this launcher)
// ?capture=screen      the screen capture (a TV with neither of the others, e.g. an AU9000)
// The frame time follows the delay (7 batches of 2 slots).

import {
  CAPTURE_DELAY_MS, type CaptureSettingsStatus, type ServiceCaptureSettings,
  type CaptureStatus, type GoveeOutputSettings, type OutputsStatus, type ServiceCommandResult,
  type ServiceGoveeMode, type ServiceStatus,
} from '@ambilight/protocol';
import type { Backend, ServiceLink } from './api';

export type MockState = 'ok' | 'off' | 'unsupported';

const delay = <T>(value: T, ms = 60) => new Promise<T>((r) => setTimeout(() => r(value), ms));

export function readMockState(search: string): MockState {
  const s = new URLSearchParams(search).get('state');
  return s === 'off' || s === 'unsupported' ? s : 'ok';
}

/** Batches per frame: 14 points, 2 slots. */
const BATCHES = 7;

// A sunset scene, EdgeFrame order: top L→R (4), right T→B (3), bottom R→L (4), left B→T (3).
const SCENE = [
  'F6B04A', 'F28C3B', 'E8663A', 'C94D4A',
  '9B4A63', '4A4E7A', '21406B',
  '1C3A63', '245A7A', '2E7186', '2A5E7F',
  '3B4F7A', '8E5A6E', 'E39A52',
];

function drift(hex: string, t: number, i: number): string {
  const k = Math.sin(t / 1500 + i) * 18;
  let out = '';
  for (let c = 0; c < 3; c++) {
    const v = Math.max(0, Math.min(255, parseInt(hex.slice(c * 2, c * 2 + 2), 16) + k));
    out += Math.round(v).toString(16).padStart(2, '0');
  }
  return out;
}

const PANEL_DEFAULT: GoveeOutputSettings = { enabled: true, brightness: 100, satBoost: 1.4, subtitleFilter: true, zoneStart: 11, zoneFlip: false };

export function createMock(state: MockState): Backend {
  const t0 = Date.now();
  const query = new URLSearchParams(location.search);
  const model = query.get('model') === 's90c' ? 'QE65S90CATXXU' : 'QE50QN92DATXXU';
  const oldService = query.get('service') === 'old';
  const plane = query.get('capture');
  const defaultDelayMs = /^[A-Z]{2}\d{2,3}S90C/.test(model) ? 35 : 20;
  /** set-capture's delay, null = none saved. */
  let savedDelayMs: number | null = null;
  const delayMs = () => savedDelayMs ?? defaultDelayMs;
  const frameMs = () => delayMs() * BATCHES;
  let serviceUp = state !== 'off';
  let paused = false;
  let framesSent = 0;
  const outputs: OutputsStatus = { source: 'package', ...(oldService ? {} : { govee: { ...PANEL_DEFAULT } }) };
  /** The set-govee runtime mode; ambilight until the panel picks another. */
  let goveeMode: ServiceGoveeMode = { mode: 'ambilight' };
  const listeners = new Set<(l: ServiceLink) => void>();

  const captureRuns = () => state !== 'unsupported' && !paused;

  function capture(now: number): CaptureStatus {
    if (state === 'unsupported') {
      const attempts = 3 + Math.floor((now - t0) / 30000);
      return {
        state: 'failed', failure: 'library', failedAttempts: attempts, frames: 0,
        error: 'libvideoenhance.so: cannot open shared object file: No such file or directory',
        retryInMs: 30000 - ((now - t0) % 30000),
      };
    }
    if (plane === 'videoPlane' || plane === 'noPicture' || plane === 'screen') {
      const frames = Math.floor((now - t0) / 80);
      const base = { backend: plane === 'screen' ? 'screen' as const : 'videoPlane' as const, failure: null, error: null, failedAttempts: 0, frames };
      if (paused) return { ...base, state: 'paused' };
      const picture = plane !== 'noPicture';
      return {
        ...base, state: 'running', frameMs: picture ? 80 : 0, lastFrameAgoMs: (now - t0) % 80,
        reads: 1, badReads: picture ? 0 : 1, lastBadRet: picture ? 0 : -1,
        h: 4, v: 3, rgb: picture ? SCENE.map((c, i) => drift(c, now - t0, i)).join('') : '0'.repeat(84),
      };
    }
    const hw = { ret: 0, blocks: 2, blockW: 16, blockH: 16, fullW: 3840, fullH: 2160, hwDelayMs: 20, delayMs: delayMs() };
    const frames = Math.floor((now - t0) / frameMs());
    if (paused) return { state: 'paused', failure: null, error: null, failedAttempts: 0, hw, frames };
    return {
      state: 'running', failure: null, error: null, failedAttempts: 0, hw, frames,
      frameMs: frameMs(), lastFrameAgoMs: (now - t0) % frameMs(), reads: 14, badReads: 0, lastBadRet: 0,
      h: 4, v: 3, rgb: SCENE.map((c, i) => drift(c, now - t0, i)).join(''),
    };
  }

  // Checks like the service's (OutputConfig.ParseCommand): the whole command fails on any problem.
  function setOutputs(o: { govee?: GoveeOutputSettings }): Promise<ServiceCommandResult> {
    if (!serviceUp) return delay({ ok: false, error: 'The service is not running' });
    if (oldService) return delay({ ok: false, error: 'invalid outputs: unknown key govee' });
    if (o.govee) {
      const g = o.govee;
      const errors: string[] = [];
      if (!Number.isInteger(g.brightness) || g.brightness < 0 || g.brightness > 100) errors.push('govee.brightness must be an integer 0..100');
      if (typeof g.satBoost !== 'number' || g.satBoost < 1.0 || g.satBoost > 3.0) errors.push('govee.satBoost must be a number 1..3');
      if (!Number.isInteger(g.zoneStart) || g.zoneStart < 0 || g.zoneStart > 13) errors.push('govee.zoneStart must be an integer 0..13');
      if (errors.length) return delay({ ok: false, error: `invalid outputs: ${errors.join('; ')}` });
      outputs.govee = { ...g };
      outputs.source = 'saved';
    }
    return delay({ ok: true, error: null }, 150);
  }

  // Checks like the service's (GoveeModeRequest.Parse); the mode applies at once.
  function setGovee(m: ServiceGoveeMode): Promise<ServiceCommandResult> {
    if (!serviceUp) return delay({ ok: false, error: 'The service is not running' });
    if (oldService) return delay({ ok: false, error: 'unknown command "set-govee" (expected pause, resume, rediscover, set-outputs or set-capture)' });
    if (!outputs.govee?.enabled) return delay({ ok: false, error: 'set-govee failed: the Govee output is off' });
    if (m.mode === 'manual' && !m.color) return delay({ ok: false, error: 'invalid govee mode: color is missing (manual mode needs a "#RRGGBB" color)' });
    if (m.mode !== 'manual' && m.color) return delay({ ok: false, error: 'invalid govee mode: color is only allowed with mode "manual"' });
    goveeMode = m.mode === 'manual' ? { mode: 'manual', color: m.color!.toUpperCase() } : { mode: m.mode };
    return delay({ ok: true, error: null }, 60);
  }

  // Checks like the service's (CaptureSettings.Parse).
  function setCapture(c: ServiceCaptureSettings): Promise<ServiceCommandResult> {
    if (!serviceUp) return delay({ ok: false, error: 'The service is not running' });
    const d = c.delayMs;
    if (d !== null && !(Number.isInteger(d) && d >= CAPTURE_DELAY_MS.min && d <= CAPTURE_DELAY_MS.max)) {
      return delay({ ok: false, error: `invalid capture settings: delayMs must be null or an integer ${CAPTURE_DELAY_MS.min}..${CAPTURE_DELAY_MS.max}` });
    }
    savedDelayMs = d;
    return delay({ ok: true, error: null }, 150);
  }

  function captureSettings(): CaptureSettingsStatus {
    return {
      delayMs: delayMs(),
      source: savedDelayMs !== null ? 'saved' : defaultDelayMs !== 20 ? 'model' : 'default',
      defaultDelayMs,
      model,
    };
  }

  function status(now: number): ServiceStatus {
    if (captureRuns() && outputs.govee?.enabled) framesSent += 7;
    return {
      version: '1.15.0',
      capture: capture(now),
      ...(oldService ? {} : { captureSettings: captureSettings() }),
      govee: oldService
        ? { enabled: true, target: 'Govee_H6098', deviceName: 'Govee_H6098_2A79', deviceAddress: 'E8:6E:82:C6:2A:79', connected: true, session: 'aes_rc4_psk' as const, zones: 14, stateSince: now, framesSent, writeErrors: 0, notifications: framesSent, lastError: null }
        : outputs.govee?.enabled
          ? {
            enabled: true, target: 'Govee_H6098', deviceName: 'Govee_H6098_2A79', deviceAddress: 'E8:6E:82:C6:2A:79', connected: true, session: 'aes_rc4_psk' as const, zones: 14, stateSince: now, framesSent, writeErrors: 0, notifications: framesSent, lastError: null,
            mode: goveeMode.mode, manualColor: goveeMode.mode === 'manual' ? goveeMode.color ?? null : null,
          }
          : { enabled: false },
      outputs: { source: outputs.source, ...(outputs.govee ? { govee: { ...outputs.govee } } : {}) },
      configWarnings: [],
    };
  }

  function command(name: string): Promise<ServiceCommandResult> {
    if (!serviceUp) return delay({ ok: false, error: 'The service is not running' });
    if (name === 'pause') paused = true;
    else if (name === 'resume') paused = false;
    else if (name === 'rediscover') { /* the log hosts are not modelled in the preview */ }
    else return delay({ ok: false, error: `Unknown command ${name}` });
    return delay({ ok: true, error: null });
  }

  return {
    service: {
      subscribe(cb) {
        listeners.add(cb);
        return () => listeners.delete(cb);
      },
      requestStatus() {
        const link: ServiceLink = serviceUp ? { kind: 'up', status: status(Date.now()) } : { kind: 'down', reason: 'not-running' };
        setTimeout(() => listeners.forEach((cb) => cb(link)), 20);
      },
      command,
      setOutputs,
      setGovee,
      setCapture,
      start() {
        setTimeout(() => { serviceUp = true; }, 800);
        return delay(undefined, 100);
      },
    },
    platform: {
      appVersion: () => '1.15.0',
      modelName: () => model,
      exit: () => console.info('[mock] exit()'),
    },
  };
}
