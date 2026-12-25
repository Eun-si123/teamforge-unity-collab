import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {browserMatches, recommendLocaleFromPreferences} from './locale-picker.js';
const registry = JSON.parse(readFileSync(new URL('./i18n/locales.json', import.meta.url)));
const published = registry.locales.filter(l => l.publish);
test('the requested locales are published with unique routes and preview boundaries', () => {
  assert.deepEqual(published.map(l=>l.code), ['en','ko','ja','zh-Hans','es','de','fr','pt-BR','it','pl','tr','id','vi','ru','ar','zh-Hant','nl','uk','sv','cs','et']);
  assert.equal(new Set(published.map(l=>l.path)).size, 21);
  for (const locale of published.filter(l=>!['en','ko'].includes(l.code))) {
    assert.equal(locale.lifecycle,'preview');
    assert.equal(locale.indexable,false);
  }
  for (const code of ['ja','zh-Hans','es','de','fr','pt-BR','it','pl','tr','id','vi','ru','ar','zh-Hant']) {
    const locale=published.find(l=>l.code===code);
    assert.ok(locale.documents['docs/']);
    assert.ok(locale.documents['compatibility/']);
  }
  for (const code of ['nl','uk','sv','cs','et']) {
    const locale=published.find(l=>l.code===code);
    assert.ok(locale.homepageManifest);
    assert.equal(locale.documents, undefined);
  }
  assert.equal(published.find(l=>l.code==='ar').direction,'rtl');
  for (const language of ['zh-TW','zh-HK','zh-MO','zh-Hant']) {
    assert.equal(recommendLocaleFromPreferences(published,published[0],null,[language]).code,'zh-Hant');
  }
  for (const code of ['ja','es','de','fr','pt-BR']) {
    const locale=published.find(l=>l.code===code);
    assert.ok(locale.documents['status/']);
    assert.ok(locale.documents['how-it-works/']);
  }
  for (const locale of published) assert.ok(locale.documentUi.translationNotice);
  assert.equal(registry.defaultLocale,'en');
  assert.equal(browserMatches(published.find(l=>l.code==='pt-BR'),'pt-PT'),false);
  assert.equal(recommendLocaleFromPreferences(published,published[0],'de',['ja-JP']).code,'de');
  // The editor demo and its runtime translation bundles are retired; the registry must not point at them.
  for (const locale of registry.locales) assert.equal(locale.runtimeTranslation, undefined, locale.code);
  assert.ok(!registry.sharedAssets.some(asset => asset.startsWith('editor-demo')));
});
test('browser recommendations respect an explicit Chinese script with a region', () => {
  const active = published[0];
  const pick = (tag, remembered = null) =>
    recommendLocaleFromPreferences(published, active, remembered, [tag, 'ja']).code;
  for (const tag of ['zh-Hant-TW', 'zh-Hant-HK', 'zh-Hant-CN', 'zh-TW-u-nu-hanidec']) {
    assert.equal(pick(tag), 'zh-Hant', tag);
  }
  for (const tag of ['zh-Hans-CN', 'zh-Hans-TW']) {
    assert.equal(pick(tag), 'zh-Hans', tag);
  }
  for (const tag of ['zh', 'zh-Latn-TW', 'zh-Hantx', 'pt-PT']) {
    assert.equal(pick(tag), 'ja', tag);
  }
  assert.equal(pick('zh-Hant-TW', 'de'), 'de');
});
