#!/usr/bin/env node
// agentkit-bundle-budget [--config bundle-budget.json] [--package <name>] [--verbose] [--write]
import { runBundleBudget } from '../src/bundle-budget.js';

try {
  if (runBundleBudget(process.argv.slice(2)).failed) process.exitCode = 1;
} catch (error) {
  console.error(error instanceof Error ? error.message : error);
  process.exitCode = 1;
}
