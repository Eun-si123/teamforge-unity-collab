import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import path from "node:path";
import test from "node:test";
import { PRODUCT_VERSION } from "../src/constants.mjs";
import { inspectGuestDestination, prepareGuestDestination } from "../src/guest-destination.mjs";
import { cleanup, temporaryRoot } from "./helpers.mjs";

async function fixture(t, { siblingProjectId = "other", createdAtUnixMs } = {}) {
  const destinationRoot = await temporaryRoot("teamforge-destination-metadata-");
  t.after(() => cleanup(destinationRoot));
  await prepareGuestDestination({ destinationRoot });

  async function store(projectId, timestamp) {
    const project = { projectId, projectUuid: randomUUID() };
    const metadata = path.join(destinationRoot, project.projectUuid, "metadata");
    await mkdir(metadata, { recursive: true });
    const filename = path.join(metadata, "project.json");
    const bytes = JSON.stringify({
      schemaVersion: 1, productVersion: PRODUCT_VERSION, ...project, createdAtUnixMs: timestamp,
    });
    await writeFile(filename, bytes);
    return { project, filename, bytes };
  }

  return {
    destinationRoot,
    good: await store("existing", Date.now()),
    damaged: await store(siblingProjectId, createdAtUnixMs),
  };
}

test("Guest destination keeps a verified target usable without listing a sibling with damaged metadata (#678)", async (t) => {
  const { destinationRoot, good, damaged } = await fixture(t);
  const result = await inspectGuestDestination({ destinationRoot, expectedProject: good.project });
  assert.equal(result.managed, true);
  assert.deepEqual(result.projects, [good.project]);
  assert.equal(await readFile(damaged.filename, "utf8"), damaged.bytes);
});

test("Guest destination explicitly rejects a damaged target record and cannot create another Project (#678)", async (t) => {
  const { destinationRoot, damaged } = await fixture(t, { createdAtUnixMs: "old" });
  await assert.rejects(
    inspectGuestDestination({ destinationRoot, expectedProject: damaged.project }),
    { code: "invalid_project_metadata", message: /Restore it from a verified backup/u },
  );
  await assert.rejects(
    inspectGuestDestination({ destinationRoot, expectedProject: { projectId: "new", projectUuid: randomUUID() } }),
    { code: "destination_contains_unmanaged_content" },
  );
  assert.equal(await readFile(damaged.filename, "utf8"), damaged.bytes);
});

test("damaged metadata still fences a duplicate Project ID (#678)", async (t) => {
  const { destinationRoot, good } = await fixture(t, { siblingProjectId: "existing" });
  await assert.rejects(
    inspectGuestDestination({ destinationRoot, expectedProject: good.project }),
    { code: "invite_conflict" },
  );
});

test("valid older metadata retains its incompatible-version diagnostic (#678)", async (t) => {
  const { destinationRoot, good } = await fixture(t, { createdAtUnixMs: Date.now() });
  await writeFile(good.filename, JSON.stringify({ ...JSON.parse(good.bytes), productVersion: "0.5.0" }));
  await assert.rejects(
    inspectGuestDestination({ destinationRoot, expectedProject: good.project }),
    { code: "invalid_project_metadata", message: "The requested TeamForge Project identity is incompatible." },
  );
});

test("a sibling missing only its Project ID cannot block a pinned target or authorize new Projects (#678)", async (t) => {
  const { destinationRoot, good, damaged } = await fixture(t, { createdAtUnixMs: Date.now() });
  const record = JSON.parse(damaged.bytes);
  delete record.projectId;
  const bytes = JSON.stringify(record);
  await writeFile(damaged.filename, bytes);
  const inspect = (expectedProject) => inspectGuestDestination({ destinationRoot, expectedProject });
  assert.deepEqual((await inspect(good.project)).projects, [good.project]);
  await assert.rejects(inspect(damaged.project), { code: "invalid_project_metadata" });
  await assert.rejects(inspect(), { code: "destination_contains_unmanaged_content" });
  await assert.rejects(inspect({ projectId: "new", projectUuid: randomUUID() }), { code: "destination_contains_unmanaged_content" });
  assert.equal(await readFile(damaged.filename, "utf8"), bytes);
  assert.equal(await readFile(good.filename, "utf8"), good.bytes);

  for (const overrides of [
    { schemaVersion: 2 }, { productVersion: "unknown" }, { projectUuid: randomUUID() },
    { createdAtUnixMs: 0 }, { projectId: "" }, { projectId: null }, { extra: 1 },
  ]) {
    await writeFile(damaged.filename, JSON.stringify({ ...record, ...overrides }));
    await assert.rejects(inspect(good.project), { code: "destination_contains_unmanaged_content" });
  }
});
