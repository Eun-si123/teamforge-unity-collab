import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, existsSync } from 'node:fs';
import { join } from 'node:path';

const read = (path) => readFileSync(join(process.cwd(), path), 'utf8');
const src = read('site/index.html');
const registry = JSON.parse(read('site/i18n/locales.json'));

test('homepage source DOM carries the demo, capture and section anchors, with no decorative art nodes', () => {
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

test('homepage has one canonical dedicated stylesheet and progressive motion script', () => {
  assert.match(src, /href="homepage\.css\?v=20261205-forged4"/);
  assert.match(src, /src="homepage-motion\.js\?v=20261123-forged1"/);
  assert.doesNotMatch(read('site/site-theme.css'), /cinematic-home\.css/);
  assert.doesNotMatch(read('site/site-navigation.js'), /cinematic-home\.js/);
  assert.ok(!existsSync('site/cinematic-home.css'));
  assert.ok(!existsSync('site/cinematic-home.js'));
  for (const path of ['homepage.css','homepage-motion.js']) {
    assert.ok(registry.sharedAssets.includes(path), path + ' missing from localized assets');
  }
});

test('motion script adds effects but never inserts or overwrites homepage markup', () => {
  const motion = read('site/homepage-motion.js');
  assert.doesNotMatch(motion, /innerHTML|insertAdjacentHTML|appendChild|\.prepend\(|\.after\(/);
  assert.match(motion, /prefers-reduced-motion/);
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

test('built static pages keep styles and media on root and translated pages', () => {
  const root = '.pages-site';
  if (!existsSync(join(root,'index.html'))) return;
  assert.ok(existsSync(join(root,'homepage.css')));
  assert.ok(existsSync(join(root,'homepage-motion.js')));
  for (const locale of ['en','ko','ja','de']) {
    const localRoot = registry.locales.find(entry => entry.code === locale)?.path ?? '';
    const html = read(join(root,localRoot,'index.html'));
    assert.match(html, /collabLab/);
    assert.match(html, /data-teamforge-proof-video/);
    assert.match(html, /homepage\.css/);
    assert.match(html, /homepage-motion\.js/);
  }
});


test('homepage uses a graphite editor surface with one restrained accent', () => {
  const css = read('site/homepage.css');
  // Unity-editor neutrality: mid-tone graphite, not near-black plus neon.
  assert.match(css, /--bg:#232629/);
  assert.match(css, /--accent:#9cc0e2/);
  assert.match(css, /:root:has\(> body\.site-home\) \{color-scheme:dark;background:#232629\}/);
  // Tells of generated landing pages that the redesign removed.
  assert.doesNotMatch(css, /radial-gradient\(/);
  assert.doesNotMatch(css, /linear-gradient\(/);
  assert.doesNotMatch(css, /text-transform:uppercase/);
  assert.doesNotMatch(css, /Impact/);
  assert.doesNotMatch(css, /letter-spacing:\.0[6-9]em/);
  assert.doesNotMatch(css, /box-shadow:\s*\d+px\s+\d+px\s+0/);
  assert.doesNotMatch(css, /@keyframes/);
});


test('layout keeps three readable breakpoints and honours reading preferences', () => {
  const css = read('site/homepage.css');
  assert.match(src, /<a class="preview-label"/);
  assert.match(css, /\.site-home \.hero-grid \{[^}]*grid-template-columns:minmax\(0,1\.14fr\) minmax\(0,\.86fr\)/);
  assert.match(css, /@media \(max-width:1000px\)/);
  assert.match(css, /@media \(max-width:760px\)/);
  assert.match(css, /@media \(max-width:420px\)/);
  assert.match(css, /prefers-reduced-motion:reduce/);
  assert.match(css, /:focus-visible/);
  // Physical side properties would break the Arabic/RTL landing page.
  assert.doesNotMatch(css, /padding-left:|padding-right:|border-left:|border-right:/);
});


test('hero typography is sentence case with a clear scale, not a poster template', () => {
  const css = read('site/homepage.css');
  assert.match(css, /header\.hero h1 \{[^}]*font:600 clamp\(37px,4\.4vw,57px\)\/1\.06/);
  assert.match(css, /header\.hero h1 \{[^}]*text-transform:none/);
  assert.match(css, /header\.hero h1 \{[^}]*text-wrap:balance/);
  assert.match(css, /\.site-home h2 \{[^}]*font:620 clamp\(25px,2\.7vw,34px\)/);
  // The build pipeline rewrites this class for search copy; it must stay flat.
  assert.match(css, /header\.hero h1 \.gradient \{[^}]*-webkit-text-fill-color:currentColor/);
  assert.match(css, /\.site-home \.hero \.lead \{[^}]*font:400 16\.5px\/1\.68/);
  // Korean headlines must break at word boundaries even though the shared
  // heading rule allows anywhere-breaks for long Latin words.
  assert.match(css, /header\.hero h1:lang\(ko\) \{word-break:keep-all\}/);
  assert.match(css, /\.site-home main > section \{[^}]*border-top:1px solid var\(--line\)/);
  assert.doesNotMatch(css, /--tfc-head/);
  assert.doesNotMatch(css, /word-break:normal;text-wrap|clip-path/);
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
  assert.match(src, /homepage\.css\?v=20261205-forged4/);
  assert.match(src, /homepage-motion\.js\?v=20261123-forged1/);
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
  assert.match(css, /@media \(max-width:760px\) \{[\s\S]*?header\.hero h1 \{font-size:clamp\(31px,8\.6vw,38px\)/);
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

test('reviewed diagram controls and source fallback follow the document language', async t => {
  const english = ['Show diagram', 'Diagram source', 'Diagram 1 of 1', diagramErrorLabel];
  const cases = [
    ['ko', ['다이어그램 보기', '다이어그램 원문', '다이어그램 1 / 1',
      '다이어그램을 불러오지 못했습니다. 아래 원문을 확인하세요.']],
    ['zh-Hans', ['查看图表', '图表源代码', '图表 1/1', '无法加载图表。请查看下方源代码。']],
    ['zh-Hant', english],
    ['ar', english],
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

test('homepage fixed chrome is independent of reading-page theme preference', () => {
  assert.match(src, /<meta name="theme-color" content="#232629" data-teamforge-home-chrome>/u);
  const theme=read('site/theme-toggle.js');
  assert.match(theme, /fixedHome \? '#232629' : theme === 'light'/u);
  assert.match(theme, /fixedHome \? 'dark' : next/u);
  assert.match(read('site/homepage.css'), /:root:has\(> body\.site-home\) \{color-scheme:dark;background:#232629\}/u);
  assert.match(read('site/locale-picker.js'), /\.locale-picker-search:focus \{ border-color: var\(--accent\); outline: 2px solid var\(--accent\); outline-offset: -2px; \}/u);
});
