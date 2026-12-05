export declare const RAILWAY_TOKEN_VARIABLES: string[];
export declare function resolveRailwayBinary(options?: { platform?: string; npmRoot?: () => string; exists?: (path: string) => boolean }): string;
export interface RailwayScope {
  project?: string;
  environment?: string;
  service?: string;
  json?: boolean;
}
export declare function railwayArgs(args: string[], scope?: RailwayScope): string[];
export declare function secretsFromEnv(env?: Record<string, string | undefined>): string[];
export declare function redact(text: string, secrets: Array<string | undefined | null>): string;
export declare function redactArgs(args: string[]): string[];
export declare function argSecrets(args: string[]): string[];
export declare class RailwayError extends Error {
  code?: string | number;
  constructor(message: string, options?: { code?: string | number });
}
export type Exec = (binary: string, args: string[], options: object) => Promise<{ stdout: string; stderr?: string }>;
export interface Railway {
  json<T = unknown>(args: string[], scope?: { service?: string }): Promise<T>;
  variableNames(scope: { service: string }): Promise<string[]>;
  variables(scope: { service: string; keys: string[] }): Promise<Record<string, string>>;
  args(args: string[], scope?: RailwayScope): string[];
}
export declare function createRailway(options?: {
  binary?: string;
  project?: string;
  environment?: string;
  timeoutMs?: number;
  exec?: Exec;
  secrets?: string[];
  env?: Record<string, string | undefined>;
}): Railway;
export declare function passthrough(args: string[], options?: { binary?: string; spawn?: (binary: string, args: string[], options: { stdio: "inherit"; env: Record<string, string | undefined> }) => { status: number | null; error?: Error }; env?: Record<string, string | undefined> }): number;
