import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';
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
const MODULE = pathToFileURL(fileURLToPath(new URL('../src/ship-gate.js', import.meta.url))).href;
const tmp = () => mkdtempSync(join(tmpdir(), 'ak-gate-'));
const quiet = () => {};
/** A pid no process has. */
const DEAD = 2147483646;

/** A runner that records each command step (name and cwd) and answers from `status` (name → exit codes, in turn). */
function fakeRun(status = {}) {
  const order = [];
  const cwds = [];
  const run = (step) => {
    order.push(step.name);
    cwds.push(step.cwd);
    const s = status[step.name];
    return { status: Array.isArray(s) ? s.shift() ?? 0 : s ?? 0 };
  };
  return { order, cwds, run };
}
const steps = (...names) => names.map((name) => ({ name, cmd: 'tool', args: [name] }));

/** A real repository with two commits, and the worktree config a gate of it uses. */
function fixture() {
  const root = tmp();
  const repo = join(root, 'repo');
  mkdirSync(repo);
  const g = (args, cwd = repo) => execFileSync('git', ['-c', 'core.autocrlf=false', ...args], { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim();
  const commit = (text, message) => {
    writeFileSync(join(repo, 'a.txt'), text);
    g(['add', 'a.txt']);
    g(['-c', 'user.name=t', '-c', 'user.email=t@t', 'commit', '-q', '-m', message]);
    return g(['rev-parse', 'HEAD']);
  };
  g(['init', '-q', '-b', 'main']);
  const first = commit('one\n', 'one');
  const second = commit('two\n', 'two');
  const worktree = { repo, path: join(root, 'wt'), git: gitRunner(repo) };
  return { root, repo, g, first, second, worktree, receipts: join(root, 'receipts') };
}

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

test('steps run in the given order in the worktree; the first failure stops the gate, names why, writes no receipt', async () => {
  const f = fixture();
  const { order, cwds, run } = fakeRun({ test: 8 });
  const result = await runGate({
    sha: f.second,
    fingerprint: 'f1',
    worktree: f.worktree,
    receiptDir: f.receipts,
    steps: [...steps('install', 'build'), { name: 'test', cmd: 'dotnet', cwd: 'tests', exitCodes: DOTNET_TEST_EXIT_CODES }, ...steps('pack')],
    run,
    log: quiet,
  });
  assert.deepEqual(order, ['install', 'build', 'test'], 'pack never ran');
  assert.deepEqual(cwds, [f.worktree.path, f.worktree.path, join(f.worktree.path, 'tests')], 'cwd defaults to and resolves against the worktree');
  assert.equal(readFileSync(join(f.worktree.path, 'a.txt'), 'utf8'), 'two\n', 'the worktree holds the pinned sha');
  assert.equal(result.ok, false);
  assert.deepEqual(result.failed, { name: 'test', why: 'exit 8 (no tests ran)' });
  assert.equal(existsSync(receiptFile(f.receipts, f.second)), false, 'no receipt for a red gate');
});

test('a function step is handed the worktree as its cwd, and the sha', async () => {
  const f = fixture();
  let seen;
  await runGate({ sha: f.first, fingerprint: 'f', worktree: f.worktree, steps: [{ name: 'check', run: (context) => { seen = context; } }], log: quiet });
  assert.deepEqual(seen, { cwd: f.worktree.path, sha: f.first });
});

test('a green gate writes a receipt for its sha, with every step in order', async () => {
  const f = fixture();
  let t = Date.parse('2026-12-05T10:00:00Z');
  const result = await runGate({ sha: f.second, base: f.first, fingerprint: 'f1', key: { replay: 'v1' }, worktree: f.worktree, receiptDir: f.receipts, steps: steps('build', 'test'), run: fakeRun().run, log: quiet, now: () => (t += 1000) });
  assert.equal(result.ok, true);
  const receipt = JSON.parse(readFileSync(receiptFile(f.receipts, f.second), 'utf8'));
  assert.equal(receipt.sha, f.second);
  assert.equal(receipt.base, f.first);
  assert.deepEqual(receipt.key, { replay: 'v1' });
  assert.deepEqual(receipt.steps.map((s) => s.name), ['build', 'test']);
  assert.ok(receipt.steps.every((s) => s.ms === 1000));
});

test('a receipt is written only for a gate run in a prepared worktree', async () => {
  await assert.rejects(
    runGate({ sha: SHA, fingerprint: 'f', receiptDir: tmp(), steps: steps('a'), run: fakeRun().run, log: quiet }),
    /written only for a gate run in a worktree prepared at that sha/,
  );
  // Without a receipt the gate may run where the host says; it records nothing.
  const result = await runGate({ sha: SHA, fingerprint: 'f', steps: steps('a'), run: fakeRun().run, log: quiet });
  assert.equal(result.ok, true);
});

test('the same sha, base, fingerprint and key within a day reuse the receipt without touching the worktree; anything else gates again', async () => {
  const f = fixture();
  const start = Date.parse('2026-12-05T10:00:00Z');
  const gate = (overrides = {}) => {
    const { order, run } = fakeRun();
    return runGate({ sha: f.second, base: f.first, fingerprint: 'f1', key: 'k', worktree: f.worktree, receiptDir: f.receipts, steps: steps('build'), run, log: quiet, now: () => start, ...overrides }).then((r) => ({ ...r, order }));
  };
  assert.equal((await gate()).reused, false);
  writeFileSync(join(f.worktree.path, 'a.txt'), 'edited\n');
  writeFileSync(join(f.worktree.path, 'stray.txt'), 'x');
  const again = await gate({ now: () => start + 60_000 });
  assert.equal(again.reused, true);
  assert.deepEqual(again.order, [], 'no step ran');
  assert.equal(readFileSync(join(f.worktree.path, 'a.txt'), 'utf8'), 'edited\n', 'a reuse resets nothing');
  assert.ok(existsSync(join(f.worktree.path, 'stray.txt')), 'and cleans nothing');
  for (const changed of [{ fingerprint: 'f2' }, { base: f.second }, { key: 'k2' }, { regate: true }, { now: () => start + 25 * 3600_000 }]) {
    assert.equal((await gate(changed)).reused, false, JSON.stringify(Object.keys(changed)));
    await gate(); // put the original receipt back
  }
});

test("a red re-gate clears its own sha's green receipt and leaves other shas' receipts alone", async () => {
  const f = fixture();
  const now = Date.now();
  writeReceipt(f.receipts, { sha: f.second, base: null, fingerprint: 'f1', key: null, steps: [], gatedAt: new Date(now).toISOString() });
  writeReceipt(f.receipts, { sha: f.first, base: null, fingerprint: 'f1', key: null, steps: [], gatedAt: new Date(now).toISOString() });
  const result = await runGate({ sha: f.second, fingerprint: 'f1', worktree: f.worktree, receiptDir: f.receipts, regate: true, steps: steps('build'), run: fakeRun({ build: 1 }).run, log: quiet });
  assert.equal(result.ok, false);
  assert.equal(reusableReceipt(f.receipts, { sha: f.second, fingerprint: 'f1' }), null);
  assert.notEqual(reusableReceipt(f.receipts, { sha: f.first, fingerprint: 'f1' }), null);
});

test('writing a receipt prunes stale receipts and nothing else in the folder', () => {
  const dir = tmp();
  const now = Date.parse('2026-12-05T10:00:00Z');
  writeFileSync(join(dir, 'package.json'), '{"name":"host"}');
  writeFileSync(join(dir, 'notes.json'), 'not a receipt');
  writeFileSync(join(dir, `${'c'.repeat(40)}.json.bak`), 'x');
  writeReceipt(dir, { sha: OTHER, fingerprint: 'f', steps: [], gatedAt: new Date(now - 2 * 86400_000).toISOString() }, { now: now - 2 * 86400_000 });
  writeFileSync(join(dir, `${'c'.repeat(40)}.json`), 'unreadable receipt');
  writeReceipt(dir, { sha: SHA, fingerprint: 'f', steps: [], gatedAt: new Date(now).toISOString() }, { now });
  assert.deepEqual(readdirSync(dir).sort(), [`${'c'.repeat(40)}.json.bak`, `${SHA}.json`, 'notes.json', 'package.json'].sort());
  assert.equal(readFileSync(join(dir, 'package.json'), 'utf8'), '{"name":"host"}');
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

test('a worktree whose lock another gate holds is not touched: no reset, no clean, GateBusyError', async () => {
  const f = fixture();
  await runGate({ sha: f.first, fingerprint: 'f', worktree: f.worktree, steps: steps('a'), run: fakeRun().run, log: quiet });
  writeFileSync(join(f.worktree.path, 'a.txt'), 'the other gate is using this\n');
  writeFileSync(join(f.worktree.path, 'bin.dll'), 'its build output');
  writeFileSync(`${f.worktree.path}.lock`, String(process.pid)); // a live holder: this test process
  const { order, run } = fakeRun();
  await assert.rejects(runGate({ sha: f.second, fingerprint: 'f', worktree: f.worktree, receiptDir: f.receipts, steps: steps('a'), run, log: quiet }), GateBusyError);
  assert.deepEqual(order, []);
  assert.equal(readFileSync(join(f.worktree.path, 'a.txt'), 'utf8'), 'the other gate is using this\n');
  assert.ok(existsSync(join(f.worktree.path, 'bin.dll')));
  assert.equal(readFileSync(`${f.worktree.path}.lock`, 'utf8'), String(process.pid), 'the holder keeps its lock');
});

test('a lock: a live holder refuses, a dead one is taken over, and release removes only a lock that is still ours', () => {
  const lock = join(tmp(), 'wt.lock');
  writeFileSync(lock, '4242');
  assert.throws(() => takeLock(lock, { isAlive: () => true }), (e) => e instanceof GateBusyError && e.holder === 4242);
  const release = takeLock(lock, { pid: 7, isAlive: () => false });
  assert.equal(readFileSync(lock, 'utf8'), '7');
  assert.deepEqual(readdirSync(join(lock, '..')), ['wt.lock'], 'the takeover guard is gone');
  writeFileSync(lock, '8'); // someone else's lock now
  release();
  assert.equal(readFileSync(lock, 'utf8'), '8', 'not ours: left alone');
  writeFileSync(lock, '7');
  release();
  assert.equal(existsSync(lock), false);
});

test('an interrupted takeover is not guessed at: the error names both files', () => {
  const lock = join(tmp(), 'wt.lock');
  writeFileSync(lock, String(DEAD));
  const guard = `${lock}.takeover-${createHash('sha256').update(String(DEAD)).digest('hex').slice(0, 16)}`;
  writeFileSync(guard, String(DEAD - 1)); // its taker died too
  assert.throws(() => takeLock(lock, { isAlive: () => false }), (e) => e.message.includes(lock) && e.message.includes(guard));
  writeFileSync(guard, String(process.pid)); // a live taker: busy
  assert.throws(() => takeLock(lock), GateBusyError);
});

test('many processes taking one stale lock at the same instant: exactly one owns it', async () => {
  const lock = join(tmp(), 'wt.lock');
  writeFileSync(lock, String(DEAD));
  const startAt = Date.now() + 1500;
  const script = `
    import { takeLock } from ${JSON.stringify(MODULE)};
    while (Date.now() < ${startAt}) {}
    try {
      const release = takeLock(${JSON.stringify(lock)});
      console.log('owner');
      setTimeout(release, 2000);
    } catch (e) {
      console.log(e.name === 'GateBusyError' ? 'busy' : 'error ' + e.message);
    }`;
  const outcomes = await Promise.all(
    Array.from({ length: 8 }, () =>
      new Promise((done) => {
        const child = spawn(process.execPath, ['--input-type=module', '-e', script], { stdio: ['ignore', 'pipe', 'inherit'] });
        let out = '';
        child.stdout.on('data', (d) => (out += d));
        child.on('close', () => done(out.trim()));
      }),
    ),
  );
  assert.equal(outcomes.filter((o) => o === 'owner').length, 1, outcomes.join(', '));
  assert.equal(outcomes.filter((o) => o === 'busy').length, 7, outcomes.join(', '));
  assert.equal(existsSync(lock), false, 'the owner released it');
});

test('an exit is described by its error, its signal, or its code and meaning', () => {
  assert.equal(describeExit({ status: null, error: new Error('spawn x ENOENT') }), 'error spawn x ENOENT');
  assert.equal(describeExit({ status: null, signal: 'SIGKILL' }), 'signal SIGKILL');
  assert.equal(describeExit({ status: 7 }, DOTNET_TEST_EXIT_CODES), 'exit 7 (the test host crashed)');
  assert.equal(describeExit({ status: 1 }), 'exit 1');
});

test('the worktree is created and marked once, then reset and cleaned; an unmarked or nested one is refused', () => {
  const f = fixture();
  const { repo, g, first, second } = f;
  const git = gitRunner(repo);
  const worktree = f.worktree.path;

  prepareWorktree({ repo, worktree, sha: first, git });
  assert.equal(readFileSync(join(worktree, 'a.txt'), 'utf8'), 'one\n');
  writeFileSync(join(worktree, 'a.txt'), 'edited\n');
  writeFileSync(join(worktree, 'stray.txt'), 'left behind\n');
  prepareWorktree({ repo, worktree, sha: second, git });
  assert.equal(readFileSync(join(worktree, 'a.txt'), 'utf8'), 'two\n');
  assert.equal(existsSync(join(worktree, 'stray.txt')), false, 'cleaned');

  const foreign = join(f.root, 'foreign');
  g(['worktree', 'add', '-q', '--detach', foreign, first]);
  assert.throws(() => prepareWorktree({ repo, worktree: foreign, sha: second, git }), /not a gate worktree .* refusing to reset it/);
  assert.throws(() => prepareWorktree({ repo, worktree: join(repo, 'inside'), sha: second, git }), /must not be the main tree or inside it/);
  assert.throws(() => prepareWorktree({ repo, worktree: repo, sha: second, git }), /must not be the main tree/);
});
