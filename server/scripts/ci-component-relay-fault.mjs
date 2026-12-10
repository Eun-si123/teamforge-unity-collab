// Test-only fault control for a dedicated loopback relay. Never choose a target
// by address, identity or remote input: act only on the single owned pair.
import assert from "node:assert/strict";
import { once } from "node:events";
import { WebSocket } from "ws";

export function createOwnedRelayFault() {
  const pairs = new Map();
  let interrupted = false;
  let blocked = 0;
  return {
    blockedAttempts: () => blocked,
    admit(downstream, createUpstream) {
      if (interrupted) {
        blocked += 1;
        downstream.terminate();
        return null;
      }
      const upstream = createUpstream();
      pairs.set(downstream, upstream);
      downstream.once("close", () => pairs.delete(downstream));
      return upstream;
    },
    interrupt() {
      assert(!interrupted && pairs.size === 1, "Expected exactly one owned relay connection.");
      const [[downstream, upstream]] = pairs;
      assert(downstream.readyState === WebSocket.OPEN && upstream.readyState === WebSocket.OPEN,
        "Expected a live owned relay connection.");
      interrupted = true;
      // Register before termination so the controller's receipt records both closes.
      const signal = AbortSignal.timeout(5_000);
      const closed = Promise.all([downstream, upstream].map(socket =>
        once(socket, "close", { signal })));
      downstream.terminate();
      upstream.terminate();
      return closed;
    },
    release() {
      assert(interrupted && pairs.size === 0, "Expected the disrupted relay connection to be retired.");
      interrupted = false;
    },
  };
}

// Shared with the Node fixture test so it exercises the real phase sequence;
// waitJson and output are the fixture's existing bounded/atomic file I/O.
export async function runOwnedRelayFaultPhase({ fault, waitJson, output }) {
  await waitJson("phase.json", value => value.phase === "interrupt_owned_relay");
  await fault.interrupt();
  await output("relay-interrupted.json", { closed: true });
  await waitJson("phase.json", value => value.phase === "release_owned_relay");
  fault.release();
  await output("relay-released.json", { released: true, blockedAttempts: fault.blockedAttempts() });
}
