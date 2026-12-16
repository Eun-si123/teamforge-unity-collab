// Budgets for the two disposable Unity/Node CI fixtures, not product limits.
import { setTimeout as sleep } from "node:timers/promises";

const minute = 60_000;

export function createComponentFixtureWait({
  readJson,
  isStopping,
  trafficMinutes,
  now = () => performance.now(),
  delay = sleep,
}) {
  const startedAt = now();
  // GameCI pulls and starts the Editor after the peer starts. The 30-minute
  // GitHub job still bounds everything, including the preceding host work.
  const startupDeadline = startedAt + 25 * minute;
  const peerDeadline = startedAt + 28 * minute;
  let trafficDeadline;

  async function wait(name, predicate, deadline, stage) {
    for (;;) {
      if (isStopping()) throw new Error(`Unity Component fixture stopped during ${stage}: ${name}.`);
      if (now() >= deadline) throw new Error(`Unity Component fixture timed out during ${stage}: ${name}.`);
      try {
        const value = await readJson(name);
        if (!isStopping() && now() < deadline && predicate(value)) return value;
      } catch (error) {
        if (error.code !== "ENOENT" && !(error instanceof SyntaxError)) throw error;
      }
      const remaining = deadline - now();
      if (remaining > 0 && !isStopping()) await delay(Math.min(100, remaining));
    }
  }

  return {
    async waitForEditorRequest() {
      if (trafficDeadline !== undefined) throw new Error("Unity Component fixture has already received its Editor request.");
      const request = await wait("request.json", () => true, startupDeadline, "Editor startup");
      trafficDeadline = Math.min(now() + trafficMinutes * minute, peerDeadline);
      return request;
    },
    async waitForTraffic(name, predicate = () => true) {
      if (trafficDeadline === undefined) throw new Error("Unity Component fixture has not received an Editor request.");
      return wait(name, predicate, trafficDeadline, "fixture traffic");
    },
  };
}
