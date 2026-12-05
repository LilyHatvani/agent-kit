#!/usr/bin/env node
// agentkit-ship-gate <gate.config.mjs> [--rev=<rev>] [--regate]
// Pins <rev> (default HEAD) in the current repository and gates it. The config's default export:
//   { steps: Step[] | (sha) => Step[], worktree?: { path, clean?, marker? }, receiptDir?, lockPath?, base?: '<rev>',
//     fingerprintFiles?: string[] }   (paths relative to the config)
// With a worktree, runGate takes the lock first, then reuses a receipt or prepares the worktree at the sha, and runs
// the steps there. Without one, the steps run in this checkout, which must be clean and at the pinned sha, and no
// receipt is written. It pushes nothing: the host pushes the sha it prints.
import { dirname, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { fingerprintFiles, gitRunner, pinSha, runGate } from '../src/ship-gate.js';

const args = process.argv.slice(2);
const file = args.find((a) => !a.startsWith('--'));
const rev = args.find((a) => a.startsWith('--rev='))?.slice(6) ?? 'HEAD';
try {
  if (!file) throw new Error('usage: agentkit-ship-gate <gate.config.mjs> [--rev=<rev>] [--regate]');
  const path = resolve(file);
  const here = dirname(path);
  const config = (await import(pathToFileURL(path).href)).default;
  const git = gitRunner();
  const repo = git(['rev-parse', '--show-toplevel']);
  const sha = pinSha({ rev, git });
  const base = config.base ? pinSha({ rev: config.base, git }) : null;
  console.log(`Pinned ${rev} at ${sha.slice(0, 10)}: ${git(['log', '-1', '--format=%s', sha])}`);
  const worktree = config.worktree
    ? { repo, path: resolve(here, config.worktree.path), git, clean: config.worktree.clean, marker: config.worktree.marker }
    : undefined;
  if (!worktree) {
    if (config.receiptDir) throw new Error('ship-gate: receiptDir needs a worktree: a receipt is written only for a gate run in a worktree prepared at the sha');
    if (pinSha({ rev: 'HEAD', git }) !== sha) throw new Error(`ship-gate: without a worktree the steps run in this checkout, which is not at ${rev}; gate HEAD or configure a worktree`);
    if (git(['status', '--porcelain'])) throw new Error('ship-gate: without a worktree the steps run in this checkout, which has uncommitted changes; commit them or configure a worktree');
  }
  const listed = typeof config.steps === 'function' ? await config.steps(sha) : config.steps;
  const steps = worktree ? listed : listed.map((s) => ({ ...s, cwd: s.cwd ? resolve(repo, s.cwd) : repo }));
  const result = await runGate({
    sha,
    base,
    steps,
    worktree,
    fingerprint: fingerprintFiles([path, ...(config.fingerprintFiles ?? []).map((f) => resolve(here, f))]),
    receiptDir: config.receiptDir ? resolve(here, config.receiptDir) : undefined,
    lockPath: config.lockPath ? resolve(here, config.lockPath) : undefined,
    regate: args.includes('--regate'),
  });
  if (!result.ok) process.exitCode = 1;
} catch (error) {
  console.error(error instanceof Error ? error.message : error);
  process.exitCode = 1;
}
