#!/usr/bin/env node
// Source-checkout compatibility entrypoint; implementation ships in server/src.
import {runOfflineGuestReconciliation} from "../src/reconcile-transition-guests-cli.mjs";
await runOfflineGuestReconciliation();
