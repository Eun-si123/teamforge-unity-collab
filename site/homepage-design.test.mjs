import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, existsSync } from 'node:fs';
import { join } from 'node:path';
import { runInNewContext } from 'node:vm';

const read = (path) => readFileSync(join(process.cwd(), path), 'utf8');
const src = read('site/index.html');
const registry = JSON.parse(read('site/i18n/locales.json'));

test('homepage source DOM carries the demo, capture, hero stage and section anchors', () => {
  assert.match(src, /<body class="site-home">/);
  assert.match(src, /id="collabLab"/);
  assert.match(src, /id="moveButton"/);
  assert.match(src, /data-teamforge-proof-video/);
  // The forged-cube reactor, its four rings and the scrolling word ticker were
  // always hidden by CSS; the redesign removed them from the source instead of
  // shipping dead decoration.
  assert.doesNotMatch(src, /tfc-reactor/);
  assert.doesNotMatch(src, /tfc-ring/);
  assert.doesNotMatch(src, /tfc-ticker/);
  assert.doesNotMatch(src, /tfc-stage/);
  for (const id of ['top','main','demo','proof','features','workflow','contribute']) {
    assert.match(src, new RegExp('id="' + id + '"'), id);
  }
  assert.equal((src.match(/<h1/g) || []).length, 1, 'one search-intent headline');
});

test('the hero puts a live two-Editor Scene above the fold, not a still image', () => {
  // Two Editor windows share one Scene: hierarchy, viewport and the Transform
  // readout that proves both editors hold the same value.
  assert.match(src, /data-hero-stage/);
  assert.equal((src.match(/data-hero-window=/g) || []).length, 2);
  assert.equal((src.match(/data-hero-canvas=/g) || []).length, 2);
  assert.equal((src.match(/data-hero-readout=/g) || []).length, 2);
  assert.match(src, /data-tree-item="cube"/);
  assert.match(src, /data-hero-beam/);
  assert.match(src, /data-hero-rig/);
  // The visual is an illustration and must say so; it is never a video, and it
  // is never presented as a Unity capture.
  assert.match(src, />Illustration · not Unity</);
  assert.doesNotMatch(src, /<video[^>]*data-hero/);
  // Decorative window chrome stays out of the accessibility tree, while the
  // figure itself and its pause control are named.
  assert.match(src, /<figure class="hero-stage" data-hero-stage role="group" aria-label="Interactive collaboration illustration">/);
  assert.match(src, /data-hero-window="a" aria-hidden="true"/);
  assert.match(src, /data-hero-window="b" aria-hidden="true"/);
});

test('the live Scene can be paused, and its control is announced in the page language', () => {
  assert.match(src, /<button class="stage-toggle" type="button" data-hero-toggle aria-pressed="false" aria-label="Pause the scene" data-play-label="Play the scene">/);
  // Pausing must be reachable without a pointer: it is a real button, not a
  // canvas click target.
  assert.match(read('site/homepage-hero.js'), /toggle\.addEventListener\('click'/);
  assert.match(read('site/homepage-hero.js'), /setAttribute\('aria-label'/);
});

test('the hero offers a keyboard position control outside the decorative canvases', () => {
  assert.match(src, /<div class="stage-controls" data-hero-controls hidden>/);
  assert.match(src, /<input[^>]+data-hero-position[^>]+type="range"[^>]+aria-label="Cube position"/);
  const script = read('site/homepage-hero.js');
  assert.match(script, /stage\.addEventListener\('pointerdown'/);
  assert.match(script, /setPointerCapture\(event\.pointerId\)/);
  assert.match(script, /'pointercancel', 'lostpointercapture'/);
  assert.match(read('site/homepage.css'), /touch-action:pan-y/);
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

test('the install path is the hero\'s primary action, with demo and docs beside it', () => {
  const actions = src.slice(src.indexOf('<div class="actions">'), src.indexOf('</div>', src.indexOf('<div class="actions">')));
  assert.match(actions, /<a class="btn primary" href="https:\/\/eun-si123\.github\.io\/teamforge-unity-collab\/source\/">Get started<\/a>/);
  assert.match(actions, /<a class="btn" href="#demo">Try the collaboration<\/a>/);
  assert.match(actions, /<span aria-hidden="true">→<\/span>/);
  assert.ok(actions.indexOf('Get started') < actions.indexOf('Try the collaboration'));
});

test('homepage has one canonical stylesheet and one versioned hero script', () => {
  assert.match(src, /href="homepage\.css\?v=20261205-studio5"/);
  assert.match(src, /src="homepage-hero\.js\?v=20261205-studio4"/);
  assert.doesNotMatch(src, /homepage-motion\.js/);
  assert.doesNotMatch(read('site/site-theme.css'), /cinematic-home\.css/);
  assert.doesNotMatch(read('site/site-navigation.js'), /cinematic-home\.js/);
  assert.ok(!existsSync('site/cinematic-home.css'));
  assert.ok(!existsSync('site/cinematic-home.js'));
  assert.ok(!existsSync('site/homepage-motion.js'), 'the scroll-reveal script is gone');
  for (const path of ['homepage.css','homepage-hero.js']) {
    assert.ok(registry.sharedAssets.includes(path), path + ' missing from localized assets');
  }
});

test('the hero script draws, never injects markup, and respects motion preferences', () => {
  const hero = read('site/homepage-hero.js');
  assert.doesNotMatch(hero, /innerHTML|insertAdjacentHTML|outerHTML|document\.write|eval\(/);
  assert.match(hero, /getContext\('2d'\)/);
  assert.match(hero, /prefers-reduced-motion: reduce/);
  assert.match(hero, /requestAnimationFrame/);
  // No third-party runtime, no network calls, no remote assets.
  assert.doesNotMatch(hero, /https?:\/\//);
  assert.doesNotMatch(hero, /import\s*\(/);
});

test('scrolling moves one thing, the recorded capture, with CSS alone', () => {
  const css = read('site/homepage.css');
  assert.match(css, /@keyframes hero-rise/);
  assert.match(css, /@media \(prefers-reduced-motion:no-preference\) \{[\s\S]*?hero-rise \.7s var\(--ease-enter\)/);
  // No per-section reveals, in CSS or script.
  assert.doesNotMatch(css, /tfc-reveal|tfc-visible/);
  assert.doesNotMatch(read('site/homepage-hero.js'), /IntersectionObserver\([\s\S]{0,400}classList\.add\('tfc/);
  // Exactly one scroll-linked animation: the evidence capture coming forward.
  // It is progressive (view() timelines only) and off for reduced motion, and
  // it never hides the capture: transform only, no opacity.
  assert.equal((css.match(/^\s*animation-timeline:/gm) || []).length, 1);
  const approach = css.match(/@supports \(animation-timeline:view\(\)\) \{\s*@media \(prefers-reduced-motion:no-preference\) \{\s*\.site-home \.proof-frame \{[^}]*\}/);
  assert.ok(approach, 'the capture approach must be gated by support and motion preference');
  assert.match(approach[0], /animation:proof-approach linear both/);
  const frames = css.match(/@keyframes proof-approach \{[\s\S]*?\n\}/);
  assert.ok(frames);
  assert.doesNotMatch(frames[0], /opacity/);
});

test('below the fold keeps the editor vocabulary instead of becoming a document', () => {
  const css = read('site/homepage.css');
  // Demo panes are Scene views: window bar, floor grid, readout, sync mark.
  assert.match(css, /\.site-home \.fallback-pair > div \{[^}]*grid-template-areas:"name state" "scene scene" "x x"/);
  assert.match(css, /\.site-home \.fallback-scene::before \{[^}]*rotateX\(64deg\)/);
  // The cube is drawn inline: no remote image, and the drag hit area from the
  // demo runtime (::after) is left alone.
  const cube = css.match(/\.site-home \.fallback-scene \.fallback-cube \{[\s\S]*?\n\}/)[0];
  assert.match(cube, /url\("data:image\/svg\+xml,/);
  assert.doesNotMatch(css, /url\(["']?https?:/);
  assert.doesNotMatch(css, /\.fallback-cube::after/);
  assert.match(css, /\.site-home \.collab-lab\[data-dragging="true"\] \.fallback-cube \{transition:none\}/);
  // The workflow is one path; its line follows the reading direction.
  assert.match(css, /\.workflow-steps li:not\(:last-child\)::after \{[^}]*inset-inline-start:17px/);
  // The closing panel stays dark in both themes, so it sets its own foreground.
  assert.match(css, /\.site-home \.contribution \{[^}]*background:#16191d/);
  assert.match(css, /\.site-home \.contribution h2 \{color:#eef2f5/);
  assert.match(css, /\.site-home \.contribution \.btn\.primary,\s*\.site-home \.contribution \.btn\.primary:hover \{[^}]*color:#14181c/);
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

test('every new hero string is translated in every published locale', () => {
  const required = ['>Get started<','>Illustration · not Unity<','aria-label="Pause the scene"','data-play-label="Play the scene"',
    '>Drag the Cube or use the position slider.<','aria-label="Cube position"'];
  for (const locale of registry.locales.filter(loc => loc.publish !== false)) {
    if (locale.code === registry.defaultLocale) continue;
    const manifest = JSON.parse(read(locale.homepageManifest));
    const sources = new Set(manifest.replacements.map(rule => rule.source));
    for (const anchor of required) {
      assert.ok(sources.has(anchor), `${locale.code} does not translate ${anchor}`);
    }
  }
});

test('built static pages keep styles and the hero script on root and translated pages', () => {
  const root = '.pages-site';
  if (!existsSync(join(root,'index.html'))) return;
  assert.ok(existsSync(join(root,'homepage.css')));
  assert.ok(existsSync(join(root,'homepage-hero.js')));
  for (const locale of ['en','ko','ja','de']) {
    const localRoot = registry.locales.find(entry => entry.code === locale)?.path ?? '';
    const html = read(join(root,localRoot,'index.html'));
    assert.match(html, /collabLab/);
    assert.match(html, /data-teamforge-proof-video/);
    assert.match(html, /homepage\.css/);
    assert.match(html, /homepage-hero\.js/);
    assert.match(html, /data-hero-stage/);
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
  // Two collaborator identities, and the Unity gizmo axes, are the only
  // product-meaning colours beyond the accent.
  assert.match(css, /\.site-home \.stage-window-peer \.window-presence \{background:#ffb780/);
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
  assert.match(css, /\.site-home \.stage-windows \{[^}]*grid-template-columns:minmax\(0,1fr\) 46px minmax\(0,1fr\)/);
  assert.match(css, /@media \(max-width:1000px\)/);
  assert.match(css, /@media \(max-width:760px\)/);
  assert.match(css, /@media \(max-width:420px\)/);
  assert.match(css, /prefers-reduced-motion:reduce/);
  assert.match(css, /:focus-visible/);
  // Physical side properties would break the Arabic/RTL landing page.
  assert.doesNotMatch(css, /padding-left:|padding-right:|border-left:|border-right:/);
  // Stacked windows on a phone, one column, no horizontal overflow.
  assert.match(css, /@media \(max-width:760px\) \{[\s\S]*?\.stage-windows \{grid-template-columns:minmax\(0,1fr\);gap:16px\}/);
  assert.match(css, /\.site-home \{[^}]*overflow-x:clip/);
});

test('display type is self-hosted, licensed and scoped to the scripts it covers', () => {
  const css = read('site/homepage.css');
  const faces = css.match(/@font-face \{[^}]*\}/g) || [];
  assert.equal(faces.length, 3);
  for (const face of faces) {
    assert.match(face, /font-family:"Archivo"/);
    assert.match(face, /font-display:swap/);
    assert.match(face, /unicode-range:U\+/);
    const file = face.match(/url\("(assets\/fonts\/archivo-[a-z-]+\.woff2)"\)/)[1];
    assert.ok(existsSync(join('site', file)), file);
  }
  // No font CDN: the page makes no third-party request for its type.
  assert.doesNotMatch(css, /fonts\.googleapis|fonts\.gstatic|@import/);
  assert.match(read('site/assets/fonts/OFL.txt'), /SIL OPEN FONT LICENSE Version 1\.1/);
  assert.match(css, /--display:"Archivo",var\(--sans\)/);
  assert.match(css, /\.site-home \.brand \{[^}]*font:720 18px\/1 "Archivo",var\(--sans\)/);
  // A headline never mixes Archivo Latin with a system-face script.
  for (const lang of ['ko','ja','zh','ru','uk','ar']) assert.match(css, new RegExp(':lang\\(' + lang + '\\)'));
  assert.match(css, /:lang\(ar\)\) \{--display:var\(--sans\)\}/);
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
  assert.match(css, /\.brand::before \{[^}]*clip-path:polygon/);
});

test('the recorded capture gets the full column and the demo card is plain', () => {
  const css = read('site/homepage.css');
  assert.match(css, /The capture is the product's own evidence/);
  assert.match(css, /\.site-home \.proof-layout \{[^}]*grid-template-columns:minmax\(0,1fr\)/);
  assert.match(css, /\.site-home \.proof-frame \{[^}]*border:1px solid var\(--line-2\)/);
  assert.match(css, /\.site-home \.collab-lab \{[^}]*box-shadow:none/);
  assert.match(css, /@media \(max-width:1000px\) \(?[\s\S]*?proof-layout \.section-title \{grid-template-columns:1fr/);
});

test('landing release CSS/JS URL versions match the reviewed locale source pin', () => {
  assert.match(src, /homepage\.css\?v=20261205-studio5/);
  assert.match(src, /homepage-hero\.js\?v=20261205-studio4/);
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
  for (const label of ['01 / Interactive illustration','02 / Actual Unity capture','03 / Selected workflows','04 / Between commits']) {
    assert.ok(src.includes('>' + label + '<'), label);
  }
});

test('mobile keeps the reading column and drops decorative density', () => {
  const css = read('site/homepage.css');
  assert.match(css, /@media \(max-width:760px\) \{[\s\S]*?header\.hero h1 \{font-size:clamp\(30px,8\.4vw,37px\)/);
  assert.match(css, /@media \(max-width:760px\) \{[\s\S]*?\.capabilities > div \{grid-template-columns:1fr/);
  assert.match(css, /@media \(max-width:420px\)/);
  assert.doesNotMatch(css, /min-height:860px|min-height:980px/);
});

test('dark demo defines its foreground and no-JS light docs preserve highlight contrast', () => {
  const home=read('site/homepage.css');
  const demo=home.match(/\.site-home \.collab-lab\.v4\s*\{([^}]+)\}/)?.[1];
  assert.ok(demo);
  assert.match(demo,/\bcolor:var\(--text\)/);
  assert.match(demo,/color-scheme:dark/);
  const reading=read('site/reading-design.css');
  assert.match(reading,/@media\(prefers-color-scheme:light\)\s*\{\s*:root:not\(\[data-theme\]\) \.site-reading\.doc-test-lab\s*\{--reading-highlight:#006a6c\}/);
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
  assert.match(theme, /document\.querySelector\('meta\[name="theme-color"\]\[data-teamforge-home-chrome\]'\)/u);
  assert.match(read('site/homepage.css'), /:root:has\(> body\.site-home\) \{color-scheme:dark;background:#232629\}/u);
  assert.match(read('site/locale-picker.js'), /\.locale-picker-search:focus \{ border-color: var\(--accent\); outline: 2px solid var\(--accent\); outline-offset: -2px; \}/u);
});

// Runtime regression checks: run the actual scene against a deterministic Canvas/DOM fixture.
const source = readFileSync(new URL('./homepage-hero.js', import.meta.url), 'utf8');

function fixture() {
  const events = new Map(), stageEvents = new Map(), attrs = new Map([['aria-label','Pause the scene']]);
  const frames = new Map(), glyphs = {a: [], b: []}, readouts = {a:{textContent:'0.00'},b:{textContent:'0.00'}};
  let next = 0, intersection;
  const reduced = {matches:false, addEventListener(_,fn){events.set('reduced',fn);}};
  const gradient = {addColorStop(){}};
  function canvas(key) {
    const ctx = new Proxy({}, {get(target, prop) {
      if (prop in target) return target[prop];
      if (prop === 'measureText') return () => ({width:10});
      if (prop === 'createLinearGradient' || prop === 'createRadialGradient') return () => gradient;
      if (prop === 'fillText') return text => glyphs[key]?.push(text);
      return () => {};
    }});
    return {clientWidth:320,clientHeight:200,width:320,height:200,style:{},getContext:()=>ctx,
      getBoundingClientRect:()=>({left:key==='b'?350:0,top:0,width:320,height:200})};
  }
  const toggle = {dataset:{playLabel:'Play the scene'},getAttribute:k=>attrs.get(k),
    setAttribute:(k,v)=>attrs.set(k,v),addEventListener:(k,fn)=>stageEvents.set(k,fn)};
  const rig = {style:{setProperty(){}},getBoundingClientRect:()=>({left:0,top:0,width:670,height:220})};
  const elements = {'[data-hero-rig]':rig,'[data-hero-beam]':canvas('beam'),'[data-hero-toggle]':toggle,
    '[data-hero-canvas="a"]':canvas('a'),'[data-hero-canvas="b"]':canvas('b')};
  for (const key of ['a','b']) elements['[data-hero-readout="'+key+'"]']={dataset:{},querySelector:()=>readouts[key]};
  const stage = {querySelector:k=>elements[k],querySelectorAll:()=>[],addEventListener:(k,fn)=>stageEvents.set(k,fn)};
  const document = {readyState:'complete',hidden:false,querySelector:()=>stage,
    createElement:()=>canvas('backdrop'),addEventListener:(k,fn)=>events.set(k,fn)};
  class IntersectionObserver {
    constructor(fn){intersection=fn;}
    observe(){}
  }
  const window = {devicePixelRatio:1,matchMedia:q=>q.includes('reduced-motion')?reduced:{matches:false},
    IntersectionObserver, requestAnimationFrame:fn=>{frames.set(++next,fn);return next;},
    cancelAnimationFrame:id=>frames.delete(id),setTimeout:()=>1,clearTimeout(){},addEventListener:(k,fn)=>events.set(k,fn)};
  runInNewContext(source,{window,document,IntersectionObserver});
  const api = window.__teamforgeStage;
  return {api,glyphs,readouts,attrs,frames,document,reduced,events,stageEvents,
    intersect:visible=>intersection([{isIntersecting:visible}]),
    seek(t){glyphs.a.length=0;glyphs.b.length=0;api.seek(t);}};
}

test('blocked peer draws refusal glyph and later peer drag draws B cursor', () => {
  const f=fixture();
  f.seek(7.5);
  assert.ok(f.glyphs.b.includes('⊘'));
  f.seek(12);
  assert.ok(f.glyphs.b.includes('B'));
  assert.ok(!f.glyphs.b.includes('⊘'));
});

test('both receivers lag, including the end of each drag, and converge', () => {
  const f=fixture();
  f.seek(4);
  assert.ok(Number(f.readouts.a.textContent)>Number(f.readouts.b.textContent));
  f.seek(5.6);
  assert.ok(Number(f.readouts.a.textContent)>Number(f.readouts.b.textContent));
  f.seek(5.73);
  assert.equal(f.readouts.a.textContent,f.readouts.b.textContent);
  f.seek(12);
  assert.ok(Number(f.readouts.a.textContent)>Number(f.readouts.b.textContent));
  f.seek(13.4);
  assert.ok(Number(f.readouts.a.textContent)>Number(f.readouts.b.textContent));
  f.seek(13.53);
  assert.equal(f.readouts.a.textContent,f.readouts.b.textContent);
  f.seek(2.365);
  assert.ok(Math.abs(f.api.frames().packets[0].p-0.5)<1e-8);
});

test('pause, hidden tab, offscreen and reduced motion do not schedule scene frames', () => {
  const f=fixture();
  assert.equal(f.frames.size,1);
  f.stageEvents.get('click')();
  assert.equal(f.frames.size,0);
  assert.equal(f.attrs.get('aria-label'),'Play the scene');
  f.intersect(false);f.intersect(true);
  assert.equal(f.frames.size,0);
  f.api.play();
  assert.equal(f.attrs.get('aria-pressed'),'false');
  assert.equal(f.frames.size,1);
  f.intersect(false);
  assert.equal(f.frames.size,0);
  f.intersect(true);
  assert.equal(f.frames.size,1);
  f.document.hidden=true;f.events.get('visibilitychange')();
  assert.equal(f.frames.size,0);
  f.document.hidden=false;f.events.get('visibilitychange')();
  assert.equal(f.frames.size,1);
  f.reduced.matches=true;f.events.get('reduced')();
  assert.equal(f.frames.size,0);
  f.reduced.matches=false;f.events.get('reduced')();
  assert.equal(f.frames.size,1);
});

test('hero has balanced div tags, static halo and readable light quiet text', () => {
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
