// The Govee panel's shared helpers (Home's tiles and the Govee screen): the panel values
// in effect, set-outputs payloads that carry them, and the zone-start label.

import type { GoveeOutputSettings, OutputsStatus, ServiceOutputs } from '@ambilight/protocol';

/** The panel in effect, or null when the service has none (older than 1.15.0). */
export function panelOf(outputs: OutputsStatus | null | undefined): GoveeOutputSettings | null {
  return outputs?.govee ?? null;
}

/** A set-outputs payload: the panel in effect with `change` over it. */
export function outputsWith(outputs: OutputsStatus, change: Partial<GoveeOutputSettings>): ServiceOutputs {
  const panel = panelOf(outputs);
  if (!panel) return {};
  return { govee: { ...panel, ...change } };
}

/**
 * What a capture-walk position is, for the zone-start stepper: the four corners by name,
 * the other positions by their side. The walk runs clockwise from the top-left corner:
 * top L→R (0…h−1), right T→B (h…h+v−1), bottom R→L (h+v…2h+v−1), left B→T (2h+v…).
 */
export function zoneLabel(zoneStart: number, h: number, v: number): string {
  if (zoneStart === 0) return 'top-left corner';
  if (zoneStart === h) return 'top-right corner';
  if (zoneStart === h + v) return 'bottom-right corner';
  if (zoneStart === 2 * h + v) return 'bottom-left corner';
  if (zoneStart < h) return `top · ${zoneStart + 1} of ${h}`;
  if (zoneStart < h + v) return `right · ${zoneStart - h + 1} of ${v}`;
  if (zoneStart < 2 * h + v) return `bottom · ${zoneStart - (h + v) + 1} of ${h}`;
  return `left · ${zoneStart - (2 * h + v) + 1} of ${v}`;
}
