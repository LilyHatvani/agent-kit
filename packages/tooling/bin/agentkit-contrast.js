#!/usr/bin/env node
// agentkit-contrast <config.mjs | config.json> [--verbose]
// The config: { css: '<stylesheet, relative to the config>', themes: { light: ':root', dark: { selector, extends } }, pairs: [...] }.
import { readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { runContrast } from '../src/contrast.js';

const args = process.argv.slice(2);
const file = args.find((a) => !a.startsWith('--'));
try {
  if (!file) throw new Error('usage: agentkit-contrast <config.mjs | config.json> [--verbose]');
  const path = resolve(file);
  const config = path.endsWith('.json') ? JSON.parse(readFileSync(path, 'utf8')) : (await import(pathToFileURL(path).href)).default;
  const css = readFileSync(resolve(dirname(path), config.css), 'utf8');
  if (runContrast({ ...config, css }, { verbose: args.includes('--verbose') }).failed) process.exitCode = 1;
} catch (error) {
  console.error(error instanceof Error ? error.message : error);
  process.exitCode = 1;
}
