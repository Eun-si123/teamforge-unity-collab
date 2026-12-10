import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {buildTranslator} from './editor-demo-localize.js';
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
    assert.ok(locale.runtimeTranslation);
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
for (const locale of published.filter(l=>l.runtimeTranslation)) {
  const bundle=JSON.parse(readFileSync(new URL(locale.runtimeTranslation,import.meta.url)));
  const translator=buildTranslator(bundle);
  test(`${locale.code}: English fallback, dynamic ownership, and keyboard guidance`,()=>{
    assert.equal(translator.translateValue('A newly added English message'), 'A newly added English message');
    assert.equal(translator.translateValue('  Lock object  '),'  '+bundle.exact['Lock object']+'  ');
    assert.equal(translator.translateValue('session / '),bundle.exact['session /']+' ');
    assert.notEqual(translator.translateValue('Editor B cannot edit: Cube is owned by Editor A'),'Editor B cannot edit: Cube is owned by Editor A');
    assert.notEqual(translator.translateValue('Cube locked by Editor A'),'Cube locked by Editor A');
    const editorPair = 'Editor A ↔ Editor B · Cube';
    const mirrorIdentity = locale.direction === 'rtl' ? '\u2066' + editorPair + '\u2069' : editorPair;
    for (const [coordinate, ownership] of [['0.00', 'shared'], ['1.25', 'Owner A'], ['-0.25', 'Owner B']]) {
      const mirrored = translator.translateValue(`${editorPair} X ${coordinate} · ${ownership}`);
      assert.equal(mirrored, `${mirrorIdentity} · ${bundle.attributes['position X']} ${coordinate} · ${bundle.terms.mirrorOwner[ownership]}`);
      assert.equal(translator.translateValue(mirrored), mirrored, 'a translated mirror caption must remain stable');
    }
    assert.ok(bundle.exact['Drag either Cube sideways, or use the buttons. Arrow keys also move a focused Cube.']);
    assert.equal(translator.translateValue('SerializedProperty'), 'SerializedProperty');
    for (const editor of ['Editor A', 'Editor B']) {
      const sliderLabel = editor + ' · Cube X';
      const localized = translator.translateValue(sliderLabel);
      const axisName = bundle.attributes['position X'];
      const visible = editor + ' · Cube · ' + axisName;
      const expected = locale.direction === 'rtl' ? '\u2066' + editor + ' · Cube\u2069 · ' + axisName : visible;
      assert.equal(localized, expected, 'localize the slider axis without changing editor or object names');
      assert.equal(translator.translateValue(localized), localized, 'keep translated slider names stable');
    }

    assert.equal(
      translator.translateValue(`${editorPair} X -0.25`),
      `${mirrorIdentity} · ${bundle.attributes['position X']} -0.25`,
      'localize the first position before ownership is shown',
    );
    const eas = translator.translateValue('Editor A · Eun');
    const peer = translator.translateValue('Editor B · Peer');
    assert.ok(eas.includes('Editor A · Eun'), 'preserve the personal name and Editor A');
    assert.notEqual(peer,'Editor B · Peer');
    assert.ok(peer.includes('Editor B'), 'preserve the Editor B identifier');
    for (const [editor, caption] of [['Editor A · Eun', eas], ['Editor B · Peer', peer]]) {
      const label = translator.translateValue(`${editor} interactive Scene view`);
      assert.ok(label.includes(caption), 'the accessible label uses the visible caption');
      assert.ok(!label.includes('interactive Scene view'), 'translate the live canvas accessible label');
    }
    const mirrored = translator.translateValue('Editor B · Peer Transform mirrored from Editor B · Peer');
    assert.ok(mirrored.includes('Editor B · Peer'), 'an object named like a UI role stays verbatim');
    assert.ok(mirrored.includes(peer), 'only the editor role is localized in the status');
    assert.equal(translator.translateValue(mirrored),mirrored);
    const literal = translator.translateValue('Hero $& cube Transform mirrored from Editor B · Peer');
    assert.ok(literal.includes('Hero $& cube'), 'replacement-like text in object names stays literal');
    assert.ok(!literal.includes('Transform mirrored from'));
    assert.equal(translator.translateValue(literal),literal);
  });
}
