import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { checkContrast, contrastRatio, parseColor, readBlock, readThemes, runContrast } from '../src/contrast.js';

const BIN = fileURLToPath(new URL('../bin/agentkit-contrast.js', import.meta.url));

test('WCAG ratios of known pairs: black on white is 21, #767676 is the lightest grey that passes 4.5 on white', () => {
  assert.equal(contrastRatio('#000000', '#ffffff'), 21);
  assert.equal(contrastRatio('#ffffff', '#ffffff'), 1);
  assert.ok(contrastRatio('#767676', '#ffffff') >= 4.5, 'the WCAG-documented AA grey passes');
  assert.ok(contrastRatio('#777777', '#ffffff') < 4.5, 'one step lighter fails');
  assert.equal(contrastRatio('#767676', '#ffffff').toFixed(2), '4.54');
  assert.equal(contrastRatio('#ffffff', '#767676'), contrastRatio('#767676', '#ffffff'), 'order does not matter');
});

test('colours are read as CSS reads them; anything else is no colour', () => {
  assert.deepEqual(parseColor('#abc'), { rgb: [170, 187, 204], alpha: 1 });
  assert.deepEqual(parseColor('#00000080').rgb, [0, 0, 0]);
  assert.ok(Math.abs(parseColor('#00000080').alpha - 128 / 255) < 1e-9);
  assert.deepEqual(parseColor('rgb(10, 20, 30)'), { rgb: [10, 20, 30], alpha: 1 });
  assert.deepEqual(parseColor('rgba(10, 20, 30, 0.5)'), { rgb: [10, 20, 30], alpha: 0.5 });
  assert.deepEqual(parseColor('rgb(10 20 30 / 50%)'), { rgb: [10, 20, 30], alpha: 0.5 });
  assert.deepEqual(parseColor('rgb(0, 0, 900)').rgb, [0, 0, 255], 'clamped as CSS clamps');
  assert.deepEqual(parseColor('rgb(50% 0 0)').rgb, [128, 0, 0]);
  for (const bad of ['red', 'hsl(0 0% 0%)', 'rgb(1, 2)', 'rgb(10%, 20, 30)', '#12345', 'var(--x)', '']) {
    assert.equal(parseColor(bad), null, bad);
  }
});

test('a translucent foreground is laid over its ground; a translucent or unreadable ground measures nothing', () => {
  assert.equal(contrastRatio('rgba(0, 0, 0, 0.5)', '#ffffff'), contrastRatio('#808080', '#ffffff'));
  assert.ok(Number.isNaN(contrastRatio('#000000', 'rgba(255, 255, 255, 0.5)')));
  assert.ok(Number.isNaN(contrastRatio('#000000', 'white')));
});

const CSS = `
/* :root { --color-text: #ffffff; }  a comment is not a block */
:root {
  --color-text: #16181d;
  --color-ground: #ffffff;
}
:root[data-theme="dark"] {
  --color-text: #e6edfb;
  --color-ground: #0c1324;
}
:root { --color-link: var(--color-text); }
@media (prefers-color-scheme: dark) { :root { --color-text: #ffffff; } }
.card { --color-ground: #000000; }
`;

test('a theme is every block with exactly its selector, merged in order; a dark block extends the light one', () => {
  const light = readBlock(CSS, ':root');
  assert.deepEqual(light, { '--color-text': '#16181d', '--color-ground': '#ffffff', '--color-link': 'var(--color-text)' });
  const themes = readThemes(CSS, { light: ':root', dark: { selector: ":root[data-theme='dark']", extends: 'light' } });
  assert.equal(themes.dark['--color-text'], '#e6edfb', 'quote style does not matter');
  assert.equal(themes.dark['--color-link'], 'var(--color-text)', 'inherited from light');
  assert.throws(() => readBlock(CSS, ':root.missing'), /no ":root.missing \{" block/);
});

test('every pair is checked in every theme, on its worst ground, with var() followed through the theme', () => {
  const themes = readThemes(CSS, { light: ':root', dark: { selector: ":root[data-theme='dark']", extends: 'light' } });
  const { ok, results } = checkContrast(themes, [
    ['color-text', 'color-ground', 4.5, 'body text'],
    { fg: '--color-link', bg: ['--color-ground'], min: 4.5, what: 'link' },
  ]);
  assert.equal(ok, true);
  assert.equal(results.length, 4);
  assert.deepEqual(results.map((r) => r.theme), ['light', 'light', 'dark', 'dark']);
  // The dark link reads the dark text through var().
  assert.equal(results[3].ratio, contrastRatio('#e6edfb', '#0c1324'));
});

test('the worst ground is reported, and a wash over a ground counts as a ground', () => {
  const themes = { t: { '--fg': '#767676', '--white': '#ffffff', '--grey': '#eeeeee', '--tint': '#000000' } };
  const { results } = checkContrast(themes, [{ fg: '--fg', bg: ['--white', '--grey'], min: 4.5, washes: [{ token: '--tint', alpha: 0.1 }] }]);
  assert.equal(results[0].ok, false);
  assert.match(results[0].ground, /under --tint at 0.1/, 'the darkest ground is the washed one');
});

test('a token the theme lacks, or a colour it cannot read, fails instead of being skipped', () => {
  const { ok, results } = checkContrast({ t: { '--fg': '#000000', '--odd': 'hsl(0 0% 100%)' } }, [
    ['--fg', '--missing', 3],
    ['--fg', '--odd', 3],
  ]);
  assert.equal(ok, false);
  assert.ok(results.every((r) => !r.ok && Number.isNaN(r.ratio)));
});

test('runContrast prints failures and counts them', () => {
  const lines = [];
  const css = ':root { --a: #777777; --b: #ffffff; }';
  const { failed } = runContrast({ css, themes: { light: ':root' }, pairs: [['--a', '--b', 4.5, 'text']] }, { log: (l) => lines.push(l) });
  assert.equal(failed, 1);
  assert.match(lines[0], /^FAIL light {2}4\.48 ≥ 4\.5 {2}--a on --b \(text\)$/);
  assert.match(lines.at(-1), /1 of 1 pair\(s\) below the minimum/);
});

test('the bin exits 0 on a passing config and 1 on a failing one', () => {
  const dir = mkdtempSync(join(tmpdir(), 'ak-contrast-'));
  writeFileSync(join(dir, 'tokens.css'), ':root { --fg: #767676; --bg: #ffffff; --weak: #777777; }');
  const write = (name, pairs) => writeFileSync(join(dir, name), JSON.stringify({ css: 'tokens.css', themes: { light: ':root' }, pairs }));
  write('pass.json', [['--fg', '--bg', 4.5]]);
  write('fail.json', [['--weak', '--bg', 4.5]]);
  const run = (name) => spawnSync(process.execPath, [BIN, join(dir, name)], { encoding: 'utf8' });
  assert.equal(run('pass.json').status, 0);
  const failed = run('fail.json');
  assert.equal(failed.status, 1);
  assert.match(failed.stdout, /FAIL/);
});
