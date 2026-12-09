import assert from "node:assert/strict";
import test from "node:test";
import { createTeamForgeServer } from "../src/teamforge-server.mjs";

test("HTTP HEAD health probes use the configured path and the same status as GET", async () => {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, healthPath: "/ready/teamforge" });
  try {
    const { port, healthPath } = await server.start();
    const base = `http://127.0.0.1:${port}`;
    const get = await fetch(base + healthPath);
    assert.equal(get.status, 200);
    assert.equal((await get.json()).status, "ok");
    const head = await fetch(base + healthPath, { method: "HEAD" });
    assert.equal(head.status, get.status);
    for (const name of ["content-type", "cache-control"]) {
      assert.equal(head.headers.get(name), get.headers.get(name));
    }
    assert.equal(await head.text(), "");
    const wrongPath = await fetch(base + "/health", { method: "HEAD" });
    assert.equal(wrongPath.status, 404);
    assert.equal(await wrongPath.text(), "");
    const wrongMethod = await fetch(base + healthPath, { method: "POST" });
    assert.equal(wrongMethod.status, 404);
    assert.deepEqual(await wrongMethod.json(), { error: "not_found" });
  } finally {
    await server.stop();
  }
});
