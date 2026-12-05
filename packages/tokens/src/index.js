/**
 * @dream-agent-kit/tokens, the JS half: the token names and their defaults as data, the contrast pairs they are held
 * to, the focus ring as a style object, and the reduced-motion helpers for what CSS can't reach.
 *
 * The reduced-motion half is Echo of Dreams' `shared/ui/src/tokens/transitions.ts` without the React hook and without
 * the appearance runtime's "settled" state (EoD-specific); Relay's PWA (Preact) reads the same two sources inline.
 */

/** The colour roles, as custom property names. */
export const COLOR_ROLES = Object.freeze([
  '--color-bg-primary',
  '--color-bg-secondary',
  '--color-bg-elevated',
  '--color-surface-default',
  '--color-surface-hover',
  '--color-surface-sunken',
  '--color-surface-raised',
  '--color-border-default',
  '--color-border-strong',
  '--color-text-primary',
  '--color-text-secondary',
  '--color-text-tertiary',
  '--color-text-on-primary',
  '--color-primary-main',
  '--color-primary-hover',
  '--color-primary-tint',
  '--color-link',
  '--color-inverse-bg',
  '--color-inverse-text',
  '--color-warning-bg',
  '--color-warning-border',
  '--color-warning-text',
  '--color-focus',
  '--color-overlay',
  '--color-effects-shadow',
]);

/** Every custom property tokens.css declares: the colour roles, then type, the focus ring and motion. */
export const TOKEN_NAMES = Object.freeze([
  ...COLOR_ROLES,
  '--font-ui',
  '--font-mono',
  '--focus-ring-width',
  '--focus-ring-offset',
  '--duration-fast',
  '--duration-default',
  '--duration-slow',
  '--easing-out',
]);

const common = {
  '--font-ui': "system-ui, -apple-system, 'Segoe UI', Roboto, sans-serif",
  '--font-mono': 'ui-monospace, Menlo, Consolas, monospace',
  '--focus-ring-width': '2px',
  '--focus-ring-offset': '2px',
  '--duration-fast': '150ms',
  '--duration-default': '200ms',
  '--duration-slow': '300ms',
  '--easing-out': 'ease-out',
};

/** The defaults tokens.css declares, per theme (the dark theme repeats only colours; the rest is inherited). */
export const defaults = Object.freeze({
  light: Object.freeze({
    '--color-bg-primary': '#f5f5f6',
    '--color-bg-secondary': '#ececee',
    '--color-bg-elevated': '#ffffff',
    '--color-surface-default': '#ffffff',
    '--color-surface-hover': '#f0f0f2',
    '--color-surface-sunken': '#e6e6e9',
    '--color-surface-raised': '#ffffff',
    '--color-border-default': '#d4d4d8',
    '--color-border-strong': '#71717a',
    '--color-text-primary': '#18181b',
    '--color-text-secondary': '#4b4b53',
    '--color-text-tertiary': '#5a5a63',
    '--color-text-on-primary': '#ffffff',
    '--color-primary-main': '#1f4fbf',
    '--color-primary-hover': '#183e96',
    '--color-primary-tint': '#e5ecfa',
    '--color-link': '#1f4fbf',
    '--color-inverse-bg': '#18181b',
    '--color-inverse-text': '#ffffff',
    '--color-warning-bg': '#fff4e5',
    '--color-warning-border': '#b45309',
    '--color-warning-text': '#18181b',
    '--color-focus': '#1f4fbf',
    '--color-overlay': 'rgba(24, 24, 27, 0.55)',
    '--color-effects-shadow': 'rgba(24, 24, 27, 0.18)',
    ...common,
  }),
  dark: Object.freeze({
    '--color-bg-primary': '#0e0f12',
    '--color-bg-secondary': '#15161a',
    '--color-bg-elevated': '#1e1f24',
    '--color-surface-default': '#17181c',
    '--color-surface-hover': '#222329',
    '--color-surface-sunken': '#0a0b0d',
    '--color-surface-raised': '#1e1f24',
    '--color-border-default': '#2f3038',
    '--color-border-strong': '#7c7d88',
    '--color-text-primary': '#ececef',
    '--color-text-secondary': '#a9aab4',
    '--color-text-tertiary': '#9a9ba6',
    '--color-text-on-primary': '#0b1430',
    '--color-primary-main': '#7ea4ff',
    '--color-primary-hover': '#a9c1ff',
    '--color-primary-tint': '#18264a',
    '--color-link': '#7ea4ff',
    '--color-inverse-bg': '#ececef',
    '--color-inverse-text': '#17181c',
    '--color-warning-bg': '#2d220f',
    '--color-warning-border': '#f0a43a',
    '--color-warning-text': '#ececef',
    '--color-focus': '#9dbaff',
    '--color-overlay': 'rgba(0, 0, 0, 0.7)',
    '--color-effects-shadow': 'rgba(0, 0, 0, 0.6)',
    ...common,
  }),
});

/** Every opaque ground text is read on. */
export const READ_GROUNDS = Object.freeze([
  '--color-bg-primary',
  '--color-bg-secondary',
  '--color-bg-elevated',
  '--color-surface-default',
  '--color-surface-hover',
  '--color-surface-sunken',
  '--color-surface-raised',
]);

/** Every ground a focus ring or a control's edge touches: the read grounds and the accent tint. */
export const MARK_GROUNDS = Object.freeze([...READ_GROUNDS, '--color-primary-tint']);

/**
 * The contrast every theme of these roles promises, in @dream-agent-kit/tooling's pair shape (`checkContrast`): text at
 * 4.5 : 1 (WCAG 1.4.3), the focus ring and a strong edge at 3 : 1 (1.4.11). A product that overrides the palette runs
 * these against its own tokens.css; one that adds roles appends its own pairs.
 */
export const contrastPairs = Object.freeze([
  { fg: '--color-text-primary', bg: [...READ_GROUNDS, '--color-primary-tint'], min: 4.5, what: 'body text' },
  { fg: '--color-text-secondary', bg: READ_GROUNDS, min: 4.5, what: 'secondary text' },
  { fg: '--color-text-tertiary', bg: READ_GROUNDS, min: 4.5, what: 'tertiary text' },
  { fg: '--color-link', bg: [...READ_GROUNDS, '--color-primary-tint'], min: 4.5, what: 'link text' },
  { fg: '--color-primary-main', bg: READ_GROUNDS, min: 4.5, what: 'accent text' },
  { fg: '--color-focus', bg: MARK_GROUNDS, min: 3, what: 'focus ring' },
  { fg: '--color-border-strong', bg: MARK_GROUNDS, min: 3, what: 'control edge' },
  { fg: '--color-text-on-primary', bg: ['--color-primary-main', '--color-primary-hover'], min: 4.5, what: 'primary button label' },
  { fg: '--color-inverse-text', bg: '--color-inverse-bg', min: 4.5, what: 'toast, inverse chip' },
  { fg: '--color-warning-text', bg: '--color-warning-bg', min: 4.5, what: 'warning text' },
  { fg: '--color-warning-border', bg: '--color-warning-bg', min: 3, what: 'warning edge' },
]);

/**
 * `var(--name)` or `var(--name, fallback)`; the leading `--` is optional.
 * @param {string} name
 * @param {string} [fallback]
 */
export function cssVar(name, fallback) {
  const n = name.startsWith('--') ? name : `--${name}`;
  return fallback === undefined ? `var(${n})` : `var(${n}, ${fallback})`;
}

/**
 * The focus ring as a style object, for a surface that draws the ring for a control it stands in for (EoD's
 * `focusRing.primary`). Longhands only, so a caller's `outline*` can't swallow it. Works in React and Preact styles.
 */
export const focusRing = Object.freeze({
  outlineWidth: cssVar('--focus-ring-width', '2px'),
  outlineStyle: 'solid',
  outlineColor: cssVar('--color-focus'),
  outlineOffset: cssVar('--focus-ring-offset', '2px'),
});

/** Durations in ms, as tokens.css declares them. */
export const duration = Object.freeze({ none: 0, fast: 150, default: 200, slow: 300 });

// ---------------------------------------------------------------------------------------------------------------------
// Reduced motion: the device OR the stored preference; reduction only ever adds.
// ---------------------------------------------------------------------------------------------------------------------

export const REDUCED_MOTION_QUERY = '(prefers-reduced-motion: reduce)';
/** The attribute motion.css keys its stored-preference rules on. */
export const REDUCED_MOTION_ATTRIBUTE = 'data-reduced-motion';

const win = () => (typeof window === 'undefined' ? null : window);
const doc = () => (typeof document === 'undefined' ? null : document);

/** The live MediaQueryList, or null where matchMedia is absent (SSR, tests): no preference expressed. */
export function reducedMotionQuery() {
  const w = win();
  return w && typeof w.matchMedia === 'function' ? w.matchMedia(REDUCED_MOTION_QUERY) : null;
}

/** Whether the stored preference asks for reduction: `:root[data-reduced-motion='reduce']`, read from the DOM. */
export function storedReducedMotion() {
  return doc()?.documentElement.getAttribute(REDUCED_MOTION_ATTRIBUTE) === 'reduce';
}

/** Whether reduced motion is requested right now, by the device or the stored preference. */
export function prefersReducedMotion() {
  return (reducedMotionQuery()?.matches ?? false) || storedReducedMotion();
}

const listeners = new Set();
let observer = null;
const notify = () => {
  for (const l of [...listeners]) l();
};

/**
 * Store (`'reduce'`) or clear (`'system'`, null) the reduced-motion preference on `:root`, and tell every subscriber.
 * There is deliberately no value that means "allow motion": a stored value never overrides a device asking for less.
 * @param {'system' | 'reduce' | null} value
 */
export function setReducedMotionPreference(value) {
  const root = doc()?.documentElement;
  if (!root) return;
  if (value === 'reduce') root.setAttribute(REDUCED_MOTION_ATTRIBUTE, 'reduce');
  else root.removeAttribute(REDUCED_MOTION_ATTRIBUTE);
  notify();
}

/**
 * Subscribe to both sources: the media query and the attribute (watched, so a pre-paint script or another writer is
 * heard too). Returns the unsubscribe.
 * @param {() => void} onChange
 */
export function subscribeReducedMotion(onChange) {
  listeners.add(onChange);
  const media = reducedMotionQuery();
  media?.addEventListener?.('change', onChange);
  const d = doc();
  if (!observer && d && typeof MutationObserver !== 'undefined') {
    observer = new MutationObserver(notify);
    observer.observe(d.documentElement, { attributes: true, attributeFilter: [REDUCED_MOTION_ATTRIBUTE] });
  }
  return () => {
    listeners.delete(onChange);
    media?.removeEventListener?.('change', onChange);
    if (listeners.size === 0) {
      observer?.disconnect();
      observer = null;
    }
  };
}

/**
 * A transition string that collapses to `none` when motion is reduced.
 * @param {string} transition
 * @param {boolean} [reduced]
 */
export function motionSafeTransition(transition, reduced = prefersReducedMotion()) {
  return reduced ? 'none' : transition;
}

/**
 * A duration in ms that collapses to 0 when motion is reduced: the callback still fires, at once ("arrive
 * immediately", never "never arrive").
 * @param {number} ms
 * @param {boolean} [reduced]
 */
export function motionSafeDuration(ms, reduced = prefersReducedMotion()) {
  return reduced ? 0 : ms;
}
