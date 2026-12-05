/**
 * The Railway CLI from Node: find the real binary, build its arguments, read its `--json` answers, and never let a
 * secret reach a message, a log line or an error.
 *
 * Lifted from Echo of Dreams' `scripts/railway-cli.mjs` (Relay's copy is the same code): on Windows the CLI must be
 * run as the real `railway.exe`, because the npm shim can't be exec'd and `railway/iac` checks the version through
 * `process.env._`. The JSON reader is EoD's `railwayJson` / `railwayReader` (ship.mjs, redeploy-stale.mjs), hardened:
 * those let `JSON.parse` and `execFile` errors through, and both carry the CLI's stdout (variables included) or the
 * command line into the message.
 */

import { execFile, execSync, spawnSync } from 'node:child_process';
import { existsSync } from 'node:fs';
import { join } from 'node:path';

/** Environment variables the Railway CLI authenticates with: their values are redacted wherever this module speaks. */
export const RAILWAY_TOKEN_VARIABLES = ['RAILWAY_TOKEN', 'RAILWAY_API_TOKEN'];

/**
 * The real CLI binary: `railway.exe` under the global npm root on Windows, `railway` elsewhere.
 * @param {{ platform?: string, npmRoot?: () => string, exists?: (path: string) => boolean }} [options]
 */
export function resolveRailwayBinary({ platform = process.platform, npmRoot, exists = existsSync } = {}) {
  if (platform !== 'win32') return 'railway';
  // One command string through the shell (npm is a .cmd on Windows): an args array with shell: true is DEP0190.
  const root = (npmRoot ?? (() => execSync('npm root -g', { encoding: 'utf8' })))().trim();
  const binary = join(root, '@railway', 'cli', 'bin', 'railway.exe');
  if (!exists(binary)) throw new Error(`Railway CLI not found at ${binary}. Install it with: npm install -g @railway/cli`);
  return binary;
}

/**
 * The argument list for one call: the command, then `--json`, `-p`, `-e` and `-s` where given. A scope the caller
 * already wrote into `args` is not added twice.
 * @param {string[]} args
 * @param {{ project?: string, environment?: string, service?: string, json?: boolean }} [scope]
 */
export function railwayArgs(args, { project, environment, service, json = true } = {}) {
  const has = (...flags) => args.some((a) => flags.includes(a) || flags.some((f) => f.startsWith('--') && a.startsWith(`${f}=`)));
  const out = [...args];
  if (json && !has('--json')) out.push('--json');
  if (project && !has('-p', '--project')) out.push('-p', project);
  if (environment && !has('-e', '--environment')) out.push('-e', environment);
  if (service && !has('-s', '--service')) out.push('-s', service);
  return out;
}

/** The token values in `env` (RAILWAY_TOKEN, RAILWAY_API_TOKEN). @param {Record<string, string | undefined>} [env] */
export function secretsFromEnv(env = process.env) {
  return RAILWAY_TOKEN_VARIABLES.map((k) => env[k]).filter((v) => typeof v === 'string' && v.length > 0);
}

/**
 * `text` with every secret replaced by `[redacted]`. Secrets shorter than 4 characters are ignored (redacting `a`
 * would mangle the message and protect nothing).
 * @param {string} text
 * @param {Array<string | undefined | null>} secrets
 */
export function redact(text, secrets) {
  let out = String(text);
  const list = secrets.filter((s) => typeof s === 'string' && s.length >= 4).sort((a, b) => b.length - a.length);
  for (const s of list) out = out.split(s).join('[redacted]');
  return out;
}

/** An argument list as a message may show it: a `KEY=value` argument (`variables --set`, also `--set=KEY=value`) keeps only its key. */
export function redactArgs(args) {
  // `KEY=value`, and `--set=KEY=value` / `--flag=KEY=value`: everything after the variable's `=` goes.
  return args.map((a) => {
    const m = a.match(/^((?:--?[\w-]+=)?[A-Za-z_][A-Za-z0-9_]*)=/);
    return m ? `${m[1]}=[redacted]` : a;
  });
}

/** A failed or unreadable Railway call. Its message never holds the CLI's stdout or a secret. */
export class RailwayError extends Error {
  constructor(message, { code } = {}) {
    super(message);
    this.name = 'RailwayError';
    this.code = code;
  }
}

/** @typedef {(binary: string, args: string[], options: object) => Promise<{ stdout: string, stderr?: string }>} Exec */

/** @type {Exec} */
const defaultExec = (binary, args, options) =>
  new Promise((resolvePromise, reject) => {
    execFile(binary, args, options, (error, stdout, stderr) => {
      if (error) {
        error.stderr = stderr;
        reject(error);
      } else resolvePromise({ stdout, stderr });
    });
  });

/**
 * A Railway client bound to one project and environment.
 * @param {{
 *   binary?: string, project?: string, environment?: string, timeoutMs?: number,
 *   exec?: Exec, secrets?: string[], env?: Record<string, string | undefined>
 * }} [options]
 */
export function createRailway({ binary, project, environment, timeoutMs = 60_000, exec = defaultExec, secrets = [], env = process.env } = {}) {
  const known = () => [...secrets, ...secretsFromEnv(env)];
  const bin = () => binary ?? (binary = resolveRailwayBinary());

  /**
   * One call's parsed `--json` answer. Fails with a RailwayError naming the command (KEY=value arguments redacted)
   * and the first line of stderr (secrets redacted); stdout never appears in an error.
   * @param {string[]} args
   * @param {{ service?: string }} [scope]
   */
  async function json(args, { service } = {}) {
    const full = railwayArgs(args, { project, environment, service });
    const shown = `railway ${redactArgs(full).join(' ')}`;
    let stdout;
    try {
      ({ stdout } = await exec(bin(), full, { maxBuffer: 256 * 1024 * 1024, windowsHide: true, timeout: timeoutMs, env }));
    } catch (error) {
      const firstLine = String(error?.stderr ?? '').split('\n').map((l) => l.trim()).find(Boolean);
      const why = error?.killed ? `timed out after ${timeoutMs} ms` : firstLine ?? (error?.code !== undefined ? `exit ${error.code}` : 'failed');
      throw new RailwayError(redact(`${shown} failed: ${why}`, known()), { code: error?.code });
    }
    try {
      return JSON.parse(stdout);
    } catch {
      throw new RailwayError(`${shown} printed no JSON (${Buffer.byteLength(String(stdout))} bytes, not shown)`);
    }
  }

  /** The variable NAMES a service has, sorted; never their values. @param {{ service: string }} scope */
  async function variableNames({ service }) {
    return Object.keys(await json(['variables'], { service })).sort();
  }

  /**
   * Only the named variables of a service (a key it doesn't have is left out). The rest of the answer, every other
   * secret in it, is dropped before this returns.
   * @param {{ service: string, keys: string[] }} scope
   */
  async function variables({ service, keys }) {
    const all = await json(['variables'], { service });
    return Object.fromEntries(keys.filter((k) => Object.hasOwn(all, k)).map((k) => [k, all[k]]));
  }

  return { json, variableNames, variables, args: (args, scope) => railwayArgs(args, { project, environment, ...scope }) };
}

/**
 * Run the CLI with the terminal attached and `process.env._` pointing at the real binary (what `railway/iac` reads).
 * Returns the exit status. The bin `agentkit-railway` is this.
 * @param {string[]} args
 * @param {{ binary?: string, spawn?: typeof spawnSync, env?: Record<string, string | undefined> }} [options]
 */
export function passthrough(args, { binary = resolveRailwayBinary(), spawn = spawnSync, env = process.env } = {}) {
  const result = spawn(binary, args, { stdio: 'inherit', env: { ...env, _: binary } });
  if (result.error) throw result.error;
  return result.status ?? 1;
}
