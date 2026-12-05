#!/usr/bin/env node
// agentkit-ship-gate <gate.config.mjs> [--rev=<rev>] [--regate]
// Pins <rev> (default HEAD) in the current repository, prepares the config's worktree when it names one, runs the
// config's steps there and records a receipt. It pushes nothing: the host pushes the printed sha.
// The config's default export: { steps: Step[] | (sha) => Step[], base?: '<rev>', receiptDir?, lockPath?,
// fingerprintFiles?: string[], worktree?: { path, clean?, marker? } }; paths are relative to the config.
import { dirname, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { fingerprintFiles, gitRunner, pinSha, prepareWorktree, runGate } from '../src/ship-gate.js';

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
  const worktree = config.worktree ? resolve(here, config.worktree.path) : null;
  if (worktree) prepareWorktree({ repo, worktree, sha, git, clean: config.worktree.clean, marker: config.worktree.marker });
  const listed = typeof config.steps === 'function' ? await config.steps(sha) : config.steps;
  const steps = listed.map((s) => ({ ...s, cwd: s.cwd ? resolve(worktree ?? repo, s.cwd) : worktree ?? repo }));
  const result = await runGate({
    sha,
    base,
    steps,
    fingerprint: fingerprintFiles([path, ...(config.fingerprintFiles ?? []).map((f) => resolve(here, f))]),
    receiptDir: config.receiptDir ? resolve(here, config.receiptDir) : undefined,
    lockPath: config.lockPath ? resolve(here, config.lockPath) : worktree ? `${worktree}.lock` : undefined,
    regate: args.includes('--regate'),
  });
  if (!result.ok) process.exitCode = 1;
} catch (error) {
  console.error(error instanceof Error ? error.message : error);
  process.exitCode = 1;
}
