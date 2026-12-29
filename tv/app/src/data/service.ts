// Client of the TV service's local message port (tv/service/StatusPort.cs): IPC between the
// two apps of the package on the TV, nothing leaves the device. The messages are built and
// read by @ambilight/protocol (protocol/schemas/service); this file is the Tizen glue:
// the ports, the reply timeouts and the AppControl launch.
//
// Requests carry the launcher's own port (constants.messagePort.uiPort) as the reply port.

import {
  type MessagePortDataItem, type ServiceCommandResult, type ServiceReply,
  buildCommandRequest, buildSetCaptureRequest, buildSetGoveeRequest, buildSetOutputsRequest, buildStatusRequest, constants, parseServiceReply,
} from '@ambilight/protocol';
import type { ServiceApi, ServiceLink } from './api';

const { serviceAppId } = constants.tvApp;
const { servicePort, uiPort } = constants.messagePort;
/** The port is there but the service does not answer. */
const NO_REPLY_MS = 3000;
const COMMAND_TIMEOUT_MS = 3000;

interface PendingCommand {
  id: string;
  resolve: (r: ServiceCommandResult) => void;
  timer: number;
}

export function createServiceClient(tz: TizenApi.Tizen): ServiceApi {
  const listeners = new Set<(link: ServiceLink) => void>();
  const pending: PendingCommand[] = [];
  let nextId = 1;
  let localPort: TizenApi.LocalMessagePort | null = null;
  let portError = '';
  let waitingSince = 0; // first unanswered status request, 0 when the last one was answered

  const emit = (link: ServiceLink) => listeners.forEach((cb) => cb(link));

  // Launches the service with the same AppControl as the Start button.
  const launch = () =>
    new Promise<void>((resolve, reject) => {
      try {
        const control = new tz.ApplicationControl(
          'http://tizen.org/appcontrol/operation/default',
          null, null, null,
          [new tz.ApplicationControlData('command', ['start'])],
        );
        tz.application.launchAppControl(control, serviceAppId, () => resolve(), (err) => reject(new Error(err.message)));
      } catch (e) {
        reject(e instanceof Error ? e : new Error(String(e)));
      }
    });

  // The service starts with the TV, but a wake from standby does not relaunch
  // it (standby kills the process; only a real boot runs on-boot apps) — the
  // service's own alarm watchdog is the primary fix for that (1.15.1). This is
  // the fallback for when even that fails: while the launcher is open and the
  // status port is missing (the service process is provably gone), launch it
  // without waiting for the banner's Start press. Throttled: at most one
  // attempt per AUTO_START_RETRY_MS while it stays down, and the throttle
  // resets whenever the service answers, so a later death is retried at once.
  const AUTO_START_RETRY_MS = 10000;
  let lastAutoStartAt = 0;
  let autoStartPending = false;
  const maybeAutoStart = () => {
    const now = Date.now();
    if (autoStartPending || now - lastAutoStartAt < AUTO_START_RETRY_MS) return;
    autoStartPending = true;
    lastAutoStartAt = now;
    const done = () => { autoStartPending = false; };
    launch().then(done, (e) => { console.warn('Auto-start failed', e); done(); });
  };

  // A reply carries the id of its request. A reply without one comes from a service that
  // predates ids and answers in request order: it settles the oldest command. A reply whose
  // id is no longer pending (it timed out) is dropped instead of answering another command.
  const settle = (id: string | null, result: ServiceCommandResult) => {
    const i = id === null ? 0 : pending.findIndex((p) => p.id === id);
    if (i < 0 || i >= pending.length) return;
    const [p] = pending.splice(i, 1);
    clearTimeout(p.timer);
    p.resolve(result);
  };

  try {
    localPort = tz.messageport.requestLocalMessagePort(uiPort);
    localPort.addMessagePortListener((data) => {
      let reply: ServiceReply | null;
      try {
        reply = parseServiceReply(data);
      } catch (e) {
        console.warn('Bad reply from the service', e);
        // A malformed result can't be matched to its command; that command times out.
        return;
      }
      if (reply?.kind === 'status') {
        waitingSince = 0;
        lastAutoStartAt = 0; // it answers: the next outage gets an immediate attempt
        emit({ kind: 'up', status: reply.status });
      } else if (reply?.kind === 'result') {
        settle(reply.id, reply.result);
      }
    });
  } catch (e) {
    portError = e instanceof Error ? e.message : String(e);
  }

  // Throws NotFoundError while the service (or its port) is not up.
  const remote = () => tz.messageport.requestRemoteMessagePort(serviceAppId, servicePort);

  // One command request with a fresh id; resolves with the reply that carries that id.
  const send = (build: (id: string) => MessagePortDataItem[]) =>
    new Promise<ServiceCommandResult>((resolve) => {
      if (!localPort) return resolve({ ok: false, error: 'Message ports are unavailable' });
      let port: TizenApi.RemoteMessagePort;
      try {
        port = remote();
      } catch {
        return resolve({ ok: false, error: 'The service is not running' });
      }
      const entry: PendingCommand = {
        id: String(nextId++),
        resolve,
        timer: window.setTimeout(() => {
          const i = pending.indexOf(entry);
          if (i >= 0) pending.splice(i, 1);
          resolve({ ok: false, error: 'The service did not answer' });
        }, COMMAND_TIMEOUT_MS),
      };
      pending.push(entry);
      try {
        port.sendMessage(build(entry.id), localPort);
      } catch (e) {
        clearTimeout(entry.timer);
        pending.splice(pending.indexOf(entry), 1);
        resolve({ ok: false, error: e instanceof Error ? e.message : String(e) });
      }
    });

  return {
    subscribe(cb) {
      listeners.add(cb);
      return () => listeners.delete(cb);
    },

    requestStatus() {
      if (!localPort) {
        emit({ kind: 'down', reason: 'unavailable', detail: portError });
        return;
      }
      let port: TizenApi.RemoteMessagePort;
      try {
        port = remote();
      } catch {
        waitingSince = 0;
        emit({ kind: 'down', reason: 'not-running' });
        maybeAutoStart();
        return;
      }
      try {
        port.sendMessage(buildStatusRequest(), localPort);
      } catch (e) {
        emit({ kind: 'down', reason: 'not-responding', detail: e instanceof Error ? e.message : String(e) });
        return;
      }
      const now = Date.now();
      if (!waitingSince) waitingSince = now;
      else if (now - waitingSince > NO_REPLY_MS) emit({ kind: 'down', reason: 'not-responding' });
    },

    command: (command) => send((id) => buildCommandRequest(command, { id })),
    setOutputs: (outputs) => send((id) => buildSetOutputsRequest(outputs, { id })),
    setGovee: (mode) => send((id) => buildSetGoveeRequest(mode, { id })),
    setCapture: (capture) => send((id) => buildSetCaptureRequest(capture, { id })),

    start: launch,
  };
}
