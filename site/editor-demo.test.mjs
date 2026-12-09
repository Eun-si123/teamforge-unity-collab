import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
// Exercise the existing illustration model without requiring a GPU or a DOM.
const source = readFileSync(new URL('./editor-demo-v4.js', import.meta.url), 'utf8');
const modelSource = source.slice(source.indexOf('const stripCount ='), source.indexOf('    const restoreLabFocus'));
const SharedScene = vm.runInNewContext(`${modelSource}; SharedScene`, { structuredClone });
test('ownership blocks peer transform/rename/delete and unlock restores editing', () => {
  const model = new SharedScene();
  assert.equal(model.toggleLock('cube', 'a'), true);
  const transform = {position:[2,.5,0],rotation:[0,24,0],scale:[1,1,1]};
  assert.equal(model.setTransform('cube', transform, 'b'), false);
  assert.equal(model.rename('cube', 'Peer edit', 'b'), false);
  assert.equal(model.remove('cube', 'b'), false);
  assert.equal(model.toggleLock('cube', 'b'), false);
  assert.equal(model.records.get('cube').position[0], 0);
  assert.equal(model.setTransform('cube', transform, 'a'), true);
  assert.equal(model.toggleLock('cube', 'a'), true);
  assert.equal(model.setTransform('cube', {...transform,position:[3,.5,0]}, 'b'), true);
  assert.equal(model.records.get('cube').position[0], 3);
});
test('reset restores deleted Cube, clears ownership and removes created objects', () => {
  const model = new SharedScene();
  model.remove('cube','a');model.create('sphere','b');model.toggleLock('camera','a');model.reset();
  assert.equal(model.records.size,3);
  assert.equal(model.records.get('cube').position[0],0);
  assert.equal(model.records.get('camera').lockedBy,null);
});

function lightweightDemo(load = async () => ({})) {
  const sheets = [];
  class Element {
    constructor() { this.handlers = {}; this.attributes = {}; this.dataset = {}; this.style = {setProperty(){}}; this.parentElement = {clientWidth:120,removeAttribute(){}}; }
    addEventListener(type, callback) { this.handlers[type] = callback; }
    setAttribute(key,value) { this.attributes[key] = value; }
    removeAttribute(key) { delete this.attributes[key]; }
    before() {}
    remove() { const index = sheets.indexOf(this); if (index !== -1) sheets.splice(index, 1); }
    focus() { document.activeElement = this; }
    setPointerCapture(id) { this.capture = id; }
    hasPointerCapture(id) { return this.capture === id; }
    releasePointerCapture() { this.capture = null; }
    fire(type, overrides = {}) { return this.handlers[type]?.({isPrimary:true,button:0,pointerId:1,clientX:0,preventDefault(){},...overrides}); }
  }
  const cubes = [new Element(), new Element()];
  const outputs = [new Element(), new Element()];
  const elements = Object.fromEntries(['collabLab','fallback-status','lockButton','moveButton','peerMoveButton','resetButton','loadDemo'].map(id=>[id,new Element()]));
  elements.collabLab.querySelectorAll = selector => selector === '.fallback-cube' ? cubes : outputs;
  elements.collabLab.querySelector = () => new Element();
  const body = new Element();
  const document = {body, activeElement:body, currentScript:{src:'https://example.test/demo.js'},
    getElementById:id=>elements[id], createElement:()=>new Element(), head:{append:sheet=>sheets.push(sheet)}};
  const code = readFileSync(new URL('./editor-demo-v2.js', import.meta.url),'utf8').replace("import(new URL('editor-demo-localize.js', assetBase)).catch(() => {});",'');
  // Substitute only the module-loading boundary, retaining the actual click
  // handler, link events and cleanup logic.
  vm.runInNewContext(code.replaceAll("await import(", "await load("), {
    URL, load, setTimeout, clearTimeout, document
  });
  return {cubes, outputs, elements, sheets, document};
}
test('lightweight pointer drag mirrors both directions and refuses locked peer edits', () => {
  const {cubes,outputs,elements} = lightweightDemo();
  cubes[0].fire('pointerdown');cubes[0].fire('pointermove',{clientX:36});cubes[0].fire('pointerup');
  assert.deepEqual(outputs.map(x=>x.textContent),['2.00','2.00']);
  elements.lockButton.fire('click');
  cubes[1].fire('pointerdown');cubes[1].fire('pointermove',{clientX:72});
  assert.equal(outputs[0].textContent,'2.00');
  assert.match(elements['fallback-status'].textContent,/cannot edit/);
  elements.lockButton.fire('click');
  cubes[1].fire('pointerdown');cubes[1].fire('pointermove',{clientX:-18});cubes[1].fire('pointercancel');
  assert.deepEqual(outputs.map(x=>x.textContent),['1.00','1.00']);
  cubes[1].fire('pointermove',{clientX:36});
  assert.equal(outputs[0].textContent,'1.00');
});
test('lightweight reset cancels capture; keyboard is bounded and respects ownership', () => {
  const {cubes,outputs,elements} = lightweightDemo();
  cubes[0].fire('pointerdown');elements.resetButton.fire('click');
  cubes[0].fire('pointermove',{clientX:72});assert.equal(outputs[0].textContent,'0.00');
  assert.equal(cubes[0].capture,null);
  cubes[1].fire('keydown',{key:'End'});assert.equal(outputs[0].textContent,'4.00');
  cubes[1].fire('keydown',{key:'ArrowRight'});assert.equal(outputs[0].textContent,'4.00');
  elements.lockButton.fire('click');cubes[1].fire('keydown',{key:'Home'});
  assert.equal(outputs[0].textContent,'4.00');
  cubes[0].fire('keydown',{key:'Home'});assert.equal(outputs[0].textContent,'0.00');
});

test('lightweight slider supports Up and Down and leaves modified shortcuts alone', () => {
  const {cubes, outputs, elements} = lightweightDemo();
  let consumed = 0;
  const key = (cube, name, extras = {}) => cube.fire('keydown', {
    key: name, preventDefault() { consumed++; }, ...extras
  });
  key(cubes[0], 'ArrowUp');
  assert.deepEqual(outputs.map(output => output.textContent), ['0.25', '0.25']);
  assert.deepEqual(cubes.map(cube => cube.attributes['aria-valuenow']), ['0.25', '0.25']);
  for (const modifiers of [{ctrlKey: true}, {metaKey: true}, {altKey: true},
    {shiftKey: true}, {isComposing: true}, {defaultPrevented: true}]) {
    key(cubes[0], 'Home', modifiers);
  }
  assert.equal(consumed, 1);
  assert.deepEqual(outputs.map(output => output.textContent), ['0.25', '0.25']);
  key(cubes[1], 'ArrowDown');
  assert.deepEqual(outputs.map(output => output.textContent), ['0.00', '0.00']);
  elements.lockButton.fire('click');
  key(cubes[1], 'ArrowUp');
  assert.deepEqual(outputs.map(output => output.textContent), ['0.00', '0.00']);
  assert.match(elements['fallback-status'].textContent, /cannot edit/);
  assert.equal(consumed, 3);
});

test('3D enhancement waits for CSS, ignores duplicate activation and retries failed stylesheet', async () => {
  const modules=[];
  const {elements, sheets, outputs}=lightweightDemo(async url=>{modules.push(url.pathname);return {startEditorDemo:async()=>true};});
  const start=elements.loadDemo;
  const pending=start.fire('click');
  await new Promise(resolve=>setImmediate(resolve));
  assert.equal(sheets.length,1);
  assert.equal(modules.filter(x=>x.endsWith('editor-demo-v4.js')).length,0);
  assert.equal(start.attributes['aria-busy'],'true');
  await start.fire('click');
  assert.equal(sheets.length,1);
  sheets[0].fire('error');
  await pending;
  assert.equal(sheets.length,0);
  assert.equal(start.disabled,false);
  assert.equal(start.attributes['aria-busy'],undefined);
  elements.moveButton.fire('click');
  assert.deepEqual(outputs.map(x=>x.textContent),['1.00','1.00']);
  const retry=start.fire('click');
  await new Promise(resolve=>setImmediate(resolve));
  assert.equal(sheets.length,1);
  sheets[0].fire('load');
  await retry;
  assert.equal(modules.filter(x=>x.endsWith('editor-demo-v4.js')).length,1);
  assert.equal(sheets.length,1);
  assert.equal(start.attributes['aria-busy'],undefined);
});

test('3D module load failure removes enhancement sheet and leaves fallback usable', async () => {
  const {elements,sheets,outputs}=lightweightDemo(async url=>{
    if(url.pathname.endsWith('editor-demo-v4.js'))throw Error('fixture module unavailable');
    return {};
  });
  const pending=elements.loadDemo.fire('click');
  await new Promise(resolve=>setImmediate(resolve));
  assert.equal(sheets.length,1);
  sheets[0].fire('load');
  await pending;
  assert.equal(sheets.length,0);
  assert.equal(elements.loadDemo.disabled,false);
  assert.equal(elements.loadDemo.attributes['aria-busy'],undefined);
  elements.peerMoveButton.fire('click');
  assert.deepEqual(outputs.map(x=>x.textContent),['1.00','1.00']);
});

test('3D launch hands off keyboard focus and keeps intervening navigation on failure', async () => {
  const focusRequests = [];
  const {elements,sheets,document} = lightweightDemo(async () => ({
    startEditorDemo: async ({restoreLaunchFocus}) => { focusRequests.push(restoreLaunchFocus); return false; }
  }));
  const start = elements.loadDemo;

  start.focus();
  const pending = start.fire('click');
  document.activeElement = document.body; // The browser blurs the disabled button.
  await new Promise(resolve=>setImmediate(resolve));
  sheets[0].fire('load');
  await pending;
  assert.deepEqual(focusRequests, [true]);
  assert.equal(document.activeElement, start);

  const retry = start.fire('click');
  elements.moveButton.focus();
  await new Promise(resolve=>setImmediate(resolve));
  sheets[0].fire('error');
  await retry;
  assert.equal(document.activeElement, elements.moveButton);
});

test('failed 3D initialization keeps the fallback usable and the cached module can retry', async () => {
  let attempts=0;
  const cachedModule={startEditorDemo:async()=>++attempts===2};
  const {elements,sheets,outputs}=lightweightDemo(async url=>
    url.pathname.endsWith('editor-demo-v4.js')?cachedModule:{});
  const start=elements.loadDemo;
  for(let call=1;call<=2;call++){
    const pending=start.fire('click');
    await new Promise(resolve=>setImmediate(resolve));
    assert.equal(sheets.length,1);
    assert.equal(start.attributes['aria-busy'],'true');
    sheets[0].fire('load');
    await pending;
    assert.equal(attempts,call);
    assert.equal(sheets.length,call===1?0:1);
    assert.equal(start.disabled,call===2);
    assert.equal(start.attributes['aria-busy'],undefined);
    if(call===1){
      elements.peerMoveButton.fire('click');
      assert.deepEqual(outputs.map(x=>x.textContent),['1.00','1.00']);
    }
  }
});

test('3D initializer reports unavailable WebGL without replacing the lightweight DOM', async () => {
  const {startEditorDemo}=await import('./editor-demo-v4.js');
  const lab={};
  const originalDocument=globalThis.document;
  let probes=0;
  globalThis.document={
    getElementById:id=>id==='collabLab'?lab:{},
    createElement:tag=>{
      assert.equal(tag,'canvas');
      return {getContext:kind=>{assert.equal(kind,'webgl2');probes++;return null;}};
    }
  };
  try {
    assert.equal(await startEditorDemo(),false);
    assert.equal(await startEditorDemo(),false);
    assert.equal(probes,2);
  } finally {
    if(originalDocument===undefined) delete globalThis.document;
    else globalThis.document=originalDocument;
  }
});

test('soft Inspector refresh mirrors identity fields while preserving an editable draft', () => {
  const model=new SharedScene();
  const document={activeElement:null};
  const methods=source.slice(source.indexOf('      renderInspector(soft=false)'),source.indexOf('      fillTransformInputs()'));
  const Editor=vm.runInNewContext(`class Editor {${methods}}; Editor`,{model,document});
  const create=id=>{
    const name={value:'Cube'},active={checked:true};
    const editor=new Editor();
    Object.assign(editor,{id,selectedId:'cube',inspector:{dataset:{objectId:'cube'},querySelector:s=>s==='[data-name]'?name:active},
      fillTransformInputs(){},updateInspectorDisabled(){}});
    return {editor,name,active};
  };
  const a=create('a'),b=create('b');
  model.subscribe(()=>{a.editor.renderInspector(true);b.editor.renderInspector(true);});
  model.rename('cube','Changed A','a');model.setActive('cube',false,'a');
  assert.equal(b.name.value,'Changed A');assert.equal(b.active.checked,false);
  model.rename('cube','Changed B','b');model.setActive('cube',true,'b');
  assert.equal(a.name.value,'Changed B');assert.equal(a.active.checked,true);
  document.activeElement=b.name;b.name.value='unfinished draft';
  model.rename('cube','Remote update','a');
  assert.equal(b.name.value,'unfinished draft');
  model.toggleLock('cube','a');
  assert.equal(b.name.value,'Remote update');
  assert.equal(model.rename('cube','blocked','b'),false);
  document.activeElement=null;model.toggleLock('cube','a');
  model.rename('cube','Unlocked','b');assert.equal(a.name.value,'Unlocked');
});

test('quick Cube move wraps in the lightweight demo range without altering manual transforms', () => {
  const model=new SharedScene();
  for(const [x,expected] of [[-4,2],[-2,4],[-1,0],[0,1],[4,0],[4.8,0],[-0.2,0],[20,1]]){
    const r=model.records.get('cube');
    model.setTransform('cube',{position:[x,2,3],rotation:[4,5,6],scale:[1,2,3]},'a');
    assert.equal(r.position[0],x);
    assert.equal(model.moveCubeStep('a'),true);
    assert.deepEqual(Array.from(r.position),[expected,2,3]);
    assert.deepEqual(Array.from(r.rotation),[4,5,6]);
    assert.deepEqual(Array.from(r.scale),[1,2,3]);
  }
  model.toggleLock('cube','a');assert.equal(model.moveCubeStep('b'),false);
  model.remove('cube','a');assert.equal(model.moveCubeStep('a'),false);
});

test('scene keyboard commands preserve browser shortcuts and form interaction', () => {
  const action=vm.runInNewContext(`${modelSource}; demoKeyboardAction`,{structuredClone});
  const lab={},canvas={},button={},input={};
  const event=(key,target=canvas,modifiers={})=>({key,target,...modifiers});
  assert.equal(action(event('w'),lab,canvas),'move');
  assert.equal(action(event('Escape'),lab,canvas),'view');
  assert.equal(action(event('Delete'),lab,canvas),'delete');
  for(const e of [event('w',input),event('Escape',button),event('d',canvas,{ctrlKey:true}),
    event('d',canvas,{metaKey:true}),event('r',canvas,{ctrlKey:true}),event('w',canvas,{altKey:true}),
    event('e',canvas,{isComposing:true}),event('Delete',canvas,{repeat:true}),event('Backspace'),event('constructor')])
    assert.equal(action(e,lab,canvas),null);
});

test('drag announcements are coalesced until the completed gesture', () => {
  const messages=[];
  const methods=source.slice(source.indexOf('      announceTransform(name)'),source.indexOf('      configureOrbit()'));
  const Editor=vm.runInNewContext(`class Editor {${methods}}; Editor`,{site:{message:(text,syncing)=>messages.push([text,syncing])}});
  const editor=Object.assign(new Editor(),{label:'Editor A',transformDragging:true});
  for(let i=0;i<100;i++)editor.announceTransform('Cube');
  assert.equal(messages.length,0);
  editor.transformDragging=false;editor.finishTransformAnnouncement();editor.finishTransformAnnouncement();
  assert.deepEqual(messages,[['Cube Transform mirrored from Editor A',true]]);
  editor.announceTransform('Camera');assert.equal(messages.length,2);
});

test('3D hierarchy refresh preserves keyboard focus on the same surviving object', () => {
  const first = { id: 'cube', type: 'primitive', name: 'Cube' };
  const second = { id: 'camera', type: 'camera', name: 'Camera' };
  const model = { records: new Map([first, second].map(row => [row.id, row])) };
  const body = {};
  const outside = { dataset: { objectId: 'cube' } };
  const document = { activeElement: body, body };
  let rows = [];
  let selection = [];
  let focusOptions;
  const hierarchy = {
    contains: element => rows.includes(element),
    set innerHTML(markup) {
      if (rows.includes(document.activeElement)) document.activeElement = body;
      rows = Array.from(markup.matchAll(/data-object-id="([^"]+)"/g), ([, objectId]) => ({
        dataset: { objectId },
        addEventListener(type, callback) { assert.equal(type, 'click'); this.activate = callback; },
        focus(options) { focusOptions = options; document.activeElement = this; },
      }));
    },
    querySelectorAll: () => rows,
  };
  const start = source.indexOf('      renderHierarchy()');
  const end = source.indexOf('      renderInspector(', start);
  const { renderHierarchy } = vm.runInNewContext(`({ ${source.slice(start, end)} })`, {
    model, document, site: { selections: new Map() }, escapeHtml: value => value,
  });
  const view = { id: 'a', hierarchy, select(id, announced) {
    selection.push([id, announced]); this.selectedId = id; renderHierarchy.call(this);
  }};
  renderHierarchy.call(view);
  const original = rows[0];
  original.focus();
  original.activate(); // Native buttons dispatch click from Enter and Space.
  assert.deepEqual(selection, [['cube', true]]);
  assert.notEqual(document.activeElement, original);
  assert.equal(document.activeElement, rows[0]);
  assert.equal(focusOptions.preventScroll, true);

  renderHierarchy.call(view); // Remote selection / lock refresh uses this same renderer.
  assert.equal(document.activeElement, rows[0]);
  model.records.delete('cube');
  renderHierarchy.call(view);
  assert.equal(document.activeElement, body); // Never change to a different object.
  document.activeElement = outside;
  renderHierarchy.call(view);
  assert.equal(document.activeElement, outside);
});
