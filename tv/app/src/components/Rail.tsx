import type { JSX } from 'preact';
import { ChipIcon, HomeIcon, type IconProps, Logo, PulseIcon } from '@ambilight/ui';

export type ScreenId = 'home' | 'outputs' | 'diagnostics';

export const RAIL: { id: ScreenId; label: string; icon: (p: IconProps) => JSX.Element }[] = [
  { id: 'home', label: 'Home', icon: HomeIcon },
  { id: 'outputs', label: 'Govee', icon: ChipIcon },
  { id: 'diagnostics', label: 'Diagnostics', icon: PulseIcon },
];

interface Props {
  current: ScreenId;
  /** Index of the focused entry, -1 when the focus is on the screen. */
  focused: number;
  problems: number;
  version: string | null;
}

export function Rail({ current, focused, problems, version }: Props) {
  return (
    <nav class="rail" aria-label="Sections">
      <div class="brand">
        <Logo />
        <div class="brand-text">
          <span class="brand-name">Ambilight</span>
          {version && <span class="brand-version">v{version}</span>}
        </div>
      </div>
      <div class="rail-items">
        {RAIL.map((it, i) => (
          <div key={it.id} class={`rail-item${it.id === current ? ' current' : ''}${i === focused ? ' focused' : ''}`} aria-current={it.id === current ? 'page' : undefined}>
            <it.icon size={28} />
            {it.label}
            {it.id === 'home' && problems > 0 && <span class="badge" aria-label={`${problems} problems`}>{problems}</span>}
          </div>
        ))}
      </div>
      <p class="rail-note">Starts with the TV. The Govee panel settings are saved on the TV.</p>
    </nav>
  );
}
