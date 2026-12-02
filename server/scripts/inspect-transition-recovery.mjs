#!/usr/bin/env node
// Source-checkout compatibility entrypoint; implementation ships in server/src.
import {runOfflineTransitionInspection} from "../src/inspect-transition-recovery-cli.mjs";
await runOfflineTransitionInspection();
