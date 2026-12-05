#!/usr/bin/env node
// The Railway CLI with `process.env._` pointing at the real binary (railway/iac reads it to check the version; on
// Windows the npm shim can't be exec'd). Usage: agentkit-railway config plan
// A failure to find or start the CLI prints one redacted line, never Node's error object (it carries the arguments).
import { argSecrets, passthrough, redact, secretsFromEnv } from '../src/railway.js';

const args = process.argv.slice(2);
try {
  process.exitCode = passthrough(args);
} catch (error) {
  const message = error instanceof Error ? error.message : String(error);
  console.error(redact(message, [...secretsFromEnv(), ...argSecrets(args)]));
  process.exitCode = 1;
}
