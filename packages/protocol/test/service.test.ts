import assert from 'node:assert/strict'
import { describe, it } from 'node:test'
import { readFileSync } from 'node:fs'
import {
  CAPTURE_DELAY_MS,
  MAX_COMMAND_ID_LENGTH,
  ServiceReplyError,
  buildCommandRequest,
  buildSetCaptureRequest,
  buildSetGoveeRequest,
  buildSetOutputsRequest,
  buildStatusRequest,
  constants,
  parseCommandResult,
  parseServiceReply,
  parseServiceStatus,
} from '../src/index.ts'
import type { MessagePortDataItem, ServiceCaptureSettings, ServiceCommand, ServiceGoveeMode, ServiceOutputs } from '../src/index.ts'
import { fixture, fixtureText } from './fixtures.ts'

const schemaFile = (name: string) =>
  JSON.parse(readFileSync(new URL(`../../../protocol/schemas/service/${name}.schema.json`, import.meta.url), 'utf8'))

// A bundle fixture ({key: value}) as the [{key, value}] array tizen.messageport delivers.
const asItems = (bundle: Record<string, string>): MessagePortDataItem[] =>
  Object.entries(bundle).map(([key, value]) => ({ key, value }))

describe('requests', () => {
  it('builds the status request', () => {
    assert.deepEqual(buildStatusRequest(), asItems(fixture('service/status-request')))
  })

  it('builds command requests', () => {
    assert.deepEqual(buildCommandRequest('pause'), asItems(fixture('service/command-request')))
    assert.deepEqual(buildCommandRequest('rediscover'), [
      { key: 'request', value: 'command' },
      { key: 'command', value: 'rediscover' },
    ])
  })

  it('rejects unknown commands from untyped callers', () => {
    assert.throws(() => buildCommandRequest('reboot' as ServiceCommand), TypeError)
    assert.throws(() => buildCommandRequest('set-outputs' as ServiceCommand), TypeError)
  })

  it('adds the request id when given', () => {
    assert.deepEqual(buildCommandRequest('resume', { id: 'ui-1730459000123-4' }), asItems(fixture('service/command-request.with-id')))
    assert.deepEqual(buildCommandRequest('pause', {}), asItems(fixture('service/command-request')))
  })

  it('rejects ids the service would not echo', () => {
    assert.equal(MAX_COMMAND_ID_LENGTH, schemaFile('command-request').$defs.commandId.maxLength)
    assert.doesNotThrow(() => buildCommandRequest('pause', { id: 'x'.repeat(MAX_COMMAND_ID_LENGTH) }))
    assert.throws(() => buildCommandRequest('pause', { id: 'x'.repeat(MAX_COMMAND_ID_LENGTH + 1) }), TypeError)
    assert.throws(() => buildCommandRequest('pause', { id: 7 as unknown as string }), TypeError)
  })

  it('builds the set-outputs request', () => {
    const outputs = fixture<ServiceOutputs>('service/outputs')
    assert.deepEqual(buildSetOutputsRequest(outputs, { id: '7' }), asItems(fixture('service/command-request.set-outputs')))
  })

  it('sends every key outputs.schema.json has', () => {
    const items = buildSetOutputsRequest(fixture<ServiceOutputs>('service/outputs'))
    const sent = JSON.parse(items[2]!.value as string)
    const defs = schemaFile('outputs').$defs
    assert.deepEqual(Object.keys(sent.govee).sort(), Object.keys(defs.GoveeOutputSettings.properties).sort())
  })

  it('sends only the ServiceOutputs keys', () => {
    const items = buildSetOutputsRequest({
      govee: { enabled: false, brightness: 100, satBoost: 1.4, subtitleFilter: true, zoneStart: 11, zoneFlip: false, namePrefix: 'X' } as ServiceOutputs['govee'],
    })
    assert.deepEqual(items.map((i) => i.key), ['request', 'command', 'outputs'])
    assert.deepEqual(JSON.parse(items[2]!.value as string), fixture('service/outputs.govee-off'))
  })

  it('sends an empty object without a govee section (change nothing)', () => {
    const items = buildSetOutputsRequest({})
    assert.deepEqual(JSON.parse(items[2]!.value as string), {})
  })

  it('rejects what is not ServiceOutputs at all', () => {
    const good = fixture<ServiceOutputs>('service/outputs')
    const bad: unknown[] = [
      null,
      { govee: { enabled: 'yes' } },
      { ...good, govee: { ...good.govee, brightness: '80' } },
      { ...good, govee: { ...good.govee, satBoost: undefined } },
      { ...good, govee: { ...good.govee, zoneFlip: 0 } },
    ]
    for (const outputs of bad) assert.throws(() => buildSetOutputsRequest(outputs as ServiceOutputs), TypeError)
  })

  it('builds the set-govee request', () => {
    assert.deepEqual(buildSetGoveeRequest({ mode: 'calibration' }, { id: '11' }), asItems(fixture('service/command-request.set-govee')))
    const items = buildSetGoveeRequest({ mode: 'manual', color: '#FF8800' })
    assert.deepEqual(items.map((i) => i.key), ['request', 'command', 'govee'])
    assert.deepEqual(JSON.parse(items[2]!.value as string), fixture('service/govee'))
  })

  it('rejects malformed set-govee requests', () => {
    const bad: unknown[] = [
      null,
      {},
      { mode: 'party' },
      { mode: 'manual' },
      { mode: 'manual', color: 'red' },
      { mode: 'manual', color: '#12345' },
      { mode: 'ambilight', color: '#FF8800' },
    ]
    for (const mode of bad) assert.throws(() => buildSetGoveeRequest(mode as ServiceGoveeMode), TypeError)
  })

  it('builds the set-capture request', () => {
    const capture = fixture<ServiceCaptureSettings>('service/capture')
    assert.deepEqual(buildSetCaptureRequest(capture, { id: '9' }), asItems(fixture('service/command-request.set-capture')))
    const items = buildSetCaptureRequest({ delayMs: null })
    assert.deepEqual(items.map((i) => i.key), ['request', 'command', 'capture'])
    assert.deepEqual(JSON.parse(items[2]!.value as string), fixture('service/capture.default'))
  })

  it('rejects capture delays the service would refuse', () => {
    const delay = schemaFile('capture').properties.delayMs
    assert.deepEqual(CAPTURE_DELAY_MS, { min: delay.minimum, max: delay.maximum })
    assert.doesNotThrow(() => buildSetCaptureRequest({ delayMs: CAPTURE_DELAY_MS.min }))
    assert.doesNotThrow(() => buildSetCaptureRequest({ delayMs: CAPTURE_DELAY_MS.max }))
    const bad: unknown[] = [CAPTURE_DELAY_MS.min - 1, CAPTURE_DELAY_MS.max + 1, 25.5, '35', undefined]
    for (const delayMs of bad) assert.throws(() => buildSetCaptureRequest({ delayMs } as ServiceCaptureSettings), TypeError)
    assert.throws(() => buildSetCaptureRequest(null as unknown as ServiceCaptureSettings), TypeError)
  })

  it('uses the message port names from constants.json', () => {
    assert.equal(constants.messagePort.servicePort, 'ambilight.status')
    assert.equal(constants.messagePort.uiPort, 'ambilight.ui')
    assert.equal(constants.tvApp.serviceAppId, 'fCAYP0k0uD.Service')
  })
})

describe('parseServiceReply', () => {
  it('parses a status reply', () => {
    const reply = parseServiceReply(asItems(fixture('service/status-reply')))
    assert.deepEqual(reply, { kind: 'status', status: fixture('service/status') })
  })

  it('parses a command reply without id (older services, requests without id)', () => {
    const reply = parseServiceReply(asItems(fixture('service/command-reply')))
    assert.deepEqual(reply, { kind: 'result', id: null, result: { ok: true, error: null } })
  })

  it('parses a command reply with id', () => {
    const reply = parseServiceReply(asItems(fixture('service/command-reply.with-id')))
    assert.deepEqual(reply, {
      kind: 'result',
      id: '7',
      result: { ok: false, error: 'invalid outputs: govee.brightness must be an integer 0..100' },
    })
  })

  it('rejects a reply whose id is not a string, as a bad result', () => {
    assert.throws(
      () => parseServiceReply([{ key: 'result', value: '{"ok":true,"error":null}' }, { key: 'id', value: ['7'] }]),
      (e) => e instanceof ServiceReplyError && e.reply === 'result',
    )
  })

  it('returns null for other messages', () => {
    assert.equal(parseServiceReply([{ key: 'hello', value: 'world' }]), null)
    assert.equal(parseServiceReply([]), null)
  })

  it('rejects malformed replies', () => {
    assert.throws(() => parseServiceReply([{ key: 'status', value: '{' }]), ServiceReplyError)
    assert.throws(() => parseServiceReply([{ key: 'status', value: ['{}'] }]), ServiceReplyError)
    assert.throws(
      () => parseServiceReply([{ key: 'status', value: '{}' }, { key: 'result', value: '{}' }]),
      ServiceReplyError,
    )
  })

  it('tells which reply was malformed', () => {
    const replyOf = (data: MessagePortDataItem[]) => {
      try {
        parseServiceReply(data)
      } catch (e) {
        assert.ok(e instanceof ServiceReplyError)
        return e.reply
      }
      return assert.fail('no ServiceReplyError')
    }
    assert.equal(replyOf([{ key: 'status', value: '{' }]), 'status')
    assert.equal(replyOf([{ key: 'status', value: '{"version":1}' }]), 'status')
    assert.equal(replyOf([{ key: 'result', value: 'nope' }]), 'result')
    assert.equal(replyOf([{ key: 'result', value: ['{}'] }]), 'result')
    assert.equal(replyOf([{ key: 'result', value: '{"error":null}' }]), 'result')
    assert.equal(replyOf([{ key: 'status', value: '{}' }, { key: 'result', value: '{}' }]), null)
  })
})

describe('parseServiceStatus', () => {
  for (const name of ['service/status', 'service/status.failed', 'service/status.paused', 'service/status.unknown-version']) {
    it(`accepts ${name}`, () => {
      assert.deepEqual(parseServiceStatus(fixtureText(name)), fixture(name))
    })
  }

  const running = () => fixture<Record<string, any>>('service/status')

  it('accepts a status without captureSettings (services older than 1.4.0)', () => {
    const s = running()
    delete s.captureSettings
    assert.deepEqual(parseServiceStatus(JSON.stringify(s)), s)
  })
  const bad: [string, (s: Record<string, any>) => void][] = [
    ['an unknown capture state', (s) => { s.capture.state = 'sleeping' }],
    ['an unknown failure', (s) => { s.capture.failure = 'cosmic-rays' }],
    ['a missing version', (s) => { delete s.version }],
    ['govee.enabled that is not boolean', (s) => { s.govee.enabled = 'yes' }],
    ['enabled govee without a target', (s) => { delete s.govee.target }],
    ['an unknown govee mode', (s) => { s.govee.mode = 'party' }],
    ['configWarnings that are not strings', (s) => { s.configWarnings = [1] }],
    ['rgb without h/v', (s) => { delete s.capture.h }],
    ['an array', (s) => { s.capture = [] }],
    ['a missing outputs', (s) => { delete s.outputs }],
    ['an unknown outputs.source', (s) => { s.outputs.source = 'cloud' }],
    ['outputs.govee without satBoost', (s) => { delete s.outputs.govee.satBoost }],
    ['outputs.govee that is not an object', (s) => { s.outputs.govee = true }],
    ['an unknown captureSettings.source', (s) => { s.captureSettings.source = 'guess' }],
    ['captureSettings without defaultDelayMs', (s) => { delete s.captureSettings.defaultDelayMs }],
    ['a captureSettings.model that is not a string', (s) => { s.captureSettings.model = 42 }],
  ]
  for (const [what, mutate] of bad) {
    it(`rejects ${what}`, () => {
      const s = running()
      mutate(s)
      assert.throws(() => parseServiceStatus(JSON.stringify(s)), ServiceReplyError)
    })
  }
})

describe('parseCommandResult', () => {
  it('accepts both outcomes', () => {
    assert.deepEqual(parseCommandResult(fixtureText('service/command-result')), { ok: true, error: null })
    assert.deepEqual(parseCommandResult(fixtureText('service/command-result.error')), fixture('service/command-result.error'))
  })

  it('rejects a result without ok', () => {
    assert.throws(() => parseCommandResult('{"error":null}'), (e) => e instanceof ServiceReplyError && e.reply === 'result')
    assert.throws(() => parseServiceStatus('[]'), (e) => e instanceof ServiceReplyError && e.reply === 'status')
  })
})
