#!/usr/bin/env node
// The Railway CLI with `process.env._` pointing at the real binary (railway/iac reads it to check the version; on
// Windows the npm shim can't be exec'd). Usage: agentkit-railway config plan
import { passthrough } from '../src/railway.js';

process.exitCode = passthrough(process.argv.slice(2));
