import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { argSecrets, createRailway, passthrough, railwayArgs, redact, redactArgs, RailwayError, resolveRailwayBinary } from '../src/railway.js';

const BIN = fileURLToPath(new URL('../bin/agentkit-railway.js', import.meta.url));

const TOKEN = 'rw_live_0123456789abcdef';
const SECRET_VALUE = 'postgres://user:hunter2-very-secret@db:5432/app';

test('the binary is `railway` off Windows and the real railway.exe under the global npm root on it', () => {
  assert.equal(resolveRailwayBinary({ platform: 'linux' }), 'railway');
  const root = join('C:', 'npm', 'global');
  const want = join(root, '@railway', 'cli', 'bin', 'railway.exe');
  assert.equal(resolveRailwayBinary({ platform: 'win32', npmRoot: () => `${root}\n`, exists: (p) => p === want }), want);
  assert.throws(() => resolveRailwayBinary({ platform: 'win32', npmRoot: () => root, exists: () => false }), /npm install -g @railway\/cli/);
});

test('arguments get --json and the scope once, never twice', () => {
  assert.deepEqual(railwayArgs(['service', 'list'], { project: 'p1', environment: 'staging' }), ['service', 'list', '--json', '-p', 'p1', '-e', 'staging']);
  assert.deepEqual(railwayArgs(['variables', '-s', 'api', '--json'], { project: 'p1', service: 'web' }), ['variables', '-s', 'api', '--json', '-p', 'p1']);
  assert.deepEqual(railwayArgs(['up', '--service=api'], { service: 'web', json: false }), ['up', '--service=api']);
});

test('redaction replaces every secret, longest first, and keeps only a key from KEY=value arguments', () => {
  assert.equal(redact(`a ${TOKEN} b ${TOKEN}`, [TOKEN, 'rw_live', null]), 'a [redacted] b [redacted]');
  assert.equal(redact('abc', ['abc'.slice(0, 2)]), 'abc', 'a secret under 4 characters is ignored');
  assert.deepEqual(redactArgs(['variables', '--set', `DATABASE_URL=${SECRET_VALUE}`, '-s', 'api']), ['variables', '--set', 'DATABASE_URL=[redacted]', '-s', 'api']);
  assert.deepEqual(redactArgs([`--set=DATABASE_URL=${SECRET_VALUE}`, '--service=api']), ['--set=DATABASE_URL=[redacted]', '--service=api']);
  // Any key a --set value can carry: everything before its first '=' is the key.
  assert.deepEqual(redactArgs(['--set', 'my-key=v1secret', '--set', 'KEY.X=v2secret', '--set', 'K=a=b', 'plain', '-s', 'api']), ['--set', 'my-key=[redacted]', '--set', 'KEY.X=[redacted]', '--set', 'K=[redacted]', 'plain', '-s', 'api']);
  assert.deepEqual(argSecrets(['--set', 'my-key=v1secret', '--set=A=v2secret', 'B=v3secret', '--service=api']), ['v1secret', 'v2secret', 'v3secret']);
});

test('--set KEY value: the value is its own argument and is redacted whole', () => {
  assert.deepEqual(redactArgs(['variables', '--set', 'API_KEY', 'sk-live-0123456789', '-s', 'api']), ['variables', '--set', 'API_KEY', '[redacted]', '-s', 'api']);
  assert.deepEqual(argSecrets(['variables', '--set', 'API_KEY', 'sk-live-0123456789', '-s', 'api']), ['sk-live-0123456789']);
});

test('every line of a multi-line secret is redacted, with \\n and \\r\\n endings alike', () => {
  for (const eol of ['\n', '\r\n']) {
    const pem = ['-----BEGIN KEY-----', 'MIIBOgIBAAJBAKj34GkxFhD9', '-----END KEY-----'].join(eol);
    const out = redact(`first line: MIIBOgIBAAJBAKj34GkxFhD9${eol}and the whole: ${pem}`, [pem]);
    assert.ok(!out.includes('MIIBOgIBAAJBAKj34GkxFhD9') && !out.includes('BEGIN KEY'), JSON.stringify(out));
  }
});

/** A fake CLI: records each call and answers from `answer(args)`. */
function fakeExec(answer) {
  const calls = [];
  const exec = async (binary, args, options) => {
    calls.push({ binary, args, options });
    return answer(args);
  };
  return { calls, exec };
}

test('json() runs the bound scope with --json and returns the parsed answer', async () => {
  const { calls, exec } = fakeExec(() => ({ stdout: '[{"id":"s1","name":"api"}]' }));
  const railway = createRailway({ binary: 'railway', project: 'p1', environment: 'staging', exec, env: {} });
  assert.deepEqual(await railway.json(['deployment', 'list'], { service: 's1' }), [{ id: 's1', name: 'api' }]);
  assert.deepEqual(calls[0].args, ['deployment', 'list', '--json', '-p', 'p1', '-e', 'staging', '-s', 's1']);
  assert.equal(calls[0].options.timeout, 60_000);
});

test('a failed call names the command and stderr, with the token and KEY=value redacted and stdout never shown', async () => {
  const { exec } = fakeExec(() => {
    const error = Object.assign(new Error(`Command failed: railway ... ${SECRET_VALUE}`), { code: 1, stdout: SECRET_VALUE, stderr: `\nUnauthorized: token ${TOKEN} rejected\nmore` });
    throw error;
  });
  const railway = createRailway({ binary: 'railway', exec, env: { RAILWAY_TOKEN: TOKEN } });
  await assert.rejects(railway.json(['variables', '--set', `DATABASE_URL=${SECRET_VALUE}`]), (error) => {
    assert.ok(error instanceof RailwayError);
    assert.equal(error.message, 'railway variables --set DATABASE_URL=[redacted] --json failed: Unauthorized: token [redacted] rejected');
    assert.ok(!error.message.includes(SECRET_VALUE) && !error.message.includes(TOKEN));
    return true;
  });
});

test('a multi-line value the CLI echoes back is redacted before stderr is cut to its first line', async () => {
  for (const eol of ['\n', '\r\n']) {
    const value = ['line-one-s3cret', 'line-two-s3cret'].join(eol);
    const { exec } = fakeExec(() => {
      throw Object.assign(new Error('failed'), { code: 2, stderr: `error: unexpected argument 'K=${value}' found` });
    });
    const railway = createRailway({ binary: 'railway', exec, env: {} });
    for (const args of [['variables', '--set', `K=${value}`], ['variables', '--set', 'K', value]]) {
      await assert.rejects(railway.json(args), (error) => {
        assert.ok(!error.message.includes('s3cret'), JSON.stringify(error.message));
        assert.ok(error.message.endsWith("unexpected argument 'K=[redacted]' found"), JSON.stringify(error.message));
        return true;
      });
    }
  }
});

test('a value the CLI echoes back in stderr is redacted too', async () => {
  const { exec } = fakeExec(() => {
    throw Object.assign(new Error('failed'), { code: 2, stderr: "error: unexpected argument 'my-key=s3cretvalue' found" });
  });
  const railway = createRailway({ binary: 'railway', exec, env: {} });
  await assert.rejects(railway.json(['variables', '--set', 'my-key=s3cretvalue']), (error) => {
    assert.ok(!error.message.includes('s3cretvalue'), error.message);
    assert.ok(error.message.endsWith("unexpected argument 'my-key=[redacted]' found"), error.message);
    return true;
  });
});

test('an answer that is not JSON is reported by size, never by content', async () => {
  const { exec } = fakeExec(() => ({ stdout: `DATABASE_URL=${SECRET_VALUE}` }));
  const railway = createRailway({ binary: 'railway', exec, env: {} });
  await assert.rejects(railway.json(['variables']), (error) => {
    assert.match(error.message, /^railway variables --json printed no JSON \(\d+ bytes, not shown\)$/);
    assert.ok(!error.message.includes('hunter2'));
    return true;
  });
});

test('a timed-out call says so', async () => {
  const { exec } = fakeExec(() => {
    throw Object.assign(new Error('killed'), { killed: true, signal: 'SIGTERM', stderr: '' });
  });
  await assert.rejects(createRailway({ binary: 'railway', exec, env: {}, timeoutMs: 5 }).json(['status']), /timed out after 5 ms/);
});

test('variables() returns only the keys asked for; variableNames() returns names and no value', async () => {
  const { exec } = fakeExec(() => ({ stdout: JSON.stringify({ ASPNETCORE_ENVIRONMENT: 'Staging', DATABASE_URL: SECRET_VALUE, JWT_KEY: 'k'.repeat(40) }) }));
  const railway = createRailway({ binary: 'railway', exec, env: {} });
  assert.deepEqual(await railway.variables({ service: 'api', keys: ['ASPNETCORE_ENVIRONMENT', 'MISSING'] }), { ASPNETCORE_ENVIRONMENT: 'Staging' });
  const names = await railway.variableNames({ service: 'api' });
  assert.deepEqual(names, ['ASPNETCORE_ENVIRONMENT', 'DATABASE_URL', 'JWT_KEY']);
});

test('passthrough runs the binary with the terminal attached and env._ set to it, and returns its status', () => {
  let seen;
  const spawn = (binary, args, options) => {
    seen = { binary, args, options };
    return { status: 3 };
  };
  assert.equal(passthrough(['config', 'plan'], { binary: '/bin/railway', spawn, env: { PATH: '/bin' } }), 3);
  assert.deepEqual(seen.args, ['config', 'plan']);
  assert.equal(seen.options.stdio, 'inherit');
  assert.equal(seen.options.env._, '/bin/railway');
  assert.equal(seen.options.env.PATH, '/bin');
});

test('a spawn failure carries only its redacted message, never the arguments', () => {
  const spawn = (binary, args) => ({ status: null, error: Object.assign(new Error(`spawnSync ${binary} ENOENT`), { code: 'ENOENT', spawnargs: args }) });
  assert.throws(
    () => passthrough(['variables', '--set', 'K=supersecret'], { binary: 'railway', spawn, env: {} }),
    (error) => error instanceof RailwayError && error.message === 'railway could not be started: spawnSync railway ENOENT' && !('spawnargs' in error),
  );
});

test('the bin, when the CLI cannot be found or started, prints one line without the values it was given', () => {
  const result = spawnSync(process.execPath, [BIN, 'variables', '--set', 'K=supersecret', '--set=L=othersecret'], {
    encoding: 'utf8',
    env: { ...process.env, PATH: '', Path: '', RAILWAY_TOKEN: TOKEN },
  });
  assert.equal(result.status, 1);
  const output = result.stdout + result.stderr;
  assert.ok(output.trim().length > 0, 'it says why');
  for (const secret of ['supersecret', 'othersecret', TOKEN]) assert.ok(!output.includes(secret), `${secret} leaked: ${output}`);
  assert.ok(!output.includes('spawnargs'), output);
});
