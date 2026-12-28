// App shell: the rail and the one mounted screen. Owns the remote keys and the status poll
// (once per second while the page is visible).

import { useEffect, useMemo, useRef, useState } from 'preact/hooks';
import { RAIL, Rail, type ScreenId } from './components/Rail';
import type { Backend, ServiceLink } from './data';
import { keyOf } from './focus';
import { Home, type KeyHandler } from './screens/Home';
import { Diagnostics, type Section as DiagSection } from './screens/Diagnostics';
import { Outputs } from './screens/Outputs';
import { TestPattern } from './screens/TestPattern';
import type { ScreenProps } from './screens/types';
import { problems as findProblems } from './status';

const POLL_MS = 1000;

/** Desktop preview only (no window.tizen): ?screen=outputs|diagnostics|test opens that screen
 *  (with test, &pattern=<id> picks the pattern: see PATTERNS in TestPattern.tsx). */
const devScreen = window.tizen ? null : new URLSearchParams(location.search).get('screen');

export function App({ backend }: { backend: Backend }) {
  const [link, setLink] = useState<ServiceLink>({ kind: 'checking' });
  const [visible, setVisible] = useState(!document.hidden);
  const initial = RAIL.find((r) => r.id === devScreen)?.id ?? 'home';
  const [screen, setScreen] = useState<ScreenId>(initial);
  const [testPattern, setTestPattern] = useState(devScreen === 'test');
  const [zone, setZone] = useState<'rail' | 'content'>('content');
  const [railIndex, setRailIndex] = useState(RAIL.findIndex((r) => r.id === initial));
  const keys = useRef<KeyHandler | null>(null);
  /** Where the focus goes when Home mounts again (after the test pattern). */
  const [diagSection, setDiagSection] = useState<DiagSection | null>(null);

  // ---------------------------------------------------------------- status poll
  useEffect(() => backend.service.subscribe((l) => setLink(l)), [backend]);

  useEffect(() => {
    const onVis = () => setVisible(!document.hidden);
    document.addEventListener('visibilitychange', onVis);
    return () => document.removeEventListener('visibilitychange', onVis);
  }, []);

  useEffect(() => {
    if (!visible || testPattern) return;
    const poll = () => backend.service.requestStatus();
    poll();
    const id = setInterval(poll, POLL_MS);
    return () => clearInterval(id);
  }, [visible, testPattern, backend]);

  const problems = useMemo(() => findProblems(link), [link]);

  // ---------------------------------------------------------------- remote
  const exit = () => backend.platform.exit();
  /** Shows a section without moving the focus (▲ ▼ on the rail). */
  const show = (id: ScreenId) => {
    setDiagSection(null);
    setScreen(id);
    keys.current = null; // the new screen registers its own handler when it renders
  };
  /** Shows a section and puts the focus in it. */
  const open = (id: ScreenId) => {
    show(id);
    setRailIndex(RAIL.findIndex((r) => r.id === id));
    setZone('content');
  };
  const toRail = () => {
    setRailIndex(RAIL.findIndex((it) => it.id === screen));
    setZone('rail');
  };

  // The listener is registered once and calls the handler of the latest render, so the
  // 1 s status poll doesn't re-subscribe it on every render.
  const onKeyRef = useRef<(e: KeyboardEvent) => void>(() => {});
  useEffect(() => {
    const listener = (e: KeyboardEvent) => onKeyRef.current(e);
    document.addEventListener('keydown', listener);
    return () => document.removeEventListener('keydown', listener);
  }, []);
  {
    const onKey = (e: KeyboardEvent) => {
      const key = keyOf(e);
      if (!key) return;
      e.preventDefault();
      if (testPattern) {
        if (key === 'back' || key === 'ok') {
          setDiagSection('preview');
          setTestPattern(false);
        } else keys.current?.(key);
        return;
      }
      if (zone === 'rail') {
        // ▲ ▼ switch sections right away, the focus stays on the rail; OK / ▶ go into the section.
        if (key === 'up' || key === 'down') {
          const i = Math.max(0, Math.min(RAIL.length - 1, railIndex + (key === 'up' ? -1 : 1)));
          if (i !== railIndex) { setRailIndex(i); show(RAIL[i].id); }
        } else if (key === 'ok' || key === 'right') setZone('content');
        else if (key === 'back') { if (screen === 'home') exit(); else open('home'); }
        return;
      }
      const r = keys.current ? keys.current(key) : false;
      if (r === 'rail') toRail();
      else if (!r && key === 'back') {
        // Back from a section returns to the rail; on Home it exits.
        if (screen === 'home') exit(); else toRail();
      }
    };
    onKeyRef.current = onKey;
  }

  // ---------------------------------------------------------------- view
  const bindKeys = (h: KeyHandler) => { keys.current = h; };
  if (testPattern) return <TestPattern bindKeys={bindKeys} />;

  const screenProps: ScreenProps = {
    backend, link, problems, active: zone === 'content', bindKeys, open,
  };

  return (
    <div class="shell">
      <Rail current={screen} focused={zone === 'rail' ? railIndex : -1} problems={problems.length} version={backend.platform.appVersion()} />
      {screen === 'home' ? (
        <Home {...screenProps} model={backend.platform.modelName()} onOutputs={() => open('outputs')} />
      ) : screen === 'outputs' ? (
        <Outputs {...screenProps} />
      ) : (
        <Diagnostics {...screenProps} initialSection={diagSection} onTestPattern={() => setTestPattern(true)} />
      )}
    </div>
  );
}
