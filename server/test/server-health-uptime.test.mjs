import assert from "node:assert/strict";
import { request } from "node:http";
import { performance } from "node:perf_hooks";
import { test } from "node:test";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

test("health uptime does not jump when the system clock is corrected", async (t) => {
  const initialTime = Date.now();
  let wallTime = initialTime;
  let elapsed = 10_000;
  t.mock.method(Date, "now", () => wallTime);
  t.mock.method(performance, "now", () => elapsed);
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0 });
  t.after(() => server.stop());
  const { port, healthPath } = await server.start();
  const health = () => new Promise((resolve, reject) => {
    const req = request({ hostname: "127.0.0.1", port, path: healthPath, agent: false }, (response) => {
      response.setEncoding("utf8");
      let body = "";
      response.on("data", chunk => { body += chunk; });
      response.on("end", () => {
        try {
          assert.equal(response.statusCode, 200);
          resolve(JSON.parse(body));
        } catch (error) { reject(error); }
      });
      response.on("error", reject);
    });
    req.on("error", reject);
    req.end();
  });

  const baseline = await health();
  wallTime = initialTime + 3_600_000;
  elapsed += 1_250;
  const forward = await health();
  wallTime = initialTime - 3_600_000;
  elapsed += 1_750;
  const backward = await health();
  assert.equal(baseline.status, "ok");
  assert.deepEqual([baseline, forward, backward].map(entry => entry.uptimeSeconds), [0, 1, 3]);
});
