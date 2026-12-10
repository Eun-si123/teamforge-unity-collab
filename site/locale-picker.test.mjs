import assert from 'node:assert/strict';
import test from 'node:test';

import {
  browserMatches,
  localeCodeForStaticElement,
  localeLinkWithSharedSection,
  normalizeSearch,
  normalizeTag,
  recommendLocaleFromPreferences,
  searchHaystack,
  whenLocaleMenuClosed,
} from './locale-picker.js';

test('locale enhancement waits for the static disclosure to close, and runs once', () => {
  const menu = new EventTarget();
  let calls = 0;
  menu.open = true;
  whenLocaleMenuClosed(menu, () => calls++);
  assert.equal(calls, 0);
  menu.dispatchEvent(new Event('toggle'));
  assert.equal(calls, 0);
  menu.open = false;
  menu.dispatchEvent(new Event('toggle'));
  assert.equal(calls, 1);
  menu.open = true;
  menu.dispatchEvent(new Event('toggle'));
  menu.open = false;
  menu.dispatchEvent(new Event('toggle'));
  assert.equal(calls, 1);
  whenLocaleMenuClosed(menu, () => calls++);
  assert.equal(calls, 2);
});

const locales = [
  {
    code: 'en',
    label: 'English',
    htmlLang: 'en',
    hreflang: 'en',
    searchAliases: ['English', '영어'],
    browserMatches: ['en'],
  },
  {
    code: 'ko',
    label: '한국어',
    htmlLang: 'ko',
    hreflang: 'ko',
    searchAliases: ['Korean', '한국어', '韩语'],
    browserMatches: ['ko'],
  },
  {
    code: 'zh-Hans',
    label: '简体中文',
    htmlLang: 'zh-Hans',
    hreflang: 'zh-Hans',
    searchAliases: ['Chinese', 'Simplified Chinese', '중국어', '简体'],
    browserMatches: ['zh-Hans', 'zh-CN', 'zh-SG', 'zh-MY'],
  },
];

test('normalization handles whitespace, case, Unicode width, and underscore tags', () => {
  assert.equal(normalizeSearch('  ＣＨＩＮＥＳＥ   Language '), 'chinese language');
  assert.equal(normalizeSearch('Čeština'), 'cestina');
  assert.equal(normalizeTag('ZH_Hans'), 'zh-hans');
});

test('search haystack includes native labels, codes, and explicit aliases', () => {
  const haystack = searchHaystack(locales[2]);
  assert.ok(haystack.includes('简体中文'));
  assert.ok(haystack.includes('chinese'));
  assert.ok(haystack.includes('중국어'));
  assert.ok(haystack.includes('zh-hans'));
});

test('search haystack adds CLDR display names for supported site languages', () => {
  const german = {
    code: 'de',
    label: 'Deutsch',
    htmlLang: 'de',
    hreflang: 'de',
    searchAliases: ['German'],
  };
  const supported = [
    german,
    { code: 'ko', htmlLang: 'ko' },
    { code: 'ja', htmlLang: 'ja' },
  ];
  const haystack = searchHaystack(german, supported);
  assert.ok(haystack.includes('deutsch'));
  assert.ok(haystack.includes('german'));
  assert.ok(haystack.includes(normalizeSearch('독일어')));
  assert.ok(haystack.includes(normalizeSearch('ドイツ語')));
});

test('base-language browser rules match regional variants', () => {
  assert.equal(browserMatches(locales[1], 'ko-KR'), true);
  assert.equal(browserMatches(locales[0], 'en-US'), true);
});

test('Simplified Chinese rules do not guess Traditional Chinese', () => {
  assert.equal(browserMatches(locales[2], 'zh-CN'), true);
  assert.equal(browserMatches(locales[2], 'zh-Hans'), true);
  assert.equal(browserMatches(locales[2], 'zh-TW'), false);
  assert.equal(browserMatches(locales[2], 'zh-Hant'), false);
});

test('remembered explicit choice wins over browser recommendation', () => {
  const active = locales[0];
  const recommendation = recommendLocaleFromPreferences(
    locales,
    active,
    'zh-Hans',
    ['ko-KR'],
  );
  assert.equal(recommendation?.code, 'zh-Hans');
});

test('browser recommendation is used when no explicit remembered choice exists', () => {
  const active = locales[0];
  const recommendation = recommendLocaleFromPreferences(locales, active, '', ['ko-KR', 'en-US']);
  assert.equal(recommendation?.code, 'ko');
});

test('current locale is never recommended back to the user', () => {
  const active = locales[1];
  const recommendation = recommendLocaleFromPreferences(locales, active, 'ko', ['ko-KR']);
  assert.equal(recommendation, null);
});

test('a saved language already in use suppresses a different browser suggestion', () => {
  const recommendation = recommendLocaleFromPreferences(
    locales, locales[1], 'ko', ['en-US', 'zh-CN'],
  );
  assert.equal(recommendation, null);
});

test('the first available browser preference decides even if already active', () => {
  const recommendation = recommendLocaleFromPreferences(
    locales, locales[0], '', ['es-ES', 'en-US', 'ko-KR'],
  );
  assert.equal(recommendation, null);
});

test('an unavailable saved or browser language does not block a supported suggestion', () => {
  const recommendation = recommendLocaleFromPreferences(
    locales, locales[0], 'ja', ['es-ES', 'ko-KR', 'en-US'],
  );
  assert.equal(recommendation?.code, 'ko');
});

test('static locale links can be identified by hreflang before enhancement replaces them', () => {
  const fakeAnchor = {
    textContent: '한국어',
    getAttribute(name) {
      if (name === 'hreflang') return 'ko';
      if (name === 'lang') return 'ko';
      return null;
    },
  };
  assert.equal(localeCodeForStaticElement(fakeAnchor, locales), 'ko');
});

test('locale links preserve only eligible Docs Hub sections on same-origin static targets', () => {
  const origin = 'https://example.test';
  const target = origin + '/ko/docs/?view=short';
  const sections = new Set(['machine-resources', 'more-resources']);
  for (const section of sections) {
    assert.equal(localeLinkWithSharedSection(target, '#' + section, sections, origin), target + '#' + section);
  }
  for (const hash of ['', '#not-a-documented-anchor', '#machine%2Dresources', '#main']) {
    assert.equal(localeLinkWithSharedSection(target, hash, sections, origin), target);
  }
  assert.equal(localeLinkWithSharedSection(target, '#machine-resources', new Set(), origin), target);
  const foreign = 'https://other.example/ko/docs/';
  assert.equal(localeLinkWithSharedSection(foreign, '#machine-resources', sections, origin), foreign);
  const preset = target + '#language-specific';
  assert.equal(localeLinkWithSharedSection(preset, '#machine-resources', sections, origin), preset);
});
