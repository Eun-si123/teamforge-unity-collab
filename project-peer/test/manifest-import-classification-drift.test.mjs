import assert from 'node:assert/strict';
import test from 'node:test';
import { writeFile, rm } from 'node:fs/promises';
import path from 'node:path';
import { buildManifest } from '../src/manifest.mjs';
import { ChunkStore } from '../src/content-store.mjs';
import { cleanup, createUnityProject, temporaryRoot } from './helpers.mjs';

const projectUuid = '12345678-1234-4234-8234-123456789abc';
const folderMarker = 'fileFormatVersion: 2\nguid: 9f3c2091e83c4ef1984a4d84e34ec095\nfolderAsset: yes\n';
const marker = 'Assets/Logs.meta';
const child = 'Assets/Logs/Sample.txt';
const generated = 'Library/import.log';
const later = 'm_EditorVersion: 6000.3.21f1\n';
async function fixture(t) {
  const root = await temporaryRoot('teamforge-import-classification-');
  t.after(() => cleanup(root));
  const projectRoot = path.join(root, 'source');
  await createUnityProject(projectRoot, { assetFiles: {
    'Assets/Good.txt': 'included', [child]: 'folder child', [generated]: 'initial generated state',
  }});
  const store = new ChunkStore(path.join(root, 'chunks'));
  const full = rel => path.join(projectRoot, rel);
  async function build(change) {
    let invoked = false;
    try {
      return await buildManifest({
        projectRoot, projectUuid, baselineRevision: 1,
        store: {
          put: async data => {
            if (!invoked && change && data.toString('utf8') === later) {
              invoked = true;
              await change();
            }
            return store.put(data);
          }
        }
      });
    } finally {
      if (change) assert.equal(invoked, true, 'late mutation must occur inside the real hash pass');
    }
  }
  return { full, build };
}
const contains = (capture, rel) => capture.manifest.files.some(file => file.path === rel);

test('capture refuses classification drift when a Unity marker imports a generated-looking Asset folder', async t => {
  const f = await fixture(t);
  const prior = await f.build();
  assert.equal(contains(prior, child), false);
  await assert.rejects(f.build(() => writeFile(f.full(marker), folderMarker)), { code: 'source_changed' });
  const reviewed = await f.build();
  assert.equal(contains(reviewed, marker), true);
  assert.equal(contains(reviewed, child), true);
  assert.notEqual(reviewed.manifestHash, prior.manifestHash);
});

test('capture refuses classification drift when Unity marker is removed from an imported Asset folder', async t => {
  const f = await fixture(t);
  await writeFile(f.full(marker), folderMarker);
  const prior = await f.build();
  assert.equal(contains(prior, child), true);
  await assert.rejects(f.build(() => rm(f.full(marker))), { code: 'source_changed' });
  const reviewed = await f.build();
  assert.equal(contains(reviewed, marker), false);
  assert.equal(contains(reviewed, child), false);
  assert.notEqual(reviewed.manifestHash, prior.manifestHash);
});

test('capture does not reject Unity generated-cache writes outside the saved source boundary', async t => {
  const f = await fixture(t);
  const prior = await f.build();
  const captured = await f.build(() => writeFile(f.full(generated), 'new generated state'));
  assert.equal(contains(captured, generated), false);
  assert.deepEqual(captured.manifest, prior.manifest);
});
