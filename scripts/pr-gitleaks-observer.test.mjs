import test from 'node:test';
import assert from 'node:assert/strict';
import { observe, policy } from './pr-gitleaks-observer.mjs';

const baseSha = 'a'.repeat(40), headSha = 'b'.repeat(40);
const repo = {id: policy.repoId, full_name: policy.repository};
const base = {repo, ref: 'main', sha: baseSha};
const head = {repo, ref: 'topic', sha: headSha};
const pr = {number: 12, state: 'open', base, head};
const event = {action: 'completed', repository: repo, workflow_run: {
  status: 'completed', event: 'pull_request', repository: repo, workflow_id: policy.workflowId,
  path: policy.workflowPath, head_sha: headSha, head_repository: repo, pull_requests: [{number: 12, base, head}],
}};
function fixture({scanResult = 'pass', reads = [], input = event, scanReject = false} = {}) {
  const calls = [];
  const fetchImpl = async (url, options) => {
    assert.equal(options.redirect, 'error');
    assert.equal(options.headers.authorization, undefined);
    assert.match(url, /^https:\/\/api\.github\.com\/repos\/Eun-si123\/teamforge-unity-collab\/(pulls\/12|branches\/main)$/u);
    calls.push(url.split('/').slice(-2).join('/'));
    const next = reads.shift();
    return next instanceof Response ? next : Response.json(next ??
      (url.endsWith('/main') ? {commit: {sha: baseSha}} : pr));
  };
  const scan = async target => {
    assert.deepEqual(target, {ok: true, number: 12, baseSha, headSha});
    calls.push('scan');
    if (scanReject) throw Error('scanner unavailable');
    return scanResult;
  };
  return {calls, result: observe(input, {fetchImpl, scan})};
}

for (const status of ['pass', 'findings']) test(status + ' requires 2 fixed public reads before and after scan', async () => {
  const {calls, result} = fixture({scanResult: status});
  assert.deepEqual(await result, {status, number: 12, baseSha, headSha});
  assert.deepEqual(calls, ['pulls/12', 'branches/main', 'scan', 'pulls/12', 'branches/main']);
});
for (const [name, mutate] of Object.entries({
  'wrong workflow': e => { e.workflow_run.workflow_id++; },
  'wrong path': e => { e.workflow_run.path += '.old'; },
  'wrong event': e => { e.workflow_run.event = 'push'; },
  'wrong repo': e => { e.repository.id++; },
  'not completed': e => { e.workflow_run.status = 'in_progress'; },
  'no linked base': e => { e.workflow_run.pull_requests = []; },
  'ambiguous links': e => { e.workflow_run.pull_requests.push(e.workflow_run.pull_requests[0]); },
  'non-integer number': e => { e.workflow_run.pull_requests[0].number = 1.5; },
  'nonmatching embedded head': e => { e.workflow_run.pull_requests[0].head.sha = baseSha; },
})) test(name + ' never fetches or scans', async () => {
  const input = structuredClone(event);
  mutate(input);
  const {calls, result} = fixture({input});
  assert.equal((await result).status, 'not-scanned');
  assert.deepEqual(calls, []);
});
for (const [name, reads] of Object.entries({
  'base moved before scan': [pr, {commit: {sha: headSha}}],
  'head moved before scan': [{...pr, head: {...head, sha: baseSha}}, {commit: {sha: baseSha}}],
  'closed before scan': [{...pr, state: 'closed'}, {commit: {sha: baseSha}}],
  'API full': [new Response('', {status: 403}), {commit: {sha: baseSha}}],
  'oversized metadata': [new Response('x'.repeat(512 * 1024 + 1)), {commit: {sha: baseSha}}],
})) test(name + ' rejects without scan', async () => {
  const {calls, result} = fixture({reads});
  assert.equal((await result).status, 'not-scanned');
  assert.equal(calls.includes('scan'), false);
});
for (const [name, reads] of Object.entries({
  'base moved after scan':[pr, {commit: {sha: baseSha}}, pr, {commit: {sha: headSha}}],
  'head moved after scan':[pr, {commit: {sha: baseSha}}, {...pr, head: {...head, sha: baseSha}}, {commit: {sha: baseSha}}],
  'unable to reconfirm': [pr, {commit: {sha: baseSha}}, new Response('', {status: 503}), {commit: {sha: baseSha}}],
})) test(name + ' invalidates even findings', async () => {
  const {calls, result} = fixture({scanResult: 'findings', reads});
  assert.equal((await result).status, 'not-scanned');
  assert.equal(calls.includes('scan'), true);
});
test('scanner failure never reports pass', async () => {
  const {result} = fixture({scanReject:true});
  assert.deepEqual(await result, {status:'not-scanned', reason:'scanner-unavailable-or-incomplete'});
});

test('scanner rejects a nonpinned executable before Git or binary launch', async () => {
  const {scanRepository} = await import('./pr-gitleaks-observer.mjs');
  const {mkdtemp, writeFile, rm} = await import('node:fs/promises');
  const {tmpdir} = await import('node:os');
  const {join} = await import('node:path');
  const dir = await mkdtemp(join(tmpdir(), 'teamforge-pin-test-'));
  try {
    const p = join(dir,'gitleaks');
    await writeFile(p,'not the pinned scanner');
    await assert.rejects(scanRepository({number: 12, headSha, baseSha}, p), /untrusted-scanner/u);
  } finally { await rm(dir,{recursive:true,force:true}); }
});

test('trusted observer, selection logic and workflow are pinned together', async () => {
  const {readFile} = await import('node:fs/promises');
  const {assertReviewedGitleaksWorkflow} = await import('./validate-workflows.mjs');
  const read = path => readFile(new URL(path, import.meta.url), 'utf8');
  const [workflow, observer, target] = await Promise.all([
    read('../.github/workflows/gitleaks.yml'),
    read('./pr-gitleaks-observer.mjs'),
    read('./pr-gitleaks-target.mjs'),
  ]);
  assert.doesNotThrow(() => assertReviewedGitleaksWorkflow(workflow, observer, target));
  assert.throws(() => assertReviewedGitleaksWorkflow(workflow,
    observer.replace("baseRef + ':.gitleaksignore'", "headRef + ':.gitleaksignore'"), target), /security review/u);
  assert.throws(() => assertReviewedGitleaksWorkflow(workflow, observer,
    target.replace('r.workflow_id !== policy.workflowId', 'false')), /security review/u);
});
