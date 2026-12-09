import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import assert from 'node:assert/strict';
import test from 'node:test';

const source = readFileSync(new URL('./site-navigation.js', import.meta.url), 'utf8');

function fixture(initialDesktop) {
  const keys = {};
  const changes = {};
  const desktop = {
    matches: initialDesktop,
    addEventListener(name, handler) { (changes[name] ??= []).push(handler); },
  };
  const doc = {
    activeElement: null,
    addEventListener(name, handler) { keys[name] = handler; },
    querySelectorAll(selector) {
      if (selector === '.site-menu') return [nav];
      if (selector === '.locale-menu') return [language];
      if (selector === 'details[open]') return panels.filter(panel => panel.open);
      return [];
    },
    querySelector(selector) { return selector === '.doc-toc' ? toc : null; },
  };
  function disclosure(name) {
    const panel = {
      open: true,
      classList: { contains: value => value === name },
      style: { removeProperty() {} },
      addEventListener() {},
      contains(el) { return el?.owner === panel; },
      querySelector(selector) { return selector === 'summary' ? panel.summary : null; },
    };
    panel.summary = {
      owner: panel,
      focus() { doc.activeElement = this; },
      closest(selector) { return selector.includes('.' + name + '[open]') && panel.open ? panel : null; },
    };
    panel.link = { ...panel.summary };
    return panel;
  }
  const nav = disclosure('site-menu');
  const toc = disclosure('doc-toc');
  const language = disclosure('locale-menu');
  const content = disclosure('meta');
  const panels = [nav, toc, language, content];
  runInNewContext(source, {
    document: doc,
    window: { addEventListener() {} },
    matchMedia: () => desktop,
    getComputedStyle: () => ({ position: 'static' }),
  });
  return {
    nav, toc, language, content,
    active: () => doc.activeElement,
    moveFocus(target) {
      doc.activeElement = target;
      keys.focusin?.({ target });
    },
    pressEscape(target, defaultPrevented = false, isComposing = false) {
      doc.activeElement = target;
      let prevented = defaultPrevented;
      keys.keydown({ key: 'Escape', target, defaultPrevented, isComposing, preventDefault() { prevented = true; } });
      return prevented;
    },
    resize(matches) {
      desktop.matches = matches;
      changes.change.forEach(handler => handler());
    },
  };
}

test('desktop table of contents opens after resizing up and restores focus before closing on mobile', () => {
  const page = fixture(false);
  assert.equal(page.toc.open, false);
  page.resize(true);
  assert.equal(page.toc.open, true);
  page.toc.link.focus();
  page.resize(false);
  assert.equal(page.toc.open, false);
  assert.equal(page.active(), page.toc.summary);
});

test('Escape collapses only the focused mobile disclosure, not other menus or document content', () => {
  const page = fixture(false);
  page.nav.open = page.toc.open = true;
  page.pressEscape(page.toc.link);
  assert.equal(page.toc.open, false);
  assert.equal(page.active(), page.toc.summary);
  assert.equal(page.nav.open, true);
  assert.equal(page.language.open, true);
  assert.equal(page.content.open, true);
});

test('nested Escape handling is honored and desktop navigation remains exposed', () => {
  const page = fixture(true);
  page.pressEscape(page.language.link, true);
  assert.equal(page.language.open, true);
  page.pressEscape(page.nav.link);
  assert.equal(page.nav.open, true);
  page.pressEscape(page.language.link);
  assert.equal(page.language.open, false);
  assert.equal(page.active(), page.language.summary);
  assert.equal(page.content.open, true);
});

test('leaving the language picker closes it without moving focus or collapsing other disclosures', () => {
  for (const desktop of [false, true]) {
    const page = fixture(desktop);
    page.nav.open = page.toc.open = true;
    for (const target of [page.language.link, page.language.summary]) {
      page.moveFocus(target);
      assert.equal(page.language.open, true);
    }
    page.moveFocus(page.toc.summary);
    assert.equal(page.language.open, false);
    assert.equal(page.active(), page.toc.summary);
    assert.equal(page.nav.open, true);
    assert.equal(page.toc.open, true);
    assert.equal(page.content.open, true);
  }
});


test('Escape while composing leaves the language picker and IME default action intact', () => {
  const page = fixture(false);
  assert.equal(page.pressEscape(page.language.link, false, true), false);
  assert.equal(page.language.open, true);
  assert.equal(page.active(), page.language.link);

  assert.equal(page.pressEscape(page.language.link), true);
  assert.equal(page.language.open, false);
  assert.equal(page.active(), page.language.summary);
});
