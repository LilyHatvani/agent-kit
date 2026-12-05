export interface Asset {
  file: string;
  gzipBytes: number;
}
export interface Measurement {
  eager: Asset[];
  lazy: Asset[];
  files: string[];
  fonts: string[];
  missing: string[];
  eagerGzipBytes: number;
  eagerJsGzipBytes: number;
  eagerCssGzipBytes: number;
  fontCdn: boolean;
}
export interface BudgetEntry {
  dist?: string;
  budgets?: { initialGzipBytes?: number; initialJsGzipBytes?: number; initialCssGzipBytes?: number; lazyChunkGzipBytes?: number };
  chunkLimits?: Array<{ prefix: string; gzipBytes: number }>;
  measuredGzipBytes?: number;
  measuredAssets?: number;
  lazyOnlyChunks?: string[];
  exclude?: string[];
  fonts?: { extensions?: string[]; allowEager?: boolean; allowCdn?: boolean };
  note?: string;
}
export declare function eagerAssetsFromHtml(html: string): string[];
export declare function lazyOnlyViolations(assets: Array<string | { file: string }>, prefixes?: string[]): string[];
export declare function missingLazyOnlyChunks(files: string[], prefixes?: string[]): string[];
export declare function checkGrowth(recorded: number, measured: number, slack: number): { ok: boolean; growth: number };
export declare function measureDist(distDir: string, options?: { exclude?: string[] }): Measurement;
export declare function checkBudget(measurement: Measurement, entry: BudgetEntry, options?: { slack?: number }): { ok: boolean; failures: string[]; lines: string[] };
export declare function recordMeasurement(entry: BudgetEntry, measurement: Measurement): BudgetEntry;
export declare function readBudgetFile(path: string): {
  doc: Record<string, unknown>;
  slack: number | undefined;
  targets: Array<{ name: string | null; entry: BudgetEntry; distDir: string }>;
};
export declare function runBundleBudget(argv: string[], options?: { cwd?: string; log?: (line: string) => void }): { failed: boolean };
