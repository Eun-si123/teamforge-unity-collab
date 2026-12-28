import test from 'node:test';
import assert from 'node:assert/strict';
import { observe, policy, rateLimitKind, rateLimitWaitMs, trustedToken } from './pr-gitleaks-observer.mjs';

const baseSha = 'a'.repeat(40), headSha = 'b'.repeat(40);
const repo = {id: policy.repoId, full_name: policy.repository};
const base = {repo, ref: 'main', sha: baseSha};
const head = {repo, ref: 'topic', sha: headSha};
const pr = {number: 12, state: 'open', base, head};
const event = {action: 'completed', repository: repo, workflow_run: {
  status: 'completed', event: 'pull_request', repository: repo, workflow_id: policy.workflowId,
  path: policy.workflowPath, head_sha: headSha, head_repository: repo, pull_requests: [{number: 12, base, head}],
}};
function fixture({scanResult = 'pass', reads = [], input = event, scanReject = false, token, waits = [], scanBase = baseSha} = {}) {
  const calls = [];
  const fetchImpl = async (url, options) => {
    assert.equal(options.redirect, 'manual');
    assert.equal(options.headers.authorization, token ? 'Bearer ' + token : undefined);
    assert.match(url, /^https:\/\/api\.github\.com\/repos\/Eun-si123\/teamforge-unity-collab\/(pulls\/12|branches\/main)$/u);
    calls.push(url.split('/').slice(-2).join('/'));
    const next = reads.shift();
    if (next instanceof Error) throw next;
    return next instanceof Response ? next : Response.json(next ??
      (url.endsWith('/main') ? {commit: {sha: baseSha}} : pr));
  };
  const scan = async target => {
    assert.deepEqual(target, {ok: true, number: 12, baseSha: scanBase, headSha});
    calls.push('scan');
    if (scanReject) throw Error('scanner unavailable');
    return scanResult;
  };
  return {calls, result: observe(input, {fetchImpl, scan, sleep: async ms => { waits.push(ms); }, token})};
}

test('the job token authenticates only the fixed metadata reads', async () => {
  const token = 'ghs_' + 'x'.repeat(36);
  const {calls, result} = fixture({token});
  assert.equal((await result).status, 'pass');
  assert.deepEqual(calls, ['pulls/12', 'branches/main', 'scan', 'pulls/12', 'branches/main']);
  assert.equal(trustedToken(token), token);
  const stateless = 'ghs_1234567_' + ['h'.repeat(40), 'p'.repeat(380), 's'.repeat(86)].join('.');
  assert.equal(trustedToken(stateless), stateless, 'the job token has been about 520 characters since October 2026');
  for (const unsafe of [undefined, '', 'short', 'ghs_' + 'x'.repeat(36) + '\nX-Injected: 1', 'x'.repeat(4097), 'a b'.repeat(10), 7])
    assert.equal(trustedToken(unsafe), undefined, 'anything else reads anonymously, as before');
});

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
})) test(name + ' never fetches or scans', async () => {
  const input = structuredClone(event);
  mutate(input);
  const {calls, result} = fixture({input});
  const outcome = await result;
  assert.equal(outcome.status, 'not-scanned');
  assert.match(outcome.diagnostic ?? outcome.reason, /^(not-a-trusted-ci-completion-[a-z-]+|missing-or-ambiguous-pr-link|not-a-unique-current-pr-[a-z-]+)$/u);
  assert.deepEqual(calls, []);
});

test('a refused CI completion names the check that failed, never a value', async () => {
  const cases = {
    path: e => { e.workflow_run.path += '@refs/heads/main'; },
    workflow: e => { e.workflow_run.workflow_id++; },
    'run-repository': e => { e.workflow_run.repository = {...repo, full_name: 'someone/else'}; },
    'head-repository': e => { e.workflow_run.head_repository = {id: repo.id + 1}; },
  };
  for (const [field, mutate] of Object.entries(cases)) {
    const input = structuredClone(event);
    mutate(input);
    const {calls, result} = fixture({input});
    const outcome = await result;
    assert.equal(outcome.reason, 'not-a-trusted-ci-completion');
    assert.match(outcome.diagnostic, new RegExp('-' + field + '$', 'u'));
    assert.deepEqual(calls, []);
  }
});
for (const [name, reads] of Object.entries({
  'unreadable main': [pr, {commit: {sha: 'not-a-sha'}}],
  'closed before scan': [{...pr, state: 'closed'}, {commit: {sha: baseSha}}],
  'API full': [new Response('', {status: 403}), {commit: {sha: baseSha}}],
  'oversized metadata': [new Response('x'.repeat(512 * 1024 + 1)), {commit: {sha: baseSha}}],
})) test(name + ' rejects without scan', async () => {
  const {calls, result} = fixture({reads});
  assert.equal((await result).status, 'not-scanned');
  assert.equal(calls.includes('scan'), false);
});
test('a PR branch behind main is scanned against today\'s main', async () => {
  const mainSha = 'c'.repeat(40);
  const {calls, result} = fixture({reads: [pr, {commit: {sha: mainSha}}, pr, {commit: {sha: mainSha}}], scanBase: mainSha});
  assert.deepEqual(await result, {status: 'pass', number: 12, baseSha: mainSha, headSha});
  assert.deepEqual(calls, ['pulls/12', 'branches/main', 'scan', 'pulls/12', 'branches/main']);
});

test('a run whose linked PR head moved on is superseded without any read', async () => {
  const input = structuredClone(event);
  input.workflow_run.pull_requests[0].head.sha = 'c'.repeat(40);
  const {calls, result} = fixture({input});
  assert.deepEqual(await result, {status: 'superseded', number: 12});
  assert.deepEqual(calls, []);
});

test('a PR stacked on another branch is out of scope without any read', async () => {
  const input = structuredClone(event);
  input.workflow_run.pull_requests[0].base.ref = 'agent/lower-pr';
  const {calls, result} = fixture({input});
  assert.deepEqual(await result, {status: 'out-of-scope', number: 12});
  assert.deepEqual(calls, []);
});

test('a newer push supersedes the run without a scan or a failure', async () => {
  const {calls, result} = fixture({reads: [{...pr, head: {...head, sha: 'c'.repeat(40)}}, {commit: {sha: baseSha}}]});
  assert.deepEqual(await result, {status: 'superseded', number: 12});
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
test('single transport or ordinary 503 retry must preserve successful fresh observations', async () => {
  for (const first of [new TypeError('network failure'), new Response('', {status: 503})]) {
    const {calls, result} = fixture({reads: [first, pr, {commit:{sha:baseSha}}]});
    assert.equal((await result).status, 'pass');
    assert.deepEqual(calls, ['pulls/12', 'pulls/12', 'branches/main', 'scan', 'pulls/12', 'branches/main']);
  }
});

test('transient failure once more is a sanitized no-scan', async () => {
  const {calls, result} = fixture({reads: [new TypeError('DO NOT REPORT BODY'), new Response('fixture', {status: 502})]});
  assert.deepEqual(await result, {status:'not-scanned', reason:'github-metadata-unavailable', diagnostic:'pull-request-http-502-after-retry'});
  assert.deepEqual(calls, ['pulls/12','pulls/12']);
});

for (const [name, response, diagnostic] of [
  ['primary rate-limit without a reset', new Response('',{status:403,headers:{'x-ratelimit-remaining':'0'}}),'rate-limited-403-quota'],
  ['secondary retry-after past a minute', new Response('',{status:403,headers:{'retry-after':'120'}}),'rate-limited-403-retry-after-120s'],
  ['429', new Response('',{status:429}),'rate-limited-429'],
  ['forbidden', new Response('',{status:403}),'http-403'],
  ['server retry-after', new Response('',{status:503,headers:{'retry-after':'99'}}),'http-503'],
  ['redirect', new Response('',{status:302,headers:{location:'https://example.invalid/not-read'}}),'redirect-302'],
  ['invalid JSON', new Response('PRIVATE-RESPONSE-FIXTURE'),'invalid-json'],
  ['body max', new Response('',{headers:{'content-length':'999999'}}),'missing-or-oversized-body'],
]) test(name + ' is never retried, followed or echoed', async () => {
  const {calls, result} = fixture({reads:[pr,response]});
  assert.deepEqual(await result,{status:'not-scanned',reason:'github-metadata-unavailable',diagnostic:'base-'+diagnostic});
  assert.deepEqual(calls,['pulls/12','branches/main']);
});

test('a rate limit that lifts within a minute is waited out once', async () => {
  const waits = [];
  const limited = () => new Response('',{status:403,headers:{'retry-after':'59'}});
  const {calls, result} = fixture({reads:[limited()], waits});
  assert.equal((await result).status, 'pass');
  assert.deepEqual(waits, [59000]);
  assert.deepEqual(calls, ['pulls/12','pulls/12','branches/main','scan','pulls/12','branches/main']);

  const again = [];
  const second = fixture({reads:[limited(), new Response('',{status:429,headers:{'retry-after':'1'}})], waits: again});
  assert.deepEqual(await second.result,
    {status:'not-scanned', reason:'github-metadata-unavailable', diagnostic:'pull-request-rate-limited-429-retry-after-1s-after-retry'});
  assert.deepEqual(again, [59000]);
  assert.deepEqual(second.calls, ['pulls/12','pulls/12']);
});

test('a no-scan names which rate limit GitHub reported', () => {
  const now = 1_700_000_000_000;
  const headers = values => new Headers(values);
  assert.equal(rateLimitKind(headers({}), now), '');
  assert.equal(rateLimitKind(headers({'retry-after':'45'}), now), '-retry-after-45s');
  assert.equal(rateLimitKind(headers({'retry-after':'soon <script>'}), now), '-retry-after');
  assert.equal(rateLimitKind(headers({'x-ratelimit-remaining':'0'}), now), '-quota');
  assert.equal(rateLimitKind(headers({'x-ratelimit-remaining':'0','x-ratelimit-reset':String(now / 1000 + 1500)}), now), '-quota-reset-25m');
});

test('only a short, well-formed rate limit is waited out', () => {
  const now = 1_700_000_000_000;
  const headers = values => new Headers(values);
  assert.equal(rateLimitWaitMs(headers({'retry-after':'0'}), now), 1000);
  assert.equal(rateLimitWaitMs(headers({'retry-after':'60'}), now), 60000);
  assert.equal(rateLimitWaitMs(headers({'retry-after':'61'}), now), undefined);
  assert.equal(rateLimitWaitMs(headers({'retry-after':'Wed, 21 Oct 2015 07:28:00 GMT'}), now), undefined);
  assert.equal(rateLimitWaitMs(headers({'x-ratelimit-remaining':'0','x-ratelimit-reset':String(now / 1000 + 20)}), now), 21000);
  assert.equal(rateLimitWaitMs(headers({'x-ratelimit-remaining':'0','x-ratelimit-reset':String(now / 1000 + 3600)}), now), undefined);
  assert.equal(rateLimitWaitMs(headers({'x-ratelimit-remaining':'0','x-ratelimit-reset':String(now / 1000 - 5)}), now), undefined);
  assert.equal(rateLimitWaitMs(headers({'x-ratelimit-remaining':'3','x-ratelimit-reset':String(now / 1000 + 20)}), now), undefined);
});

test('revalidation metadata failures cannot become a stale positive', async () => {
  const {calls, result}=fixture({reads:[pr,{commit:{sha:baseSha}},pr,new Response('',{status:429})]});
  assert.deepEqual(await result,{status:'not-scanned',reason:'github-revalidation-unavailable',diagnostic:'base-rate-limited-429'});
  assert.deepEqual(calls,['pulls/12','branches/main','scan','pulls/12','branches/main']);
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
    target.replace('r?.workflow_id === policy.workflowId', 'true')), /security review/u);
});
