import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import {
  DOTNET_TEST_EXIT_CODES,
  GateBusyError,
  describeExit,
  fingerprint,
  gitRunner,
  pinSha,
  prepareWorktree,
  receiptFile,
  reusableReceipt,
  runGate,
  takeLock,
  writeReceipt,
} from '../src/ship-gate.js';

const SHA = 'a'.repeat(40);
const OTHER = 'b'.repeat(40);
const tmp = () => mkdtempSync(join(tmpdir(), 'ak-gate-'));
const quiet = () => {};

/** A runner that records the order of command steps and answers each from `status` (name → exit codes, in turn). */
function fakeRun(status = {}) {
  const order = [];
  const run = (step) => {
    order.push(step.name);
    const s = status[step.name];
    return { status: Array.isArray(s) ? s.shift() ?? 0 : s ?? 0 };
  };
  return { order, run };
}
const steps = (...names) => names.map((name) => ({ name, cmd: 'tool', args: [name] }));

test('the pin is the full sha a revision names, read once', () => {
  const asked = [];
  const git = (args) => {
    asked.push(args);
    return `${SHA}\n`;
  };
  assert.equal(pinSha({ rev: 'develop', git }), SHA);
  assert.deepEqual(asked, [['rev-parse', '--verify', 'develop^{commit}']]);
  assert.throws(() => pinSha({ rev: 'x', git: () => 'abc123' }), /did not resolve to a full commit sha/);
});

test('the fingerprint ignores line endings and nothing else', () => {
  assert.equal(fingerprint(['a\r\nb']), fingerprint(['a\nb']));
  assert.notEqual(fingerprint(['a', 'b']), fingerprint(['ab']));
  assert.notEqual(fingerprint(['step: test']), fingerprint(['step: build']));
});

test('steps run in the given order; the first failure stops the gate and names why', async () => {
  const dir = tmp();
  const { order, run } = fakeRun({ test: 8 });
  const result = await runGate({
    sha: SHA,
    fingerprint: 'f1',
    receiptDir: dir,
    steps: [...steps('install', 'build'), { name: 'test', cmd: 'dotnet', exitCodes: DOTNET_TEST_EXIT_CODES }, ...steps('pack')],
    run,
    log: quiet,
  });
  assert.deepEqual(order, ['install', 'build', 'test'], 'pack never ran');
  assert.equal(result.ok, false);
  assert.deepEqual(result.failed, { name: 'test', why: 'exit 8 (no tests ran)' });
  assert.equal(existsSync(receiptFile(dir, SHA)), false, 'no receipt for a red gate');
});

test('a green gate writes a receipt for its sha, with every step in order', async () => {
  const dir = tmp();
  const { run } = fakeRun();
  let t = Date.parse('2026-12-05T10:00:00Z');
  const result = await runGate({ sha: SHA, base: OTHER, fingerprint: 'f1', key: { replay: 'v1' }, receiptDir: dir, steps: steps('build', 'test'), run, log: quiet, now: () => (t += 1000) });
  assert.equal(result.ok, true);
  const receipt = JSON.parse(readFileSync(receiptFile(dir, SHA), 'utf8'));
  assert.equal(receipt.sha, SHA);
  assert.equal(receipt.base, OTHER);
  assert.deepEqual(receipt.key, { replay: 'v1' });
  assert.deepEqual(receipt.steps.map((s) => s.name), ['build', 'test']);
  assert.ok(receipt.steps.every((s) => s.ms === 1000));
});

test('the same sha, base, fingerprint and key within a day reuse the receipt; anything else gates again', async () => {
  const dir = tmp();
  const start = Date.parse('2026-12-05T10:00:00Z');
  const gate = (overrides = {}) => {
    const { order, run } = fakeRun();
    return runGate({ sha: SHA, base: OTHER, fingerprint: 'f1', key: 'k', receiptDir: dir, steps: steps('build'), run, log: quiet, now: () => start, ...overrides }).then((r) => ({ ...r, order }));
  };
  assert.equal((await gate()).reused, false);
  const again = await gate({ now: () => start + 60_000 });
  assert.equal(again.reused, true);
  assert.deepEqual(again.order, [], 'no step ran');
  for (const changed of [{ fingerprint: 'f2' }, { base: SHA }, { key: 'k2' }, { regate: true }, { now: () => start + 25 * 3600_000 }]) {
    assert.equal((await gate(changed)).reused, false, JSON.stringify(Object.keys(changed)));
    await gate(); // put the original receipt back
  }
});

test('a red re-gate clears its own sha\'s green receipt and leaves other shas\' receipts alone', async () => {
  const dir = tmp();
  const now = Date.now();
  writeReceipt(dir, { sha: SHA, base: null, fingerprint: 'f1', key: null, steps: [], gatedAt: new Date(now).toISOString() });
  writeReceipt(dir, { sha: OTHER, base: null, fingerprint: 'f1', key: null, steps: [], gatedAt: new Date(now).toISOString() });
  const { run } = fakeRun({ build: 1 });
  const result = await runGate({ sha: SHA, fingerprint: 'f1', receiptDir: dir, regate: true, steps: steps('build'), run, log: quiet });
  assert.equal(result.ok, false);
  assert.equal(reusableReceipt(dir, { sha: SHA, fingerprint: 'f1' }), null);
  assert.notEqual(reusableReceipt(dir, { sha: OTHER, fingerprint: 'f1' }), null);
});

test('writing a receipt prunes the ones past their day', () => {
  const dir = tmp();
  const now = Date.parse('2026-12-05T10:00:00Z');
  writeReceipt(dir, { sha: OTHER, fingerprint: 'f', steps: [], gatedAt: new Date(now - 2 * 86400_000).toISOString() }, { now: now - 2 * 86400_000 });
  writeFileSync(join(dir, `${'c'.repeat(40)}.json`), 'not json');
  writeReceipt(dir, { sha: SHA, fingerprint: 'f', steps: [], gatedAt: new Date(now).toISOString() }, { now });
  assert.deepEqual(readdirSync(dir), [`${SHA}.json`]);
});

test('a receipt is keyed by a full sha only, so no name escapes the folder', () => {
  assert.throws(() => receiptFile(tmp(), '../../etc/passwd'), /full commit sha/);
  assert.throws(() => receiptFile(tmp(), 'abc123'), /full commit sha/);
});

test('a step marked retry that passes the second time is a flake; an unmarked one fails at once', async () => {
  const { order, run } = fakeRun({ test: [2, 0], lint: [1, 0] });
  const result = await runGate({ sha: SHA, fingerprint: 'f', steps: [{ name: 'test', cmd: 'x', retry: true }, { name: 'lint', cmd: 'x' }], run, log: quiet });
  assert.deepEqual(order, ['test', 'test', 'lint']);
  assert.equal(result.steps[0].flake, true);
  assert.equal(result.ok, false);
  assert.equal(result.failed.name, 'lint');
});

test('a function step fails by throwing or returning false', async () => {
  const a = await runGate({ sha: SHA, fingerprint: 'f', steps: [{ name: 'check', run: () => { throw new Error('schema drift'); } }], log: quiet });
  assert.deepEqual(a.failed, { name: 'check', why: 'schema drift' });
  const b = await runGate({ sha: SHA, fingerprint: 'f', steps: [{ name: 'check', run: async () => false }], log: quiet });
  assert.deepEqual(b.failed, { name: 'check', why: 'returned false' });
  const c = await runGate({ sha: SHA, fingerprint: 'f', steps: [{ name: 'check', run: async () => undefined }], log: quiet });
  assert.equal(c.ok, true);
});

test('the gate refuses a short sha, a missing fingerprint and steps without a unique name or one action', async () => {
  await assert.rejects(runGate({ sha: 'abc', fingerprint: 'f', steps: [], log: quiet }), /full commit sha/);
  await assert.rejects(runGate({ sha: SHA, steps: [], log: quiet }), /fingerprint/);
  await assert.rejects(runGate({ sha: SHA, fingerprint: 'f', steps: steps('a', 'a'), log: quiet }), /unique name/);
  await assert.rejects(runGate({ sha: SHA, fingerprint: 'f', steps: [{ name: 'a' }], log: quiet }), /exactly one of cmd or run/);
});

test('one gate per lock: a live holder refuses, a dead holder is taken over, the lock is released after the gate', async () => {
  const lock = join(tmp(), 'wt.lock');
  writeFileSync(lock, '4242');
  assert.throws(() => takeLock(lock, { isAlive: () => true }), (e) => e instanceof GateBusyError && e.holder === 4242);
  const release = takeLock(lock, { pid: 7, isAlive: () => false });
  assert.equal(readFileSync(lock, 'utf8'), '7');
  release();
  assert.equal(existsSync(lock), false);

  writeFileSync(lock, String(process.pid));
  await assert.rejects(runGate({ sha: SHA, fingerprint: 'f', lockPath: lock, steps: steps('a'), run: fakeRun().run, log: quiet }), GateBusyError);
  writeFileSync(lock, '999999999');
  const { run } = fakeRun({ a: 1 });
  await runGate({ sha: SHA, fingerprint: 'f', lockPath: lock, steps: steps('a'), run, log: quiet });
  assert.equal(existsSync(lock), false, 'released after a red gate too');
});

test('an exit is described by its error, its signal, or its code and meaning', () => {
  assert.equal(describeExit({ status: null, error: new Error('spawn x ENOENT') }), 'error spawn x ENOENT');
  assert.equal(describeExit({ status: null, signal: 'SIGKILL' }), 'signal SIGKILL');
  assert.equal(describeExit({ status: 7 }, DOTNET_TEST_EXIT_CODES), 'exit 7 (the test host crashed)');
  assert.equal(describeExit({ status: 1 }), 'exit 1');
});

test('the worktree is created and marked once, then reset and cleaned; an unmarked or nested one is refused', () => {
  const root = tmp();
  const repo = join(root, 'repo');
  mkdirSync(repo);
  const g = (args, cwd = repo) => execFileSync('git', ['-c', 'core.autocrlf=false', ...args], { cwd, encoding: 'utf8' }).trim();
  g(['init', '-q', '-b', 'main']);
  writeFileSync(join(repo, 'a.txt'), 'one\n');
  g(['add', 'a.txt']);
  g(['-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-q', '-m', 'one']);
  const first = g(['rev-parse', 'HEAD']);
  writeFileSync(join(repo, 'a.txt'), 'two\n');
  g(['-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-q', '-am', 'two']);
  const second = g(['rev-parse', 'HEAD']);
  const git = gitRunner(repo);
  const worktree = join(root, 'wt');

  prepareWorktree({ repo, worktree, sha: first, git });
  assert.equal(readFileSync(join(worktree, 'a.txt'), 'utf8'), 'one\n');
  writeFileSync(join(worktree, 'a.txt'), 'edited\n');
  writeFileSync(join(worktree, 'stray.txt'), 'left behind\n');
  prepareWorktree({ repo, worktree, sha: second, git });
  assert.equal(readFileSync(join(worktree, 'a.txt'), 'utf8'), 'two\n');
  assert.equal(existsSync(join(worktree, 'stray.txt')), false, 'cleaned');

  const foreign = join(root, 'foreign');
  g(['worktree', 'add', '-q', '--detach', foreign, first]);
  assert.throws(() => prepareWorktree({ repo, worktree: foreign, sha: second, git }), /not a gate worktree .* refusing to reset it/);
  assert.throws(() => prepareWorktree({ repo, worktree: join(repo, 'inside'), sha: second, git }), /must not be the main tree or inside it/);
  assert.throws(() => prepareWorktree({ repo, worktree: repo, sha: second, git }), /must not be the main tree/);
});
