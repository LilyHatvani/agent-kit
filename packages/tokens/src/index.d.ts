export declare const COLOR_ROLES: readonly string[];
export declare const TOKEN_NAMES: readonly string[];
export declare const defaults: Readonly<{ light: Readonly<Record<string, string>>; dark: Readonly<Record<string, string>> }>;
export declare const READ_GROUNDS: readonly string[];
export declare const MARK_GROUNDS: readonly string[];
export interface ContrastPair {
  fg: string;
  bg: string | readonly string[];
  min: number;
  what?: string;
}
export declare const contrastPairs: readonly ContrastPair[];
export declare function cssVar(name: string, fallback?: string): string;
export declare const focusRing: Readonly<{ outlineWidth: string; outlineStyle: 'solid'; outlineColor: string; outlineOffset: string }>;
export declare const duration: Readonly<{ none: 0; fast: 150; default: 200; slow: 300 }>;
export declare const REDUCED_MOTION_QUERY: '(prefers-reduced-motion: reduce)';
export declare const REDUCED_MOTION_ATTRIBUTE: 'data-reduced-motion';
export type ReducedMotionPreference = 'system' | 'reduce';
export declare function reducedMotionQuery(): MediaQueryList | null;
export declare function storedReducedMotion(): boolean;
export declare function prefersReducedMotion(): boolean;
export declare function setReducedMotionPreference(value: ReducedMotionPreference | null): void;
export declare function subscribeReducedMotion(onChange: () => void): () => void;
export declare function motionSafeTransition(transition: string, reduced?: boolean): string;
export declare function motionSafeDuration(ms: number, reduced?: boolean): number;
