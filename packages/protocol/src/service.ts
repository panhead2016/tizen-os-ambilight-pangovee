// TV UI ↔ TV service messages over Tizen MessagePort (protocol/schemas/service).
//
//   const local = tizen.messageport.requestLocalMessagePort(constants.messagePort.uiPort)
//   local.addMessagePortListener((data) => { const reply = parseServiceReply(data); … })
//   tizen.messageport
//     .requestRemoteMessagePort(constants.tvApp.serviceAppId, constants.messagePort.servicePort)
//     .sendMessage(buildStatusRequest(), local)
import { constants } from './generated/constants.ts'
import { CaptureDelaySourceValues, CaptureFailureValues, CaptureStateValues, OutputsSourceValues, ServiceCommandValues } from './generated/types.ts'
import type { ServiceCaptureSettings, ServiceCommand, ServiceCommandResult, ServiceGoveeMode, ServiceOutputs, ServiceStatus } from './generated/types.ts'

/** One entry of a MessagePort message, as tizen.messageport sends and delivers it. */
export interface MessagePortDataItem {
  key: string
  value: string | string[] | number[] | number[][]
}

export type ServiceReply =
  | { kind: 'status'; status: ServiceStatus }
  /** `id`: the command request's id, echoed by the service; null if the request had none. */
  | { kind: 'result'; id: string | null; result: ServiceCommandResult }

/** Options of a command request. */
export interface CommandRequestOptions {
  /**
   * Request id (at most 64 characters), echoed in the reply's `id`, so a reply that arrives
   * late can be matched to its request. Left out: the reply has no id either.
   */
  id?: string
}

/** Longest request id the service accepts (command-request.schema.json `commandId`). */
export const MAX_COMMAND_ID_LENGTH = 64

/** A reply that doesn't match protocol/schemas/service. */
export class ServiceReplyError extends Error {
  /**
   * Which reply was malformed, a `status` or a `result` one (e.g. to fail the pending command
   * on a bad `result`); null when that isn't known (a message with both keys).
   */
  readonly reply: ServiceReply['kind'] | null

  constructor(message: string, reply: ServiceReply['kind'] | null = null) {
    super(message)
    this.name = 'ServiceReplyError'
    this.reply = reply
  }
}

const mp = constants.messagePort

/** {request: "status"} — the service answers with a `status` reply. */
export function buildStatusRequest(): MessagePortDataItem[] {
  return [{ key: mp.requestKey, value: 'status' }]
}

/** {request: "command", command, id?} — the service answers with a `result` reply. */
export function buildCommandRequest(command: ServiceCommand, options: CommandRequestOptions = {}): MessagePortDataItem[] {
  if (!(ServiceCommandValues as readonly string[]).includes(command)) {
    throw new TypeError(`Unknown service command: ${String(command)}`)
  }
  return [
    { key: mp.requestKey, value: 'command' },
    { key: mp.commandKey, value: command },
    ...idItem(options.id),
  ]
}

/**
 * {request: "command", command: "set-outputs", outputs: "<JSON>", id?} — sets the Govee panel,
 * live where the output allows it, and saves it on the TV. Only the keys of ServiceOutputs are
 * sent (extra properties of the object are left out); a missing `govee` section sends an empty
 * object, which the service takes as "change nothing". The service checks the values and
 * answers ok: false if one is invalid; this throws TypeError only for what isn't
 * ServiceOutputs at all.
 */
export function buildSetOutputsRequest(outputs: ServiceOutputs, options: CommandRequestOptions = {}): MessagePortDataItem[] {
  if (outputs == null) throw new TypeError('outputs must be an object')
  const govee = outputs?.govee
  const payload: ServiceOutputs = {}
  if (govee !== undefined) {
    if (typeof govee?.enabled !== 'boolean') throw new TypeError('outputs.govee.enabled must be a boolean')
    if (typeof govee.brightness !== 'number') throw new TypeError('outputs.govee.brightness must be a number')
    if (typeof govee.satBoost !== 'number') throw new TypeError('outputs.govee.satBoost must be a number')
    if (typeof govee.subtitleFilter !== 'boolean') throw new TypeError('outputs.govee.subtitleFilter must be a boolean')
    if (typeof govee.zoneStart !== 'number') throw new TypeError('outputs.govee.zoneStart must be a number')
    if (typeof govee.zoneFlip !== 'boolean') throw new TypeError('outputs.govee.zoneFlip must be a boolean')
    payload.govee = {
      enabled: govee.enabled,
      brightness: govee.brightness,
      satBoost: govee.satBoost,
      subtitleFilter: govee.subtitleFilter,
      zoneStart: govee.zoneStart,
      zoneFlip: govee.zoneFlip,
    }
  }
  return [
    { key: mp.requestKey, value: 'command' },
    { key: mp.commandKey, value: 'set-outputs' },
    { key: mp.outputsKey, value: JSON.stringify(payload) },
    ...idItem(options.id),
  ]
}

/** Modes of a `set-govee` request (govee.schema.json). */
export const GOVEE_MODES = ['ambilight', 'manual', 'calibration'] as const

/**
 * {request: "command", command: "set-govee", govee: "<JSON>", id?} — switches the Govee
 * output's runtime mode. Runtime-only: nothing is saved. `color` is required exactly when
 * the mode is `manual`; this throws TypeError for anything else malformed.
 */
export function buildSetGoveeRequest(mode: ServiceGoveeMode, options: CommandRequestOptions = {}): MessagePortDataItem[] {
  if (!(GOVEE_MODES as readonly string[]).includes(mode?.mode)) {
    throw new TypeError(`govee.mode must be one of ${GOVEE_MODES.join(', ')}`)
  }
  if (mode.mode === 'manual') {
    if (typeof mode.color !== 'string' || !/^#[0-9A-Fa-f]{6}$/.test(mode.color)) {
      throw new TypeError('govee.color must be a "#RRGGBB" string in manual mode')
    }
  } else if (mode.color !== undefined) {
    throw new TypeError('govee.color is only allowed in manual mode')
  }
  const payload: ServiceGoveeMode = mode.mode === 'manual' ? { mode: mode.mode, color: mode.color } : { mode: mode.mode }
  return [
    { key: mp.requestKey, value: 'command' },
    { key: mp.commandKey, value: 'set-govee' },
    { key: mp.goveeKey, value: JSON.stringify(payload) },
    ...idItem(options.id),
  ]
}

/** Range of ServiceCaptureSettings.delayMs (capture.schema.json). */
export const CAPTURE_DELAY_MS = { min: 20, max: 100 } as const

/**
 * {request: "command", command: "set-capture", capture: "<JSON>", id?} — sets the capture delay,
 * live, and saves it on the TV; `delayMs: null` goes back to this TV's default. Throws TypeError
 * for a delay that is not null or an integer in CAPTURE_DELAY_MS.
 */
export function buildSetCaptureRequest(capture: ServiceCaptureSettings, options: CommandRequestOptions = {}): MessagePortDataItem[] {
  const delayMs = capture?.delayMs
  if (delayMs !== null && !(Number.isInteger(delayMs) && delayMs >= CAPTURE_DELAY_MS.min && delayMs <= CAPTURE_DELAY_MS.max)) {
    throw new TypeError(`capture.delayMs must be null or an integer from ${CAPTURE_DELAY_MS.min} to ${CAPTURE_DELAY_MS.max}`)
  }
  const payload: ServiceCaptureSettings = { delayMs }
  return [
    { key: mp.requestKey, value: 'command' },
    { key: mp.commandKey, value: 'set-capture' },
    { key: mp.captureKey, value: JSON.stringify(payload) },
    ...idItem(options.id),
  ]
}

function idItem(id: string | undefined): MessagePortDataItem[] {
  if (id === undefined) return []
  if (typeof id !== 'string' || id.length > MAX_COMMAND_ID_LENGTH) {
    throw new TypeError(`Command id must be a string of at most ${MAX_COMMAND_ID_LENGTH} characters`)
  }
  return [{ key: mp.idKey, value: id }]
}

/**
 * Reads a message received on the UI port. Returns null for a message that is neither a
 * `status` nor a `result` reply; throws ServiceReplyError for a malformed one.
 */
export function parseServiceReply(data: readonly MessagePortDataItem[]): ServiceReply | null {
  const status = data.find((item) => item.key === mp.statusKey)
  const result = data.find((item) => item.key === mp.resultKey)
  if (status && result) throw new ServiceReplyError(`Reply has both "${mp.statusKey}" and "${mp.resultKey}"`)
  if (status) return { kind: 'status', status: tagged('status', () => parseServiceStatus(stringValue(status))) }
  if (result) {
    const idEntry = data.find((item) => item.key === mp.idKey)
    const id = idEntry ? tagged('result', () => stringValue(idEntry)) : null
    return { kind: 'result', id, result: tagged('result', () => parseCommandResult(stringValue(result))) }
  }
  return null
}

/** Parses and checks the ServiceStatus JSON (structure and enums, not every optional field). */
export function parseServiceStatus(json: string): ServiceStatus {
  return tagged('status', () => checkServiceStatus(parseObject(json, 'status')))
}

/** Parses and checks the ServiceCommandResult JSON. */
export function parseCommandResult(json: string): ServiceCommandResult {
  return tagged('result', () => checkCommandResult(parseObject(json, 'result')))
}

type Json = Record<string, unknown>

function checkServiceStatus(s: Json): ServiceStatus {
  expect(s.version === null || typeof s.version === 'string', 'status.version')
  expect(Array.isArray(s.configWarnings) && s.configWarnings.every((w) => typeof w === 'string'), 'status.configWarnings')

  const c = object(s.capture, 'status.capture')
  expect(oneOf(c.state, CaptureStateValues), 'status.capture.state')
  expect(c.failure === null || oneOf(c.failure, CaptureFailureValues), 'status.capture.failure')
  expect(c.error === null || typeof c.error === 'string', 'status.capture.error')
  expect(typeof c.failedAttempts === 'number', 'status.capture.failedAttempts')
  expect(typeof c.frames === 'number', 'status.capture.frames')
  expect(c.rgb === undefined || (typeof c.rgb === 'string' && typeof c.h === 'number' && typeof c.v === 'number'), 'status.capture.rgb')

  // Missing from services older than 1.4.0 (a launcher can meet one still running after an update).
  if (s.captureSettings !== undefined) {
    const cs = object(s.captureSettings, 'status.captureSettings')
    expect(typeof cs.delayMs === 'number' && typeof cs.defaultDelayMs === 'number', 'status.captureSettings delays')
    expect(oneOf(cs.source, CaptureDelaySourceValues), 'status.captureSettings.source')
    expect(cs.model === null || typeof cs.model === 'string', 'status.captureSettings.model')
  }

  const g = object(s.govee, 'status.govee')
  expect(typeof g.enabled === 'boolean', 'status.govee.enabled')
  if (g.enabled) {
    expect(typeof g.target === 'string' && typeof g.connected === 'boolean', 'status.govee')
    expect(typeof g.framesSent === 'number' && typeof g.notifications === 'number', 'status.govee counters')
    // Missing from services older than 1.15.0.
    if (g.mode !== undefined) expect(oneOf(g.mode, GOVEE_MODES), 'status.govee.mode')
    if (g.manualColor !== undefined) expect(g.manualColor === null || typeof g.manualColor === 'string', 'status.govee.manualColor')
  }

  const o = object(s.outputs, 'status.outputs')
  expect(oneOf(o.source, OutputsSourceValues), 'status.outputs.source')
  // Missing from services older than 1.15.0.
  if (o.govee !== undefined) {
    const og = object(o.govee, 'status.outputs.govee')
    expect(typeof og.enabled === 'boolean' && typeof og.subtitleFilter === 'boolean' && typeof og.zoneFlip === 'boolean', 'status.outputs.govee switches')
    expect(typeof og.brightness === 'number' && typeof og.satBoost === 'number' && typeof og.zoneStart === 'number', 'status.outputs.govee values')
  }
  return s as unknown as ServiceStatus
}

function checkCommandResult(r: Json): ServiceCommandResult {
  expect(typeof r.ok === 'boolean', 'result.ok')
  expect(r.error === null || typeof r.error === 'string', 'result.error')
  return r as unknown as ServiceCommandResult
}

/** Runs `read`, marking a ServiceReplyError it throws as one about a `reply` reply. */
function tagged<T>(reply: ServiceReply['kind'], read: () => T): T {
  try {
    return read()
  } catch (e) {
    throw e instanceof ServiceReplyError && e.reply === null ? new ServiceReplyError(e.message, reply) : e
  }
}

function stringValue(item: MessagePortDataItem): string {
  if (typeof item.value !== 'string') throw new ServiceReplyError(`"${item.key}" is not a string`)
  return item.value
}

function parseObject(json: string, what: string): Json {
  let value: unknown
  try {
    value = JSON.parse(json)
  } catch (e) {
    throw new ServiceReplyError(`${what} is not JSON: ${e instanceof Error ? e.message : String(e)}`)
  }
  return object(value, what)
}

function object(value: unknown, what: string): Json {
  expect(typeof value === 'object' && value !== null && !Array.isArray(value), what)
  return value as Json
}

function oneOf(value: unknown, values: readonly string[]): boolean {
  return typeof value === 'string' && values.includes(value)
}

function expect(ok: boolean, what: string): void {
  if (!ok) throw new ServiceReplyError(`Unexpected ${what} in the service reply`)
}
