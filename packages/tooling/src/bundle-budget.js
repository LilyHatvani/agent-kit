/**
 * Bundle budgets: measure a built web app's assets (gzip, what crosses the wire) against a budget file.
 *
 * Merged from Echo of Dreams' `scripts/bundle-budget.mjs` (the eager payload read out of the emitted index.html, the
 * lazy-only leak check, a recorded size plus one slack) and Relay's `pwa/scripts/bundle-budget.mjs` (absolute limits
 * on the initial JS, the initial CSS and each lazy chunk, and the font rules). A target may use either kind of limit,
 * or both.
 *
 * What is measured is the EAGER payload: the module entry, every `modulepreload` and every stylesheet index.html
 * names. Lazily imported chunks are excluded by construction; they get a per-chunk limit of their own.
 */

import { existsSync, readdirSync, readFileSync, statSync, writeFileSync } from 'node:fs';
import { dirname, extname, join, relative, resolve } from 'node:path';
import { gzipSync } from 'node:zlib';

/** An opening tag; a `>` inside a quoted value doesn't end it. */
const openTag = (name) => new RegExp(`<${name}\\b(?:[^>"']|"[^"]*"|'[^']*')*>`, 'gi');

/**
 * An opening tag's attributes as HTML reads them: names lowercased, the first of a repeated name wins, the value
 * double-quoted, single-quoted or unquoted, and an attribute without a value is ''.
 * @param {string} tag
 * @returns {Map<string, string>}
 */
function attributes(tag) {
  const attrs = new Map();
  const body = tag.replace(/^<[^\s>/]+/, '').replace(/>$/, '');
  for (const m of body.matchAll(/([^\s"'>/=]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>`]+)))?/g)) {
    const name = m[1].toLowerCase();
    if (!attrs.has(name)) attrs.set(name, (m[2] ?? m[3] ?? m[4] ?? '').trim());
  }
  return attrs;
}

/**
 * The eager asset list from a built index.html. Attribute order and quoting don't matter. An index.html without a
 * `<script type="module" src>` entry is an error, and so is a module script, a `modulepreload` or a stylesheet whose
 * address can't be read: a measurement that silently shrinks would pass forever. An inline module script (no `src`)
 * is not an entry, and a commented-out tag is not read.
 * @param {string} html
 * @returns {string[]} hrefs as written
 */
export function eagerAssetsFromHtml(html) {
  const assets = [];
  let sawEntry = false;
  const source = html.replace(/<!--[\s\S]*?-->/g, '');
  for (const match of source.matchAll(openTag('script'))) {
    const attrs = attributes(match[0]);
    if (attrs.get('type')?.toLowerCase() !== 'module' || !attrs.has('src')) continue;
    const src = attrs.get('src');
    if (!src) throw new Error(`bundle-budget: index.html has a module script whose src can't be read: ${match[0]}`);
    sawEntry = true;
    if (!/^https?:/i.test(src)) assets.push(src);
  }
  if (!sawEntry) {
    throw new Error('bundle-budget: index.html contains no <script type="module"> entry. Did the build run?');
  }
  for (const match of source.matchAll(openTag('link'))) {
    const attrs = attributes(match[0]);
    const rel = attrs.get('rel')?.toLowerCase();
    if (rel !== 'modulepreload' && rel !== 'stylesheet') continue;
    const href = attrs.get('href');
    if (!href) throw new Error(`bundle-budget: index.html has a ${rel} link whose href can't be read: ${match[0]}`);
    if (/^https?:/i.test(href)) continue;
    assets.push(href);
  }
  return [...new Set(assets)];
}

const fileName = (p) => p.slice(p.lastIndexOf('/') + 1);

/**
 * Eager files whose name starts with a lazy-only prefix: a leak at any size.
 * @param {Array<string | { file: string }>} assets
 * @param {string[]} [prefixes]
 */
export function lazyOnlyViolations(assets, prefixes = []) {
  return assets
    .map((a) => (typeof a === 'string' ? a : a.file))
    .filter((f) => prefixes.some((p) => fileName(f).startsWith(p)));
}

/**
 * Lazy-only prefixes no emitted file starts with: the leak check would pass by proving nothing.
 * @param {string[]} files
 * @param {string[]} [prefixes]
 */
export function missingLazyOnlyChunks(files, prefixes = []) {
  return prefixes.filter((p) => !files.some((f) => fileName(f).startsWith(p)));
}

/**
 * The ratchet rule: a measurement passes while it is less than `slack` over the recorded size.
 * @param {number} recorded
 * @param {number} measured
 * @param {number} slack
 */
export function checkGrowth(recorded, measured, slack) {
  const growth = measured - recorded;
  return { ok: growth < slack, growth };
}

function walk(dir) {
  return readdirSync(dir).flatMap((n) => {
    const p = join(dir, n);
    return statSync(p).isDirectory() ? walk(p) : [p];
  });
}

/** Paths in a build as `/`-separated, relative to the dist directory. */
const rel = (dist, f) => relative(dist, f).split('\\').join('/');
const stripHref = (href) => href.replace(/^\.?\//, '').split(/[?#]/)[0];
const FONT = /\.(woff2?|ttf|otf|eot)$/i;

/**
 * @typedef {{ file: string, gzipBytes: number }} Asset
 * @typedef {{
 *   eager: Asset[], lazy: Asset[], files: string[], fonts: string[], missing: string[],
 *   eagerGzipBytes: number, eagerJsGzipBytes: number, eagerCssGzipBytes: number, fontCdn: boolean
 * }} Measurement
 */

/**
 * Measure one build: its eager payload (what index.html names), every other `.js` file as a lazy chunk (minus
 * `exclude`, e.g. a service worker), and the fonts it emits.
 * @param {string} distDir
 * @param {{ exclude?: string[] }} [options] file paths relative to dist, or bare file names
 * @returns {Measurement}
 */
export function measureDist(distDir, { exclude = [] } = {}) {
  const indexPath = join(distDir, 'index.html');
  if (!existsSync(indexPath)) throw new Error(`bundle-budget: ${indexPath} is missing. Run the build first.`);
  const html = readFileSync(indexPath, 'utf8');
  const files = walk(distDir).map((f) => rel(distDir, f));
  const gz = (f) => gzipSync(readFileSync(join(distDir, f))).length;
  const named = eagerAssetsFromHtml(html).map(stripHref);
  const missing = named.filter((f) => !files.includes(f));
  const eager = named.filter((f) => files.includes(f)).map((file) => ({ file, gzipBytes: gz(file) })).sort((a, b) => b.gzipBytes - a.gzipBytes);
  const excluded = (f) => exclude.some((x) => x === f || x === fileName(f));
  const lazy = files
    .filter((f) => f.endsWith('.js') && !named.includes(f) && !excluded(f))
    .map((file) => ({ file, gzipBytes: gz(file) }))
    .sort((a, b) => b.gzipBytes - a.gzipBytes);
  const sum = (list) => list.reduce((n, a) => n + a.gzipBytes, 0);
  const eagerCss = eager.filter((a) => a.file.endsWith('.css'));
  const cdnText = html + eagerCss.map((a) => readFileSync(join(distDir, a.file), 'utf8')).join('');
  return {
    eager,
    lazy,
    files,
    fonts: files.filter((f) => FONT.test(f)),
    missing,
    eagerGzipBytes: sum(eager),
    eagerJsGzipBytes: sum(eager.filter((a) => a.file.endsWith('.js'))),
    eagerCssGzipBytes: sum(eagerCss),
    fontCdn: /fonts\.(googleapis|gstatic)\.com/.test(cdnText),
  };
}

const kb = (n) => `${(n / 1024).toFixed(1)} KB`;

/**
 * @typedef {{
 *   dist?: string,
 *   budgets?: { initialGzipBytes?: number, initialJsGzipBytes?: number, initialCssGzipBytes?: number, lazyChunkGzipBytes?: number },
 *   chunkLimits?: Array<{ prefix: string, gzipBytes: number }>,
 *   measuredGzipBytes?: number, measuredAssets?: number,
 *   lazyOnlyChunks?: string[],
 *   exclude?: string[],
 *   fonts?: { extensions?: string[], allowEager?: boolean, allowCdn?: boolean },
 *   note?: string
 * }} BudgetEntry
 */

/**
 * Hold one measurement to its entry. Never throws for an over-budget result: it returns every failure, so a caller can
 * print the breakdown first.
 * @param {Measurement} m
 * @param {BudgetEntry} entry
 * @param {{ slack?: number }} [options] the ratchet's slack (gzip bytes), required when the entry has a recorded size
 * @returns {{ ok: boolean, failures: string[], lines: string[] }}
 */
export function checkBudget(m, entry, { slack } = {}) {
  const failures = [];
  const lines = [];
  for (const f of m.missing) failures.push(`${f} is named by index.html but missing from the build`);

  for (const leak of lazyOnlyViolations(m.eager, entry.lazyOnlyChunks)) failures.push(`${leak} must load lazily but is in the initial payload`);
  for (const p of missingLazyOnlyChunks(m.files, entry.lazyOnlyChunks)) failures.push(`no emitted chunk starts with "${p}": the lazy-only check proves nothing for it (renamed? update lazyOnlyChunks)`);

  const b = entry.budgets ?? {};
  const absolute = [
    ['initial payload', m.eagerGzipBytes, b.initialGzipBytes],
    ['initial JS', m.eagerJsGzipBytes, b.initialJsGzipBytes],
    ['initial CSS', m.eagerCssGzipBytes, b.initialCssGzipBytes],
  ];
  for (const [what, bytes, limit] of absolute) {
    if (limit === undefined) continue;
    lines.push(`${what.padEnd(15)} ${kb(bytes).padStart(9)} / ${kb(limit)}`);
    if (bytes > limit) failures.push(`${what} ${kb(bytes)} > ${kb(limit)}`);
  }

  if (entry.measuredGzipBytes !== undefined) {
    if (!Number.isInteger(slack) || slack <= 0) throw new Error('bundle-budget: a recorded size needs a positive integer slackGzipBytes');
    const v = checkGrowth(entry.measuredGzipBytes, m.eagerGzipBytes, slack);
    lines.push(`eager payload   ${kb(m.eagerGzipBytes).padStart(9)}, recorded ${kb(entry.measuredGzipBytes)}, fails at ${kb(entry.measuredGzipBytes + slack)}`);
    if (!v.ok) failures.push(`eager payload grew to ${kb(m.eagerGzipBytes)}, ${kb(v.growth)} over its recorded ${kb(entry.measuredGzipBytes)} (the slack is ${kb(slack)}). Find what grew before re-recording.`);
  }

  const limitOf = (f) => entry.chunkLimits?.find((c) => fileName(f).startsWith(c.prefix))?.gzipBytes ?? b.lazyChunkGzipBytes;
  for (const a of m.lazy) {
    const limit = limitOf(a.file);
    if (limit !== undefined && a.gzipBytes > limit) failures.push(`lazy chunk ${a.file} ${kb(a.gzipBytes)} > ${kb(limit)}`);
  }
  if (b.lazyChunkGzipBytes !== undefined) {
    const biggest = m.lazy.find((a) => limitOf(a.file) === b.lazyChunkGzipBytes);
    lines.push(`lazy chunks     ${String(m.lazy.length).padStart(9)}, largest ${biggest ? `${biggest.file} ${kb(biggest.gzipBytes)}` : 'none'} / ${kb(b.lazyChunkGzipBytes)}`);
  }

  if (entry.fonts) {
    const { extensions, allowEager = false, allowCdn = false } = entry.fonts;
    if (extensions) for (const f of m.fonts) if (!extensions.includes(extname(f).toLowerCase())) failures.push(`${f}: fonts ship as ${extensions.join(', ')} only`);
    if (!allowEager) for (const a of m.eager) if (FONT.test(a.file)) failures.push(`${a.file}: a font is in the initial payload`);
    if (!allowCdn && m.fontCdn) failures.push('a font CDN is referenced: fonts are self-hosted');
  }

  return { ok: failures.length === 0, failures, lines };
}

/**
 * The entry with this measurement recorded (`--write`): the eager size and asset count. Limits are untouched.
 * @param {BudgetEntry} entry
 * @param {Measurement} m
 */
export function recordMeasurement(entry, m) {
  return { ...entry, measuredGzipBytes: m.eagerGzipBytes, measuredAssets: m.eager.length };
}

/**
 * The targets a budget file names. A file is either ONE target (`dist`, its limits at the top, dist relative to the
 * file) or several (`packages: { <name>: entry }`, each dist under `<root>/<name>/`, root relative to the file,
 * default the file's own directory). `slackGzipBytes` sits at the top in both.
 * @param {string} path
 */
export function readBudgetFile(path) {
  const doc = JSON.parse(readFileSync(path, 'utf8'));
  const dir = dirname(resolve(path));
  if (doc.packages) {
    const root = resolve(dir, doc.root ?? '.');
    const targets = Object.entries(doc.packages).map(([name, entry]) => ({ name, entry, distDir: resolve(root, name, entry.dist ?? 'dist') }));
    return { doc, slack: doc.slackGzipBytes, targets };
  }
  return { doc, slack: doc.slackGzipBytes, targets: [{ name: null, entry: doc, distDir: resolve(dir, doc.dist ?? 'dist') }] };
}

function parseArgs(argv) {
  const opts = { config: 'bundle-budget.json', pkg: null, write: false, verbose: false };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--write') opts.write = true;
    else if (a === '--verbose') opts.verbose = true;
    else if (a === '--config' || a === '--package') {
      const v = argv[++i];
      if (!v) throw new Error(`bundle-budget: ${a} needs a value`);
      opts[a === '--config' ? 'config' : 'pkg'] = v;
    } else throw new Error(`bundle-budget: unknown argument '${a}'`);
  }
  return opts;
}

/**
 * The command: check every target (or `--package <name>`), or with `--write` record the measured sizes of the targets
 * that carry a recorded size. A lazy-only leak, a lazy-only name the build no longer emits, or a named file it lacks is
 * never recorded: those fail as a check would.
 * @param {string[]} argv
 * @param {{ cwd?: string, log?: (line: string) => void }} [options]
 * @returns {{ failed: boolean }}
 */
export function runBundleBudget(argv, { cwd = process.cwd(), log = console.log } = {}) {
  const opts = parseArgs(argv);
  const path = resolve(cwd, opts.config);
  const { doc, slack, targets } = readBudgetFile(path);
  const chosen = opts.pkg ? targets.filter((t) => t.name === opts.pkg) : targets;
  if (opts.pkg && chosen.length === 0) {
    log(`bundle-budget: ${opts.pkg} has no entry: skipping.`);
    return { failed: false };
  }
  let failed = false;
  let wrote = false;
  for (const t of chosen) {
    const label = t.name ? `${t.name}: ` : '';
    const m = measureDist(t.distDir, { exclude: t.entry.exclude });
    const leaks = lazyOnlyViolations(m.eager, t.entry.lazyOnlyChunks);
    const absent = missingLazyOnlyChunks(m.files, t.entry.lazyOnlyChunks);
    if (opts.write && t.entry.measuredGzipBytes !== undefined && leaks.length === 0 && absent.length === 0 && m.missing.length === 0) {
      const next = recordMeasurement(t.entry, m);
      if (t.name) doc.packages[t.name] = next;
      else Object.assign(doc, next);
      wrote = true;
      log(`bundle-budget: ${label}recorded ${kb(m.eagerGzipBytes)} across ${m.eager.length} eager assets.`);
      continue;
    }
    const r = checkBudget(m, t.entry, { slack });
    if (opts.verbose || !r.ok) for (const line of r.lines) log(`${label}${line}`);
    if (opts.verbose || !r.ok) {
      for (const a of m.eager) log(`  eager ${a.file} ${kb(a.gzipBytes)}`);
      if (opts.verbose) for (const a of m.lazy) log(`  lazy  ${a.file} ${kb(a.gzipBytes)}`);
    }
    if (r.ok) log(`bundle-budget: ${label}OK`);
    else {
      failed = true;
      log(`bundle-budget: ${label}FAILED\n- ${r.failures.join('\n- ')}`);
    }
  }
  if (wrote) writeFileSync(path, `${JSON.stringify(doc, null, 2)}\n`);
  return { failed };
}
