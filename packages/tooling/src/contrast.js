/**
 * WCAG 2.x contrast over a theme's tokens: read the theme blocks out of a CSS file, then hold every
 * foreground/ground pair the host names to its bar, in every theme.
 *
 * Merged from Relay's `pwa/scripts/contrast.mjs` (theme blocks read out of tokens.css, pairs as data, a CLI that
 * exits 1) and Echo of Dreams' `shared/ui/src/utils/contrast.ts` + `theme/contrastReport.ts` (CSS Color 4 parsing of
 * hex and rgb(), a translucent foreground laid over its ground, washes, and an unreadable colour reported as a
 * failure, never skipped).
 */

/** WCAG AA for normal-size text (1.4.3). */
export const AA_TEXT = 4.5;
/** WCAG AA for large text (1.4.3). */
export const AA_LARGE_TEXT = 3;
/** WCAG AA for a mark that carries meaning: a focus ring, a control's edge, a status dot (1.4.11). */
export const AA_NON_TEXT = 3;
/** WCAG AAA for normal-size text (1.4.6). */
export const AAA_TEXT = 7;

/** CSS whitespace: space, tab, line feed, carriage return, form feed (not JavaScript's `\s`). */
const CSS_SPACE = /[ \t\n\r\f]+/;
/** Whitespace JavaScript knows and CSS doesn't: a colour holding one is no colour. */
const NON_CSS_SPACE = /[^\S \t\n\r\f]/;
/** A CSS `<number>`: sign, digits with an optional fraction, an optional exponent. */
const CSS_NUMBER = /^[+-]?(?:\d+(?:\.\d+)?|\.\d+)(?:e[+-]?\d+)?$/i;

function cssTrim(text) {
  const space = (c) => c === ' ' || c === '\t' || c === '\n' || c === '\r' || c === '\f';
  let start = 0;
  let end = text.length;
  while (start < end && space(text[start])) start++;
  while (end > start && space(text[end - 1])) end--;
  return text.slice(start, end);
}

const clamp = (n, low, high) => Math.min(high, Math.max(low, n));

function parseHex(value) {
  const hex = value.slice(1);
  const full = /^[0-9a-f]{3,4}$/i.test(hex)
    ? hex.slice(0, 3).split('').map((c) => c + c).join('')
    : /^[0-9a-f]{6}([0-9a-f]{2})?$/i.test(hex)
      ? hex.slice(0, 6)
      : null;
  if (full === null) return null;
  const rgb = [0, 2, 4].map((i) => parseInt(full.slice(i, i + 2), 16));
  const pair = hex.length === 4 ? hex[3] + hex[3] : hex.length === 8 ? hex.slice(6) : null;
  return { rgb, alpha: pair ? parseInt(pair, 16) / 255 : 1 };
}

function readTerm(term, allowNone) {
  if (allowNone && term.toLowerCase() === 'none') return { value: 0, percent: false };
  const percent = term.endsWith('%');
  const digits = percent ? term.slice(0, -1) : term;
  if (!CSS_NUMBER.test(digits)) return null;
  const value = Number(digits);
  return Number.isNaN(value) ? null : { value, percent };
}

function splitRgbBody(body) {
  if (body.includes(',')) {
    const parts = body.split(',').map(cssTrim);
    if (parts.length !== 3 && parts.length !== 4) return null;
    return { channels: parts.slice(0, 3), alpha: parts[3], commas: true };
  }
  const [rest, alpha, extra] = body.split('/').map(cssTrim);
  if (extra !== undefined || alpha === '' || (alpha !== undefined && CSS_SPACE.test(alpha))) return null;
  const channels = rest.split(CSS_SPACE);
  return channels.length === 3 ? { channels, alpha, commas: false } : null;
}

/**
 * A colour as CSS reads an sRGB one: `#rgb`, `#rgba`, `#rrggbb`, `#rrggbbaa`, or `rgb()` / `rgba()` in the comma or the
 * space syntax. Channels and alpha out of range are clamped as CSS clamps them; a channel is rounded to the whole step a
 * browser paints. Anything else (a named colour, `hsl()`, `color-mix()`, a `var()`) is `null`: no colour, never a
 * different one.
 * @param {string} value
 * @returns {{ rgb: [number, number, number], alpha: number } | null}
 */
export function parseColor(value) {
  if (typeof value !== 'string' || NON_CSS_SPACE.test(value)) return null;
  const raw = cssTrim(value);
  if (raw.startsWith('#')) return parseHex(raw);
  const fn = raw.match(/^rgba?\(([^()]*)\)$/i);
  const split = fn ? splitRgbBody(cssTrim(fn[1])) : null;
  if (!split) return null;
  const terms = split.channels.map((term) => readTerm(term, !split.commas));
  if (!terms.every((t) => t !== null)) return null;
  if (split.commas && terms.some((t) => t.percent !== terms[0].percent)) return null;
  const alpha = split.alpha === undefined ? { value: 1, percent: false } : readTerm(split.alpha, !split.commas);
  if (alpha === null) return null;
  const rgb = terms.map((t) => Math.round(clamp(t.percent ? (t.value * 255) / 100 : t.value, 0, 255)));
  return { rgb, alpha: clamp(alpha.percent ? alpha.value / 100 : alpha.value, 0, 1) };
}

/**
 * An sRGB channel (0–255) in linear light. The threshold is the sRGB standard's 0.04045 (WCAG 2.2's corrected text);
 * Relay's script used WCAG 2.0's 0.03928. No 8-bit channel falls between the two, so they agree on every colour here.
 * @param {number} c
 */
export function channelToLinear(c) {
  const s = c / 255;
  return s <= 0.04045 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
}

/** @param {[number, number, number]} rgb */
export function relativeLuminance([r, g, b]) {
  return 0.2126 * channelToLinear(r) + 0.7152 * channelToLinear(g) + 0.0722 * channelToLinear(b);
}

/** `fg` at `alpha` over the opaque `bg`, rounded to whole channels as a browser paints it. */
function over(fg, alpha, bg) {
  return [0, 1, 2].map((i) => Math.round(fg[i] * alpha + bg[i] * (1 - alpha)));
}

const toHex = (rgb) => '#' + rgb.map((c) => Math.round(c).toString(16).padStart(2, '0')).join('');

function opaque(value) {
  const c = parseColor(value);
  return c !== null && c.alpha === 1 ? c.rgb : null;
}

/**
 * The contrast ratio (1 to 21) of `foreground` on `ground`. A translucent foreground is laid over the ground first. The
 * ground must be opaque: a translucent ground, or a colour that can't be read, gives `NaN` (what shows through is
 * unknown, so it is never a pass).
 * @param {string} foreground
 * @param {string} ground
 */
export function contrastRatio(foreground, ground) {
  const fg = parseColor(foreground);
  const bg = opaque(ground);
  if (!fg || !bg) return Number.NaN;
  const painted = fg.alpha < 1 ? over(fg.rgb, fg.alpha, bg) : fg.rgb;
  const a = relativeLuminance(painted);
  const b = relativeLuminance(bg);
  return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
}

// ---------------------------------------------------------------------------------------------------------------------
// Reading themes out of CSS
// ---------------------------------------------------------------------------------------------------------------------

const normSelector = (s) => s.replace(/\s+/g, ' ').replaceAll('"', "'").trim();

/** Top-level rules as `[selector, body]`, comments removed; `@layer` blocks are read through, other at-rules skipped. */
function rules(css) {
  const out = [];
  const text = css.replace(/\/\*[\s\S]*?\*\//g, '');
  let i = 0;
  while (i < text.length) {
    const open = text.indexOf('{', i);
    if (open < 0) break;
    const head = text.slice(i, open).trim();
    let depth = 1;
    let j = open + 1;
    while (j < text.length && depth > 0) {
      if (text[j] === '{') depth++;
      else if (text[j] === '}') depth--;
      j++;
    }
    const body = text.slice(open + 1, j - 1);
    // A statement at-rule before the block (`@import …;`) ends at its semicolon.
    const selector = head.slice(head.lastIndexOf(';') + 1).trim();
    if (/^@layer\b/i.test(selector)) out.push(...rules(body));
    else if (!selector.startsWith('@')) out.push([selector, body]);
    i = j;
  }
  return out;
}

/**
 * Every custom property declared in a rule whose selector list holds `selector` exactly (whitespace and quote style
 * aside), merged in source order. Every matching block counts, not only the first.
 * @param {string} css
 * @param {string} selector
 * @returns {Record<string, string>} keyed `--name`
 */
export function readBlock(css, selector) {
  const want = normSelector(selector);
  const vars = {};
  let found = false;
  for (const [sel, body] of rules(css)) {
    if (!sel.split(',').map(normSelector).includes(want)) continue;
    found = true;
    for (const m of body.matchAll(/(--[\w-]+)\s*:\s*([^;]+);?/g)) vars[m[1]] = m[2].trim();
  }
  if (!found) throw new Error(`contrast: no "${selector} {" block in the stylesheet`);
  return vars;
}

/**
 * Each theme's variables. A theme is a selector, or `{ selector, extends }` to lay its block over another theme's
 * (a dark block that redefines only colours).
 * @param {string} css
 * @param {Record<string, string | { selector: string, extends?: string }>} themes
 */
export function readThemes(css, themes) {
  const out = {};
  const pending = Object.entries(themes);
  const resolveTheme = (name, seen = new Set()) => {
    if (out[name]) return out[name];
    const spec = themes[name];
    if (spec === undefined) throw new Error(`contrast: theme "${name}" is not defined`);
    if (seen.has(name)) throw new Error(`contrast: theme "${name}" extends itself`);
    seen.add(name);
    const { selector, extends: base } = typeof spec === 'string' ? { selector: spec } : spec;
    out[name] = { ...(base ? resolveTheme(base, seen) : {}), ...readBlock(css, selector) };
    return out[name];
  };
  for (const [name] of pending) resolveTheme(name);
  return out;
}

const tokenName = (t) => (t.startsWith('--') ? t : `--${t}`);

/** A token's value with `var(--x)` / `var(--x, fallback)` followed through the theme (cycles and depth > 16 stop). */
function valueOf(vars, token, depth = 0) {
  const raw = vars[tokenName(token)];
  if (raw === undefined || depth > 16) return undefined;
  const ref = raw.match(/^var\(\s*(--[\w-]+)\s*(?:,\s*(.+))?\)$/);
  if (!ref) return raw;
  return valueOf(vars, ref[1], depth + 1) ?? ref[2]?.trim();
}

/**
 * @typedef {{ token: string, alpha?: number }} Wash
 * @typedef {{ fg: string, bg: string | string[], min: number, what?: string, washes?: Wash[], washedOnly?: boolean }} Pair
 * @typedef {{ theme: string, fg: string, ground: string, ratio: number, min: number, what: string, ok: boolean }} PairResult
 */

/** A pair in Relay's tuple form `[fg, bg, min, what]` or the object form. */
function normPair(pair) {
  if (Array.isArray(pair)) {
    const [fg, bg, min, what] = pair;
    return { fg, bg, min, what };
  }
  return pair;
}

/** Every ground a pair is read on, bare then under each wash; a missing or unreadable one stays in so it reports NaN. */
function groundsOf(pair, vars) {
  const bareTokens = (Array.isArray(pair.bg) ? pair.bg : [pair.bg]).map(tokenName);
  const bare = bareTokens.map((t) => ({ label: t, value: valueOf(vars, t) ?? `var(${t})` }));
  const washed = (pair.washes ?? []).flatMap((wash) => {
    const raw = valueOf(vars, wash.token);
    const tint = raw === undefined ? null : parseColor(raw);
    if (!tint) return [{ label: tokenName(wash.token), value: raw ?? `var(${tokenName(wash.token)})` }];
    const alpha = wash.alpha ?? tint.alpha;
    return bare.map((g) => {
      const bg = opaque(g.value);
      return { label: `${g.label} under ${tokenName(wash.token)} at ${alpha}`, value: bg ? toHex(over(tint.rgb, alpha, bg)) : g.value };
    });
  });
  return pair.washedOnly ? washed : [...bare, ...washed];
}

/**
 * Every pair in every theme, each on the ground it reads worst on. A token the theme doesn't define, or can't be read
 * as a colour, gives `NaN` and fails.
 * @param {Record<string, Record<string, string>>} themes
 * @param {Array<Pair | [string, string, number, string?]>} pairs
 * @returns {{ ok: boolean, results: PairResult[] }}
 */
export function checkContrast(themes, pairs) {
  const results = [];
  for (const [theme, vars] of Object.entries(themes)) {
    for (const raw of pairs) {
      const pair = normPair(raw);
      const fg = valueOf(vars, pair.fg) ?? `var(${tokenName(pair.fg)})`;
      const grounds = groundsOf(pair, vars);
      let worst = grounds.length ? { ground: grounds[0].label, ratio: contrastRatio(fg, grounds[0].value) } : { ground: '', ratio: Number.NaN };
      for (const g of grounds.slice(1)) {
        if (Number.isNaN(worst.ratio)) break;
        const ratio = contrastRatio(fg, g.value);
        if (Number.isNaN(ratio) || ratio < worst.ratio) worst = { ground: g.label, ratio };
      }
      results.push({ theme, fg: tokenName(pair.fg), ground: worst.ground, ratio: worst.ratio, min: pair.min, what: pair.what ?? '', ok: worst.ratio >= pair.min });
    }
  }
  return { ok: results.every((r) => r.ok), results };
}

/** One result as a line: `ok   light  4.54 ≥ 4.5  --fg on --bg (what)`. @param {PairResult} r */
export function formatResult(r) {
  const ratio = Number.isNaN(r.ratio) ? '  n/a' : r.ratio.toFixed(2).padStart(5);
  return `${r.ok ? 'ok  ' : 'FAIL'} ${r.theme.padEnd(5)} ${ratio} ≥ ${r.min}  ${r.fg} on ${r.ground}${r.what ? ` (${r.what})` : ''}`;
}

/**
 * The check a CLI runs: `config.css` (a stylesheet's text), `config.themes`, `config.pairs`. Prints failures (every line
 * with `verbose`) and a summary; resolves `{ failed }`, the number of failing rows.
 * @param {{ css: string, themes: Record<string, string | { selector: string, extends?: string }>, pairs: Array<Pair | [string, string, number, string?]> }} config
 * @param {{ verbose?: boolean, log?: (line: string) => void }} [options]
 */
export function runContrast(config, { verbose = false, log = console.log } = {}) {
  const themes = readThemes(config.css, config.themes);
  const { results } = checkContrast(themes, config.pairs);
  const failed = results.filter((r) => !r.ok);
  for (const r of results) if (!r.ok || verbose) log(formatResult(r));
  log(failed.length
    ? `contrast: ${failed.length} of ${results.length} pair(s) below the minimum.`
    : `contrast: ${results.length} pairs pass in ${Object.keys(themes).join(' and ')}.`);
  return { failed: failed.length };
}
