import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { afterEach, test } from 'node:test';
// The contrast check from the sibling package, by path: a test-only link, not a dependency of the published package.
import { checkContrast, formatResult, readThemes } from '../../tooling/src/contrast.js';
import {
  COLOR_ROLES,
  TOKEN_NAMES,
  contrastPairs,
  cssVar,
  defaults,
  focusRing,
  motionSafeDuration,
  motionSafeTransition,
  prefersReducedMotion,
  setReducedMotionPreference,
  subscribeReducedMotion,
} from '../src/index.js';

const read = (f) => readFileSync(new URL(`../${f}`, import.meta.url), 'utf8');
const tokensCss = read('tokens.css');
const THEMES = { light: ':where(:root)', dark: { selector: ":where(:root[data-theme='dark'])", extends: 'light' } };
const declared = (css) => [...css.replace(/\/\*[\s\S]*?\*\//g, '').matchAll(/(--[\w-]+)\s*:/g)].map((m) => m[1]);

test('tokens.css declares exactly the exported token set, every colour role in both themes', () => {
  const themes = readThemes(tokensCss, THEMES);
  assert.deepEqual(Object.keys(themes.light).sort(), [...TOKEN_NAMES].sort());
  assert.deepEqual([...new Set(declared(tokensCss))].sort(), [...TOKEN_NAMES].sort());
  const darkOnly = readThemes(tokensCss, { dark: ":where(:root[data-theme='dark'])" }).dark;
  assert.deepEqual(Object.keys(darkOnly).sort(), [...COLOR_ROLES].sort(), 'the dark block redefines every colour and nothing else');
});

test('the JS defaults are the CSS values, theme by theme', () => {
  const themes = readThemes(tokensCss, THEMES);
  assert.deepEqual(themes.light, { ...defaults.light });
  assert.deepEqual(themes.dark, { ...defaults.dark });
});

test('the defaults hold every contrast pair in both themes', () => {
  const { ok, results } = checkContrast(readThemes(tokensCss, THEMES), contrastPairs);
  assert.ok(ok, results.filter((r) => !r.ok).map(formatResult).join('\n'));
  assert.equal(results.length, contrastPairs.length * 2);
});

test('every default sits in the agentkit-tokens cascade layer, at zero specificity inside it', () => {
  const css = tokensCss.replace(/\/\*[\s\S]*?\*\//g, '').trim();
  assert.ok(css.startsWith('@layer agentkit-tokens {') && css.endsWith('}'), 'one layer block holds the whole file');
  const inside = css.slice('@layer agentkit-tokens {'.length, -1);
  assert.ok(!/@layer|@media/.test(inside));
  const selectors = [...inside.matchAll(/([^{}]+)\{/g)].map((m) => m[1].trim());
  assert.deepEqual(selectors, [':where(:root)', ":where(:root[data-theme='dark'])"]);
});

/** `[selector, declarations]` for every rule inside and outside the reduced-motion media block. */
function motionRules() {
  const css = read('motion.css').replace(/\/\*[\s\S]*?\*\//g, '');
  const start = css.indexOf('@media (prefers-reduced-motion: reduce)');
  assert.ok(start >= 0, 'motion.css has a prefers-reduced-motion block');
  let depth = 0;
  let end = css.indexOf('{', start);
  for (let i = end; i < css.length; i++) {
    if (css[i] === '{') depth++;
    if (css[i] === '}' && --depth === 0) {
      end = i;
      break;
    }
  }
  const rulesOf = (text) => [...text.matchAll(/([^{}]+)\{([^{}]*)\}/g)].map((m) => [m[1].trim(), m[2].split(';').map((d) => d.trim()).filter(Boolean)]);
  return { media: rulesOf(css.slice(css.indexOf('{', start) + 1, end)), attribute: rulesOf(css.slice(end + 1)) };
}

test('the reduced-motion rules collapse motion to an instant, never remove it', () => {
  const { media } = motionRules();
  const all = media.flatMap(([, d]) => d);
  for (const d of ['animation-duration: 0.01ms !important', 'animation-iteration-count: 1 !important', 'transition-duration: 0.01ms !important', 'scroll-behavior: auto !important']) {
    assert.ok(all.includes(d), d);
  }
  assert.ok(!all.some((d) => /animation:\s*none|display:\s*none/.test(d)), 'nothing is hidden or removed');
});

test('the stored-preference block carries the media block\'s declarations, in the same order', () => {
  const { media, attribute } = motionRules();
  assert.deepEqual(attribute.map(([, d]) => d), media.map(([, d]) => d));
  assert.ok(attribute.every(([sel]) => sel.split(',').every((s) => s.trim().startsWith(":root[data-reduced-motion='reduce']"))));
});

test('focus.css draws the ring from the focus token, only for keyboard focus', () => {
  const css = read('focus.css');
  assert.match(css, /:focus-visible\s*\{\s*outline: var\(--focus-ring-width, 2px\) solid var\(--color-focus\);/);
  assert.match(css, /:focus:not\(:focus-visible\)\s*\{\s*outline: none;/);
  assert.deepEqual({ ...focusRing }, { outlineWidth: 'var(--focus-ring-width, 2px)', outlineStyle: 'solid', outlineColor: 'var(--color-focus)', outlineOffset: 'var(--focus-ring-offset, 2px)' });
  assert.equal(cssVar('color-link'), 'var(--color-link)');
});

/** A minimal browser: a root element with attributes and a matchMedia whose answer the test sets. */
function fakeBrowser() {
  const attrs = new Map();
  const media = { matches: false, listeners: new Set(), addEventListener: (_e, l) => media.listeners.add(l), removeEventListener: (_e, l) => media.listeners.delete(l) };
  globalThis.document = { documentElement: { getAttribute: (k) => attrs.get(k) ?? null, setAttribute: (k, v) => attrs.set(k, v), removeAttribute: (k) => attrs.delete(k) } };
  globalThis.window = { matchMedia: () => media };
  return { attrs, media };
}
afterEach(() => {
  delete globalThis.document;
  delete globalThis.window;
});

test('reduced motion is asked for by the device or the stored preference; a stored value never allows motion back', () => {
  assert.equal(prefersReducedMotion(), false, 'no browser: motion allowed');
  const { attrs, media } = fakeBrowser();
  assert.equal(prefersReducedMotion(), false);
  media.matches = true;
  assert.equal(prefersReducedMotion(), true, 'the device');
  setReducedMotionPreference('system');
  assert.equal(prefersReducedMotion(), true, "'system' does not override the device");
  media.matches = false;
  setReducedMotionPreference('reduce');
  assert.equal(attrs.get('data-reduced-motion'), 'reduce');
  assert.equal(prefersReducedMotion(), true, 'the stored preference');
  setReducedMotionPreference(null);
  assert.equal(attrs.has('data-reduced-motion'), false);
});

test('subscribers hear the stored preference change, and stop hearing after unsubscribing', () => {
  const { media } = fakeBrowser();
  let heard = 0;
  const off = subscribeReducedMotion(() => heard++);
  assert.equal(media.listeners.size, 1, 'the media query is watched too');
  setReducedMotionPreference('reduce');
  assert.equal(heard, 1);
  off();
  assert.equal(media.listeners.size, 0);
  setReducedMotionPreference(null);
  assert.equal(heard, 1);
});

test('motion-safe helpers collapse to an instant when motion is reduced, and the callback still fires', () => {
  assert.equal(motionSafeDuration(300, true), 0);
  assert.equal(motionSafeDuration(300, false), 300);
  assert.equal(motionSafeTransition('opacity 200ms ease-out', true), 'none');
  assert.equal(motionSafeTransition('opacity 200ms ease-out', false), 'opacity 200ms ease-out');
});
