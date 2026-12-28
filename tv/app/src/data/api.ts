// What the screens talk to. Two implementations: the real one on the TV (service.ts) and an
// in-memory mock for a desktop browser (mock.ts). Wire types come from @ambilight/protocol.

import type { ServiceCaptureSettings, ServiceCommand, ServiceCommandResult, ServiceGoveeMode, ServiceOutputs, ServiceStatus } from '@ambilight/protocol';

/** Whether the launcher can reach the service, and its last status. */
export type ServiceLink =
  | { kind: 'checking' }
  /** not-running: the status port does not exist (requestRemoteMessagePort throws);
   *  not-responding: the port is there but no reply for 3 s, or sending failed;
   *  unavailable: this runtime has no message ports at all. */
  | { kind: 'down'; reason: 'not-running' | 'not-responding' | 'unavailable'; detail?: string }
  | { kind: 'up'; status: ServiceStatus };

export interface ServiceApi {
  /** Every status reply or link change. Returns an unsubscribe function. */
  subscribe(cb: (link: ServiceLink) => void): () => void;
  /** Sends one status request; the answer arrives through subscribe(). */
  requestStatus(): void;
  command(command: ServiceCommand): Promise<ServiceCommandResult>;
  /**
   * `set-outputs`: the Govee panel settings, applied live where the output allows it; the
   * service saves them on the TV. ok: false with the service's reason if they are invalid.
   */
  setOutputs(outputs: ServiceOutputs): Promise<ServiceCommandResult>;
  /**
   * `set-govee`: the Govee output's runtime mode (ambilight / manual / calibration).
   * Runtime-only, never saved. ok: false with the service's reason if it is invalid or the
   * output is off.
   */
  setGovee(mode: ServiceGoveeMode): Promise<ServiceCommandResult>;
  /**
   * `set-capture`: the capture delay, used from the next frame; the service saves it on the TV.
   * `delayMs: null` goes back to this TV's default. ok: false with the service's reason if invalid.
   */
  setCapture(capture: ServiceCaptureSettings): Promise<ServiceCommandResult>;
  /** Launches the service (AppControl command=start), the old launcher's *Start*. */
  start(): Promise<void>;
}

export interface PlatformApi {
  /** The launcher's version from config.xml, null when unknown. */
  appVersion(): string | null;
  /** The TV model (system info), null when unknown. */
  modelName(): string | null;
  exit(): void;
}

export interface Backend {
  service: ServiceApi;
  platform: PlatformApi;
}
