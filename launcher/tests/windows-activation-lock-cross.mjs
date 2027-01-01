// Run inside the existing real Windows Node/Core cross-runtime test command.
// All paths are fixed beneath one parent-created disposable fixture directory.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {mkdir, readFile, writeFile, lstat, rm, stat} from 'node:fs/promises';
import path from 'node:path';
import {createInterface} from 'node:readline';
import {fileURLToPath} from 'node:url';
import {withProcessBoundLock} from './process-bound-lock.mjs';

const options = {busyCode: 'activation_busy', busyMessage: 'fixture busy'};
function deadline(promise, label, milliseconds = 10000) {
  let timer;
  return Promise.race([promise, new Promise((_, reject) => {
    timer = setTimeout(() => reject(new Error(`${label} timed out`)), milliseconds);
  })]).finally(() => clearTimeout(timer));
}
async function missing(file) {
  return (await lstat(file).catch(error => {
    if (error.code !== 'ENOENT') throw error;
    return null;
  })) === null;
}
if (process.platform !== 'win32') throw new Error('Native Windows file-handle fixture required');
const [root, executable, entry, mode] = process.argv.slice(2);
assert.ok(path.isAbsolute(root) && /^teamforge-activation-lock-fixture-[a-f0-9]{32}$/u.test(path.basename(root)));
const metadata = path.join(root, 'one', 'metadata');
const lock = path.join(metadata, 'activation.lock');
if (mode === '--node-holder') {
  await withProcessBoundLock(lock, async () => {
    console.log('HELD');
    await deadline(new Promise(resolve => { process.stdin.once('data', resolve); }), 'Node release', 30000);
  }, options);
} else {
  assert.equal(mode, undefined);
  assert.ok(path.isAbsolute(executable) && path.isAbsolute(entry));
  await mkdir(metadata, {recursive: true});
  const other = path.join(root, 'two', 'metadata');
  await mkdir(other, {recursive: true});
  const children = new Set();
  let checks = 0;
  const pass = label => console.log(`PASS ${++checks} ${label}`);
  function child(node = false) {
    const args = node ? [fileURLToPath(import.meta.url), root, executable, entry, '--node-holder'] :
      [...(path.basename(executable).toLowerCase() === 'dotnet.exe' || path.basename(executable) === 'dotnet' ? [entry] : []), '--activation-lock-fixture', root];
    const proc = spawn(node ? process.execPath : executable, args, {windowsHide: true, stdio: ['pipe', 'pipe', 'pipe']});
    const reader = createInterface({input: proc.stdout});
    let errors = '';
    proc.stderr.on('data', chunk => { if (errors.length < 8192) errors += chunk.toString().slice(0, 8192 - errors.length); });
    const first = new Promise((resolve, reject) => {
      reader.once('line', resolve);
      proc.once('error', reject);
      reader.once('close', () => reject(new Error('Child did not report ownership: ' + errors)));
    });
    const exited = new Promise((resolve, reject) => {proc.once('error', reject); proc.once('exit', (code, signal) => resolve({code, signal}));});
    const fixture = {proc, first, exited};
    children.add(fixture);
    // Both promises may settle before a caller reaches their next await.
    first.catch(() => {}); exited.catch(() => {});
    exited.finally(() => children.delete(fixture)).catch(() => {});
    return fixture;
  }
  const state = c => deadline(c.first, 'child ownership');
  const exit = c => deadline(c.exited, 'child exit');
  async function refused() {
    const c = child(); assert.equal(await state(c), 'REFUSED'); assert.equal((await exit(c)).code, 2);
  }
  async function release(c) {c.proc.stdin.end('release\n'); assert.equal((await exit(c)).code, 0);}
  async function kill(c) {assert.equal(c.proc.kill('SIGKILL'), true); const result = await exit(c); assert.notEqual(result.code, 0);}
  async function nodeRefuses(file) {
    let entered = false;
    await assert.rejects(withProcessBoundLock(file, async () => {entered = true;}, options),
      error => ["activation_busy", "EACCES", "EPERM", "EBUSY", "EEXIST"].includes(error?.code));
    assert.equal(entered, false, 'Node never entered its protected operation');
  }
  try {
    let cs = child(); assert.equal(await state(cs), 'HELD');
    await refused(); pass('two C# processes exclude each other');
    await nodeRefuses(lock); await refused(); pass('actual Node refuses C# owner and does not unlink its name');
    const alias = path.join(root, 'ONE', 'METADATA');
    const [one, aliased] = await Promise.all([stat(metadata, {bigint: true}), stat(alias, {bigint: true})]);
    assert.ok(one.ino !== 0n && one.ino === aliased.ino && one.dev === aliased.dev, 'case alias must identify the same native metadata directory');
    await nodeRefuses(path.join(alias, 'activation.lock')); await refused(); pass('case alias cannot escape exclusion');
    await withProcessBoundLock(path.join(other, 'activation.lock'), async () => {}, options); pass('independent metadata remains usable');
    await release(cs); assert.equal(await missing(lock), true);
    await withProcessBoundLock(lock, async () => {}, options); pass('normal C# close permits genuine Node reacquire');
    await withProcessBoundLock(lock, async () => {
      const before = await readFile(lock); assert.equal(JSON.parse(before.toString()).kind, 'teamforge-process-bound-lock');
      await refused(); assert.deepEqual(await readFile(lock), before);
    }, options); pass('C# refuses Node v2 owner without changing record');
    cs = child(); assert.equal(await state(cs), 'HELD'); await release(cs); pass('C# reacquires after normal Node release');
    const unknown = Buffer.from('legacy-unrecognized fixture marker');
    await writeFile(lock, unknown, {flag: 'wx'});
    await nodeRefuses(lock); await refused(); assert.deepEqual(await readFile(lock), unknown);
    pass('unknown non-v2 marker is preserved byte-for-byte by both');
    await rm(lock); // Only the fixture-created marker, after independent assertions.
    const node = child(true); assert.equal(await state(node), 'HELD'); await kill(node);
    const stale = await readFile(lock); assert.equal(JSON.parse(stale.toString()).kind, 'teamforge-process-bound-lock');
    await refused(); assert.deepEqual(await readFile(lock), stale);
    await withProcessBoundLock(lock, async () => {}, options); assert.equal(await missing(lock), true);
    pass('crashed Node v2 recovery remains exclusively in existing Node logic');
    cs = child(); assert.equal(await state(cs), 'HELD'); await kill(cs);
    assert.equal(await missing(lock), true, 'Windows kernel must release DeleteOnClose marker on abnormal death');
    await withProcessBoundLock(lock, async () => {}, options);
    pass('abrupt C# death releases Windows handle and actual Node can reacquire');
    assert.equal(checks, 10);
    console.log('PASS actual Windows C# and Node activation lock exclusion and crash recovery');
  } finally {
    for (const fixture of children) {
      if (fixture.proc.exitCode === null && fixture.proc.signalCode === null) fixture.proc.kill('SIGKILL');
      await exit(fixture).catch(() => {});
    }
    // Parent C# owns and cleans the unique root. No actual Project involved.
  }
}
