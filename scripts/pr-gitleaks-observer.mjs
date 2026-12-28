import { createHash } from 'node:crypto';
import { execFile as execute } from 'node:child_process';
import { appendFile, mkdtemp, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { basename, isAbsolute, join, resolve } from 'node:path';
import { promisify } from 'node:util';
import { pathToFileURL } from 'node:url';
import { selectPrAuditTarget } from './pr-gitleaks-target.mjs';

const execFile = promisify(execute);
export const policy = Object.freeze({
  repoId: 1336806534, repository: 'Eun-si123/teamforge-unity-collab',
  workflowId: 336579234, workflowPath: '.github/workflows/ci.yml', baseRef: 'main',
});
const limit = 512 * 1024;
const apiRoot = 'https://api.github.com/repos/' + policy.repository + '/';
const gitRoot = 'https://github.com/' + policy.repository + '.git';
const findingsExit = 73;
const scannerSha256 = '88f91962aa2f93ac6ab281d553b9e125f5197bbbce38f9f2437f7299c32e5509';
const skipped = reason => ({ status: 'not-scanned', reason });

class MetadataError extends Error {
  constructor(diagnostic, retry = false, waitMs = undefined) {
    super(diagnostic);
    this.diagnostic = diagnostic;
    this.retry = retry;
    this.waitMs = waitMs;
  }
}

// Many PR workflows finish together and share the job token's API quota, so
// a read can meet a rate limit that lifts within seconds. Wait out a limit
// that GitHub says lifts within a minute, once; anything longer stays a
// visible no-scan.
const maxRateLimitWaitMs = 60_000;
// Which limit GitHub reported and roughly how long it said it lasts, so a
// no-scan shows whether waiting longer or spending fewer requests would help.
// Only digits from the two headers are kept; nothing else is echoed.
export function rateLimitKind(headers, now = Date.now()) {
  const after = headers.get('retry-after');
  if (after !== null) return /^\d{1,5}$/u.test(after) ? '-retry-after-' + Number(after) + 's' : '-retry-after';
  if (headers.get('x-ratelimit-remaining') !== '0') return '';
  const reset = headers.get('x-ratelimit-reset');
  if (!/^\d{1,12}$/u.test(reset ?? '')) return '-quota';
  return '-quota-reset-' + Math.max(0, Math.ceil((Number(reset) * 1000 - now) / 60_000)) + 'm';
}

export function rateLimitWaitMs(headers, now = Date.now()) {
  const after = headers.get('retry-after');
  if (after !== null) {
    if (!/^\d{1,3}$/u.test(after)) return undefined;
    const wait = Math.max(1000, Number(after) * 1000);
    return wait <= maxRateLimitWaitMs ? wait : undefined;
  }
  const reset = headers.get('x-ratelimit-reset');
  if (headers.get('x-ratelimit-remaining') !== '0' || !/^\d{1,12}$/u.test(reset ?? '')) return undefined;
  const wait = Number(reset) * 1000 - now + 1000;
  return wait > 0 && wait <= maxRateLimitWaitMs ? wait : undefined;
}

// Anonymous API reads share a 60-per-hour limit with every job on the same
// runner address, so PR observations were often not scanned at all. The job's
// own read-only token raises that to the repository's quota. It is sent only
// to the fixed api.github.com endpoints above, never to Git or the scanner.
// Since October 2026 it is about 520 characters (ghs_APPID_JWT) and may grow.
export function trustedToken(value) {
  return typeof value === 'string' && /^[A-Za-z0-9_.-]{20,4096}$/u.test(value) ? value : undefined;
}

async function publicJsonOnce(path, fetchImpl, token) {
  let response;
  try {
    response = await fetchImpl(apiRoot + path, {
      redirect: 'manual', cache: 'no-store', signal: AbortSignal.timeout(8000),
      headers: { accept: 'application/vnd.github+json', 'x-github-api-version': '2022-11-28', 'cache-control': 'no-cache',
        ...(token ? { authorization: 'Bearer ' + token } : {}) },
    });
  } catch (error) {
    throw new MetadataError(error?.name === 'TimeoutError' ? 'timeout' : 'transport', true);
  }

  if (!response.ok) {
    const status = response.status;
    if (status >= 300 && status < 400) {
      await response.body?.cancel().catch(() => {});
      throw new MetadataError('redirect-' + status);
    }
    const retryAfter = response.headers.has('retry-after');
    const quotaBlocked = response.headers.get('x-ratelimit-remaining') === '0';
    const rateLimited = status === 429 || (status === 403 && (retryAfter || quotaBlocked));
    await response.body?.cancel().catch(() => {});
    throw new MetadataError(rateLimited ? 'rate-limited-' + status + rateLimitKind(response.headers) : 'http-' + status,
      [500, 502, 503, 504].includes(status) && !retryAfter && !quotaBlocked,
      rateLimited ? rateLimitWaitMs(response.headers) : undefined);
  }

  if (Number(response.headers.get('content-length')) > limit || !response.body) {
    await response.body?.cancel().catch(() => {});
    throw new MetadataError('missing-or-oversized-body');
  }
  const reader = response.body.getReader();
  const parts = [];
  let size = 0;
  try {
    while (true) {
      const {done, value} = await reader.read();
      if (done) break;
      size += value.byteLength;
      if (size > limit) throw new MetadataError('oversized-body');
      parts.push(value);
    }
  } catch (error) {
    if (error instanceof MetadataError) throw error;
    throw new MetadataError(error?.name === 'TimeoutError' ? 'timeout' : 'body-transport', true);
  } finally {
    await reader.cancel().catch(() => {});
  }
  try {
    return JSON.parse(Buffer.concat(parts).toString('utf8'));
  } catch {
    throw new MetadataError('invalid-json');
  }
}

async function publicJson(path, fetchImpl, sleep, token) {
  const endpoint = path === 'branches/main' ? 'base' : 'pull-request';
  try {
    return await publicJsonOnce(path, fetchImpl, token);
  } catch (first) {
    if (first instanceof MetadataError && (first.retry || first.waitMs !== undefined)) {
      await sleep(first.waitMs ?? 350);
      try { return await publicJsonOnce(path, fetchImpl, token); }
      catch (last) {
        if (last instanceof MetadataError)
          throw new MetadataError(endpoint + '-' + last.diagnostic + '-after-retry');
      }
    }
    throw new MetadataError(endpoint + '-' + (first instanceof MetadataError ? first.diagnostic : 'unknown'));
  }
}

const diagnosticFailure = (reason, error) =>
  error instanceof MetadataError ? {...skipped(reason), diagnostic: error.diagnostic} : skipped(reason);

export async function observe(event, {fetchImpl = fetch, scan, sleep = ms => new Promise(resolve => setTimeout(resolve, ms)), token} = {}) {
  const run = event?.workflow_run;
  const headLink = run?.pull_requests;
  const number = headLink?.[0]?.number;
  // Without an upstream-linked base SHA, today's API base cannot establish
  // which base the completed upstream workflow actually saw.
  if (!Array.isArray(headLink) || headLink.length !== 1 ||
      !Number.isSafeInteger(number) || number < 1)
    return skipped('missing-or-ambiguous-pr-link');
  const linked = headLink[0];
  const linkedExpectation = {
    number, state: 'open',
    base: { ...linked.base, repo: {id: policy.repoId, full_name: policy.repository} },
    head: linked.head,
  };
  const linkedTarget = selectPrAuditTarget(event, linkedExpectation, policy);
  // Two refusals of a trusted CI completion are not scan failures. A PR
  // stacked on another PR's branch is outside this observer, which audits
  // PRs into main; the mainline scan covers its commits once they land there.
  // GitHub links a run to its PR's current head, so a run for a head that a
  // newer push replaced is superseded; that push's own run is observed.
  if (!linkedTarget.ok && linkedTarget.reason === 'not-a-unique-current-pr') {
    if (linkedTarget.field === 'base-ref') return { status: 'out-of-scope', number };
    if (linkedTarget.field === 'linked-head-sha') return { status: 'superseded', number };
  }
  if (!linkedTarget.ok)
    return {...skipped('not-a-trusted-ci-completion'), diagnostic: linkedTarget.reason + '-' + linkedTarget.field};
  // A PR branch that is behind main keeps, in its own metadata, the base its
  // CI saw, so it never matched today's main and was never scanned. Its exact
  // head is still checked against the upstream run; scan it with today's
  // trusted main (and that main's ignore file) instead. A newer push to the
  // PR supersedes this run: its own CI completion is observed in turn.
  async function confirm() {
    const pr = await publicJson('pulls/' + number, fetchImpl, sleep, token);
    const branch = await publicJson('branches/main', fetchImpl, sleep, token);
    if (pr?.state === 'open' && pr?.head?.sha !== run.head_sha) return 'superseded';
    const target = selectPrAuditTarget(event, pr, policy);
    const mainSha = branch?.commit?.sha;
    return target.ok && typeof mainSha === 'string' && /^[a-f0-9]{40}$/u.test(mainSha)
      ? { ...target, baseSha: mainSha } : null;
  }
  let target;
  try { target = await confirm(); }
  catch (error) { return diagnosticFailure('github-metadata-unavailable', error); }
  if (target === 'superseded') return { status: 'superseded', number };
  if (!target) return skipped('head-or-base-not-current');

  let status;
  try { status = await scan(target); }
  catch { return skipped('scanner-unavailable-or-incomplete'); }
  if (status !== 'pass' && status !== 'findings')
    return skipped('scanner-unavailable-or-incomplete');

  try {
    const again = await confirm();
    if (!again || again === 'superseded' || again.headSha !== target.headSha || again.baseSha !== target.baseSha)
      return skipped('head-or-base-moved-during-scan');
  } catch (error) { return diagnosticFailure('github-revalidation-unavailable', error); }
  return { status, number, headSha: target.headSha, baseSha: target.baseSha };
}

export async function scanRepository(target, binary) {
  if (!Number.isSafeInteger(target?.number) || target.number < 1 ||
      !/^[a-f0-9]{40}$/u.test(target.headSha) || !/^[a-f0-9]{40}$/u.test(target.baseSha) ||
      !isAbsolute(binary) || basename(binary) !== 'gitleaks')
    throw Error('invalid-scan-input');
  if ((await stat(binary)).size > 32 * 1024 * 1024 ||
      createHash('sha256').update(await readFile(binary)).digest('hex') !== scannerSha256)
    throw Error('untrusted-scanner');
  // Private HOME; disable host/global Git config, hooks, credential prompts,
  // replacement refs, local transport and optional repository execution.
  const dir = await mkdtemp(join(tmpdir(), 'teamforge-pr-audit-'));
  try {
    const env = {
      PATH: '/usr/bin:/bin', HOME: dir, XDG_CONFIG_HOME: dir, LANG: 'C.UTF-8',
      GIT_CONFIG_NOSYSTEM: '1', GIT_CONFIG_GLOBAL: '/dev/null',
      GIT_CONFIG_COUNT: '2', GIT_CONFIG_KEY_0: 'core.hooksPath', GIT_CONFIG_VALUE_0: '/dev/null',
      GIT_CONFIG_KEY_1: 'init.templateDir', GIT_CONFIG_VALUE_1: '',
      GIT_ALLOW_PROTOCOL: 'https', GIT_TERMINAL_PROMPT: '0', GIT_NO_REPLACE_OBJECTS: '1',
    };
    const run = (command, args, timeout = 10000) => execFile(command, args, {
      cwd: dir, env, timeout, killSignal: 'SIGKILL', maxBuffer: limit,
    });
    const repo = join(dir, 'audit.git');
    const baseRef = 'refs/audit/base';
    const headRef = 'refs/audit/head';
    await run('git', ['init', '--bare', '--quiet', repo]);
    const git = (args, timeout) => run('git', ['--git-dir=' + repo, ...args], timeout);
    await git(['fetch', '--quiet', '--no-tags', '--no-recurse-submodules', gitRoot,
      'refs/heads/main:' + baseRef, 'refs/pull/' + target.number + '/head:' + headRef], 150000);
    const expected = [target.baseSha + ' ' + baseRef, target.headSha + ' ' + headRef].join('\n');
    const actual = (await git(['for-each-ref', '--format=%(objectname) %(refname)'])).stdout.trim();
    if (actual !== expected) throw Error('fetched-refs-changed');
    const config = join(dir, 'trusted.toml');
    const ignore = join(dir, 'trusted.ignore');
    await writeFile(config, 'title = "Trusted Gitleaks defaults"\n[extend]\nuseDefault = true\n');
    const ignoreContents = (await git(['show', baseRef + ':.gitleaksignore'])).stdout;
    await writeFile(ignore, ignoreContents);
    try {
      await run(binary, ['git', repo, '--config', config, '--gitleaks-ignore-path', ignore,
        '--log-opts=--all', '--redact=100', '--no-banner', '--exit-code=' + findingsExit], 150000);
      return 'pass';
    } catch (error) {
      if (error?.code === findingsExit && !error.killed && !error.signal) return 'findings';
      throw Error('scanner-failed');
    }
  } finally {
    await rm(dir, { force: true, recursive: true });
  }
}

function report(result) {
  if (result.status === 'out-of-scope')
    return 'Gitleaks observation: out of scope. PR #' + result.number + ' does not target main; the mainline scan covers its commits there.\n';
  if (result.status === 'superseded')
    return 'Gitleaks observation: superseded. PR #' + result.number + ' has a newer head; its own CI run is observed instead.\n';
  if (result.status === 'not-scanned') return 'Gitleaks observation: not scanned (' + result.reason + (result.diagnostic ? '; ' + result.diagnostic : '') + '). No PR status written.\n';
  return 'Gitleaks observation: ' + result.status + '. PR #' + result.number +
    ', head ' + result.headSha + ', base ' + result.baseSha + '. No PR status written.\n';
}
async function main() {
  const [eventPath, binary] = process.argv.slice(2);
  let outcome;
  const token = trustedToken(process.env.GITHUB_TOKEN);
  if (!token) process.stdout.write('Gitleaks observation: no usable job token; reading anonymously at 60 requests an hour per runner address.\n');
  try {
    if (!eventPath || !binary || (await stat(eventPath)).size > limit) throw Error();
    const event = JSON.parse(await readFile(eventPath, 'utf8'));
    outcome = await observe(event, { scan: target => scanRepository(target, binary), token });
  } catch { outcome = skipped('observer-input-unavailable'); }
  const message = report(outcome);
  process.stdout.write(message);
  if (process.env.GITHUB_STEP_SUMMARY) await appendFile(process.env.GITHUB_STEP_SUMMARY, message);
  // An observer result is not a commit status. Make findings visible in its own run.
  if (outcome.status === 'findings') process.exitCode = 1;
  else if (!['pass', 'superseded', 'out-of-scope'].includes(outcome.status)) process.exitCode = 3;
}
if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) await main();
