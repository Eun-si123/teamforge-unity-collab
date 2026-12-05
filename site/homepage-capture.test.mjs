import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { runInNewContext } from 'node:vm';

const script = readFileSync(new URL('./homepage-hero.js', import.meta.url), 'utf8');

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

function proofFixture() {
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
    canPlayType: () => 'maybe',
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

  const stage = events({
    querySelector: name => name.includes('data-hero-canvas') ? { clientWidth: 0 }
      : name === '[data-hero-rig]' ? {} : null,
    querySelectorAll: () => [],
  });
  const document = events({
    hidden: false, readyState: 'complete', currentScript: { src: 'https://example.test/homepage-hero.js' },
    querySelector: name => name === '[data-hero-stage]' ? stage : proof,
  });
  const observers = new Map();
  class IntersectionObserver {
    constructor(callback) { this.callback = callback; }
    observe(node) { observers.set(node, this.callback); }
  }
  const window = events({
    IntersectionObserver, requestAnimationFrame: () => 1, cancelAnimationFrame() {},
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
  ['compact source errors', fixture => fixture.proof.emit('error')],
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
  ['a compact playback error', fixture => fixture.proof.emit('error')],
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
