import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  checkBudget,
  checkGrowth,
  eagerAssetsFromHtml,
  lazyOnlyViolations,
  measureDist,
  missingLazyOnlyChunks,
  runBundleBudget,
} from '../src/bundle-budget.js';

const BIN = fileURLToPath(new URL('../bin/agentkit-bundle-budget.js', import.meta.url));

/** Incompressible content of about `kb` KiB gzip. */
const blob = (kb) => randomBytes(kb * 1024).toString('latin1');

/** A built app: index.html naming an entry, a preloaded chunk and a stylesheet; the other files lazy. */
function build(dir, { entryKb = 4, cssKb = 1, lazy = { 'Settings-a1.js': 2 }, extra = {}, html } = {}) {
  const files = {
    'assets/index-x1.js': blob(entryKb),
    'assets/vendor-x2.js': blob(1),
    'assets/index-x3.css': blob(cssKb),
    ...Object.fromEntries(Object.entries(lazy).map(([f, kb]) => [`assets/${f}`, blob(kb)])),
    ...extra,
    'index.html':
      html ??
      '<html><head><script src="/assets/index-x1.js" type="module" crossorigin></script>' +
        '<link rel="modulepreload" href="/assets/vendor-x2.js"><link href="/assets/index-x3.css" rel="stylesheet">' +
        '<link rel="stylesheet" href="https://example.com/remote.css"></head></html>',
  };
  for (const [f, content] of Object.entries(files)) {
    mkdirSync(dirname(join(dir, f)), { recursive: true });
    writeFileSync(join(dir, f), content, 'latin1');
  }
  return dir;
}
const tmp = () => mkdtempSync(join(tmpdir(), 'ak-budget-'));
const KB = 1024;

test('the eager set is the module entry, its preloads and the stylesheets, whatever the attribute order', () => {
  const html = '<script crossorigin src="/a.js" type="module"></script><link href="/b.js" rel="modulepreload"><link rel="prefetch" href="/c.js"><script src="https://cdn/x.js" type="module"></script>';
  assert.deepEqual(eagerAssetsFromHtml(html), ['/a.js', '/b.js']);
  assert.throws(() => eagerAssetsFromHtml('<html></html>'), /no <script type="module"> entry/);
});

test('an unquoted src, type, rel or href is read like a quoted one, so the entry stays eager', () => {
  const html =
    '<html><head><script type=module src=/assets/index-x1.js crossorigin></script>' +
    '<link rel=modulepreload href=/assets/vendor-x2.js><link href=/assets/index-x3.css rel=stylesheet></head></html>';
  const m = measureDist(build(tmp(), { html }));
  assert.deepEqual(m.eager.map((a) => a.file).sort(), ['assets/index-x1.js', 'assets/index-x3.css', 'assets/vendor-x2.js']);
  assert.deepEqual(m.lazy.map((a) => a.file), ['assets/Settings-a1.js']);
});

test('an unquoted src beside a quoted type is still the entry', () => {
  const html = '<script type="module" src=/assets/index-abc.js></script>';
  assert.deepEqual(eagerAssetsFromHtml(html), ['/assets/index-abc.js']);
});

test('an unquoted href on a modulepreload or a stylesheet, and an unquoted rel, are eager', () => {
  const html =
    '<script type="module" src="/a.js"></script><link rel="modulepreload" href=/b.js>' +
    "<link rel='stylesheet' href=/c.css><link rel=stylesheet href=\"/d.css\"><link rel=prefetch href=/e.js>";
  assert.deepEqual(eagerAssetsFromHtml(html), ['/a.js', '/b.js', '/c.css', '/d.css']);
});

test('attributes are read by name: data-src is not src, and a > inside a quoted value does not end the tag', () => {
  const html = '<script data-src="/decoy.js" title="a > b" type="module" src="/a.js"></script><link data-rel="stylesheet" href="/x.css">';
  assert.deepEqual(eagerAssetsFromHtml(html), ['/a.js']);
  assert.deepEqual(eagerAssetsFromHtml('<!-- <script type="module" src=""></script> --><script type="module" src="/a.js"></script>'), ['/a.js']);
});

test('a module script or an eager link whose address cannot be read is an error, never a smaller number', () => {
  assert.throws(() => eagerAssetsFromHtml('<script type="module" src></script>'), /src can't be read/);
  assert.throws(() => eagerAssetsFromHtml('<script type="module" src=""></script>'), /src can't be read/);
  assert.throws(() => eagerAssetsFromHtml('<script type="module" src="/a.js"></script><link rel="stylesheet" href>'), /href can't be read/);
  assert.throws(() => eagerAssetsFromHtml('<script type="module" src="/a.js"></script><link rel=modulepreload>'), /href can't be read/);
  // An inline module script (a build plugin's) is not the entry: alone, there is no entry to measure.
  assert.throws(() => eagerAssetsFromHtml('<script type="module">import("/a.js")</script>'), /only inline <script type="module"> blocks/);
  assert.deepEqual(eagerAssetsFromHtml('<script type="module">self.x=1</script><script type="module" src="/a.js"></script>'), ['/a.js']);
});

test('a tag that cannot be read is an error, never a tag silently skipped', () => {
  // HTML reads title=Don't as a value with a stray quote; guessing where the tag ends could hide the entry.
  assert.throws(
    () => eagerAssetsFromHtml('<script type="module" src="/a.js"></script><link rel=stylesheet title=Don\'t href=/b.css>'),
    /<link> tag that can't be read/,
  );
  assert.throws(() => eagerAssetsFromHtml('<script type="module" title="open src="/a.js"></script>'), /<script> tag that can't be read/);
  assert.throws(() => eagerAssetsFromHtml('<meta content=Don\'t><script type="module" src="/a.js"></script>'), /<meta> tag that can't be read/);
});

test('a "<!--" inside a script is text: the tags after it are still read', () => {
  const html = '<script type="module" src="/a.js"></script><script>var x="<!--";</script><link rel="stylesheet" href="/b.css">';
  assert.deepEqual(eagerAssetsFromHtml(html), ['/a.js', '/b.css']);
  const titled = '<title>a <!-- b</title><script type="module" src="/a.js"></script>';
  assert.deepEqual(eagerAssetsFromHtml(titled), ['/a.js']);
});

test('<!--> and <!---> are empty comments: the entry after them is found', () => {
  assert.deepEqual(eagerAssetsFromHtml('<!--><script type="module" src="/a.js"></script><!-- x -->'), ['/a.js']);
  assert.deepEqual(eagerAssetsFromHtml('<!---><script type="module" src="/a.js"></script>'), ['/a.js']);
});

test('a protocol-relative address is external, like https:', () => {
  const html =
    '<script type="module" src="/a.js"></script><link rel="stylesheet" href="//fonts.googleapis.com/x.css">' +
    '<script type="module" src="//cdn.example.com/y.js"></script>';
  assert.deepEqual(eagerAssetsFromHtml(html), ['/a.js']);
});

test('a real Vite index.html (Echo of Dreams admin console) gives its entry, preloads and stylesheets', () => {
  // Copied from EchoOfDreams/adminConsole/dist/index.html: font preloads and the icon are not eager assets.
  const html = `<!DOCTYPE html>
<html lang="en">
  <head>
    <link rel="preload" as="font" type="font/woff2" crossorigin href="/assets/quicksand-latin-Buj9m_3d.woff2">
    <link rel="preload" as="font" type="font/woff2" crossorigin href="/assets/cormorant-garamond-latin-CUoBjw-S.woff2" media="(min-width: 768px)">

    <meta charset="UTF-8" />
    <link rel="icon" type="image/png" href="/assets/favicon-WIPYYMVa.png" />
    <meta name="viewport" content="width=device-width, initial-scale=1.0" />
    <title>Echo of Dreams - Admin Console</title>
    <script type="module" crossorigin src="/assets/index-gSGR5603.js"></script>
    <link rel="modulepreload" crossorigin href="/assets/jsx-runtime-CgGfzBDl.js">
    <link rel="modulepreload" crossorigin href="/assets/Button-B2q8kpM9.js">
    <link rel="modulepreload" crossorigin href="/assets/products-hyO1UDNf.js">
    <link rel="modulepreload" crossorigin href="/assets/useLatestRef-vEaOkyBK.js">
    <link rel="modulepreload" crossorigin href="/assets/galleryImageUrl-DwAFFtD4.js">
    <link rel="modulepreload" crossorigin href="/assets/chunkLoadError-CXI3a-9m.js">
    <link rel="modulepreload" crossorigin href="/assets/dirtyForms-Da57Wz-Q.js">
    <link rel="stylesheet" crossorigin href="/assets/Button-KH3RgV4W.css">
    <link rel="stylesheet" crossorigin href="/assets/index-BbgJitJ3.css">
  </head>
  <body>
    <div id="root"></div>
  </body>
</html>
`;
  assert.deepEqual(eagerAssetsFromHtml(html), [
    '/assets/index-gSGR5603.js',
    '/assets/jsx-runtime-CgGfzBDl.js',
    '/assets/Button-B2q8kpM9.js',
    '/assets/products-hyO1UDNf.js',
    '/assets/useLatestRef-vEaOkyBK.js',
    '/assets/galleryImageUrl-DwAFFtD4.js',
    '/assets/chunkLoadError-CXI3a-9m.js',
    '/assets/dirtyForms-Da57Wz-Q.js',
    '/assets/Button-KH3RgV4W.css',
    '/assets/index-BbgJitJ3.css',
  ]);
});

test('a measurement splits the build into eager and lazy, and leaves out what the host excludes', () => {
  const dir = build(tmp(), { extra: { 'sw.js': blob(1) } });
  const m = measureDist(dir, { exclude: ['sw.js'] });
  assert.deepEqual(m.eager.map((a) => a.file).sort(), ['assets/index-x1.js', 'assets/index-x3.css', 'assets/vendor-x2.js']);
  assert.deepEqual(m.lazy.map((a) => a.file), ['assets/Settings-a1.js']);
  assert.equal(m.eagerGzipBytes, m.eagerJsGzipBytes + m.eagerCssGzipBytes);
  assert.ok(m.eagerJsGzipBytes > 5 * KB && m.eagerJsGzipBytes < 6 * KB);
});

test('absolute limits pass under and fail over: initial JS, initial CSS, each lazy chunk, a prefix limit of its own', () => {
  const dir = build(tmp(), { entryKb: 4, lazy: { 'Settings-a1.js': 2, 'mock-a2.js': 6 } });
  const m = measureDist(dir);
  const pass = checkBudget(m, { budgets: { initialJsGzipBytes: 8 * KB, initialCssGzipBytes: 2 * KB, lazyChunkGzipBytes: 3 * KB }, chunkLimits: [{ prefix: 'mock-', gzipBytes: 8 * KB }] });
  assert.deepEqual(pass.failures, []);
  const fail = checkBudget(m, { budgets: { initialJsGzipBytes: 4 * KB, initialCssGzipBytes: 512, lazyChunkGzipBytes: 3 * KB } });
  assert.equal(fail.ok, false);
  assert.equal(fail.failures.length, 3);
  assert.match(fail.failures[0], /^initial JS .* > 4\.0 KB$/);
  assert.match(fail.failures[1], /^initial CSS/);
  assert.match(fail.failures[2], /^lazy chunk assets\/mock-a2\.js/);
});

test('a recorded size passes until it grows by the slack, and needs a slack to be checked at all', () => {
  assert.deepEqual(checkGrowth(100, 199, 100), { ok: true, growth: 99 });
  assert.deepEqual(checkGrowth(100, 200, 100), { ok: false, growth: 100 });
  const m = measureDist(build(tmp()));
  assert.equal(checkBudget(m, { measuredGzipBytes: m.eagerGzipBytes - 100 }, { slack: 1 * KB }).ok, true);
  const grown = checkBudget(m, { measuredGzipBytes: m.eagerGzipBytes - 2 * KB }, { slack: 1 * KB });
  assert.match(grown.failures[0], /eager payload grew to/);
  assert.throws(() => checkBudget(m, { measuredGzipBytes: 1 }), /needs a positive integer slackGzipBytes/);
});

test('a lazy-only chunk in the initial payload fails at any size, and so does a lazy-only name the build never emits', () => {
  assert.deepEqual(lazyOnlyViolations(['/assets/Settings-a1.js', '/assets/index.js'], ['Settings-']), ['/assets/Settings-a1.js']);
  assert.deepEqual(missingLazyOnlyChunks(['assets/Settings-a1.js'], ['Settings-', 'Gone-']), ['Gone-']);
  const html = '<script type="module" src="/assets/index-x1.js"></script><link rel="modulepreload" href="/assets/Settings-a1.js">';
  const m = measureDist(build(tmp(), { html }));
  const r = checkBudget(m, { budgets: { initialJsGzipBytes: 100 * KB }, lazyOnlyChunks: ['Settings-', 'Gone-'] });
  assert.deepEqual(r.failures, ['assets/Settings-a1.js must load lazily but is in the initial payload', 'no emitted chunk starts with "Gone-": the lazy-only check proves nothing for it (renamed? update lazyOnlyChunks)']);
});

test('font rules: one format, never eager, never a font CDN', () => {
  const html = '<script type="module" src="/assets/index-x1.js"></script><link rel="stylesheet" href="/assets/f.css">';
  const dir = build(tmp(), { html, extra: { 'assets/f.css': '@import url(https://fonts.googleapis.com/css2?family=X);', 'fonts/a.woff2': 'x', 'fonts/b.ttf': 'x' } });
  const r = checkBudget(measureDist(dir), { fonts: { extensions: ['.woff2'] } });
  assert.deepEqual(r.failures, ['fonts/b.ttf: fonts ship as .woff2 only', 'a font CDN is referenced: fonts are self-hosted']);
  assert.equal(checkBudget(measureDist(dir), {}).ok, true, 'the font rules are opt-in');
});

test('a file index.html names but the build lacks is a failure, not a smaller number', () => {
  const html = '<script type="module" src="/assets/index-x1.js"></script><link rel="modulepreload" href="/assets/gone.js">';
  const r = checkBudget(measureDist(build(tmp(), { html })), {});
  assert.deepEqual(r.failures, ['assets/gone.js is named by index.html but missing from the build']);
});

test('the command reads one target or several, and --write records only recorded sizes, never a leak or a vanished lazy-only chunk', () => {
  const root = tmp();
  build(join(root, 'app', 'dist'));
  build(join(root, 'leaky', 'dist'), { html: '<script type="module" src="/assets/index-x1.js"></script><link rel="modulepreload" href="/assets/Settings-a1.js">' });
  const config = join(root, 'budget.json');
  build(join(root, 'renamed', 'dist'));
  writeFileSync(config, JSON.stringify({ slackGzipBytes: 50 * KB, packages: { app: { measuredGzipBytes: 1 }, leaky: { measuredGzipBytes: 1, lazyOnlyChunks: ['Settings-'] }, renamed: { measuredGzipBytes: 1, lazyOnlyChunks: ['Gone-'] } } }));
  const lines = [];
  const log = (l) => lines.push(l);

  assert.equal(runBundleBudget(['--config', config, '--package', 'app'], { log }).failed, false);
  assert.equal(runBundleBudget(['--config', config, '--write'], { log }).failed, true, 'the leak still fails under --write');
  const doc = JSON.parse(readFileSync(config, 'utf8'));
  assert.ok(doc.packages.app.measuredGzipBytes > 5 * KB, 'app was recorded');
  assert.equal(doc.packages.app.measuredAssets, 3);
  assert.equal(doc.packages.leaky.measuredGzipBytes, 1, 'the leaky package was not');
  assert.equal(doc.packages.renamed.measuredGzipBytes, 1, 'nor one whose lazy-only chunk is no longer emitted');
  assert.equal(runBundleBudget(['--config', config, '--package', 'nope'], { log }).failed, false);
  assert.match(lines.at(-1), /nope has no entry/);
});

test('the bin exits 1 over budget and 0 under it, with a single-target file whose dist sits beside it', () => {
  const dir = tmp();
  build(join(dir, 'dist'));
  const write = (limit) => writeFileSync(join(dir, 'bundle-budget.json'), JSON.stringify({ dist: 'dist', budgets: { initialJsGzipBytes: limit } }));
  const run = () => spawnSync(process.execPath, [BIN], { cwd: dir, encoding: 'utf8' });
  write(100 * KB);
  assert.equal(run().status, 0);
  write(KB);
  const r = run();
  assert.equal(r.status, 1);
  assert.match(r.stdout, /initial JS/);
});
