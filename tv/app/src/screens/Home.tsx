// Home: the Govee backlight's main controls — on/off, brightness and the mode (follow the
// picture, a static colour, the zone check) — with the status of capture and the output in
// the header. When something is wrong a problem banner with the fix (if there is one) comes
// first. The full panel (saturation, subtitle filter, zone setup) is on the Govee screen.

import { useEffect, useState } from 'preact/hooks';
import {
  Button, Card, CircleIcon, ColorSwatches, Kbd, KeyHint, Option, ProblemBanner, SWATCHES, ScreenIcon,
  SliderBar, StatusPill, Switch,
} from '@ambilight/ui';
import type { ServiceGoveeMode } from '@ambilight/protocol';

type GoveeMode = ServiceGoveeMode['mode'];
import { Footer } from '../components/Footer';
import type { ScreenProps } from './types';
import { EDGE_LEFT, type FocusGrid, type Key, step } from '../focus';
import { type Problem, type Row, captureRow, goveeRow, live } from '../status';
import { outputsWith, panelOf } from './govee';

/** The screen handles a key: true = consumed, 'rail' = move the focus to the rail. */
export type KeyHandler = (key: Key) => boolean | 'rail';

interface Props extends ScreenProps {
  model: string | null;
  onOutputs: () => void;
}

export function Home(p: Props) {
  const { link, problems } = p;
  const status = link.kind === 'up' ? link.status : null;
  const problem = problems[0] as Problem | undefined;
  const panel = panelOf(status?.outputs);
  const gov = status?.govee;
  const on = !!panel?.enabled;
  const mode: GoveeMode = (gov?.enabled && gov.mode) || 'ambilight';
  const manualColor = gov?.enabled ? gov.manualColor ?? null : null;

  const [focus, setFocus] = useState<string>(problem?.action ? 'banner-primary' : 'lighting');
  const [adjusting, setAdjusting] = useState(false);
  const [busy, setBusy] = useState<string | null>(null);

  // ---------------------------------------------------------------- focus grid
  const grid: FocusGrid = [];
  if (problem?.action) grid.push([{ id: 'banner-primary', col: 2 }]);
  grid.push([
    { id: 'lighting', col: 0 },
    { id: 'brightness', col: 1 },
    { id: 'mode-follow', col: 2 },
  ]);
  grid.push([{ id: 'mode-static', col: 2, nav: { left: 'brightness' } }]);
  grid.push([{ id: 'mode-calibration', col: 2, nav: { left: 'brightness' } }]);
  grid.push(SWATCHES.map((_, i) => ({ id: `swatch-${i}`, col: 2 + i / 100, nav: i === 0 ? { left: 'brightness' } : {} })));
  const ids = grid.flat().map((it) => it.id);
  const current = ids.includes(focus) ? focus : problem?.action ? 'banner-primary' : 'lighting';
  useEffect(() => { if (current !== focus) setFocus(current); }, [current]);
  useEffect(() => { if (current !== 'brightness') setAdjusting(false); }, [current]);
  const fixable = problem?.action ? problem.title : null;
  useEffect(() => { if (fixable && !adjusting) setFocus('banner-primary'); }, [fixable]);

  // ---------------------------------------------------------------- actions
  const sendPanel = async (change: Parameters<typeof outputsWith>[1]) => {
    if (!status) return;
    const r = await p.backend.service.setOutputs(outputsWith(status.outputs, change));
    if (!r.ok) console.warn('set-outputs:', r.error);
  };
  const setMode = async (m: GoveeMode, color?: string) => {
    const r = await p.backend.service.setGovee(m === 'manual' ? { mode: m, color: color ?? manualColor ?? SWATCHES[0].color } : { mode: m });
    if (!r.ok) console.warn('set-govee:', r.error);
  };
  const nudgeBrightness = (d: number) => {
    if (!panel) return;
    const next = Math.max(0, Math.min(100, Math.round(panel.brightness / 5) * 5 + d));
    if (next !== panel.brightness) void sendPanel({ brightness: next });
  };
  const runBanner = async () => {
    if (!problem?.action || busy) return;
    setBusy('Starting…');
    try { await p.backend.service.start(); } catch (e) { console.warn('Start failed', e); }
    setTimeout(() => setBusy(null), 3000);
  };

  const ok = (id: string) => {
    if (id === 'lighting') { if (panel) void sendPanel({ enabled: !on }); }
    else if (id === 'brightness') setAdjusting((a) => !a);
    else if (id === 'mode-follow') void setMode('ambilight');
    else if (id === 'mode-static') void setMode('manual');
    else if (id === 'mode-calibration') void setMode('calibration');
    else if (id.startsWith('swatch-')) void setMode('manual', SWATCHES[+id.slice(7)].color);
    else if (id === 'banner-primary') void runBanner();
  };

  p.bindKeys((key) => {
    if (adjusting) {
      if (key === 'left' || key === 'right') { nudgeBrightness(key === 'left' ? -5 : 5); return true; }
      if (key === 'ok' || key === 'back') { setAdjusting(false); return true; }
      setAdjusting(false);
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
  const rows: Row[] = [captureRow(link, true)];
  if (gov?.enabled) rows.push(goveeRow(link));
  else if (status) rows.push({ title: 'Govee backlight', detail: panel ? 'Turned off' : 'Not in this service build', value: 'Off', tone: 'off' });

  const capture = status?.capture;
  const capturing = !!capture && live(capture);
  const lightingText = !status ? 'Waiting for the service'
    : !panel ? 'Not in this service build'
      : !on ? 'The backlight is off'
        : mode === 'manual' ? 'Showing a static colour'
          : mode === 'calibration' ? 'Running the zone check'
            : capture && !capturing ? 'No picture to follow' : 'Following the picture';
  const pct = panel?.brightness ?? null;

  return (
    <main class="main">
      <header class="header">
        <div class="header-titles">
          <h1>Home</h1>
          <p class="subtitle">{p.model ? `Samsung ${p.model}` : 'Samsung TV'}{capture?.hw ? ` · ${capture.hw.fullW}×${capture.hw.fullH}` : ''}</p>
        </div>
        <div class="home-status" aria-label="Status">
          {rows.map((r) => <StatusPill key={r.title} tone={r.tone}>{r.title}<span class="home-status-value">{r.value}</span></StatusPill>)}
        </div>
      </header>

      {problem && (
        <ProblemBanner tone={problem.tone} title={problem.title} text={problem.text} detail={problem.detail} hints={problem.hints}
          actions={problem.action && (
            <Button variant="primary" tabIndex={-1} focused={f('banner-primary')}>
              {busy ?? 'Start'}
            </Button>
          )} />
      )}

      <section class="tiles" aria-label="Main controls">
        <Card class="tile-big" focused={f('lighting')}>
          <div class="spread"><span class="ui-label">Lighting</span><Switch on={on} accent /></div>
          <span class="ui-value-xl">{panel ? (on ? 'On' : 'Off') : '—'}</span>
          <span class="ui-desc">{lightingText}</span>
          <span class="tile-hint"><Kbd>OK</Kbd>{on ? 'Turn off' : 'Turn on'}</span>
        </Card>
        <Card class="tile-big" focused={f('brightness')} adjusting={adjusting}>
          <span class="ui-label">Brightness</span>
          <span class="ui-value-xl ui-num">{pct == null ? '—' : pct}<span class="ui-unit">%</span></span>
          <SliderBar value={(pct ?? 0) / 100} knob muted={!adjusting} />
          <span class="tile-hint">{adjusting ? <><Kbd>◀▶</Kbd>5% steps · OK done</> : <><Kbd>OK</Kbd>Adjust in 5% steps</>}</span>
        </Card>
        <Card class="tile-big tile-mode">
          <span class="ui-label">Mode</span>
          <div class="modes" role="radiogroup" aria-label="Lighting mode">
            <div role="radio" aria-checked={mode === 'ambilight'}>
              <Option checked={mode === 'ambilight'} focused={f('mode-follow')} icon={<ScreenIcon size={26} />}>Follow the picture</Option>
            </div>
            <div role="radio" aria-checked={mode === 'manual'}>
              <Option checked={mode === 'manual'} focused={f('mode-static')} icon={<CircleIcon size={26} />}>Static colour</Option>
            </div>
            <div role="radio" aria-checked={mode === 'calibration'}>
              <Option checked={mode === 'calibration'} focused={f('mode-calibration')}>Zone check</Option>
            </div>
          </div>
          <ColorSwatches selected={mode === 'manual' ? manualColor : null}
            focusedIndex={SWATCHES.findIndex((_, i) => f(`swatch-${i}`))} />
        </Card>
      </section>

      <Footer>
        {problem?.action ? (
          <>
            <KeyHint k="OK">Start the service</KeyHint>
            <KeyHint k="▼">Lighting controls</KeyHint>
            <KeyHint k="↩">Back to TV</KeyHint>
            <span class="footer-note">The banner leaves by itself once the problem is gone</span>
          </>
        ) : (
          <>
            <KeyHint k="OK">Lighting on / off</KeyHint>
            <KeyHint k="▶">Brightness, mode</KeyHint>
            <KeyHint k="◀">Menu</KeyHint>
            <KeyHint k="↩">Back to TV</KeyHint>
            <span class="footer-note">Saturation, subtitles and zones are on the Govee screen</span>
          </>
        )}
      </Footer>
    </main>
  );
}
