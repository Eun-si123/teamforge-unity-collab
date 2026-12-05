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

async function publicJson(path, fetchImpl = fetch) {
  const response = await fetchImpl(apiRoot + path, {
    redirect: 'error', cache: 'no-store', signal: AbortSignal.timeout(8000),
    headers: { accept: 'application/vnd.github+json', 'x-github-api-version': '2022-11-28', 'cache-control': 'no-cache' },
  });
  if (!response.ok || Number(response.headers.get('content-length')) > limit || !response.body)
    throw Error('github-metadata-unavailable');
  const reader = response.body.getReader();
  const parts = [];
  let size = 0;
  try {
    while (true) {
      const {done, value} = await reader.read();
      if (done) break;
      size += value.byteLength;
      if (size > limit) throw Error('github-metadata-unavailable');
      parts.push(value);
    }
  } finally {
    await reader.cancel().catch(() => {});
  }
  return JSON.parse(Buffer.concat(parts).toString('utf8'));
}

export async function observe(event, {fetchImpl = fetch, scan} = {}) {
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
  if (!selectPrAuditTarget(event, linkedExpectation, policy).ok)
    return skipped('not-a-trusted-ci-completion');
  async function confirm() {
    const [pr, branch] = await Promise.all([
      publicJson('pulls/' + number, fetchImpl),
      publicJson('branches/main', fetchImpl),
    ]);
    const target = selectPrAuditTarget(event, pr, policy);
    return target.ok && target.baseSha === branch?.commit?.sha ? target : null;
  }
  let target;
  try { target = await confirm(); }
  catch { return skipped('github-metadata-unavailable'); }
  if (!target) return skipped('head-or-base-not-current');

  let status;
  try { status = await scan(target); }
  catch { return skipped('scanner-unavailable-or-incomplete'); }
  if (status !== 'pass' && status !== 'findings')
    return skipped('scanner-unavailable-or-incomplete');

  try {
    if (!await confirm()) return skipped('head-or-base-moved-during-scan');
  } catch { return skipped('github-revalidation-unavailable'); }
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
  if (result.status === 'not-scanned') return 'Gitleaks observation: not scanned (' + result.reason + '). No PR status written.\n';
  return 'Gitleaks observation: ' + result.status + '. PR #' + result.number +
    ', head ' + result.headSha + ', base ' + result.baseSha + '. No PR status written.\n';
}
async function main() {
  const [eventPath, binary] = process.argv.slice(2);
  let outcome;
  try {
    if (!eventPath || !binary || (await stat(eventPath)).size > limit) throw Error();
    const event = JSON.parse(await readFile(eventPath, 'utf8'));
    outcome = await observe(event, { scan: target => scanRepository(target, binary) });
  } catch { outcome = skipped('observer-input-unavailable'); }
  const message = report(outcome);
  process.stdout.write(message);
  if (process.env.GITHUB_STEP_SUMMARY) await appendFile(process.env.GITHUB_STEP_SUMMARY, message);
  // An observer result is not a commit status. Make findings visible in its own run.
  if (outcome.status === 'findings') process.exitCode = 1;
  else if (outcome.status !== 'pass') process.exitCode = 3;
}
if (process.argv[1] && pathToFileURL(resolve(process.argv[1])).href === import.meta.url) await main();
