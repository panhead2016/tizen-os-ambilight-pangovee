// Turns the service status into what Home shows: status rows, the problem banner and the header pill.
// problem banner and the header pill. Same verdicts as the old launcher's status panel.

import { type CaptureStatus, type GoveeOutputStatus } from '@ambilight/protocol';
import type { ServiceLink } from './data';

export type Tone = 'ok' | 'warn' | 'bad' | 'off';

export interface Row {
  title: string;
  detail: string;
  value: string;
  tone: Tone;
}

export interface Problem {
  tone: 'warn' | 'bad';
  title: string;
  text: string;
  /** Technical detail (the service's error message), shown smaller. */
  detail?: string;
  hints?: string[];
  action?: 'start';
}

/** Capture "running" but no frame for this long. */
const STALL_MS = 2000;
export const fps = (c: CaptureStatus) => (c.frameMs && c.frameMs > 0 ? (1000 / c.frameMs).toFixed(1) : '0');

const retry = (c: CaptureStatus) => (c.retryInMs != null ? `retry in ${Math.ceil(c.retryInMs / 1000)} s` : '');

export const stalled = (c: CaptureStatus) => c.state === 'running' && (c.lastFrameAgoMs ?? 0) > STALL_MS;

/** The software capture of the video plane is the primary capture: the hardware one has no picture (or the TV lacks it). */
export const videoPlane = (c: CaptureStatus) => c.backend === 'videoPlane';
/** A software capture is the primary one: the video plane, or the screen capture on a TV with neither of the others. */
export const software = (c: CaptureStatus) => c.backend === 'videoPlane' || c.backend === 'screen';
/** "Video capture" / "Screen capture", for texts about the software capture in use. */
export const softwareName = (c: CaptureStatus) => (c.backend === 'screen' ? 'Screen capture' : 'Video capture');
/** Software-capture codes in the status that mean "no picture right now", not an error (tv/service/VideoPlaneCapture.cs). */
const NO_PICTURE = -1;
const PROTECTED = -4;
/**
 * The video plane has no picture: the TV shows a menu or an app (this one, too), or protected
 * video. The strip is dark until a picture comes back; it isn't a failure.
 */
export const noPicture = (c: CaptureStatus) =>
  software(c) && c.state === 'running' && c.reads != null && c.reads > 0 && (c.badReads ?? 0) >= c.reads
  && (c.lastBadRet === NO_PICTURE || c.lastBadRet === PROTECTED);
export const noPictureText = (c: CaptureStatus) =>
  c.lastBadRet === PROTECTED ? 'Protected video: the TV keeps it from apps'
    : c.backend === 'screen' ? 'No signal right now'
      : 'No video right now (a menu or an app is on screen)';

export const allReadsFail = (c: CaptureStatus) =>
  c.state === 'running' && c.reads != null && c.reads > 0 && (c.badReads ?? 0) >= c.reads && !noPicture(c);

/** Capture is producing colors right now (a video plane without a picture sends nothing). */
export const live = (c: CaptureStatus) => c.state === 'running' && !stalled(c) && !allReadsFail(c) && !noPicture(c);

export function captureRow(link: ServiceLink, compact: boolean): Row {
  const title = 'Screen capture';
  if (link.kind === 'checking') return { title, detail: 'Asking the service…', value: '—', tone: 'off' };
  if (link.kind === 'down') return { title, detail: 'The service is not running', value: '—', tone: 'off' };
  const c = link.status.capture;
  const hw = c.hw ? `${c.hw.fullW}×${c.hw.fullH}` : '';
  switch (c.state) {
    case 'waiting':
      return { title, detail: 'Waiting for the service', value: 'Starting', tone: 'off' };
    case 'starting':
      return {
        title, value: 'Starting', tone: 'warn',
        detail: c.hw ? `Hardware found (${hw}, ${c.hw.blocks} slots), waiting for the first frame` : 'Initialising…',
      };
    case 'paused':
      return { title, detail: 'Lighting is off', value: 'Paused', tone: 'off' };
    case 'failed':
      return {
        title, value: c.failure === 'hardware' ? 'Not ready' : 'Not available', tone: 'bad',
        detail: [c.failure === 'hardware' ? 'Hardware not ready' : 'Not available on this TV', retry(c)].filter(Boolean).join(' · '),
      };
    case 'running': {
      if (stalled(c)) return { title, detail: `No new frames for ${Math.round((c.lastFrameAgoMs ?? 0) / 1000)} s`, value: 'Stalled', tone: 'bad' };
      if (noPicture(c)) return { title, detail: `Software capture · ${noPictureText(c)}`, value: 'No picture', tone: 'off' };
      if (allReadsFail(c)) return { title, detail: `${software(c) ? softwareName(c) : 'The hardware'} returns errors (ret=${c.lastBadRet})`, value: 'Failing', tone: 'bad' };
      if (software(c)) return { title, detail: `Software capture (experimental) · ${fps(c)} fps`, value: 'Working', tone: 'ok' };
      const reads = c.badReads ? `${c.badReads} of ${c.reads} reads failed (ret=${c.lastBadRet})` : 'no failed reads';
      return {
        title, value: 'Working', tone: c.badReads ? 'warn' : 'ok',
        detail: [compact ? `${fps(c)} fps` : hw, reads].filter(Boolean).join(' · '),
      };
    }
  }
  return { title, detail: `Unknown state: ${String(c.state)}`, value: '—', tone: 'off' };
}

/** A Govee outage younger than this is a reconnect in flight, not an error (see goveeRow). */
const GOVEE_RECONNECT_GRACE_MS = 30000;

/**
 * The Govee BLE output's one-line state, shared by Home, the Govee panel and Diagnostics.
 * A service older than 1.6.0 has no govee section at all. While connected, a runtime mode
 * other than ambilight (set-govee, service 1.15.0+) names the value instead of Connected:
 * a picked colour is a lamp, not a feed.
 */
export function goveeRow(link: ServiceLink): Row {
  const title = 'Govee backlight';
  if (link.kind !== 'up') return { title, detail: '—', value: '—', tone: 'off' };
  const g: GoveeOutputStatus | undefined = link.status.govee;
  if (!g) return { title, detail: 'Not in this service build', value: '—', tone: 'off' };
  if (!g.enabled) return { title, detail: 'Not set up', value: 'Off', tone: 'off' };
  const session = g.session === 'aes_rc4_psk' ? 'Encrypted session' : 'Plaintext session';
  const name = g.deviceName ?? g.target;
  if (g.connected) {
    if (g.mode === 'manual') return { title, detail: `${name} · ${g.manualColor ?? 'Static colour'}`, value: 'Static colour', tone: 'ok' };
    if (g.mode === 'calibration') return { title, detail: `${name} · Zone check running`, value: 'Test pattern', tone: 'warn' };
    return { title, detail: `${name} · ${session}`, value: 'Connected', tone: 'ok' };
  }
  // The session self-heals: a stalled write drops it and the service
  // reconnects within seconds, so a fresh outage is a reconnect in flight
  // (amber), not a failure — presenting every blip as a red Error made the
  // app cry error constantly while the system was working. Only an outage
  // that persists past the grace escalates to Error, with the error text.
  // stateSince (epoch ms, service 1.8.1+) says when the state last
  // changed; a service without it gets the pre-1.8.1 behaviour — an error
  // shows as Error at once.
  const since = typeof g.stateSince === 'number' ? g.stateSince : null;
  const freshOutage = since != null && Date.now() - since < GOVEE_RECONNECT_GRACE_MS;
  // A recorded error outranks the bare not-connected state (the HyperHDR
  // row's order): the value says Error and the detail carries the error
  // text, on every surface this row feeds — Home's pill, the Outputs card
  // and Diagnostics. (v1.7.0 buried the error in the detail of a plain
  // "Not connected", and a failure before any address was known fell
  // through to "Searching".)
  if (g.lastError) {
    if (freshOutage) return { title, detail: `${name} · ${session}`, value: 'Reconnecting', tone: 'warn' };
    return { title, detail: `${name} · ${g.lastError}`, value: 'Error', tone: 'bad' };
  }
  if (g.deviceAddress) {
    if (freshOutage) return { title, detail: `${name} · ${session}`, value: 'Reconnecting', tone: 'warn' };
    return { title, detail: `${name} · ${session}`, value: 'Not connected', tone: 'bad' };
  }
  return { title, detail: `Searching for ${g.target} · ${session}`, value: 'Searching', tone: 'warn' };
}

/** Everything that needs the user's attention, most important first. */
export function problems(link: ServiceLink): Problem[] {
  if (link.kind === 'checking') return [];
  if (link.kind === 'down') {
    if (link.reason === 'unavailable') {
      return [{ tone: 'bad', title: 'The app cannot reach the Ambilight service', text: 'This TV does not offer the message ports the app uses to talk to the service.', detail: link.detail }];
    }
    return [{
      tone: 'bad', action: 'start',
      title: link.reason === 'not-running' ? 'Ambilight service is not running' : 'Ambilight service is not responding',
      text: 'The service captures the screen and sends the colors to the strip. It normally starts with the TV.',
      detail: link.detail,
    }];
  }

  const out: Problem[] = [];
  const s = link.status;
  const c = s.capture;
  if (c.state === 'failed' && (c.failure === 'library' || c.failure === 'symbols')) {
    out.push({
      tone: 'bad', title: 'This TV does not expose the capture API',
      text: software(c)
        ? `This TV has no hardware capture, and its ${softwareName(c).toLowerCase()} is not available to the app. A static color still works.`
        : 'The strip cannot follow the picture on this TV. A static color still works.',
      detail: c.error ?? undefined,
    });
  } else if (c.state === 'failed' && software(c)) {
    out.push({
      tone: 'bad', title: `${softwareName(c)} does not work right now`,
      text: `The TV's ${softwareName(c).toLowerCase()} keeps failing. The service tries again${c.retryInMs != null ? ` in ${Math.ceil(c.retryInMs / 1000)} s` : ''}.`,
      detail: c.error ?? undefined,
    });
  } else if (c.state === 'failed') {
    out.push({
      tone: 'bad', title: 'Capture does not work on this TV right now',
      text: `The TV's video processor reported an unusable state. The service tries again${c.retryInMs != null ? ` in ${Math.ceil(c.retryInMs / 1000)} s` : ''}.`,
      detail: c.error ?? undefined,
    });
  } else if (stalled(c)) {
    out.push({ tone: 'bad', title: 'Capture stalled', text: `No new frames for ${Math.round((c.lastFrameAgoMs ?? 0) / 1000)} s.` });
  } else if (allReadsFail(c)) {
    out.push(software(c)
      ? { tone: 'bad', title: `${softwareName(c)} returns errors`, text: `Every capture of the picture fails (ret=${c.lastBadRet}). The service gives up and retries if it goes on.` }
      : { tone: 'bad', title: 'Capture does not work on this TV', text: `Every read of the screen colors fails (ret=${c.lastBadRet}).` });
  }

  if (s.configWarnings.length) {
    out.push({
      tone: 'warn', title: 'The service settings have problems',
      text: 'res/ambilight.json in the TV package: the service uses its defaults where it can’t read a setting.',
      detail: s.configWarnings.join(' · '),
    });
  }
  return out;
}

export function summary(link: ServiceLink, list: Problem[]): { tone: Tone; text: string } {
  if (link.kind === 'checking') return { tone: 'off', text: 'Checking…' };
  if (link.kind === 'down') return { tone: 'bad', text: 'Not running' };
  const c = link.status.capture;
  if (c.state === 'failed' && (c.failure === 'library' || c.failure === 'symbols')) return { tone: 'bad', text: 'Not supported' };
  if (!list.length) return c.state === 'paused' ? { tone: 'off', text: 'Lighting off' } : { tone: 'ok', text: 'Everything works' };
  return list.some((p) => p.tone === 'bad') ? { tone: 'bad', text: 'Not working' } : { tone: 'warn', text: 'Needs attention' };
}
