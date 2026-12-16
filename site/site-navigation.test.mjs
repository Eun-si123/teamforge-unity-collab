import { readFileSync } from 'node:fs';
import { runInNewContext } from 'node:vm';
import assert from 'node:assert/strict';
import test from 'node:test';

const source = readFileSync(new URL('./site-navigation.js', import.meta.url), 'utf8');

function fixture(initialDesktop, navHeight = 0, stickyToc = false, hasToc = true) {
  const keys = {};
  const changes = {};
  const desktop = {
    matches: initialDesktop,
    addEventListener(name, handler) { (changes[name] ??= []).push(handler); },
  };
  const heading = {
    focus(options) {
      this.focusOptions = options;
      doc.activeElement = this;
    },
  };
  const css = new Map();
  const doc = {
    documentElement: { style: {
      setProperty(name, value) { css.set(name, value); },
      removeProperty(name) { css.delete(name); }
    } },
    getElementById(id) { return id === '빠른-시작' ? heading : null; },
    activeElement: null,
    addEventListener(name, handler) { keys[name] = handler; },
    querySelectorAll(selector) {
      if (selector === '.site-menu') return [nav];
      if (selector === '.locale-menu') return [language];
      if (selector === 'details[open]') return panels.filter(panel => panel.open);
      return [];
    },
    querySelector(selector) { return selector === '.doc-toc' ? (hasToc ? toc : null) : selector === '.site-nav' ? header : null; },
  };
  function disclosure(name) {
    const events = {};
    const panel = {
      events,
      open: true,
      getBoundingClientRect: () => ({height: 46}),
      classList: { contains: value => value === name },
      style: { removeProperty() {} },
      addEventListener(name, listener) { events[name] = listener; },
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
  const header = { getBoundingClientRect: () => ({height: navHeight}) };
  let observe;
  const observedBoxes = [];
  const nav = disclosure('site-menu');
  const toc = disclosure('doc-toc');
  const language = disclosure('locale-menu');
  const content = disclosure('meta');
  const panels = [nav, toc, language, content];
  runInNewContext(source, {
    document: doc,
    ResizeObserver: class {
      constructor(callback) { observe = callback; }
      observe(_target, options) { observedBoxes.push(options?.box); }
    },
    window: { addEventListener() {} },
    matchMedia: () => desktop,
    getComputedStyle: () => ({ position: stickyToc ? 'sticky' : 'static' }),
  });
  return {
    nav, toc, language, content, heading, css, observedBoxes,
    resizeHeader(height) { navHeight = height; observe(); },
    clickToc(overrides = {}, hash = '#' + encodeURIComponent('빠른-시작')) {
      const link = { hash };
      toc.events.click({
        target: { closest: selector => selector === 'a' ? link : null },
        button: 0, preventDefault() { assert.fail('native fragment navigation should remain enabled'); },
        ...overrides,
      });
    },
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

test('mobile contents preserve focus and disclosure on modified or canceled activation', () => {
  for (const flags of [{ctrlKey: true}, {metaKey: true}, {shiftKey: true},
    {altKey: true}, {button: 1}, {defaultPrevented: true}]) {
    const page = fixture(false);
    page.toc.open = true;
    page.toc.link.focus();
    page.clickToc(flags);
    assert.equal(page.toc.open, true);
    assert.equal(page.active(), page.toc.link);
  }
});

test('ordinary mobile contents activation focuses the decoded heading and leaves native scrolling enabled', () => {
  const page = fixture(false);
  page.toc.open = true;
  page.clickToc();
  assert.equal(page.toc.open, false);
  assert.equal(page.active(), page.heading);
  assert.equal(page.heading.focusOptions.preventScroll, true);
  assert.equal(page.heading.tabIndex, -1);
});

test('mobile contents leave a missing or malformed target to native navigation', () => {
  for (const hash of ['#removed', '#%']) {
    const page = fixture(false);
    page.toc.open = true;
    page.toc.link.focus();
    page.clickToc({}, hash);
    assert.equal(page.toc.open, true);
    assert.equal(page.active(), page.toc.link);
  }
});

test('document anchor padding follows actual sticky navigation height independent of TOC position', () => {
  const page = fixture(false, 106.2);
  assert.deepEqual(page.observedBoxes, ['border-box', 'border-box']);
  assert.equal(page.css.get('--teamforge-doc-header-height'), '107px');
  page.resizeHeader(59);
  assert.equal(page.css.get('--teamforge-doc-header-height'), '59px');
  page.resize(true);
  assert.equal(page.css.get('--teamforge-doc-header-height'), '59px');
  page.resizeHeader(0);
  assert.equal(page.css.has('--teamforge-doc-header-height'), false);
});

test('native mobile link lands below navigation and collapsed sticky contents', () => {
  const page = fixture(false, 106.2, true);
  assert.equal(page.css.get('--teamforge-doc-header-height'), '153px');
  page.toc.open = true;
  page.resizeHeader(106.2);
  assert.equal(page.css.get('--teamforge-doc-header-height'), '107px');
  page.clickToc();
  assert.equal(page.toc.open, false);
  assert.equal(page.css.get('--teamforge-doc-header-height'), '153px');
});

test('homepage anchors and focused controls clear sticky navigation without a TOC', () => {
  const page = fixture(false, 106.2, false, false);
  assert.deepEqual(page.observedBoxes, ['border-box']);
  assert.equal(page.css.get('--teamforge-doc-header-height'), '107px');
  page.resizeHeader(126.5);
  assert.equal(page.css.get('--teamforge-doc-header-height'), '127px');
  page.resize(true);
  page.resizeHeader(72);
  assert.equal(page.css.get('--teamforge-doc-header-height'), '72px');
});
