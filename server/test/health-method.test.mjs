import assert from "node:assert/strict";
import { createConnection } from "node:net";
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

test("a bodyless HEAD health probe leaves the next response on the same connection intact", async () => {
  const server = createTeamForgeServer({ host: "127.0.0.1", port: 0, healthPath: "/ready/teamforge" });
  let socket;
  try {
    const { port, healthPath } = await server.start();
    const reply = await new Promise((resolve, reject) => {
      socket = createConnection({ host: "127.0.0.1", port });
      socket.setTimeout(5000, () => socket.destroy(new Error("health probe response timed out")));
      const chunks = [];
      socket.on("data", chunk => chunks.push(chunk));
      socket.once("error", reject);
      socket.once("end", () => resolve(Buffer.concat(chunks).toString("utf8")));
      socket.once("connect", () => socket.write(
        `HEAD ${healthPath} HTTP/1.1\r\nHost: localhost\r\nConnection: keep-alive\r\n\r\n`
        + `GET ${healthPath} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n`,
      ));
    });
    // An HTTP client may hide unexpected bytes in a HEAD response. Count
    // response boundaries from the wire on one persistent connection instead.
    const blocks = reply.split("\r\n\r\n");
    assert.equal(blocks.length, 3);
    const [head, get, body] = blocks;
    assert.match(head, /^HTTP\/1\.1 200 OK\r\n/u);
    assert.match(head, /^content-length: [1-9][0-9]*\r?$/miu);
    assert.match(get, /^HTTP\/1\.1 200 OK\r\n/u);
    assert.equal(Number(/^content-length: ([0-9]+)\r?$/miu.exec(get)?.[1]), Buffer.byteLength(body));
    assert.equal(JSON.parse(body).status, "ok");
  } finally {
    socket?.destroy();
    await server.stop();
  }
});
