import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, existsSync } from 'node:fs';
import { join } from 'node:path';

const read = (path) => readFileSync(join(process.cwd(), path), 'utf8');
const src = read('site/index.html');
const registry = JSON.parse(read('site/i18n/locales.json'));

test('homepage source DOM carries the capture and section anchors, and no demo runtime', () => {
  assert.match(src, /<body class="site-home">/);
  assert.match(src, /data-teamforge-proof-video/);
  // The forged-cube reactor, its rings and the word ticker were removed
  // earlier; the canvas illustration and the 2D/3D demo told the capture's
  // story a second and third time in drawings and are gone from the page too.
  for (const gone of [/tfc-reactor/, /tfc-ring/, /tfc-ticker/, /tfc-stage/, /data-hero-stage/, /data-hero-canvas/,
    /id="collabLab"/, /id="loadDemo"/, /id="moveButton"/, /editor-demo-v2\.js/, /homepage-hero\.js/, /id="proof"/]) {
    assert.doesNotMatch(src, gone);
  }
  for (const id of ['top','main','demo','features','workflow','contribute']) {
    assert.match(src, new RegExp('id="' + id + '"'), id);
  }
  assert.equal((src.match(/<h1/g) || []).length, 1, 'one search-intent headline');
});

test('the hero shows the recorded Unity capture once, directly under the headline', () => {
  const hero = src.slice(src.indexOf('<header id="top"'), src.indexOf('</header>'));
  // One demonstration on the whole page, and it is real Unity footage.
  assert.equal((src.match(/<video/g) || []).length, 1);
  assert.match(hero, /<figure id="demo" class="hero-capture">/);
  assert.ok(hero.indexOf('class="hero-grid"') < hero.indexOf('class="hero-capture"'), 'capture follows the headline');
  assert.match(hero, /<span class="capture-label">Actual Unity capture<\/span>/);
  // The caption keeps the evidence boundary next to the footage.
  assert.match(hero, /<figcaption><strong>The working prototype\.<\/strong> <span>Two Unity Editor instances sharing changes through TeamForge\. Recorded development evidence; not a production-readiness claim\.<\/span>/);
  assert.match(hero, /href="https:\/\/eun-si123\.github\.io\/teamforge-unity-collab\/status\/">Read the validation boundaries →<\/a>/);
  assert.match(hero, /<a class="capture-open" href="assets\/teamforge-demo\.mp4">Open video ↗<\/a>/);
  // Nothing on the page is a drawing that could be mistaken for the product.
  assert.doesNotMatch(src, /<canvas|Illustration · not Unity|Interactive illustration/);
});

test('the capture retains native controls and an unmodified no-script landscape source', () => {
  assert.match(src, /<video data-teamforge-proof-video[^>]+controls[^>]+muted[^>]+playsinline/);
  assert.match(src, /<source src="assets\/teamforge-demo\.webm"/);
  assert.match(src, /<source src="assets\/teamforge-demo\.mp4"/);
  for (const suffix of ['.webm', '.mp4', '-poster.jpg']) {
    assert.ok(existsSync('site/assets/teamforge-demo-stacked' + suffix));
  }
  assert.match(read('site/homepage.css'), /video\[data-cut="stacked"\][^}]+aspect-ratio:1 \/ 1/);
});

test('the preview status is the hero\'s primary action, with the docs beside it', () => {
  const actions = src.slice(src.indexOf('<div class="actions">'), src.indexOf('</div>', src.indexOf('<div class="actions">')));
  assert.match(actions, /<a class="btn primary" href="https:\/\/eun-si123\.github\.io\/teamforge-unity-collab\/status\/">What works today<\/a>/);
  assert.match(actions, /<a class="text-link" href="https:\/\/eun-si123\.github\.io\/teamforge-unity-collab\/docs\/">Explore the docs <span aria-hidden="true">→<\/span><\/a>/);
  assert.doesNotMatch(actions, /\/source\/|download|install|releases/i);
  // Nothing left to try in the browser, so no button pretends otherwise.
  assert.doesNotMatch(src, /Try the collaboration/);
});

test('homepage has one canonical stylesheet and one versioned capture script', () => {
  assert.match(src, /href="homepage\.css\?v=20261205-studio6"/);
  assert.match(src, /src="homepage-capture\.js\?v=20261205-studio6"/);
  assert.equal((src.match(/<script src="homepage-/g) || []).length, 1);
  assert.doesNotMatch(src, /homepage-motion\.js/);
  assert.doesNotMatch(read('site/site-theme.css'), /cinematic-home\.css/);
  assert.doesNotMatch(read('site/site-navigation.js'), /cinematic-home\.js/);
  assert.ok(!existsSync('site/cinematic-home.css'));
  assert.ok(!existsSync('site/cinematic-home.js'));
  assert.ok(!existsSync('site/homepage-motion.js'), 'the scroll-reveal script is gone');
  assert.ok(!existsSync('site/homepage-hero.js'), 'the canvas illustration runtime is gone');
  for (const path of ['homepage.css','homepage-capture.js']) {
    assert.ok(registry.sharedAssets.includes(path), path + ' missing from localized assets');
  }
});

test('the capture script only controls playback and respects motion preferences', () => {
  const capture = read('site/homepage-capture.js');
  assert.doesNotMatch(capture, /innerHTML|insertAdjacentHTML|outerHTML|document\.write|eval\(|createElement/);
  assert.match(capture, /prefers-reduced-motion: reduce/);
  assert.match(capture, /IntersectionObserver/);
  assert.match(capture, /document\.hidden/);
  // No third-party runtime, no network calls beyond the page's own assets.
  assert.doesNotMatch(capture, /https?:\/\//);
  assert.doesNotMatch(capture, /import\s*\(|fetch\(/);
});

test('the hero enters once and nothing is tied to scrolling', () => {
  const css = read('site/homepage.css');
  assert.match(css, /@keyframes hero-rise/);
  assert.match(css, /@media \(prefers-reduced-motion:no-preference\) \{[\s\S]*?hero-rise \.7s var\(--ease-enter\)/);
  assert.match(css, /@media \(prefers-reduced-motion:no-preference\) \{[\s\S]*?\.site-home \.hero-capture \{animation:capture-settle/);
  // No per-section reveals and no scroll-linked animation, in CSS or script.
  assert.doesNotMatch(css, /tfc-reveal|tfc-visible/);
  assert.doesNotMatch(css, /animation-timeline/);
  assert.doesNotMatch(read('site/homepage-capture.js'), /classList\.add/);
});

test('below the fold keeps the editor vocabulary instead of becoming a document', () => {
  const css = read('site/homepage.css');
  // The workflow is one path; its line follows the reading direction.
  assert.match(css, /\.workflow-steps li:not\(:last-child\)::after \{[^}]*inset-inline-start:17px/);
  // The closing panel stays dark in both themes, so it sets its own foreground.
  assert.match(css, /\.site-home \.contribution \{[^}]*background:#16191d/);
  assert.match(css, /\.site-home \.contribution h2 \{color:#eef2f5/);
  assert.match(css, /\.site-home \.contribution \.btn\.primary,\s*\.site-home \.contribution \.btn\.primary:hover \{[^}]*color:#14181c/);
  assert.doesNotMatch(css, /url\(["']?https?:/);
  // Direction-dependent decoration mirrors for right-to-left pages.
  assert.match(css, /\.site-home \.text-link:dir\(rtl\)/);
  assert.match(css, /\.site-home \.contribution:dir\(rtl\)::before/);
  // Korean running text breaks between words, not inside them.
  assert.match(css, /\.site-home:lang\(ko\) \{word-break:keep-all/);
});

test('all published homepage translations have reviewed source and first-class routes', () => {
  const published = registry.locales.filter(loc => loc.publish !== false);
  assert.ok(published.length >= 20, 'unexpected localization regression');
  for (const locale of published) {
    if (locale.code === registry.defaultLocale) continue;
    assert.ok(locale.homepageManifest, locale.code);
    const manifest = JSON.parse(read(locale.homepageManifest));
    assert.ok(manifest.reviewedSources['site/index.html'], locale.code);
    assert.ok(manifest.replacements?.length > 0, locale.code);
  }
});

test('every hero string is translated in every published locale', () => {
  const required = ['>What works today<','>Actual Unity capture<','>Open video ↗<','>The working prototype.<',
    '>Two Unity Editor instances sharing changes through TeamForge. Recorded development evidence; not a production-readiness claim.<',
    '>Read the validation boundaries →<'];
  for (const anchor of required) assert.ok(src.includes(anchor), anchor);
  for (const locale of registry.locales.filter(loc => loc.publish !== false)) {
    if (locale.code === registry.defaultLocale) continue;
    const manifest = JSON.parse(read(locale.homepageManifest));
    const sources = new Set(manifest.replacements.map(rule => rule.source));
    for (const anchor of required) {
      assert.ok(sources.has(anchor), `${locale.code} does not translate ${anchor}`);
    }
  }
});

test('built static pages keep styles and the capture script on root and translated pages', () => {
  const root = '.pages-site';
  if (!existsSync(join(root,'index.html'))) return;
  assert.ok(existsSync(join(root,'homepage.css')));
  assert.ok(existsSync(join(root,'homepage-capture.js')));
  const actions = code => {
    const path = registry.locales.find(locale => locale.code === code).path ?? '';
    return read(join(root, path, 'index.html')).match(/<div class="actions">([\s\S]*?)<\/div>/)[1];
  };
  assert.match(actions('en'), /\/status\/">What works today<\/a>/);
  assert.match(actions('ko'), /\/ko\/status\/">지금 가능한 기능 보기<\/a>/);
  assert.match(actions('ko'), /\/ko\/docs\/"/);
  assert.match(actions('nl'), /\/status\/">Wat er nu werkt \(Engels\)<\/a>/);
  assert.doesNotMatch(actions('nl'), /\/nl\/status\/|\/source\//);

  for (const locale of ['en','ko','ja','de','ar']) {
    const localRoot = registry.locales.find(entry => entry.code === locale)?.path ?? '';
    const html = read(join(root,localRoot,'index.html'));
    assert.match(html, /class="hero-capture"/);
    assert.match(html, /data-teamforge-proof-video/);
    assert.match(html, /homepage\.css/);
    assert.match(html, /homepage-capture\.js/);
    assert.doesNotMatch(html, /collabLab|data-hero-stage|editor-demo-v2\.js/);
  }
});

test('homepage uses a graphite studio surface with one restrained accent', () => {
  const css = read('site/homepage.css');
  // Unity-editor neutrality: mid-tone graphite, not near-black plus neon.
  assert.match(css, /--bg:#232629/);
  assert.match(css, /--accent:#9cc0e2/);
  assert.match(css, /:root:has\(> body\.site-home\) \{color-scheme:dark;background:#232629\}/);
  // Tells of generated landing pages that the redesign removed. Gradients and
  // animation are not forbidden on their own: only the poster grammar is.
  assert.doesNotMatch(css, /text-transform:uppercase/);
  assert.doesNotMatch(css, /Impact/);
  assert.doesNotMatch(css, /letter-spacing:\.0[6-9]em/);
  assert.doesNotMatch(css, /box-shadow:\s*\d+px\s+\d+px\s+0/);
  // The capture frame stays an editor surface in both themes.
  assert.match(css, /\.site-home \.capture-frame \{[^}]*background:#15181b/);
});

test('the homepage follows the reading pages\' light/dark choice instead of forcing one', () => {
  const css = read('site/homepage.css');
  const theme = read('site/theme-toggle.js');
  assert.match(css, /\[data-theme="light"\] \.site-home \{/);
  assert.match(css, /:root:has\(> body\.site-home\)\[data-theme="light"\] \{color-scheme:light;background:#f1f3f5\}/);
  // The toggle is visible in the homepage navigation.
  assert.match(css, /\.site-home \.theme-toggle \{\s*display:inline-flex/);
  assert.doesNotMatch(css, /\.site-home \.theme-toggle \{display:none\}/);
  // Browser chrome follows the actual theme rather than a pinned dark value.
  assert.match(theme, /const chrome = theme === 'light' \? '#f1f3f5' : '#232629'/);
  assert.match(theme, /root\.style\.colorScheme = next/);
  assert.match(src, /<meta name="theme-color" content="#232629" data-teamforge-home-chrome>/);
});

test('layout keeps three readable breakpoints and honours reading preferences', () => {
  const css = read('site/homepage.css');
  assert.match(src, /<a class="preview-label"/);
  assert.match(css, /\.site-home \.hero-grid \{[^}]*grid-template-columns:minmax\(0,1\.12fr\) minmax\(0,\.88fr\)/);
  assert.match(css, /@media \(max-width:1000px\)/);
  assert.match(css, /@media \(max-width:760px\)/);
  assert.match(css, /@media \(max-width:420px\)/);
  assert.match(css, /prefers-reduced-motion:reduce/);
  assert.match(css, /:focus-visible/);
  // Physical side properties would break the Arabic/RTL landing page.
  assert.doesNotMatch(css, /padding-left:|padding-right:|border-left:|border-right:/);
  // On a phone the capture keeps the full width and its bar stays one line.
  assert.match(css, /@media \(max-width:760px\) \{[\s\S]*?\.capture-bar \{min-height:36px/);
  assert.match(css, /\.site-home \{[^}]*overflow-x:clip/);
});

test('display type is self-hosted, licensed, shared and scoped to the scripts it covers', () => {
  const theme = read('site/site-theme.css');
  const faces = theme.match(/@font-face \{[^}]*\}/g) || [];
  assert.equal(faces.length, 3);
  for (const face of faces) {
    assert.match(face, /font-family:"Archivo"/);
    assert.match(face, /font-display:swap/);
    assert.match(face, /unicode-range:U\+/);
    const file = face.match(/url\("(assets\/fonts\/archivo-[a-z-]+\.woff2)"\)/)[1];
    assert.ok(existsSync(join('site', file)), file);
  }
  // Declared once, for the homepage and the reading pages alike.
  assert.doesNotMatch(read('site/homepage.css'), /@font-face/);
  assert.doesNotMatch(read('site/reading-design.css'), /@font-face/);
  // No font CDN anywhere: the site makes no third-party request for its type.
  for (const path of ['site/site-theme.css','site/homepage.css','site/reading-design.css']) {
    assert.doesNotMatch(read(path), /fonts\.googleapis|fonts\.gstatic|@import/, path);
  }
  assert.match(read('site/assets/fonts/OFL.txt'), /SIL OPEN FONT LICENSE Version 1\.1/);
  assert.match(theme, /--display:"Archivo",var\(--sans\)/);
  assert.match(read('site/homepage.css'), /\.site-home \.brand \{[^}]*font:720 18px\/1 "Archivo",var\(--sans\)/);
  // A heading never mixes Archivo Latin with a system-face script.
  for (const lang of ['ko','ja','zh','ru','uk','ar']) assert.match(theme, new RegExp(':lang\\(' + lang + '\\)'));
  assert.match(theme, /:root:is\(:lang\(ko\)[^{]*:lang\(ar\)\) \{--display:var\(--sans\)\}/);
});

test('hero typography is sentence case with a clear scale, not a poster template', () => {
  const css = read('site/homepage.css');
  assert.match(css, /header\.hero h1 \{[^}]*font:720 clamp\(34px,4\.05vw,56px\)\/1\.04 var\(--display\)/);
  assert.match(css, /header\.hero h1 \{[^}]*text-transform:none/);
  assert.match(css, /header\.hero h1 \{[^}]*text-wrap:balance/);
  assert.match(css, /\.site-home h2 \{[^}]*font:680 clamp\(27px,3\.1vw,40px\)\/1\.12 var\(--display\)/);
  // The build pipeline rewrites the headline span for search copy; it must keep
  // working as one flat block without a fixed colour.
  assert.match(css, /header\.hero h1 \.gradient \{[^}]*-webkit-text-fill-color:transparent/);
  assert.match(css, /\.site-home \.hero \.lead \{[^}]*font:400 16px\/1\.66/);
  // Korean headlines must break at word boundaries even though the shared
  // heading rule allows anywhere-breaks for long Latin words.
  assert.match(css, /:is\(header\.hero h1, main h2\):lang\(ko\) \{word-break:keep-all/);
  assert.match(css, /\.site-home main > section \{[^}]*border-top:1px solid var\(--line\)/);
  assert.doesNotMatch(css, /--tfc-head/);
  assert.doesNotMatch(css.match(/header\.hero h1 \{[^}]*\}/)[0], /clip-path/);
  // One cube mark, shared with the reading pages.
  assert.match(read('site/site-theme.css'), /\.brand::before \{[^}]*clip-path:polygon/);
  assert.doesNotMatch(css, /\.brand::before \{[^}]*clip-path/);
});

test('the recorded capture runs the full hero width in a dark editor frame', () => {
  const css = read('site/homepage.css');
  assert.match(css, /Revision 6 makes the recorded Unity capture the hero/);
  assert.match(css, /\.site-home \.capture-frame \{[^}]*overflow:hidden/);
  assert.match(css, /\.site-home \.capture-frame \{[^}]*border-radius:12px/);
  assert.match(css, /\.site-home \.capture-frame video \{display:block;width:100%;height:auto/);
  // The capture sits outside the two-column hero grid, so it is never squeezed
  // into one column beside the copy.
  const hero = src.slice(src.indexOf('<div class="hero-grid">'), src.indexOf('<figure id="demo"'));
  assert.doesNotMatch(hero, /<video/);
  // The removed demo and illustration leave no styles behind.
  assert.doesNotMatch(css, /collab-lab|fallback-|stage-window|proof-layout|\.hero-stage/);
});

test('landing release CSS/JS URL versions match the reviewed locale source pin', () => {
  assert.match(src, /homepage\.css\?v=20261205-studio6/);
  assert.match(src, /homepage-capture\.js\?v=20261205-studio6/);
  const pinned = new Set(
    registry.locales.filter(locale => locale.publish !== false &&
      locale.code !== registry.defaultLocale)
      .map(locale => JSON.parse(read(locale.homepageManifest)).reviewedSources['site/index.html'])
  );
  assert.equal(pinned.size, 1, 'localizations must review one exact source blob');
});

test('every section states its place once, in sentence case, above the heading', () => {
  const css = read('site/homepage.css');
  assert.match(css, /\.site-home \.section-index \{[^}]*text-transform:none/);
  assert.match(css, /\.site-home \.section-index \{[^}]*font:520 12\.5px\/1\.4 var\(--sans\)/);
  assert.match(css, /\.site-home \.section-index \{[^}]*font-variant-numeric:tabular-nums/);
  // Section labels keep their reviewed copy; only the treatment changed.
  for (const label of ['01 / Selected workflows','02 / Between commits']) {
    assert.ok(src.includes('>' + label + '<'), label);
  }
  // The capture moved into the hero, so the numbering starts again at 01.
  assert.doesNotMatch(src, />0[34] \//);
});

test('mobile keeps the reading column and drops decorative density', () => {
  const css = read('site/homepage.css');
  assert.match(css, /@media \(max-width:760px\) \{[\s\S]*?header\.hero h1 \{font-size:clamp\(30px,8\.4vw,37px\)/);
  assert.match(css, /@media \(max-width:760px\) \{[\s\S]*?\.capabilities > div \{grid-template-columns:1fr/);
  assert.match(css, /@media \(max-width:420px\)/);
  assert.doesNotMatch(css, /min-height:860px|min-height:980px/);
});

test('no-JS light docs preserve highlight contrast', () => {
  const reading=read('site/reading-design.css');
  assert.match(reading,/@media\(prefers-color-scheme:light\)\s*\{\s*:root:not\(\[data-theme\]\) \.site-reading\.doc-test-lab\s*\{--reading-highlight:#006a6c\}/);
});

test('reading pages speak the homepage design language', () => {
  const reading = read('site/reading-design.css');
  const theme = read('site/site-theme.css');
  const root = theme.match(/:root \{[^}]*\}/)[0];
  // One palette for every page: the homepage graphite and steel-blue accent.
  assert.match(root, /--bg:#232629/);
  assert.match(root, /--accent:#9cc0e2/);
  for (const path of ['site/site-theme.css','site/reading-design.css']) {
    assert.doesNotMatch(read(path), /#d6ff4b|#090d0a|#f6f8ef|#142315/i, path);
  }
  // The same headings, navigation and width as the homepage; no poster type.
  assert.match(reading, /\.site-reading \.doc-header h1 \{[^}]*var\(--display\)/);
  assert.match(reading, /\.site-reading \.doc-content h2 \{[^}]*var\(--display\)/);
  assert.match(reading, /\.site-reading \.brand \{[^}]*font:720 18px\/1 "Archivo",var\(--sans\)/);
  assert.match(reading, /\.site-reading \{[^}]*--max:1120px/);
  assert.doesNotMatch(reading, /text-transform:uppercase|Barlow|Manrope|DM Mono|Impact|letter-spacing:1/);
  assert.doesNotMatch(reading, /content:'TEAMFORGE/);
  // Contents stay beside the article, and borders follow the reading direction.
  assert.match(reading, /\.site-reading \.doc-main \{[^}]*grid-template-areas:"content toc"/);
  assert.doesNotMatch(reading, /border-left:|padding-left:|margin-left:/);
  // Browser chrome matches the shared surface on every page.
  assert.match(read('site/theme-toggle.js'), /meta\.content = chrome;/);
});

test('direction-dependent brand and capability spacing use logical margins',()=>{
  assert.match(read('site/homepage.css'),/\.site-home \.brand-sub \{[^}]*margin-inline-start:0/);
  assert.match(read('site/homepage.css'),/\.site-home \.hero-copy \{[^}]*border-inline-start:1px solid var\(--line\)/);
  assert.match(read('site/homepage.css'),/\.site-home \.capabilities > div \{[^}]*border-top/);
  const css=read('site/site-theme.css');
  assert.match(css,/\.capabilities dd\s*\{[^}]*margin-inline-start:36px/);
  assert.match(css,/\.capabilities dd\s*\{[^}]*margin-inline-start:35px/);
});

// Loads site/doc-diagrams.js over a small fake DOM so the documented lifecycle
// can be driven without a browser or extra dependencies. Real-browser
// confirmation of the rendered SVG, focus and theme refresh is PR evidence.
const loadDiagramPage = async ({sources, mermaid, existingIds = [], leftoverIds = [], activeTheme = 'dark', lang = 'en'}) => {
  const {runInNewContext} = await import('node:vm');
  const elements = [];
  class Element {
    constructor(tag) { this.tagName=tag; this.children=[]; this.attributes={}; this.handlers={}; this.tabIndex=-1; this.hidden=false; elements.push(this); }
    setAttribute(k,v){this.attributes[k]=v;}
    removeAttribute(k){delete this.attributes[k];}
    before(){}
    append(...nodes){this.children.push(...nodes);}
    addEventListener(type,callback){this.handlers[type]=callback;}
    focus(){document.activeElement=this;}
    click(){if(!this.disabled)this.handlers.click?.();}
  }
  const pres = sources.map(text => {
    const pre=new Element('pre'), code=new Element('code');
    code.parentElement=pre;code.textContent=text;
    return {pre,code};
  });
  const removals=[];
  const body=new Element('body');
  const leftovers=leftoverIds.map(id=>({id,parentElement:body,remove(){removals.push(id);}}));
  const document={documentElement:{lang,dataset:{theme:activeTheme}},activeElement:null,body,
    getElementById:id=>existingIds.includes(id)?{id}:leftovers.find(entry=>entry.id===id)??null,
    querySelectorAll:()=>pres.map(entry=>entry.code),createElement:tag=>new Element(tag)};
  let mutate;
  runInNewContext(read('site/doc-diagrams.js').replace('import(\'https://cdn.jsdelivr.net/npm/mermaid@11.12.0/dist/mermaid.esm.min.mjs\')','loadMermaid()'),
    {document,loadMermaid:async()=>({default:mermaid}),MutationObserver:class{constructor(fn){mutate=fn;}observe(){}}});
  return {document,pres,removals,fire:()=>mutate(),
    buttons:elements.filter(x=>x.tagName==='button'),results:elements.filter(x=>x.tagName==='div'),
    details:elements.filter(x=>x.tagName==='details'),status:elements.find(x=>x.tagName==='p')};
};
const tick=()=>new Promise(resolve=>setImmediate(resolve));
const diagramErrorLabel='The diagram could not load. The source below is still available.';

test('document diagrams stay out of the tab order, keep the source, and announce a failure once', async () => {
  let fail=true, calls=[];
  const mermaid={
    initialize(config){assert.equal(config.securityLevel,'strict');assert.equal(config.startOnLoad,false);this.theme=config.theme;},
    async render(id,source){calls.push({id,source,theme:this.theme});if(fail)throw Error('fixture render failed');return {svg:'<svg></svg>'};}
  };
  const page=await loadDiagramPage({sources:['flowchart LR\n A --> B'],mermaid});
  const [button]=page.buttons,[result]=page.results,[details]=page.details;
  assert.deepEqual(page.status.attributes,{role:'status'});
  assert.equal(page.status.className,'visually-hidden');
  assert.equal(result.attributes['aria-live'],undefined);
  assert.equal(result.attributes['aria-label'],'Diagram 1 of 1');
  assert.equal(result.hidden,true);
  assert.equal(result.tabIndex,-1);
  assert.ok(details.children.includes(page.pres[0].pre));
  button.focus();button.click();await tick();
  assert.equal(calls.length,1);
  assert.equal(button.disabled,false);
  assert.equal(button.hidden,false);
  assert.equal(details.open,true);
  assert.equal(result.tabIndex,-1);
  assert.equal(page.status.textContent,diagramErrorLabel);
  assert.equal(page.document.activeElement,button);
  fail=false;button.click();await tick();
  assert.equal(calls.length,2);
  assert.equal(result.hidden,false);
  assert.equal(result.tabIndex,0);
  assert.equal(page.document.activeElement,result);
  assert.equal(button.hidden,true);
  assert.equal(page.status.textContent,'');
  assert.ok(details.children.includes(page.pres[0].pre));
});

test('localized diagram controls and source fallback follow the document language', async t => {
  const english = ['Show diagram', 'Diagram source', 'Diagram 1 of 1', diagramErrorLabel];
  const cases = [
    ['ko', ['다이어그램 보기', '다이어그램 원문', '다이어그램 1 / 1',
      '다이어그램을 불러오지 못했습니다. 아래 원문을 확인하세요.']],
    ['zh-Hans', ['查看图表', '图表源代码', '图表 1/1', '无法加载图表。请查看下方源代码。']],
    ['zh-Hant', ['顯示圖表', '圖表原始碼', '第 1 張圖表，共 1 張', '無法載入圖表。仍可查看下方的原始碼。']],
    ['ar', ['عرض المخطط', 'شفرة المخطط', 'المخطط 1 من 1', 'تعذّر تحميل المخطط. لا تزال الشفرة متاحة أدناه.']],
    ['zz', english],
  ];
  for (const [lang, [show, source, region, error]] of cases) {
    await t.test(lang, async () => {
      let fail = true;
      const mermaid = {initialize(){}, async render(){
        if (fail) throw Error('fixture render failed');
        return {svg:'<svg></svg>'};
      }};
      const diagram = 'flowchart LR\n A --> B';
      const page = await loadDiagramPage({sources:[diagram], mermaid, lang});
      const [button] = page.buttons, [result] = page.results, [details] = page.details;
      assert.equal(button.textContent, show);
      assert.equal(details.children[0].textContent, source);
      assert.equal(result.attributes['aria-label'], region);
      button.focus(); button.click(); await tick();
      assert.equal(page.status.textContent, error);
      assert.equal(result.textContent, error);
      assert.equal(details.open, true);
      assert.equal(page.pres[0].code.textContent, diagram);
      fail = false;
      button.click(); await tick();
      assert.equal(page.status.textContent, '');
      assert.equal(result.hidden, false);
      assert.equal(button.hidden, true);
      assert.equal(page.pres[0].code.textContent, diagram);
    });
  }
});

test('all published languages localize diagram controls, errors and both region counters', async () => {
  for (const locale of registry.locales.filter(item => item.publish !== false && item.code !== 'en')) {
    const page = await loadDiagramPage({lang: locale.htmlLang, sources: ['flowchart LR', 'flowchart LR'],
      mermaid: {initialize(){}, async render(){throw Error('fixture unavailable');}}});
    assert.notEqual(page.buttons[0].textContent, 'Show diagram', locale.code);
    assert.notEqual(page.details[0].children[0].textContent, 'Diagram source', locale.code);
    const names = page.results.map(item => item.attributes['aria-label']);
    assert.notEqual(names[0], 'Diagram 1 of 2', locale.code);
    assert.notEqual(names[0], names[1], locale.code);
    assert.match(names[0], /1.*2|2.*1/, locale.code);
    assert.match(names[1], /2.*2/, locale.code);
    assert.doesNotMatch(names.join(' '), /\{(?:n|total)\}/, locale.code);
    page.buttons[0].click(); await tick();
    assert.ok(page.status.textContent, locale.code);
    assert.notEqual(page.status.textContent, diagramErrorLabel, locale.code);
    assert.equal(page.details[0].open,true,locale.code);
    assert.equal(page.pres[0].code.textContent,'flowchart LR',locale.code);
  }
});

test('a failed diagram render removes the syntax-error graphic mermaid leaves on the page', async () => {
  const mermaid={initialize(){},async render(){throw Error('parse error');}};
  const page=await loadDiagramPage({sources:['flowchart LR\n A --> '],mermaid,leftoverIds:['dteamforge-diagram-0-1']});
  page.buttons[0].focus();page.buttons[0].click();await tick();
  assert.deepEqual(page.removals,['dteamforge-diagram-0-1']);
  assert.equal(page.status.textContent,diagramErrorLabel);
  assert.equal(page.results[0].textContent,diagramErrorLabel);
});

test('diagram render queue coalesces theme changes, keeps ids unique, and never reuses a page id', async () => {
  let resolveRender, calls=[];
  const mermaid={
    initialize(config){this.theme=config.theme;},
    async render(id,source){calls.push({id,source,theme:this.theme});if(calls.length===1)await new Promise(resolve=>{resolveRender=resolve;});return {svg:'<svg></svg>'};}
  };
  // A page element already owns the first candidate id of the diagram.
  const page=await loadDiagramPage({sources:['flowchart LR\n A --> B'],mermaid,existingIds:['teamforge-diagram-0-1']});
  const [button]=page.buttons,[result]=page.results;
  button.focus();button.click();await tick();
  for(let i=0;i<30;i++){page.document.documentElement.dataset.theme=i%2?'light':'dark';page.fire();}
  assert.equal(typeof resolveRender,'function');
  resolveRender();await tick();await tick();
  assert.equal(calls.length,2);
  assert.equal(calls[0].id,'teamforge-diagram-0-2');
  assert.equal(calls[1].id,'teamforge-diagram-0-3');
  assert.equal(calls[1].theme,'neutral');
  assert.equal(new Set(calls.map(x=>x.id)).size,calls.length);
  assert.equal(result.hidden,false);
  assert.equal(result.tabIndex,0);
  assert.equal(page.document.activeElement,result);
  assert.equal(button.hidden,true);
  assert.equal(button.attributes['aria-busy'],undefined);
});

test('a failed theme refresh keeps the rendered diagram and tries again after a theme change', async () => {
  const calls=[];
  let failRefresh=true;
  const mermaid={
    initialize(config){this.theme=config.theme;},
    async render(){
      calls.push(this.theme);
      if(failRefresh && this.theme==='neutral') throw Error('fixture refresh failed');
      return {svg:`<svg data-theme="${this.theme}"></svg>`};
    }
  };
  const page=await loadDiagramPage({sources:['flowchart LR\n A --> B'],mermaid});
  const [button]=page.buttons,[result]=page.results,[details]=page.details;
  button.focus();button.click();await tick();
  assert.equal(result.innerHTML,'<svg data-theme="dark"></svg>');

  const setTheme=async theme=>{
    page.document.documentElement.dataset.theme=theme;page.fire();await tick();
  };
  await setTheme('light');
  assert.deepEqual(calls,['dark','neutral']);
  assert.equal(result.innerHTML,'<svg data-theme="dark"></svg>');
  assert.equal(result.tabIndex,0);
  assert.equal(page.document.activeElement,result);
  assert.equal(button.hidden,true);
  assert.equal(button.attributes['aria-busy'],undefined);
  assert.equal(page.status.textContent,'');
  assert.ok(details.children.includes(page.pres[0].pre));

  await setTheme('light');
  assert.equal(calls.length,2,'the same failed theme must not loop');
  await setTheme('dark');
  assert.equal(calls.length,2,'the existing diagram is already dark');
  failRefresh=false;
  await setTheme('light');
  assert.deepEqual(calls,['dark','neutral','neutral']);
  assert.equal(result.innerHTML,'<svg data-theme="neutral"></svg>');
  assert.equal(page.document.activeElement,result);
});

test('several diagrams label themselves, render independently, and keep their own source fallback', async () => {
  let calls=[];
  const mermaid={
    initialize(config){this.theme=config.theme;},
    async render(id,source){calls.push({id,source,theme:this.theme});return {svg:'<svg></svg>'};}
  };
  const page=await loadDiagramPage({sources:['flowchart LR\n A --> B','flowchart LR\n C --> D'],mermaid});
  assert.deepEqual(page.results.map(x=>x.attributes['aria-label']),['Diagram 1 of 2','Diagram 2 of 2']);
  page.buttons[1].focus();page.buttons[1].click();await tick();
  assert.equal(calls.length,1);
  assert.equal(calls[0].id,'teamforge-diagram-1-1');
  assert.equal(page.results[0].hidden,true);
  assert.equal(page.results[1].hidden,false);
  assert.equal(page.document.activeElement,page.results[1]);
  page.document.documentElement.dataset.theme='light';page.fire();await tick();await tick();
  assert.equal(calls.length,2);
  assert.equal(calls[1].id,'teamforge-diagram-1-2');
  assert.equal(calls[1].theme,'neutral');
  assert.equal(new Set(calls.map(x=>x.id)).size,calls.length);
  page.details.forEach((details,index)=>assert.ok(details.children.includes(page.pres[index].pre)));
});

test('a focus read that throws before mermaid runs leaves no diagram stuck disabled or busy', async () => {
  const calls=[];
  const mermaid={initialize(){},async render(id){calls.push(id);return {svg:'<svg></svg>'};}};
  const page=await loadDiagramPage({sources:['flowchart LR\n A --> B','flowchart LR\n C --> D'],mermaid});
  const [first,second]=page.buttons;
  let focusStore=null, throwOnFocus=false;
  Object.defineProperty(page.document,'activeElement',{configurable:true,
    get(){if(throwOnFocus){throwOnFocus=false;throw Error('activeElement unavailable');}return focusStore;},
    set(value){focusStore=value;}});
  first.click();
  // The throw lands in the render task's own focus read, which used to sit
  // before the try block and so skipped both its catch and its finally.
  throwOnFocus=true;await tick();
  assert.equal(calls.length,0);
  assert.equal(first.disabled,false);
  assert.equal(first.attributes['aria-busy'],undefined);
  assert.equal(first.hidden,false);
  assert.equal(page.results[0].textContent,diagramErrorLabel);
  assert.equal(page.status.textContent,diagramErrorLabel);
  assert.equal(page.details[0].open,true);
  first.click();await tick();
  assert.equal(calls.length,1);
  assert.equal(page.results[0].hidden,false);
  assert.equal(page.results[0].tabIndex,0);
  assert.equal(first.hidden,true);
  assert.equal(page.status.textContent,'');
  assert.equal(first.attributes['aria-busy'],undefined);
  second.click();await tick();
  assert.equal(calls.length,2);
  assert.equal(page.results[1].hidden,false);
  assert.equal(second.disabled,false);
  assert.equal(second.attributes['aria-busy'],undefined);
});

test('a pre-render setup failure restores that diagram and later diagrams still render', async () => {
  const calls=[];
  const mermaid={initialize(){},async render(id){calls.push(id);return {svg:'<svg></svg>'};}};
  const page=await loadDiagramPage({sources:['flowchart LR\n A --> B','flowchart LR\n C --> D'],mermaid});
  const [first,second]=page.buttons;
  const getById=page.document.getElementById;
  page.document.getElementById=()=>{throw Error('dom unavailable');};
  first.focus();first.click();await tick();
  assert.equal(calls.length,0);
  assert.equal(first.disabled,false);
  assert.equal(first.attributes['aria-busy'],undefined);
  assert.equal(page.results[0].textContent,diagramErrorLabel);
  assert.equal(page.status.textContent,diagramErrorLabel);
  assert.equal(page.document.activeElement,first);
  second.click();await tick();
  assert.equal(second.disabled,false);
  assert.equal(second.attributes['aria-busy'],undefined);
  assert.equal(page.results[1].textContent,diagramErrorLabel);
  page.document.getElementById=getById;
  second.click();await tick();
  assert.equal(calls.length,1);
  assert.equal(page.results[1].hidden,false);
  assert.equal(second.hidden,true);
});

test('raw homepage Korean link points at the published locale rather than a missing anchor', () => {
  const html=read('site/index.html');
  assert.doesNotMatch(html, /href="#korean"/u);
  assert.match(html, /href="https:\/\/eun-si123\.github\.io\/teamforge-unity-collab\/ko\/" lang="ko" hreflang="ko" translate="no"/u);
});

test('homepage navigation exposes the same theme control as the reading pages', () => {
  assert.match(src, /<meta name="theme-color" content="#232629" data-teamforge-home-chrome>/u);
  const theme=read('site/theme-toggle.js');
  assert.match(theme, /const chrome = theme === 'light' \? '#f1f3f5' : '#232629';\n\s*meta\.content = chrome;/u);
  assert.match(read('site/homepage.css'), /:root:has\(> body\.site-home\) \{color-scheme:dark;background:#232629\}/u);
  assert.match(read('site/locale-picker.js'), /\.locale-picker-search:focus \{ border-color: var\(--accent\); outline: 2px solid var\(--accent\); outline-offset: -2px; \}/u);
});

test('language search placeholder uses readable quiet text in both shared themes', () => {
  const css=read('site/site-theme.css');
  assert.match(css, /\.locale-picker-search::placeholder\s*\{\s*color:var\(--quiet\);\s*opacity:1\s*\}/u);
  const luminance=hex=>hex.match(/../g).map(x=>parseInt(x,16)/255)
    .map(x=>x<=.04045?x/12.92:((x+.055)/1.055)**2.4)
    .reduce((sum,x,i)=>sum+x*[.2126,.7152,.0722][i],0);
  for (const selector of [/:root \{([^}]+)\}/u, /:root\[data-theme="light"\] \{([^}]+)\}/u]) {
    const palette=css.match(selector)[1];
    const bg=luminance(palette.match(/--bg:#([a-f0-9]{6})/u)[1]);
    const quiet=luminance(palette.match(/--quiet:#([a-f0-9]{6})/u)[1]);
    assert.ok((Math.max(bg,quiet)+.05)/(Math.min(bg,quiet)+.05)>=4.5, String(selector));
  }
});

test('hero has balanced div tags and readable light quiet text', () => {
  const html=readFileSync(new URL('./index.html',import.meta.url),'utf8').split('<header id="top"')[1].split('</header>')[0];
  let depth=0;
  for (const tag of html.match(/<\/?div\b[^>]*>/g)) {
    depth+=tag.startsWith('</')?-1:1;
    assert.ok(depth>=0);
  }
  assert.equal(depth,0);
  const css=readFileSync(new URL('./homepage.css',import.meta.url),'utf8');
  assert.doesNotMatch(css,/animation:[^;]*stage-light/);
  const quiet=css.match(/\[data-theme="light"\] \.site-home \{[^}]*--quiet:#([a-f0-9]{6})/)[1];
  const luminance=hex=>hex.match(/../g).map(x=>parseInt(x,16)/255).map(x=>x<=.04045?x/12.92:((x+.055)/1.055)**2.4).reduce((sum,x,i)=>sum+x*[.2126,.7152,.0722][i],0);
  for(const bg of ['f1f3f5','e7ebee','fafbfc','eceff2','e1e6ea']) {
    assert.ok((luminance(bg)+.05)/(luminance(quiet)+.05)>=4.5,bg);
  }
});

test('a failed repaint does not hold back the next diagram or move keyboard focus', async () => {
  const attempts=[];
  let failFirst=true;
  const mermaid={
    initialize(config){this.theme=config.theme;},
    async render(_id,source){
      attempts.push([source,this.theme]);
      if(failFirst && source==='First' && this.theme==='neutral') throw Error('fixture repaint failed');
      return {svg:`<svg data-theme="${this.theme}"></svg>`};
    }
  };
  const page=await loadDiagramPage({sources:['First','Second'],mermaid});
  const [first,second]=page.results;
  page.buttons[0].click();page.buttons[1].click();await tick();
  first.focus();
  const setTheme=async theme=>{
    page.document.documentElement.dataset.theme=theme;page.fire();await tick();
  };
  await setTheme('light');
  assert.equal(first.innerHTML,'<svg data-theme="dark"></svg>');
  assert.equal(second.innerHTML,'<svg data-theme="neutral"></svg>');
  assert.equal(page.document.activeElement,first);
  assert.ok(page.buttons.every(button=>!button.disabled && !('aria-busy' in button.attributes)));
  await setTheme('light');
  assert.deepEqual(attempts,[['First','dark'],['Second','dark'],['First','neutral'],['Second','neutral']]);
  await setTheme('dark');
  failFirst=false;
  await setTheme('light');
  assert.equal(first.innerHTML,'<svg data-theme="neutral"></svg>');
  assert.equal(second.innerHTML,'<svg data-theme="neutral"></svg>');
  assert.equal(page.document.activeElement,first);
});
