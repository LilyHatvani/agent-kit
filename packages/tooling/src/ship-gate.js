/**
 * The ship-gate core: pin a sha once, prepare a worktree that holds that tree and nothing else, run the host's named
 * gate steps in order, and record a receipt for a green gate so the same tree is not gated twice in a day.
 *
 * Lifted from Echo of Dreams' `scripts/ship.mjs` (the pin, the marked worktree it alone may reset, the receipt per
 * full sha cleared before a gate and reused only for the same base, gate definition and day) and Relay's
 * `scripts/ship.mjs` (one gate per worktree under a pid lock; the dotnet test exit codes named). What to gate, how to
 * select steps and how to push stay in the host: this module runs what it is given.
 */

import { execFileSync, spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';

/** A green gate goes stale with the calendar too (date-bound tests, expiring fixtures): a day, then gate again. */
export const RECEIPT_MAX_AGE_MS = 24 * 60 * 60 * 1000;

/** Microsoft.Testing.Platform's `dotnet test` exit codes, so a silent failure still says what happened. */
export const DOTNET_TEST_EXIT_CODES = Object.freeze({ 2: 'a test failed', 3: 'the run was aborted', 7: 'the test host crashed', 8: 'no tests ran' });

const FULL_SHA = /^[0-9a-f]{40}(?:[0-9a-f]{24})?$/;

/**
 * A git runner: `git(args, { cwd })` returns trimmed stdout and throws on a non-zero exit.
 * @param {string} [cwd]
 * @returns {(args: string[], options?: { cwd?: string }) => string}
 */
export function gitRunner(cwd = process.cwd()) {
  return (args, options = {}) => execFileSync('git', args, { cwd: options.cwd ?? cwd, encoding: 'utf8', env: { ...process.env, GIT_TERMINAL_PROMPT: '0' } }).trim();
}

/**
 * The full sha a revision names, read once. Everything after is about that sha: commits that land meanwhile are not
 * part of this gate.
 * @param {{ rev: string, git: (args: string[]) => string }} options
 */
export function pinSha({ rev, git }) {
  const sha = git(['rev-parse', '--verify', `${rev}^{commit}`]).trim();
  if (!FULL_SHA.test(sha)) throw new Error(`ship-gate: "${rev}" did not resolve to a full commit sha (got "${sha}")`);
  return sha;
}

/**
 * A fingerprint of the gate's own definition (its script, its config): a receipt from another definition proved
 * something else. Line endings are normalised, so a CRLF checkout fingerprints like an LF one.
 * @param {Array<string | Buffer>} parts
 */
export function fingerprint(parts) {
  const hash = createHash('sha256');
  for (const p of parts) hash.update(String(p).replaceAll('\r\n', '\n')).update('\0');
  return hash.digest('hex');
}

/** `fingerprint` of files' contents. @param {string[]} paths */
export function fingerprintFiles(paths) {
  return fingerprint(paths.map((p) => readFileSync(p, 'utf8')));
}

// ---------------------------------------------------------------------------------------------------------------------
// Receipts
// ---------------------------------------------------------------------------------------------------------------------

/**
 * @typedef {{
 *   sha: string, base?: string | null, fingerprint: string, key?: unknown,
 *   steps: Array<{ name: string, ms: number, flake?: boolean }>, gatedAt: string
 * }} Receipt
 */

/** Where `sha`'s receipt lives. A receipt is keyed by a full sha, nothing else is a file name of ours. */
export function receiptFile(dir, sha) {
  if (!FULL_SHA.test(sha ?? '')) throw new Error(`ship-gate: a receipt is keyed by a full commit sha, not "${sha}"`);
  return join(dir, `${sha}.json`);
}

const fresh = (receipt, now, maxAgeMs) => {
  const age = now - Date.parse(receipt?.gatedAt ?? '');
  return age >= 0 && age <= maxAgeMs;
};

/** A receipt's file name: a full sha and `.json`. Nothing else in the folder is ever read or removed. */
const RECEIPT_NAME = /^[0-9a-f]{40}(?:[0-9a-f]{24})?\.json$/;

/** Receipts past their age (or unreadable) are dropped when one is written; any other file in the folder is left alone. */
function prune(dir, now, maxAgeMs) {
  let names = [];
  try {
    names = readdirSync(dir);
  } catch {
    return;
  }
  for (const name of names.filter((n) => RECEIPT_NAME.test(n))) {
    let receipt = null;
    try {
      receipt = JSON.parse(readFileSync(join(dir, name), 'utf8'));
    } catch {
      /* unreadable: stale */
    }
    if (!fresh(receipt, now, maxAgeMs)) rmSync(join(dir, name), { force: true });
  }
}

/** @param {string} dir @param {Receipt} receipt @param {{ now?: number, maxAgeMs?: number }} [options] */
export function writeReceipt(dir, receipt, { now = Date.now(), maxAgeMs = RECEIPT_MAX_AGE_MS } = {}) {
  const file = receiptFile(dir, receipt.sha);
  mkdirSync(dir, { recursive: true });
  prune(dir, now, maxAgeMs);
  writeFileSync(file, `${JSON.stringify(receipt, null, 2)}\n`);
  return file;
}

/** Forget `sha`'s green gate: a gate run of it starts here, so a red never leaves an old green behind. Other shas' stay. */
export function clearReceipt(dir, sha) {
  rmSync(receiptFile(dir, sha), { force: true });
}

/**
 * The recorded green gate for exactly this sha, base, gate definition and host key (anything else the host's gate
 * depended on, compared as JSON), younger than `maxAgeMs`; else null.
 * @param {string} dir
 * @param {{ sha: string, base?: string | null, fingerprint: string, key?: unknown, now?: number, maxAgeMs?: number }} want
 * @returns {Receipt | null}
 */
export function reusableReceipt(dir, { sha, base = null, fingerprint: fp, key = null, now = Date.now(), maxAgeMs = RECEIPT_MAX_AGE_MS }) {
  let receipt;
  try {
    receipt = JSON.parse(readFileSync(receiptFile(dir, sha), 'utf8'));
  } catch {
    return null;
  }
  if (receipt?.sha !== sha || (receipt.base ?? null) !== base || receipt.fingerprint !== fp) return null;
  if (JSON.stringify(receipt.key ?? null) !== JSON.stringify(key ?? null)) return null;
  return fresh(receipt, now, maxAgeMs) ? receipt : null;
}

// ---------------------------------------------------------------------------------------------------------------------
// Lock and worktree
// ---------------------------------------------------------------------------------------------------------------------

/** Another gate holds the lock. */
export class GateBusyError extends Error {
  constructor(path, holder) {
    super(`ship-gate: another gate (pid ${holder}) holds ${path}. Wait for it, or gate in another worktree.`);
    this.name = 'GateBusyError';
    this.holder = holder;
  }
}

function pidAlive(pid) {
  try {
    process.kill(pid, 0);
    return true;
  } catch (e) {
    return e.code === 'EPERM';
  }
}

const readHolder = (path) => {
  try {
    return readFileSync(path, 'utf8').trim();
  } catch (e) {
    if (e.code === 'ENOENT') return null;
    throw e;
  }
};

/** Create `path` holding `content`, only if it doesn't exist (atomic); false when it does. */
function createExclusive(path, content) {
  try {
    writeFileSync(path, content, { flag: 'wx' });
    return true;
  } catch (e) {
    if (e.code === 'EEXIST') return false;
    throw e;
  }
}

/**
 * One gate at a time per worktree: a second run's reset and clean would delete files under the first run's test
 * host, which then dies without reporting a failure (Relay, 2026-11-12). The lock file holds the pid. Returns the
 * release function, which removes the lock only while it still holds this pid.
 *
 * Taking over a lock whose pid is gone goes through a guard file named after the stale content (`<lock>.takeover-<hash>`,
 * created exclusively): only one taker per stale holder gets in, it checks the lock still holds that same stale pid,
 * removes it and creates its own exclusively, so two takers never both own the lock. A guard whose own taker died
 * mid-takeover is not guessed at: the error names both files to remove.
 * @param {string} path
 * @param {{ pid?: number, isAlive?: (pid: number) => boolean }} [options]
 * @returns {() => void}
 */
export function takeLock(path, { pid = process.pid, isAlive = pidAlive } = {}) {
  mkdirSync(dirname(path), { recursive: true });
  const mine = String(pid);
  const release = () => {
    if (readHolder(path) === mine) rmSync(path, { force: true });
  };
  const alive = (text) => {
    const n = Number(text);
    return Number.isInteger(n) && n > 0 && isAlive(n);
  };
  for (let attempt = 0; attempt < 5; attempt++) {
    if (createExclusive(path, mine)) return release;
    const holder = readHolder(path);
    if (holder === null) continue; // released meanwhile: try again
    if (alive(holder)) throw new GateBusyError(path, Number(holder));
    const guard = `${path}.takeover-${createHash('sha256').update(holder).digest('hex').slice(0, 16)}`;
    if (!createExclusive(guard, mine)) {
      const taker = readHolder(guard);
      if (taker === null) continue;
      if (alive(taker)) throw new GateBusyError(path, Number(taker));
      throw new Error(`ship-gate: a takeover of the stale lock ${path} was interrupted (pid ${taker} is gone). Remove ${path} and ${guard} by hand once no gate runs.`);
    }
    try {
      // Inside the guard: only a taker of this same stale holder could remove the lock, and none other is in here.
      if (readHolder(path) === holder) rmSync(path, { force: true });
      if (createExclusive(path, mine)) return release;
    } finally {
      rmSync(guard, { force: true });
    }
    const now = readHolder(path);
    if (now !== null && alive(now)) throw new GateBusyError(path, Number(now));
  }
  throw new Error(`ship-gate: could not take ${path}`);
}

const samePath = (a, b) => resolve(a).replaceAll('\\', '/').toLowerCase() === resolve(b).replaceAll('\\', '/').toLowerCase();

/**
 * Check out `sha` detached in a persistent worktree that holds that tree and nothing else. The worktree is created
 * and marked on first use; afterwards it is reset and cleaned only when it carries the marker in its own git dir, is a
 * worktree of `repo`, and is not the main tree or inside it. Files are checked out LF, as Linux CI sees them.
 * `clean` is git clean's flags: the default `-fd` keeps ignored files (warm installs); Relay used `-fdx -e node_modules/`.
 * @param {{ repo: string, worktree: string, sha: string, git: (args: string[], options?: { cwd?: string }) => string, marker?: string, clean?: string[] }} options
 */
export function prepareWorktree({ repo, worktree, sha, git, marker = 'agentkit-ship-worktree', clean = ['-fd'] }) {
  const norm = (p) => resolve(p).replaceAll('\\', '/').toLowerCase();
  if (samePath(worktree, repo) || norm(worktree).startsWith(`${norm(repo)}/`)) {
    throw new Error(`ship-gate: the worktree (${worktree}) must not be the main tree or inside it; it is reset --hard every run`);
  }
  const LF = ['-c', 'core.autocrlf=false', '-c', 'core.eol=lf'];
  const gitDirOf = () => resolve(worktree, git(['rev-parse', '--git-dir'], { cwd: worktree }));
  if (!existsSync(worktree)) {
    mkdirSync(dirname(worktree), { recursive: true });
    git([...LF, 'worktree', 'add', '--detach', worktree, sha], { cwd: repo });
    writeFileSync(join(gitDirOf(), marker), 'created by @dream-agent-kit/tooling ship-gate\n');
  }
  const top = git(['rev-parse', '--show-toplevel'], { cwd: worktree });
  const gitDir = gitDirOf();
  const mainCommon = resolve(repo, git(['rev-parse', '--git-common-dir'], { cwd: repo }));
  const wtCommon = resolve(worktree, git(['rev-parse', '--git-common-dir'], { cwd: worktree }));
  if (!samePath(top, worktree) || !samePath(mainCommon, wtCommon) || !existsSync(join(gitDir, marker))) {
    throw new Error(`ship-gate: ${worktree} is not a gate worktree of ${repo} (no ${marker} marker in ${gitDir}); refusing to reset it`);
  }
  git([...LF, 'checkout', '-q', '--detach', '--force', sha], { cwd: worktree });
  git([...LF, 'reset', '-q', '--hard', sha], { cwd: worktree });
  git(['clean', '-q', ...clean], { cwd: worktree });
}

// ---------------------------------------------------------------------------------------------------------------------
// Steps and the gate
// ---------------------------------------------------------------------------------------------------------------------

/**
 * @typedef {{
 *   name: string,
 *   cmd?: string, args?: string[], cwd?: string, env?: Record<string, string>, shell?: boolean,
 *   run?: (context: { cwd: string, sha: string }) => unknown | Promise<unknown>,
 *   retry?: boolean,
 *   exitCodes?: Record<number, string>
 * }} Step
 * A step is a command (`cmd`, `args`) or a function (`run`; it fails by throwing or returning false, and is handed the
 * `cwd` it would have run in and the sha). `cwd` is resolved against the gate's worktree. `retry` runs a
 * failed step once more and reports a pass there as a flake (EoD: test steps only, never builds or ratchets).
 */

/** Why a process result is a failure, in words: the error, the signal, or the exit code and what it means. */
export function describeExit(result, codes = {}) {
  if (result.error) return `error ${result.error.message}`;
  if (result.signal) return `signal ${result.signal}`;
  return `exit ${result.status}${codes[result.status] ? ` (${codes[result.status]})` : ''}`;
}

const quote = (a) => (/^[\w@%+=:,./\\-]+$/.test(a) ? a : `"${String(a).replaceAll('"', '\\"')}"`);

/**
 * The default command runner: the terminal attached. On Windows it goes through the shell (npm, npx are `.cmd`
 * files) as ONE command string; an args array with `shell: true` is Node's DEP0190.
 * @param {Step} step
 */
export function defaultRun(step) {
  const shell = step.shell ?? process.platform === 'win32';
  const options = { cwd: step.cwd, stdio: 'inherit', env: step.env ? { ...process.env, ...step.env } : process.env };
  return shell
    ? spawnSync([step.cmd, ...(step.args ?? [])].map(quote).join(' '), { ...options, shell: true })
    : spawnSync(step.cmd, step.args ?? [], options);
}

async function attempt(step, run, sha) {
  if (step.run) {
    try {
      const result = await step.run({ cwd: step.cwd ?? process.cwd(), sha });
      return result === false ? { ok: false, why: 'returned false' } : { ok: true };
    } catch (e) {
      return { ok: false, why: e instanceof Error ? e.message : String(e) };
    }
  }
  const result = await run(step);
  return result.status === 0 && !result.error ? { ok: true } : { ok: false, why: describeExit(result, step.exitCodes) };
}

/**
 * Gate `sha`, in this order, nothing reset before the lock is held:
 * 1. take the lock (default `<worktree>.lock`);
 * 2. reuse a fresh receipt for exactly this sha, base, fingerprint and key unless `regate` (nothing is reset then);
 * 3. prepare the worktree at `sha` (`prepareWorktree`), clear the sha's receipt;
 * 4. run the steps in order there, stop at the first that fails, and write a receipt only when every step passed.
 * A receipt says "this sha passed", so it is written only for a gate run in a worktree prepared at that sha: a
 * `receiptDir` without a `worktree` is refused. Resolves the outcome; it never exits the process and never pushes.
 * @param {{
 *   sha: string, base?: string | null, fingerprint: string, key?: unknown, steps: Step[],
 *   worktree?: { repo: string, path: string, git: (args: string[], options?: { cwd?: string }) => string, clean?: string[], marker?: string },
 *   receiptDir?: string, lockPath?: string, regate?: boolean,
 *   run?: (step: Step) => { status: number | null, signal?: string | null, error?: Error } | Promise<{ status: number | null, signal?: string | null, error?: Error }>,
 *   log?: (line: string) => void, now?: () => number, maxAgeMs?: number
 * }} options
 * @returns {Promise<{ ok: boolean, reused: boolean, sha: string, failed?: { name: string, why: string }, steps: Array<{ name: string, ok: boolean, ms: number, flake?: boolean, why?: string }>, receipt?: Receipt }>}
 */
export async function runGate({ sha, base = null, fingerprint: fp, key = null, steps, worktree, receiptDir, lockPath, regate = false, run = defaultRun, log = console.log, now = Date.now, maxAgeMs = RECEIPT_MAX_AGE_MS }) {
  if (!FULL_SHA.test(sha ?? '')) throw new Error(`ship-gate: gate a full commit sha (pinSha), not "${sha}"`);
  if (!fp) throw new Error('ship-gate: a fingerprint of the gate definition is required');
  if (receiptDir && !worktree) {
    throw new Error('ship-gate: a receipt says this sha passed, so it is written only for a gate run in a worktree prepared at that sha: pass worktree, or drop receiptDir');
  }
  const names = new Set();
  for (const s of steps) {
    if (!s.name || names.has(s.name)) throw new Error(`ship-gate: every step needs a unique name ("${s.name}")`);
    if (!s.cmd === !s.run) throw new Error(`ship-gate: step "${s.name}" needs exactly one of cmd or run`);
    names.add(s.name);
  }
  const where = worktree ? resolve(worktree.path) : null;
  const placed = steps.map((s) => (where ? { ...s, cwd: s.cwd ? resolve(where, s.cwd) : where } : s));
  const lock = lockPath ?? (where ? `${where}.lock` : null);

  const release = lock ? takeLock(lock) : () => {};
  try {
    if (receiptDir && !regate) {
      const receipt = reusableReceipt(receiptDir, { sha, base, fingerprint: fp, key, now: now(), maxAgeMs });
      if (receipt) {
        log(`Receipt: ${sha.slice(0, 10)} passed this gate at ${receipt.gatedAt}; not gating it again.`);
        return { ok: true, reused: true, sha, steps: [], receipt };
      }
    }
    if (worktree) prepareWorktree({ repo: worktree.repo, worktree: where, sha, git: worktree.git, clean: worktree.clean, marker: worktree.marker });
    if (receiptDir) clearReceipt(receiptDir, sha);
    const done = [];
    for (const step of placed) {
      log(`\n== ${step.name}`);
      const started = now();
      let outcome = await attempt(step, run, sha);
      let flake = false;
      if (!outcome.ok && step.retry) {
        log(`== ${step.name}: ${outcome.why}; running it once more`);
        const second = await attempt(step, run, sha);
        if (second.ok) {
          flake = true;
          log(`== ${step.name}: passed on the second run (a flake: ${outcome.why} the first time)`);
          outcome = second;
        }
      }
      const row = { name: step.name, ok: outcome.ok, ms: now() - started, ...(flake ? { flake: true } : {}), ...(outcome.ok ? {} : { why: outcome.why }) };
      done.push(row);
      if (!outcome.ok) {
        log(`\nGATE FAILED at: ${step.name}, ${outcome.why}.`);
        return { ok: false, reused: false, sha, failed: { name: step.name, why: outcome.why }, steps: done };
      }
    }
    const receipt = {
      sha,
      base,
      fingerprint: fp,
      key,
      steps: done.map(({ name, ms, flake }) => ({ name, ms, ...(flake ? { flake } : {}) })),
      gatedAt: new Date(now()).toISOString(),
    };
    if (receiptDir) writeReceipt(receiptDir, receipt, { now: now(), maxAgeMs });
    log(`\nGate passed for ${sha.slice(0, 10)}.`);
    return { ok: true, reused: false, sha, steps: done, receipt };
  } finally {
    release();
  }
}
