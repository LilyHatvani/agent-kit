export declare const AA_TEXT: 4.5;
export declare const AA_LARGE_TEXT: 3;
export declare const AA_NON_TEXT: 3;
export declare const AAA_TEXT: 7;

export type Rgb = [number, number, number];
export declare function parseColor(value: string): { rgb: Rgb; alpha: number } | null;
export declare function channelToLinear(c: number): number;
export declare function relativeLuminance(rgb: Rgb): number;
/** 1 to 21; NaN when either colour can't be read or the ground is translucent. */
export declare function contrastRatio(foreground: string, ground: string): number;

export type ThemeSpec = string | { selector: string; extends?: string };
export declare function readBlock(css: string, selector: string): Record<string, string>;
export declare function readThemes(css: string, themes: Readonly<Record<string, ThemeSpec>>): Record<string, Record<string, string>>;

export interface Wash {
  token: string;
  alpha?: number;
}
export interface Pair {
  fg: string;
  bg: string | readonly string[];
  min: number;
  what?: string;
  washes?: readonly Wash[];
  washedOnly?: boolean;
}
export type PairTuple = readonly [fg: string, bg: string, min: number, what?: string];
export interface PairResult {
  theme: string;
  fg: string;
  ground: string;
  ratio: number;
  min: number;
  what: string;
  ok: boolean;
}
export declare function checkContrast(themes: Record<string, Record<string, string>>, pairs: ReadonlyArray<Pair | PairTuple>): { ok: boolean; results: PairResult[] };
export declare function formatResult(result: PairResult): string;
export interface ContrastConfig {
  css: string;
  themes: Record<string, ThemeSpec>;
  pairs: ReadonlyArray<Pair | PairTuple>;
}
export declare function runContrast(config: ContrastConfig, options?: { verbose?: boolean; log?: (line: string) => void }): { failed: number };
