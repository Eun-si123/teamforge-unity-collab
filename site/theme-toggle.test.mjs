import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { runInNewContext } from 'node:vm';

const source = readFileSync(new URL('./theme-toggle.js', import.meta.url), 'utf8');

function fixture({ stored = null, blocked = false } = {}) {
  const root = { dataset: {}, style: {} };
  const meta = {};
  const listeners = {};
  const buttonListeners = {};
  const button = {
    dataset: {},
    addEventListener(name, listener) { buttonListeners[name] = listener; },
    setAttribute(name, value) { this[name] = value; },
  };
  const media = { matches: false, addEventListener(name, fn) { listeners[name] = fn; } };
  const storage = {
    getItem() { return stored; },
    setItem(_key, value) { stored = value; },
  };
  const context = {
    document: {
      documentElement: root, readyState: 'complete',
      getElementById() { return null; },
      querySelector(selector) {
        if (selector === 'meta[name="theme-color"]') return meta;
        if (selector === '.nav-links') return { insertBefore() {}, querySelector() { return null; } };
        if (selector === '[data-theme-toggle]' && button.dataset.themeToggle) return button;
        return null;
      },
      createElement() { return button; },
    },
    window: {
      matchMedia() { return media; },
      addEventListener(name, fn) { listeners[name] = fn; },
    },
    get localStorage() {
      if (blocked) throw new Error('Storage unavailable');
      return storage;
    },
  };
  runInNewContext(source, context);
  return {
    expectTheme(theme) {
      assert.equal(root.dataset.theme, theme);
      assert.equal(root.style.colorScheme, theme);
      assert.equal(button.dataset.theme, theme);
      assert.equal(button['aria-label'], theme === 'light' ? 'Switch to dark theme' : 'Switch to light theme');
      assert.equal(meta.content, theme === 'light' ? '#f1f3f5' : '#232629');
    },
    click: () => buttonListeners.click(),
    getStored: () => stored,
    system(light) {
      media.matches = light;
      listeners.change();
    },
    elsewhere(newValue, key = 'teamforge-theme', local = true) {
      if (local) stored = newValue;
      listeners.storage({ key, newValue, storageArea: local ? storage : {} });
    },
  };
}

test('explicit toggle remains in effect on this page when storage is unavailable', () => {
  const page = fixture({ blocked: true });
  page.expectTheme('dark');
  page.click();
  page.expectTheme('light');
  page.system(true);
  page.system(false);
  page.expectTheme('light');
});

test('clearing local storage restores system preference in an open tab', () => {
  const page = fixture({ stored: 'light' });
  page.expectTheme('light');
  page.elsewhere(null, null);
  page.expectTheme('dark');
  page.system(true);
  page.expectTheme('light');
});

test('only local theme changes affect this tab, and toggling still saves normally', () => {
  const page = fixture();
  page.system(true);
  page.expectTheme('light');
  page.click();
  assert.equal(page.getStored(), 'dark');
  page.elsewhere('light', 'teamforge-theme', false);
  page.expectTheme('dark');
  page.elsewhere('light');
  page.expectTheme('light');
  page.elsewhere(null);
  page.system(false);
  page.expectTheme('dark');
});
