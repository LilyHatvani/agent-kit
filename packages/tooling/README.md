# @dream-agent-kit/tooling

Release tooling for a product's own scripts: a Railway CLI wrapper that never prints a secret, a ship-gate core, bundle
budgets and a WCAG contrast check over theme tokens. Plain ESM with type declarations, no dependencies, Node 22.14 or
later. Nothing here knows a product: the host passes its project ids, its steps, its budgets and its pairs.

Lifted from Relay's `scripts/` and `pwa/scripts/` and from their Echo of Dreams originals. Where the two differed, the
stronger behaviour was taken; the table at the end says which.

```bash
npm install --save-dev @dream-agent-kit/tooling
```

## Railway: `@dream-agent-kit/tooling/railway`

```js
import { createRailway } from '@dream-agent-kit/tooling/railway';

const railway = createRailway({ project: PROJECT_ID, environment: 'staging' });
const services = await railway.json(['service', 'list']);                     // parsed --json answer
const env = await railway.variables({ service: 'api', keys: ['ASPNETCORE_ENVIRONMENT'] }); // only these keys
const names = await railway.variableNames({ service: 'api' });                // names, never values
```

- `resolveRailwayBinary()`: `railway` off Windows; on Windows the real `railway.exe` under the global npm root, because
  the npm shim can't be exec'd.
- `railwayArgs(args, { project, environment, service })` appends `--json`, `-p`, `-e`, `-s`, never twice.
- `json()` runs with a 60 s timeout. A failure is a `RailwayError` with the command line and the first line of stderr.
  Every variable value the arguments carry is redacted in both (the value after `--set`, whatever its key looks like:
  `my-key=v`, `KEY.X=v`; `--set=KEY=v`; a bare `KEY=v`), and so are `RAILWAY_TOKEN`, `RAILWAY_API_TOKEN` and any
  `secrets` you pass; the CLI echoing an argument back can't leak it. The CLI's stdout never reaches an error: an answer
  that isn't JSON is reported by its size only. Values under 4 characters are not redacted.
- `redact(text, secrets)`, `redactArgs(args)` and `argSecrets(args)` (the values `redactArgs` hides) for the host's own
  messages.
- **Bin** `agentkit-railway <args…>`: the CLI with the terminal attached and `process.env._` set to the real binary,
  which `railway/iac` reads to check the version (`agentkit-railway config plan`). When the CLI can't be found or
  started it prints one redacted line and exits 1, never Node's error object (which carries the arguments).

## Ship gate: `@dream-agent-kit/tooling/ship-gate`

Prove the exact commit you push, once. The core pins a sha, prepares a worktree that holds that tree and nothing else,
runs the host's named steps in order and records a receipt. Selecting steps and pushing stay in the host.

```js
import { gitRunner, pinSha, runGate, fingerprintFiles, DOTNET_TEST_EXIT_CODES } from '@dream-agent-kit/tooling/ship-gate';

const git = gitRunner(repo);
const sha = pinSha({ rev: 'develop', git });
const result = await runGate({
  sha,
  base: pinSha({ rev: 'origin/develop', git }),
  fingerprint: fingerprintFiles([import.meta.filename]),            // the gate's own definition
  worktree: { repo, path: join(repo, '..', '_wt', 'ship'), git },     // locked, then prepared at sha; steps run there
  receiptDir: join(repo, '.git', 'ship-receipts'),
  steps: [
    { name: 'build', cmd: 'dotnet', args: ['build', '-c', 'Release'] },
    { name: 'tests', cmd: 'dotnet', args: ['test', '--project', 'tests/X'], retry: true, exitCodes: DOTNET_TEST_EXIT_CODES },
    { name: 'schema check', run: async ({ cwd }) => checkSchema(cwd) },
  ],
});
if (result.ok) git(['push', '--atomic', 'origin', `${sha}:refs/heads/develop`]);
```

- **Order.** `runGate` takes the lock first (default `<worktree>.lock`), then reuses a receipt or prepares the worktree,
  then runs the steps. Nothing is reset or cleaned before the lock is held, and a reuse resets nothing.
- **Pin.** `pinSha` reads a revision once; commits landing meanwhile are not this gate's.
- **Worktree.** `prepareWorktree` (called by `runGate`, or on its own) checks out the sha detached and LF (as Linux CI sees
  it), refuses the main tree or a folder inside it, and only resets a worktree that carries its marker in its own git
  dir. `clean` defaults to `-fd`, which keeps ignored files (warm installs).
- **Steps.** A step is a command (`cmd`, `args`, `cwd`, `env`) or a function (`run({ cwd, sha })`, failing by throwing or
  returning false). `cwd` defaults to, and resolves against, the worktree. They run in order and the first failure
  stops the gate with its reason (`exit 8 (no tests ran)`). `retry: true` runs a failed step once more and reports a
  pass there as a flake: use it for test steps, never for builds.
- **Receipt.** A green gate writes `<receiptDir>/<sha>.json` (sha, base, fingerprint, the host's `key`, each step and its
  time), and only for a gate that ran in a worktree prepared at that sha: `receiptDir` without `worktree` is refused. A
  later run with the same sha, base, fingerprint and key within 24 hours reuses it instead of gating again; `regate:
  true` forces a gate. A gate clears its own sha's receipt before it starts, so a red never leaves an old green.
  Other shas' receipts stay; those past their day are pruned. Only files named `<full sha>.json` are ever read or
  removed, so the folder can be shared.
- **Lock.** One gate per worktree. The lock holds the pid. A lock whose pid is gone is taken over through a guard file,
  so two takers never both own it; `release` removes the lock only while it holds its own pid. A takeover that was
  itself interrupted is reported with both file names, not guessed at.
- **Bin** `agentkit-ship-gate <gate.config.mjs> [--rev=<rev>] [--regate]` runs a config whose default export is
  `{ steps, base?, receiptDir?, lockPath?, fingerprintFiles?, worktree?: { path, clean?, marker? } }`. Without a
  `worktree` it runs the steps in the current checkout, and only when that checkout is clean and at the pinned sha; it
  writes no receipt then. It pushes nothing.

## Bundle budgets: `@dream-agent-kit/tooling/bundle-budget`

Measures a built web app, gzip, against a budget file. The eager payload is what the emitted `index.html` names: the
module entry, its `modulepreload`s and its stylesheets. Every other `.js` file is a lazy chunk.

```json
{
  "dist": "dist",
  "budgets": { "initialJsGzipBytes": 51200, "initialCssGzipBytes": 15360, "lazyChunkGzipBytes": 30720 },
  "chunkLimits": [{ "prefix": "mock-", "gzipBytes": 32768 }],
  "lazyOnlyChunks": ["Settings-", "Search-"],
  "exclude": ["sw.js"],
  "fonts": { "extensions": [".woff2"] }
}
```

- **Absolute limits** (`budgets`): the initial payload, initial JS, initial CSS and each lazy chunk; `chunkLimits`
  gives chunks with a name prefix a limit of their own.
- **Recorded size plus slack** (`measuredGzipBytes` and a top-level `slackGzipBytes`): fails when the eager payload grew
  by the slack or more. `--write` re-records it.
- **Lazy-only chunks** fail the moment one is in the initial payload, at any size, and when no emitted file carries the
  prefix any more (the check would prove nothing).
- **Fonts** (opt-in): only the listed formats, never in the initial payload, never a font CDN.
- A file `index.html` names that the build lacks fails; it never just makes the number smaller.
- Several apps in one file: `{ "slackGzipBytes": …, "root": "..", "packages": { "<folder>": { … } } }`, each dist at
  `<root>/<folder>/<dist>`, root relative to the file.
- **Bin** `agentkit-bundle-budget [--config bundle-budget.json] [--package <name>] [--verbose] [--write]`. `--write`
  records only entries that carry a recorded size, and never records a lazy-only leak.
- API: `measureDist`, `checkBudget`, `checkGrowth`, `recordMeasurement`, `eagerAssetsFromHtml`, `lazyOnlyViolations`,
  `missingLazyOnlyChunks`, `readBudgetFile`, `runBundleBudget`.

## Contrast: `@dream-agent-kit/tooling/contrast`

WCAG 2.x contrast for every pair a theme promises, in every theme, read from a stylesheet.

```js
// contrast.config.mjs, run with: agentkit-contrast contrast.config.mjs [--verbose]
export default {
  css: 'src/styles/tokens.css',
  themes: { light: ':root', dark: { selector: ":root[data-theme='dark']", extends: 'light' } },
  pairs: [
    ['color-text-primary', 'color-surface-default', 4.5, 'body text'],
    { fg: '--color-focus', bg: ['--color-bg-primary', '--color-surface-default'], min: 3, what: 'focus ring' },
    { fg: '--color-text-primary', bg: '--color-surface-default', min: 4.5, washes: [{ token: '--color-primary-main', alpha: 0.1 }] },
  ],
};
```

- A theme is every rule with exactly that selector (inside `@layer` too), merged in order; `extends` lays it over
  another theme. `var(--x)` values are followed through the theme.
- Colours are read as CSS reads them: hex in 3, 4, 6 or 8 digits and `rgb()` / `rgba()` in both syntaxes, clamped. A
  translucent foreground is laid over its ground. A translucent ground, a token the theme lacks or a colour it can't
  read gives `NaN` and fails: it is never skipped.
- Each pair reports its worst ground. A wash lays a token at an alpha over each ground, for text that also sits on a
  tint.
- API: `parseColor`, `relativeLuminance`, `contrastRatio`, `readBlock`, `readThemes`, `checkContrast`, `runContrast`,
  `formatResult`; `AA_TEXT` (4.5), `AA_LARGE_TEXT` and `AA_NON_TEXT` (3), `AAA_TEXT` (7).

## What differed, and what was taken

| Module | Relay | Echo of Dreams | Here |
| --- | --- | --- | --- |
| Railway | `railway-cli.mjs`, the same code as EoD's | the same, plus `railwayJson` / `railwayReader` in `redeploy-stale.mjs` and `ship.mjs` | EoD's reader, with a timeout everywhere and errors that never carry stdout, the command's `KEY=value` or a token (EoD's let `JSON.parse` and `execFile` errors through, which can) |
| Ship gate | pin, worktree reset with `clean -fdx`, a pid lock, dotnet exit codes named; no receipt | pin, a worktree it marked itself and alone resets, LF checkout, a receipt per full sha (base, script hash, 24 h, cleared before a gate), flake reruns | EoD's pin, marked LF worktree and receipt; Relay's lock and exit codes. EoD's flake rerun is `retry` on a step. Selection, generated commits, upgrade baselines and the push stay in the hosts |
| Bundle budgets | absolute limits (initial JS, CSS, each lazy chunk, a mock chunk), fonts woff2-only, never eager, no CDN | recorded size plus one 100 KiB slack, `lazyOnlyChunks` plus the "prefix no longer emitted" check, a lazy-leak measurement from two extra Vite builds | both limit kinds and every check, as config. EoD's lazy-leak rebuild needs Vite and stays in EoD's script |
| Contrast | hex6 only; reads only the first `:root {` block; WCAG 2.0's 0.03928 threshold | CSS Color 4 parser, translucent foregrounds composited, washes, unreadable colours fail; 0.04045 | EoD's maths and parser over Relay's stylesheet reading, every matching block merged. The two thresholds agree on every 8-bit colour |

## Moving over

**Relay**
- `scripts/railway-cli.mjs` → the `agentkit-railway` bin: `"railway": "agentkit-railway"` in the root `package.json`.
- `scripts/ship.mjs` keeps its step list and its atomic push of the branch plus `refs/ship-gated/develop`; it builds them
  on `pinSha` and `runGate({ worktree: { repo, path, git, clean: ['-fdx', '-e', 'node_modules/'] } })` (its lock, then its
  worktree, as Relay's order was), with
  `DOTNET_TEST_EXIT_CODES` on the test step. It gains a receipt: `--dry`, then a push of the same sha, gates once.
- `pwa/bundle-budget.json`: `mockChunkGzipBytes` becomes `"chunkLimits": [{ "prefix": "mock-", "gzipBytes": 32768 }]`,
  `fontExtensions` becomes `"fonts": { "extensions": [".woff2"] }`, and add `"exclude": ["sw.js"]`. The script becomes
  `"budget": "agentkit-bundle-budget"`.
- `pwa/scripts/contrast.mjs` → a `contrast.config.mjs` with the same pairs (the tuple form is accepted as is) and
  `"contrast": "agentkit-contrast contrast.config.mjs"`. Every `:root` block is now read, not only the first; the later
  ones hold sizes and fonts, which no pair names.

**Echo of Dreams**
- `scripts/railway-cli.mjs` → the bin; `railwayReader` / `railwayJson` → `createRailway({ project: PROJECT_ID,
  environment: ENVIRONMENT_ID }).json(args)`.
- `scripts/bundle-budget.json` keeps its `packages` map and `slackGzipBytes`, and adds `"root": ".."` (the file sits in
  `scripts/`). `lazyLeak` stays in EoD's script, which calls `measureDist` / `checkBudget` for the rest.
- `scripts/ship.mjs`: `receiptFile`, `writeReceipt`, `clearReceipt`, `reusableReceipt`, `prepareWorktree` and the pin map
  onto the package (EoD's upgrade baselines and selection go in `key`). Selection, lanes, logs, the generated commit,
  doc citations and the ship-gated ref stay in EoD.
- The theme engine's `measureThemeContrast` measures derived palettes, not a stylesheet: it can call `checkContrast` with
  the derived variable map and `CONTRAST_PAIRS` mapped as `role → fg`, `grounds → bg`, `bar → min` (`washes` and
  `washedOnly` are the same).
