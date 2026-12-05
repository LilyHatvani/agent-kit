export declare const RECEIPT_MAX_AGE_MS: number;
export declare const DOTNET_TEST_EXIT_CODES: Readonly<Record<number, string>>;

export type Git = (args: string[], options?: { cwd?: string }) => string;
export declare function gitRunner(cwd?: string): Git;
export declare function pinSha(options: { rev: string; git: Git }): string;
export declare function fingerprint(parts: Array<string | Uint8Array>): string;
export declare function fingerprintFiles(paths: string[]): string;

export interface Receipt {
  sha: string;
  base?: string | null;
  fingerprint: string;
  key?: unknown;
  steps: Array<{ name: string; ms: number; flake?: boolean }>;
  gatedAt: string;
}
export declare function receiptFile(dir: string, sha: string): string;
export declare function writeReceipt(dir: string, receipt: Receipt, options?: { now?: number; maxAgeMs?: number }): string;
export declare function clearReceipt(dir: string, sha: string): void;
export declare function reusableReceipt(
  dir: string,
  want: { sha: string; base?: string | null; fingerprint: string; key?: unknown; now?: number; maxAgeMs?: number },
): Receipt | null;

export declare class GateBusyError extends Error {
  holder: number;
  constructor(path: string, holder: number);
}
export declare function takeLock(path: string, options?: { pid?: number; isAlive?: (pid: number) => boolean }): () => void;
export declare function prepareWorktree(options: { repo: string; worktree: string; sha: string; git: Git; marker?: string; clean?: string[] }): void;

export interface StepResult {
  status: number | null;
  signal?: string | null;
  error?: Error;
}
export interface Step {
  name: string;
  cmd?: string;
  args?: string[];
  cwd?: string;
  env?: Record<string, string>;
  shell?: boolean;
  run?: (context: { cwd: string; sha: string }) => unknown | Promise<unknown>;
  retry?: boolean;
  exitCodes?: Record<number, string>;
}
export declare function describeExit(result: StepResult, codes?: Record<number, string>): string;
export declare function defaultRun(step: Step): StepResult;
export interface GateOutcome {
  ok: boolean;
  reused: boolean;
  sha: string;
  failed?: { name: string; why: string };
  steps: Array<{ name: string; ok: boolean; ms: number; flake?: boolean; why?: string }>;
  receipt?: Receipt;
}
export declare function runGate(options: {
  sha: string;
  base?: string | null;
  fingerprint: string;
  key?: unknown;
  steps: Step[];
  /** Required with receiptDir: the gate prepares it at the sha under the lock and runs the steps there. */
  worktree?: { repo: string; path: string; git: Git; clean?: string[]; marker?: string };
  receiptDir?: string;
  lockPath?: string;
  regate?: boolean;
  run?: (step: Step) => StepResult | Promise<StepResult>;
  log?: (line: string) => void;
  now?: () => number;
  maxAgeMs?: number;
}): Promise<GateOutcome>;
