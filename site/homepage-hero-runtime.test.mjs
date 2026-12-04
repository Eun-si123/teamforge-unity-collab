import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {runInNewContext} from 'node:vm';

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
