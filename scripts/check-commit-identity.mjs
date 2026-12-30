#!/usr/bin/env node
import { readFile } from "node:fs/promises";
// Read-only GitHub PR metadata audit. Never echo potentially private identity values.
import assert from 'node:assert/strict';

const noReply = email => /@users\.noreply\.github\.com$/i.test(email) || /^(?:noreply|support)@github\.com$/i.test(email);
const normalized = value => String(value || '').trim().toLowerCase();

export function inspectCommit(item, owner, ownerId = null, publicName = null) {
  // Profile display names can be personal data; only the public account handle is approved.
  const approvedOwnerNames = new Set([normalized(owner)].filter(Boolean));
  const isOwnerEmail = email => normalized(email) === normalized(`${ownerId}+${owner}@users.noreply.github.com`) || normalized(email) === normalized(`${owner}@users.noreply.github.com`);
  const problems = [];
  const commit = item?.commit || {};
  for (const role of ['author', 'committer']) {
    const email = normalized(commit[role]?.email);
    const linked = normalized(item?.[role]?.login);
    if (!email) {
      problems.push(role + ': missing email');
    } else if (!noReply(email) && (!linked || linked === normalized(owner))) {
      // A different, linked GitHub contributor may intentionally publish their own email.
      // An unlinked agent or the repository owner's account must use GitHub no-reply.
      problems.push(role + ': unverified or owner personal email');
    }
    if ((linked === normalized(owner) || isOwnerEmail(email)) && !approvedOwnerNames.has(normalized(commit[role]?.name))) {
      problems.push(role + ': owner display name is not the public GitHub identity');
    }
  }
  const message = String(commit.message || '');
  // Co-author and other identity trailers are not rewritten by GitHub's email privacy settings.
  for (const line of message.split(/\r?\n/)) {
    if (!/^(?:co-authored-by|signed-off-by|reviewed-by|acked-by|tested-by):/i.test(line.trim())) continue;
    const match = /<([^<>\s]+@[^<>\s]+)>\s*$/.exec(line);
    if (/^Co-authored-by:\s*Claude(?: (?:Opus|Sonnet|Haiku|Fable)(?: [0-9]+(?:\.[0-9]+){0,2})?(?: \(1M context\))?)? <noreply@anthropic\.com>$/i.test(line.trim())) continue;
    if (!match || !noReply(normalized(match[1]))) {
      problems.push('identity trailer contains a non-no-reply address');
    } else if (normalized(match[1]) === 'ai-assisted@users.noreply.github.com') {
      const agentName = line.trim().replace(/^(?:co-authored-by|signed-off-by|reviewed-by|acked-by|tested-by):\s*/i, '').replace(/\s*<[^<>]+>\s*$/, '').trim();
      if (!/(?:^|\s)Agent$/.test(agentName)) {
        problems.push('unlinked AI attribution name must end with Agent');
      }
    } else if (isOwnerEmail(match[1])) {
      const displayed = line.trim().replace(/^(?:co-authored-by|signed-off-by|reviewed-by|acked-by|tested-by):\s*/i, '').replace(/\s*<[^<>]+>\s*$/, '');
      if (!approvedOwnerNames.has(normalized(displayed))) {
        problems.push('identity trailer uses a non-public owner display name');
      }
    }
  }
  return [...new Set(problems)];
}

const shaPattern = /^[0-9a-f]{40}$/u;
const isCommitSha = value => typeof value === 'string' && shaPattern.test(value) && !/^0{40}$/u.test(value);
async function readPullRequestEvent(path, expectedNumber, eventName) {
  if (!['pull_request', 'pull_request_target'].includes(eventName)) return {};
  try {
    const payload = JSON.parse(await readFile(path, 'utf8'));
    const pr = payload?.pull_request;
    if (payload?.number !== expectedNumber || pr?.number !== expectedNumber) return {};
    return { baseSha: pr.base?.sha, headSha: pr.head?.sha };
  } catch {
    return {};
  }
}

// A PR that closes while its audit starts has nothing left to gate: a closed
// PR cannot merge, reopening it sends a new event, and merged commits are
// audited again on main (--audit-push). Returns null for that case only.
const PR_CLOSED = Symbol('PR closed');
async function readPullRequestCommits(read, api, repository, prNumber, expectedBase, expectedHead, inspect) {
  const prPath = api + '/pulls/' + prNumber;
  const verifySnapshot = (pr) => {
    if (pr?.number === prNumber && pr?.state === 'closed' &&
        pr.base?.repo?.full_name?.toLowerCase() === repository.toLowerCase()) return PR_CLOSED;
    if (pr?.number !== prNumber || pr?.state !== 'open') throw new Error('PR is no longer open or does not match the event');
    if (pr.base?.repo?.full_name?.toLowerCase() !== repository.toLowerCase()) throw new Error('PR repository mismatch');
    if (pr.base?.sha !== expectedBase || pr.head?.sha !== expectedHead) throw new Error('PR revision changed; audit a fresh event');
    if (!Number.isSafeInteger(pr.commits) || pr.commits < 1)
      throw new Error('Invalid PR commit count');
    return pr.commits;
  };
  const count = verifySnapshot(await read(prPath));
  if (count === PR_CLOSED) return null;
  await readComparison(read, api, expectedBase, expectedHead, count, inspect);
  const recount = verifySnapshot(await read(prPath));
  if (recount === PR_CLOSED) return null;
  if (recount !== count)
    throw new Error('PR commit count changed; audit a fresh event');
  return count;
}

// Immutable compare is paginated; the 250 limit applies to unpaginated
// comparisons and to /pulls/{number}/commits, not this endpoint.
async function readComparison(read, api, base, head, prCount, inspect) {
  const seen = new Set();
  let count = prCount;
  let lastSha;
  for (let page = 1; ; page++) {
    const result = await read(api + '/compare/' + base + '...' + head + '?per_page=100&page=' + page);
    if (page === 1 && prCount === null) count = result.total_commits;
    if (!Number.isSafeInteger(count) || count < 1 || result.total_commits !== count ||
        result.ahead_by !== count || result.base_commit?.sha !== base ||
        (result.head_commit && result.head_commit.sha !== head) ||
        !(result.status === 'ahead' || (prCount !== null && result.status === 'diverged')) ||
        !Array.isArray(result.commits) || result.commits.length !== Math.min(100, count - seen.size))
      throw new Error('Incomplete or inconsistent commit comparison');
    for (const item of result.commits) {
      if (!isCommitSha(item?.sha) || seen.has(item.sha))
        throw new Error('Missing or duplicate comparison commit');
      seen.add(item.sha);
      lastSha = item.sha;
      inspect(item); // Collect fixed reason codes, not raw identities; report only after verification.
    }
    if (seen.size === count) break;
  }
  if (lastSha !== head) throw new Error('Expected head missing from complete comparison');
  return count;
}

async function snapshotSelfTest() {
  const api = 'https://example.invalid/repos/owner/test';
  const repository = 'owner/test';
  const base = 'a'.repeat(40);
  const head = 'b'.repeat(40);
  const commits = Array.from({length: 100}, (_, index) => ({sha: (index + 1).toString(16).padStart(40, '0')}));
  commits.push({sha: head});
  const snapshot = {number: 1, state: 'open', base: {sha: base, repo: {full_name: repository}}, head: {sha: head}, commits: commits.length};
  const comparison = {status: 'diverged', base_commit: {sha: base}, total_commits: commits.length, ahead_by: commits.length};
  const run = async ({before = snapshot, after = snapshot, pageTwo = [commits.at(-1)], alter = {}} = {}) => {
    let snapshots = 0;
    const read = async (url) => {
      if (url === api + '/pulls/1') return snapshots++ ? after : before;
      const compare = api + '/compare/' + base + '...' + head + '?per_page=100&page=';
      if (url === compare + '1') return {...comparison, commits: commits.slice(0,100)};
      if (url === compare + '2') return {...comparison, ...alter, commits: pageTwo};
      throw new Error('Unexpected API path');
    };
    const items = [];
    const count = await readPullRequestCommits(read, api, repository, 1, base, head, item => items.push(item));
    return count === null ? null : items;
  };
  assert.deepEqual(await run(), commits);
  assert.equal(await run({before: {...snapshot, state:'closed'}}), null);
  assert.equal(await run({after: {...snapshot, state:'closed'}}), null);
  await assert.rejects(run({before: {...snapshot, state:'locked'}}), /no longer open/);
  await assert.rejects(run({before: {...snapshot, number: 2, state:'closed'}}), /no longer open/);
  await assert.rejects(run({before: {...snapshot, state:'closed', base: {...snapshot.base, repo: {full_name: 'other/test'}}}}), /no longer open|repository mismatch/);
  await assert.rejects(run({before: {...snapshot, head: {sha: 'c'.repeat(40)}}}), /revision changed/);
  await assert.rejects(run({after: {...snapshot, head: {sha: 'c'.repeat(40)}}}), /revision changed/);
  await assert.rejects(run({after: {...snapshot, commits: 102}}), /count changed/);
  await assert.rejects(run({pageTwo: [commits[0]]}), /duplicate/);
  await assert.rejects(run({pageTwo: []}), /inconsistent/);
  await assert.rejects(run({alter: {total_commits: 102}}), /inconsistent/);
  await assert.rejects(run({pageTwo: [{sha: 'd'.repeat(40)}]}), /Expected head/);
  // Cross the old three-page boundary and verify every visited commit.
  const many = Array.from({length: 357}, (_, i) => ({sha: (i + 1).toString(16).padStart(40, '0')}));
  const tip = many.at(-1).sha;
  const pr = {...snapshot, head: {sha: tip}, commits: many.length};
  for (const mode of ['pr', 'push']) {
    const seen = [];
    const requests = [];
    const read = async url => {
      requests.push(url);
      if (url === api + '/pulls/1') return pr;
      const page = Number(new URL(url).searchParams.get('page'));
      const commits = many.slice((page-1)*100, page*100);
      return {status: mode === 'pr' ? 'diverged' : 'ahead', base_commit: {sha: base},
        total_commits: many.length, ahead_by: many.length, commits};
    };
    const inspect = item => seen.push(item.sha);
    const count = mode === 'pr'
      ? await readPullRequestCommits(read, api, repository, 1, base, tip, inspect)
      : await readComparison(read, api, base, tip, null, inspect);
    assert.equal(count, many.length);
    assert.deepEqual(seen, many.map(item => item.sha));
    assert.deepEqual(requests, [
      ...(mode === 'pr' ? [api + '/pulls/1'] : []),
      ...[1,2,3,4].map(page => api + '/compare/' + base + '...' + tip + '?per_page=100&page=' + page),
      ...(mode === 'pr' ? [api + '/pulls/1'] : [])
    ]);
  }
  console.log('Commit identity privacy: snapshot and multi-page checks passed');
}

function selfTest() {
  const item = (email, user, message='fix: test') => ({
    commit: { author:{email,name:'owner'}, committer:{email,name:'owner'}, message },
    author:user ? {login:user} : null, committer:user ? {login:user} : null
  });
  const masked='123+owner@users.noreply.github.com';
  assert.deepEqual(inspectCommit(item(masked,'owner'),'owner',123,'Owner Public'),[]);
  assert.ok(inspectCommit({...item(masked,'owner'),commit:{...item(masked,'owner').commit,author:{email:masked,name:'Private Name'}}},'owner',123,'Owner Public').length);
  assert.equal(inspectCommit({...item(masked,'owner'),commit:{author:{email:masked,name:'Private Profile Name'},committer:{email:masked,name:'Private Profile Name'},message:'fix: test'}},'owner',123,'Private Profile Name').length,2);
  assert.deepEqual(inspectCommit(item('public@company.example','other'),'owner'),[]);
  assert.ok(inspectCommit(item('private@example.com',null),'owner').length);
  assert.ok(inspectCommit(item('private@example.com','owner'),'owner').length);
  assert.ok(inspectCommit(item(masked,'owner','fix: test\n\nCo-authored-by: Person <private@example.com>'),'owner').length);
  assert.deepEqual(inspectCommit(item(masked,'owner','fix: test\n\nCo-authored-by: Person <456+other@users.noreply.github.com>'),'owner',123,'Owner Public'),[]);
  assert.ok(inspectCommit(item(masked,'owner','fix: test\n\nCo-authored-by: Private Name <123+owner@users.noreply.github.com>'),'owner',123,'Owner Public').length);
  const agentTrailer = (label) => item(masked,'owner', 'fix: test\n\nCo-authored-by: '+label+' <ai-assisted@users.noreply.github.com>');
  assert.deepEqual(inspectCommit(agentTrailer('Privacy Guard Agent'),'owner',123),[]);
  assert.ok(inspectCommit(agentTrailer('Privacy Guard'),'owner',123).some(reason => reason.includes('Agent')));
  assert.deepEqual(inspectCommit(item(masked,'owner','fix: test\n\nCo-authored-by: Other Human <456+other@users.noreply.github.com>'),'owner',123),[]);
  assert.deepEqual(inspectCommit(item(masked,'owner','fix: test\n\nCo-authored-by: Claude Opus 4.8 (1M context) <noreply@anthropic.com>'),'owner',123),[]);
  for (const line of ['Co-authored-by: Claude <private@example.com>','Co-authored-by: Person <noreply@anthropic.com>','Signed-off-by: Claude <noreply@anthropic.com>','Co-authored-by: Claude <noreply@anthropic.com.evil>']) {
    assert.ok(inspectCommit(item(masked,'owner','fix: test\n\n'+line),'owner',123).length);
  }
  // A GitHub-signed merge commit can still leak an owner's profile name.
  assert.ok(inspectCommit({commit:{author:{name:'Private Display',email:masked},committer:{name:'owner',email:masked},message:'Merge PR'},author:{login:'owner'},committer:{login:'owner'}},'owner',123).length);
  // An independent linked human may deliberately use a public non-GitHub email.
  const human={commit:{author:{name:'Contributor',email:'public@company.example'},committer:{name:'Contributor',email:'public@company.example'},message:'fix: human'},author:{login:'contributor'},committer:{login:'contributor'}};
  assert.deepEqual(inspectCommit(human,'owner',123),[]);
  // A bot/unlinked Agent cannot use arbitrary private email.
  assert.ok(inspectCommit({...human,author:null,committer:null},'owner',123).length);
  console.log('Commit identity privacy: synthetic cases passed');
}

if (process.argv.includes('--self-test')) {
  selfTest();
  await snapshotSelfTest();
} else {
  // Two modes share the same trusted policy. The push mode runs AFTER publication;
  // it detects merge-generated metadata, but cannot retroactively prevent disclosure.
  const pushMode = process.argv.includes('--audit-push');
  const repository = process.env.GITHUB_REPOSITORY;
  const prNumber = Number(process.env.PR_NUMBER);
  const baseSha = String(process.env.PUSH_BASE_SHA || '');
  const headSha = String(process.env.PUSH_HEAD_SHA || '');
  const token = process.env.GITHUB_TOKEN;
  // Both existing workflows receive the same platform event file. It
  // supplies immutable event SHAs without changing job permissions.
  const {baseSha: prBaseSha, headSha: prHeadSha} = !pushMode && process.env.GITHUB_EVENT_PATH
    ? await readPullRequestEvent(process.env.GITHUB_EVENT_PATH, prNumber, process.env.GITHUB_EVENT_NAME)
    : {baseSha: process.env.PR_BASE_SHA, headSha: process.env.PR_HEAD_SHA};
  const validPush = shaPattern.test(baseSha) && shaPattern.test(headSha) &&
    !/^0{40}$/.test(baseSha) && baseSha !== headSha;
  const validPR = Number.isSafeInteger(prNumber) && prNumber > 0 &&
    isCommitSha(prBaseSha) && isCommitSha(prHeadSha) && prBaseSha !== prHeadSha;
  if (!/^[-\w.]+\/[-\w.]+$/.test(repository || '') || !token ||
      (pushMode ? !validPush : !validPR)) {
    console.error('Commit identity privacy: missing or invalid trusted GitHub context');
    process.exitCode = 2;
  } else {
    const base = 'https://api.github.com/repos/' + repository;
    async function read(url) {
      const response = await fetch(url, {headers: {
        authorization:'Bearer '+token,
        accept:'application/vnd.github+json',
        'x-github-api-version':'2022-11-28'
      }});
      if(!response.ok) throw new Error('GitHub API read failed ('+response.status+')');
      try { return await response.json(); }
      catch { throw new Error('GitHub API returned invalid JSON'); }
    }
    try {
      const profile = await read('https://api.github.com/users/'+encodeURIComponent(repository.split('/')[0]));
      if (!profile || !profile.login || !profile.id) throw new Error('Cannot resolve owner public identity');
      const failures = [];
      function inspect(item) {
        const reasons = inspectCommit(item,repository.split('/')[0],profile.id,profile.name);
        if (reasons.length) failures.push({sha: item.sha, reasons});
      }
      const count = pushMode
        ? await readComparison(read, base, baseSha, headSha, null, inspect)
        : await readPullRequestCommits(read, base, repository, prNumber, prBaseSha, prHeadSha, inspect);
      if (count === null) {
        console.log('Commit identity privacy: PR closed before its audit; nothing left to gate (merged commits are audited on main)');
      } else {
        for (const {sha, reasons} of failures) {
          for (const reason of reasons) console.error('Commit '+sha.slice(0,12)+': '+reason);
        }
        if (failures.length) {
          console.error(pushMode
            ? 'Published mainline commit attribution requires privacy remediation; do not rewrite shared history automatically.'
            : 'Private attribution detected. Correct affected unmerged commits before publication.');
          process.exitCode=1;
        } else {
          console.log('Commit identity privacy: '+count+(pushMode?' pushed':' PR')+' commits passed');
        }
      }
    } catch (error) {
      // Only our own fixed errors are normally emitted; network failures are redacted.
      console.error('Commit identity privacy: '+String(error.message).slice(0,160));
      process.exitCode=2;
    }
  }
}
