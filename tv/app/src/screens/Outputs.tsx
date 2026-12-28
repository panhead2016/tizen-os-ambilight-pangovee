// The Govee screen: the backlight's control panel. One card — the switch, the mode
// (follow the picture / a static colour / the zone check), the colour finish and the
// zone setup — plus the connection facts. Panel changes go through set-outputs: the
// service applies brightness, saturation and the subtitle filter live, saves all of
// them on the TV, and reconnects the lamp for the switch and the zone controls (the
// note under the zones says so). The mode goes through set-govee and is runtime-only.
// A service older than 1.15.0 has no panel in its status: the card then reports only,
// as it did before.

import '@ambilight/ui/tokens.css';
import { useEffect, useRef, useState } from 'preact/hooks';
import { CheckIcon, ColorSwatches, KeyHint, Option, SWATCHES, SliderBar, StatusPill, Switch } from '@ambilight/ui';
import type { GoveeOutputSettings, ServiceGoveeMode } from '@ambilight/protocol';
import { Footer } from '../components/Footer';
import { EDGE_LEFT, type FocusGrid, step } from '../focus';
import { goveeRow } from '../status';
import { outputsWith, panelOf, zoneLabel } from './govee';
import type { ScreenProps } from './types';
import './outputs.css';

type GoveeMode = ServiceGoveeMode['mode'];

const OK_HINT: Record<string, string> = {
  'gov-switch': 'On / off', 'gov-subtitle': 'On / off', 'gov-flip': 'On / off',
  'gov-sat': 'Adjust', 'gov-bright': 'Adjust', 'gov-zone': 'Adjust',
};

export function Outputs(p: ScreenProps) {
  const { link } = p;
  const status = link.kind === 'up' ? link.status : null;
  const outputs = status?.outputs ?? null;
  const panel = panelOf(outputs);
  const gov = status?.govee;
  const grow = goveeRow(link);
  const mode: GoveeMode = (gov?.enabled && gov.mode) || 'ambilight';
  const manualColor = gov?.enabled ? gov.manualColor ?? null : null;
  const capH = status?.capture.h ?? 4;
  const capV = status?.capture.v ?? 3;

  const [focus, setFocus] = useState('gov-switch');
  const [adjusting, setAdjusting] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const colorInput = useRef<HTMLInputElement>(null);

  const panelOn = !!panel?.enabled;

  // ---------------------------------------------------------------- focus grid
  const grid: FocusGrid = [[{ id: 'gov-switch', col: 0 }]];
  if (panel && panelOn) {
    grid.push([
      { id: 'gov-mode-ambilight', col: 0 },
      { id: 'gov-mode-manual', col: 1 },
      { id: 'gov-mode-calibration', col: 2 },
    ]);
    if (mode === 'manual') {
      grid.push([...SWATCHES.map((_, i) => ({ id: `gov-swatch-${i}`, col: i })), { id: 'gov-color-custom', col: 6 }]);
    }
    grid.push([{ id: 'gov-sat', col: 0 }]);
    grid.push([{ id: 'gov-bright', col: 0 }]);
    grid.push([{ id: 'gov-subtitle', col: 0 }]);
    grid.push([{ id: 'gov-zone', col: 0 }]);
    grid.push([{ id: 'gov-flip', col: 0 }]);
  }
  const ids = grid.flat().map((it) => it.id);
  const current = ids.includes(focus) ? focus : 'gov-switch';
  useEffect(() => { if (current !== focus) setFocus(current); }, [current]);
  useEffect(() => { if (adjusting && adjusting !== current) setAdjusting(null); }, [current]);

  // ---------------------------------------------------------------- actions
  const sendPanel = async (change: Partial<GoveeOutputSettings>) => {
    if (!outputs || busy) return;
    setBusy(true);
    setError(null);
    const r = await p.backend.service.setOutputs(outputsWith(outputs, change));
    setBusy(false);
    if (!r.ok) setError(r.error ?? 'The service did not take the settings');
  };
  const sendMode = async (m: GoveeMode, color?: string) => {
    if (busy) return;
    setBusy(true);
    setError(null);
    const r = await p.backend.service.setGovee(m === 'manual' ? { mode: m, color: color ?? manualColor ?? SWATCHES[0].color } : { mode: m });
    setBusy(false);
    if (!r.ok) setError(r.error ?? 'The service did not take the mode');
  };
  const nudge = (dir: 1 | -1) => {
    if (!panel) return;
    if (adjusting === 'gov-sat') {
      const next = Math.round((panel.satBoost + dir * 0.1) * 10) / 10;
      if (next >= 1.0 && next <= 3.0 && next !== panel.satBoost) void sendPanel({ satBoost: next });
    } else if (adjusting === 'gov-bright') {
      const next = Math.max(0, Math.min(100, panel.brightness + dir * 5));
      if (next !== panel.brightness) void sendPanel({ brightness: next });
    } else if (adjusting === 'gov-zone') {
      const next = Math.max(0, Math.min(13, panel.zoneStart + dir));
      if (next !== panel.zoneStart) void sendPanel({ zoneStart: next });
    }
  };

  const ok = (id: string) => {
    if (id === 'gov-switch') { if (panel) void sendPanel({ enabled: !panelOn }); }
    else if (id === 'gov-mode-ambilight') void sendMode('ambilight');
    else if (id === 'gov-mode-manual') void sendMode('manual');
    else if (id === 'gov-mode-calibration') void sendMode('calibration');
    else if (id.startsWith('gov-swatch-')) void sendMode('manual', SWATCHES[+id.slice(11)].color);
    else if (id === 'gov-color-custom') colorInput.current?.click();
    else if (id === 'gov-sat' || id === 'gov-bright' || id === 'gov-zone') setAdjusting((a) => (a === id ? null : id));
    else if (id === 'gov-subtitle') { if (panel) void sendPanel({ subtitleFilter: !panel.subtitleFilter }); }
    else if (id === 'gov-flip') { if (panel) void sendPanel({ zoneFlip: !panel.zoneFlip }); }
  };

  p.bindKeys((key) => {
    if (adjusting) {
      if (key === 'left' || key === 'right') { nudge(key === 'left' ? -1 : 1); return true; }
      if (key === 'ok' || key === 'back') { setAdjusting(null); return true; }
      setAdjusting(null);
    }
    if (key === 'ok') { ok(current); return true; }
    if (key === 'back') return false;
    const next = step(grid, current, key);
    if (next === EDGE_LEFT) return 'rail';
    if (next) setFocus(next);
    return true;
  });

  const f = (id: string) => p.active && current === id;

  // ---------------------------------------------------------------- view
  const govSub = !status ? 'The Ambilight service is not running'
    : !gov ? 'Not in this service build'
      : !gov.enabled ? 'Off · the strip is dark'
        : gov.connected ? `${gov.deviceName ?? gov.target} · over Bluetooth`
          : gov.deviceAddress ? `${gov.deviceName ?? gov.target} · over Bluetooth`
            : `Searching over Bluetooth for ${gov.target}`;

  return (
    <main class="main outputs">
      <header class="header">
        <div class="header-titles">
          <h1>Govee</h1>
          <p class="subtitle">The TV backlight, driven straight from the TV over Bluetooth</p>
        </div>
        <div class="out-header-aside">
          <span class="out-chip"><span class="out-chip-check"><CheckIcon size={20} /></span>Changes apply at once, no reinstall</span>
        </div>
      </header>

      <div class="out-cards">
        <section class="out-card out-card-wide" aria-labelledby="out-gov">
          <div class="out-card-head">
            <span class="out-icon"><BulbIcon /></span>
            <div class="out-card-titles">
              <h2 id="out-gov">Govee backlight</h2>
              <span class="out-card-sub">{govSub}</span>
            </div>
            {panel ? (
              <div class={`out-switch${f('gov-switch') ? ' focused' : ''}`} role="switch" aria-checked={panelOn} aria-labelledby="out-gov">
                <Switch on={panelOn} accent />
              </div>
            ) : gov?.enabled ? (
              <div class="out-card-state"><StatusPill tone={grow.tone}>{grow.value}</StatusPill></div>
            ) : null}
          </div>
          {error && <p class="out-error" role="alert">{error}</p>}

          {!status ? (
            <div class="out-off">
              <span class="out-empty-title">Waiting for the service</span>
              <span class="out-card-sub">The Ambilight service is not running, so there is nothing to report yet.</span>
            </div>
          ) : !gov ? (
            <div class="out-off">
              <span class="out-empty-title">Not in this build</span>
              <span class="out-card-sub">This service build has no Govee output. It appears from service 1.6.0 on.</span>
            </div>
          ) : !panel ? (
            <>
              {/* A service older than 1.15.0: report-only, as before the panel. */}
              {gov.enabled ? (
                <dl class="out-facts out-facts-wide">
                  <div><dt>Device</dt><dd class="ui-num">{gov.deviceName ?? gov.target}</dd></div>
                  <div><dt>Address</dt><dd class="ui-num">{gov.deviceAddress ?? '—'}</dd></div>
                  <div><dt>Session</dt><dd class="ui-num">{gov.session === 'aes_rc4_psk' ? 'aes_rc4_psk · encrypted' : 'none · plaintext'}</dd></div>
                  <div><dt>Zones</dt><dd class="ui-num">{gov.zones > 0 ? `${gov.zones} segments` : 'Whole strip'}</dd></div>
                  <div><dt>Frames sent</dt><dd class="ui-num">{gov.framesSent} · {gov.writeErrors} failed</dd></div>
                  <div><dt>Notifications</dt><dd class="ui-num">{gov.notifications}</dd></div>
                </dl>
              ) : (
                <div class="out-off">
                  <span class="out-empty-title">Switched off</span>
                  <span class="out-card-sub">The Govee output is set in the package file (res/ambilight.json) — this service has no panel.</span>
                </div>
              )}
              <p class="out-note bottom">Update the service to 1.15.0 for the control panel: switch, saturation, brightness, modes and zone setup.</p>
            </>
          ) : !panelOn ? (
            <div class="out-off">
              <span class="out-empty-title">Switched off</span>
              <span class="out-card-sub">The TV sends nothing to the lamp and its Bluetooth session is closed. Switch it on to light the strip.</span>
            </div>
          ) : (
            <>
              <div class="gov-modes" role="radiogroup" aria-label="Mode">
                <div role="radio" aria-checked={mode === 'ambilight'}>
                  <Option checked={mode === 'ambilight'} focused={f('gov-mode-ambilight')}>Follow the picture</Option>
                </div>
                <div role="radio" aria-checked={mode === 'manual'}>
                  <Option checked={mode === 'manual'} focused={f('gov-mode-manual')}>Static colour</Option>
                </div>
                <div role="radio" aria-checked={mode === 'calibration'}>
                  <Option checked={mode === 'calibration'} focused={f('gov-mode-calibration')}>Zone check</Option>
                </div>
              </div>
              {mode === 'manual' && (
                <ColorSwatches selected={manualColor}
                  focusedIndex={SWATCHES.findIndex((_, i) => f(`gov-swatch-${i}`))}>
                  <span class={`ui-swatch${f('gov-color-custom') ? ' focused' : ''}`} aria-label="Custom colour">
                    <input ref={colorInput} type="color" class="gov-color-input" value={manualColor ?? '#ffffff'}
                      onInput={(e) => void sendMode('manual', (e.target as HTMLInputElement).value)} />
                  </span>
                </ColorSwatches>
              )}
              {mode === 'calibration' && (
                <p class="out-card-sub">One side at a time lights up — top red, right green, bottom blue, left amber — so you can check the zones below match the wall. Pick “Follow the picture” to stop.</p>
              )}

              <div class="gov-rows">
                <SliderRow id="gov-sat" label="Saturation" value={`${panel.satBoost.toFixed(1)}×`}
                  bar={((panel.satBoost - 1) / 2)} focused={f('gov-sat')} adjusting={adjusting === 'gov-sat'}
                  hint="1.0 is the picture as captured · applies live" />
                <SliderRow id="gov-bright" label="Brightness" value={`${panel.brightness}%`}
                  bar={panel.brightness / 100} focused={f('gov-bright')} adjusting={adjusting === 'gov-bright'}
                  hint="The lamp's master brightness · applies live" />
                <SwitchRow id="gov-subtitle" label="Subtitle filter" on={panel.subtitleFilter}
                  focused={f('gov-subtitle')} hint="Holds the bottom of the strip through subtitle flashes · applies live" />
                <SliderRow id="gov-zone" label="First segment" value={`${panel.zoneStart} · ${zoneLabel(panel.zoneStart, capH, capV)}`}
                  bar={panel.zoneStart / 13} focused={f('gov-zone')} adjusting={adjusting === 'gov-zone'}
                  hint="Where segment 0 sits on the capture walk" />
                <SwitchRow id="gov-flip" label="Mirrored strip" on={panel.zoneFlip}
                  focused={f('gov-flip')} hint="The strip runs the other way round the TV" />
              </div>
              <p class="out-note">The zone controls and the switch reconnect the lamp for a few seconds; saturation, brightness and the subtitle filter apply live.</p>

              {gov.enabled && (
                <dl class="out-facts out-facts-wide">
                  <div><dt>Device</dt><dd class="ui-num">{gov.deviceName ?? gov.target}</dd></div>
                  <div><dt>Address</dt><dd class="ui-num">{gov.deviceAddress ?? '—'}</dd></div>
                  <div><dt>Session</dt><dd class="ui-num">{gov.session === 'aes_rc4_psk' ? 'aes_rc4_psk · encrypted' : 'none · plaintext'}</dd></div>
                  <div><dt>Zones</dt><dd class="ui-num">{gov.zones > 0 ? `${gov.zones} segments` : 'Whole strip'}</dd></div>
                  <div><dt>Frames sent</dt><dd class="ui-num">{gov.framesSent} · {gov.writeErrors} failed</dd></div>
                  <div><dt>Notifications</dt><dd class="ui-num">{gov.notifications}</dd></div>
                </dl>
              )}
              {gov.enabled && grow.value === 'Error' && gov.lastError && <p class="out-error" role="alert">{gov.lastError}</p>}
            </>
          )}

          <p class="out-note bottom">{gov?.enabled && gov.session === 'aes_rc4_psk'
            ? 'The lamp only accepts the encrypted session the Govee Home app uses. The TV speaks it directly — no camera, no phone, no bridge.'
            : 'Colors go from the TV straight to the lamp over Bluetooth.'}</p>
        </section>
      </div>

      <Footer>
        {adjusting ? (
          <>
            <KeyHint k="◀▶">Adjust</KeyHint>
            <KeyHint k="OK">Done</KeyHint>
          </>
        ) : (
          <>
            <KeyHint k="OK">{OK_HINT[current] ?? 'Select'}</KeyHint>
            <KeyHint k="▲▼">Move</KeyHint>
            <KeyHint k="↩">Back</KeyHint>
          </>
        )}
        <span class="footer-note">Saved on the TV · used right away</span>
      </Footer>
    </main>
  );
}

function SliderRow({ id, label, value, bar, focused, adjusting, hint }: {
  id: string; label: string; value: string; bar: number; focused: boolean; adjusting: boolean; hint: string;
}) {
  return (
    <div class={`gov-row${focused ? ' focused' : ''}${adjusting ? ' adjusting' : ''}`} data-row={id}>
      <span class="gov-row-label">{label}</span>
      <span class="gov-row-bar"><SliderBar value={bar} knob muted={!adjusting && !focused} /></span>
      <span class="gov-row-value ui-num">{value}</span>
      <span class="out-card-sub gov-row-hint">{hint}</span>
    </div>
  );
}

function SwitchRow({ id, label, on, focused, hint }: {
  id: string; label: string; on: boolean; focused: boolean; hint: string;
}) {
  return (
    <div class={`gov-row${focused ? ' focused' : ''}`} data-row={id}>
      <span class="gov-row-label">{label}</span>
      <span class="gov-row-switch"><Switch on={on} accent /></span>
      <span class="gov-row-value">{on ? 'On' : 'Off'}</span>
      <span class="out-card-sub gov-row-hint">{hint}</span>
    </div>
  );
}

const BulbIcon = () => (
  <svg width="34" height="34" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">
    <path d="M12 2a7 7 0 0 0-4 12.7c.6.5 1 1.4 1 2.3h6c0-.9.4-1.8 1-2.3A7 7 0 0 0 12 2z" /><path d="M9 18h6" /><path d="M10 22h4" />
  </svg>
);
