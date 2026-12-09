import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { runInNewContext } from 'node:vm';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';

const script = readFileSync(new URL('./homepage-capture.js', import.meta.url), 'utf8');

function events(properties = {}) {
  const listeners = new Map();
  return {
    ...properties,
    addEventListener(name, callback, { once = false } = {}) {
      const list = listeners.get(name) ?? [];
      list.push({ callback, once });
      listeners.set(name, list);
    },
    emit(name, ...args) {
      const list = listeners.get(name) ?? [];
      listeners.set(name, list.filter(entry => !entry.once));
      for (const { callback } of list) callback(...args);
    },
  };
}

function proofFixture({ supportsVp9 = true, supportsMp4 = true } = {}) {
  const narrow = events({ matches: false });
  const reduced = events({ matches: false });
  const proof = events({
    dataset: {}, paused: true, playCount: 0, nativeLoads: 0, readyState: 2, currentTime: 3, duration: 33,
    poster: 'https://example.test/assets/wide.jpg',
    querySelectorAll: () => [
      { type: 'video/webm', src: 'https://example.test/assets/wide.webm' },
      { type: 'video/mp4', src: 'https://example.test/assets/wide.mp4' },
    ],
    // Generic WebM support does not guarantee that the wide VP9 file decodes.
    canPlayType: type => (type.includes('vp9') && !supportsVp9) ||
      (type === 'video/mp4' && !supportsMp4) ? '' : 'maybe',
    removeAttribute(name) {
      assert.equal(name, 'src');
      delete this.explicitSrc;
    },
    load() {
      this.nativeLoads++;
      this.currentSrc = this.explicitSrc ?? this.querySelectorAll()[1].src;
      this.currentTime = 0;
      this.paused = true;
    },
    play() {
      this.playCount++;
      this.paused = false;
      this.emit('play');
      return Promise.resolve();
    },
    pause() {
      this.paused = true;
      this.emit('pause');
    },
  });
  // Changing a source stops media and defers restoring its time until metadata.
  Object.defineProperty(proof, 'src', {
    set(value) { this.explicitSrc = value; this.currentSrc = value; this.currentTime = 0; this.paused = true; },
  });

  const document = events({
    hidden: false, readyState: 'complete', currentScript: { src: 'https://example.test/homepage-capture.js' },
    querySelector: name => name === '[data-teamforge-proof-video]' ? proof : null,
  });
  const observers = new Map();
  class IntersectionObserver {
    constructor(callback) { this.callback = callback; }
    observe(node) { observers.set(node, this.callback); }
  }
  const window = events({
    IntersectionObserver,
    matchMedia: query => query.includes('reduced-motion') ? reduced
      : query.includes('max-width') ? narrow : { matches: false },
  });
  runInNewContext(script, { document, window, IntersectionObserver, URL });

  return {
    proof,
    resize() { narrow.matches = !narrow.matches; narrow.emit('change'); },
    visible(value) { observers.get(proof)([{ isIntersecting: value, intersectionRatio: Number(value) }]); },
    reduce() { reduced.matches = true; reduced.emit('change'); },
  };
}

for (const [name, endAutoplay] of [
  ['reduced motion is enabled', fixture => fixture.reduce()],
  ['the capture leaves the viewport', fixture => fixture.visible(false)],
]) {
  test(`a delayed reframing does not restart autoplay after ${name}`, () => {
    const fixture = proofFixture();
    fixture.visible(true);
    assert.equal(fixture.proof.playCount, 1);
    fixture.resize();
    endAutoplay(fixture);
    fixture.proof.emit('loadedmetadata');
    assert.equal(fixture.proof.playCount, 1);
    assert.equal(fixture.proof.paused, true);
    assert.equal(fixture.proof.currentTime, 3);
    assert.equal(fixture.proof.dataset.cut, 'stacked');
  });
}

test('explicit playback continues when reframed, but explicit pause stays paused', () => {
  const fixture = proofFixture();
  fixture.reduce();
  fixture.proof.play();
  fixture.resize();
  fixture.proof.emit('loadedmetadata');
  assert.equal(fixture.proof.playCount, 2);
  fixture.proof.pause();
  fixture.resize();
  fixture.proof.emit('loadedmetadata');
  assert.equal(fixture.proof.playCount, 2);
  assert.equal(fixture.proof.paused, true);
  assert.equal(fixture.proof.dataset.cut, 'wide');
});

for (const [reason, restore] of [
  ['viewport grows', fixture => fixture.resize()],
  ['both compact sources error', fixture => { fixture.proof.emit('error'); fixture.proof.emit('error'); }],
]) {
  test(`native landscape codec fallback remains available when the ${reason}`, () => {
    const fixture = proofFixture();
    fixture.reduce();
    fixture.resize();
    fixture.visible(true);
    assert.equal(fixture.proof.dataset.cut, 'stacked');
    assert.match(fixture.proof.currentSrc, /teamforge-demo-stacked\.webm$/);
    restore(fixture);
    assert.equal(fixture.proof.dataset.cut, 'wide');
    assert.equal(fixture.proof.poster, 'https://example.test/assets/wide.jpg');
    assert.equal(fixture.proof.explicitSrc, undefined);
    assert.equal(fixture.proof.nativeLoads, 1);
    assert.equal(fixture.proof.currentSrc, 'https://example.test/assets/wide.mp4');
    fixture.proof.emit('loadedmetadata');
    assert.equal(fixture.proof.playCount, 0);
  });
}

for (const [name, reverse] of [
  ['a second resize', fixture => fixture.resize()],
  ['both compact playback errors', fixture => { fixture.proof.emit('error'); fixture.proof.emit('error'); }],
]) {
  test(`a pending capture keeps the playhead and manual intent after ${name}`, () => {
    const fixture = proofFixture();
    fixture.reduce();
    fixture.proof.play();
    fixture.resize();
    reverse(fixture);
    fixture.proof.emit('loadedmetadata');
    assert.equal(fixture.proof.dataset.cut, 'wide');
    assert.equal(fixture.proof.currentTime, 3);
    assert.equal(fixture.proof.playCount, 2);
  });
}

test('compact WebM failure keeps the square MP4 and the existing playhead', () => {
  const fixture = proofFixture();
  fixture.reduce();
  fixture.proof.play();
  fixture.resize();
  fixture.proof.emit('error');
  assert.match(fixture.proof.currentSrc, /teamforge-demo-stacked\.mp4$/);
  assert.equal(fixture.proof.dataset.cut, 'stacked');
  assert.match(fixture.proof.poster, /stacked-poster\.jpg$/);
  assert.equal(fixture.proof.nativeLoads, 0);
  fixture.proof.emit('loadedmetadata');
  assert.equal(fixture.proof.currentTime, 3);
  assert.equal(fixture.proof.playCount, 2);
});

test('compact MP4 is chosen directly without VP9 and falls back to native wide on failure', () => {
  const fixture = proofFixture({ supportsVp9: false });
  fixture.resize();
  assert.match(fixture.proof.currentSrc, /teamforge-demo-stacked\.mp4$/);
  fixture.proof.emit('error');
  assert.equal(fixture.proof.dataset.cut, 'wide');
  assert.equal(fixture.proof.nativeLoads, 1);
  fixture.proof.emit('error');
  assert.equal(fixture.proof.nativeLoads, 1);
});

test('no viable compact codec leaves the native landscape sources alone', () => {
  const fixture = proofFixture({ supportsVp9: false, supportsMp4: false });
  fixture.resize();
  assert.equal(fixture.proof.explicitSrc, undefined);
  assert.equal(fixture.proof.nativeLoads, 0);
});

test('local Pages preview serves byte ranges for the evidence video', async () => {
  const directory = await mkdtemp(path.join(tmpdir(), 'tf-pages-preview-'));
  let child;
  try {
    const built = path.join(directory, '.pages-site');
    await mkdir(built);
    await writeFile(path.join(built, 'index.html'), '<a href="https://eun-si123.github.io/teamforge-unity-collab/docs/">Docs</a>');
    const video = Buffer.from([0, 1, 2, 3, 4, 5, 6, 7]);
    await writeFile(path.join(built, 'demo.mp4'), video);
    const executable = fileURLToPath(new URL('../scripts/preview-site.mjs', import.meta.url));
    child = spawn(process.execPath, [executable, '--port', '0'], {
      cwd: directory, stdio: ['ignore', 'pipe', 'inherit'],
    });
    const lines = createInterface({ input: child.stdout });
    const [started] = await Promise.race([
      once(lines, 'line', { signal: AbortSignal.timeout(3_000) }),
      once(child, 'exit').then(([code]) => { throw new Error(`Preview exited before listening: ${code}`); }),
    ]);
    lines.close();
    const port = Number(started.match(/listening on (\d+)$/u)?.[1]);
    assert(port > 0);
    const url = `http://127.0.0.1:${port}`;
    const request = (range, method = 'GET') => fetch(`${url}/demo.mp4`, {
      method, headers: range ? { range } : {}, signal: AbortSignal.timeout(2_000),
    });

    const partial = await request('bytes=2-4');
    assert.equal(partial.status, 206);
    assert.equal(partial.headers.get('content-range'), 'bytes 2-4/8');
    assert.equal(partial.headers.get('content-length'), '3');
    assert.equal(partial.headers.get('accept-ranges'), 'bytes');
    assert.deepEqual(Buffer.from(await partial.arrayBuffer()), video.subarray(2, 5));
    const suffix = await request('bytes=-2');
    assert.equal(suffix.headers.get('content-range'), 'bytes 6-7/8');
    assert.deepEqual(Buffer.from(await suffix.arrayBuffer()), video.subarray(6));
    const open = await request('bytes=7-');
    assert.equal(open.headers.get('content-range'), 'bytes 7-7/8');
    assert.deepEqual(Buffer.from(await open.arrayBuffer()), video.subarray(7));
    const oversized = await request('bytes=8-');
    assert.equal(oversized.status, 416);
    assert.equal(oversized.headers.get('content-range'), 'bytes */8');
    assert.equal((await oversized.arrayBuffer()).byteLength, 0);

    const all = await request();
    assert.equal(all.status, 200);
    assert.deepEqual(Buffer.from(await all.arrayBuffer()), video);
    const multiple = await request('bytes=0-1,4-5');
    assert.equal(multiple.status, 200);
    assert.deepEqual(Buffer.from(await multiple.arrayBuffer()), video);
    const head = await request('bytes=2-4', 'HEAD');
    assert.equal(head.status, 200);
    assert.equal(head.headers.get('content-length'), '8');
    assert.equal((await head.arrayBuffer()).byteLength, 0);
    // A rebuild replaced the media after the client cached the old prefix.
    const rebuilt = Buffer.from([8, 9, 10, 11, 12]);
    await writeFile(path.join(built, 'demo.mp4'), rebuilt);
    for (const ifRange of ['"old-media"', 'Wed, 01 Jan 2025 00:00:00 GMT']) {
      const replaced = await fetch(`${url}/demo.mp4`, {
        headers: { range: 'bytes=2-', 'if-range': ifRange },
        signal: AbortSignal.timeout(2_000),
      });
      assert.equal(replaced.status, 200);
      assert.equal(replaced.headers.get('content-range'), null);
      assert.deepEqual(Buffer.from(await replaced.arrayBuffer()), rebuilt);
    }
    const ordinarySeek = await request('bytes=2-');
    assert.equal(ordinarySeek.status, 206);
    assert.deepEqual(Buffer.from(await ordinarySeek.arrayBuffer()), rebuilt.subarray(2));
    const page = await fetch(url, { signal: AbortSignal.timeout(2_000) });
    assert.equal(await page.text(), '<a href="/docs/">Docs</a>');
  } finally {
    if (child && child.exitCode === null && child.signalCode === null) {
      const exited = once(child, 'exit', { signal: AbortSignal.timeout(2_000) });
      child.kill();
      await exited;
    }
    await rm(directory, { recursive: true, force: true });
  }
});
