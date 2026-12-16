import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { once } from 'node:events';
import { createServer } from 'node:http';
import { mkdtemp, mkdir, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { promisify } from 'node:util';
import test from 'node:test';

const execute = promisify(execFile);
const validator = await readFile(new URL('./validate-published-candidate.mjs', import.meta.url), 'utf8');
const candidate = JSON.parse(await readFile(new URL('../builds/published-candidate.json', import.meta.url), 'utf8'));
const fields = [candidate.productVersion, candidate.releaseIdentity, candidate.tag, candidate.sourceCommit, candidate.filename, candidate.sha256];
const ordinal = /-(r\d+)$/u.exec(candidate.tag)?.[1];
const summary = fields.map((value) => '- ' + value).join('\n');
const localized = '# Status\n\n## Overview\n' + summary.replace('- ' + candidate.sourceCommit, '- ' + ordinal + ' Source commit: ' + candidate.sourceCommit) + '\n\n## Historical evidence\nOriginal r5/r6/r7 evidence remains historical.\n\n## Field\n1. Test exact ' + ordinal + ' on both PCs.\n2. Preserve r5/r6/r7 historical results.\n';

async function runFixture(text, liveEnv) {
  const root = await mkdtemp(path.join(tmpdir(), 'teamforge-candidate-validator-'));
  try {
    for (const dir of ['scripts', 'builds', 'docs', 'site/i18n']) await mkdir(path.join(root, dir), { recursive: true });
    const files = {
      'scripts/validate-published-candidate.mjs': validator,
      'builds/published-candidate.json': JSON.stringify(candidate),
      'builds/README.md': '# Builds\n\n## Current published candidate\n' + summary,
      'docs/STATUS.md': '# Status\n\n## Current state at a glance\n' + summary,
      'docs/STATUS.xx.md': text,
      'site/i18n/locales.json': JSON.stringify({locales: [
        {code: 'en'},
        {code: 'xx', documents: {'status/': {repoSource: 'docs/STATUS.xx.md'}}},
        {code: 'unpublished', publish: false, documents: {'status/': {repoSource: 'docs/not-published.md'}}},
      ]}),
    };
    for (const [file, content] of Object.entries(files)) await writeFile(path.join(root, file), content);
    return await execute(process.execPath, [path.join(root, 'scripts/validate-published-candidate.mjs'), ...(liveEnv ? ['--live'] : [])], {
      timeout: 10_000,
      env: liveEnv ? { ...process.env, GITHUB_TOKEN: '', ...liveEnv } : process.env,
    });
  } finally {
    await rm(root, {recursive: true, force: true});
  }
}

test('localized current identity passes while older historical evidence and unpublished locales remain valid', async () => {
  const result = await runFixture(localized);
  assert.match(result.stdout, /Localized published-candidate summaries agree: 1/);
});

test('localized overview cannot reuse a superseded artifact hash', async () => {
  await assert.rejects(runFixture(localized.replace(candidate.sha256, '0'.repeat(64))), (error) => {
    assert.match(error.stderr, /current overview is stale: missing published-candidate SHA-256/);
    return true;
  });
});

test('localized source commit cannot carry a different candidate label', async () => {
  await assert.rejects(runFixture(localized.replace(ordinal + ' Source commit', 'r0 Source commit')), (error) => {
    assert.match(error.stderr, /labels the current source commit as a different candidate/);
    return true;
  });
});

test('localized first field task cannot ask for a superseded candidate', async () => {
  await assert.rejects(runFixture(localized.replace('Test exact ' + ordinal, 'Test exact r0')), (error) => {
    assert.match(error.stderr, /asks for a superseded candidate in its first field task/);
    return true;
  });
});

const otherCommit = '0'.repeat(40);

async function withReleaseApi({ targetCommitish, taggedCommit, tagStatus = 200,
  sidecarBody = candidate.sha256 + '  ' + candidate.filename + '\n', sidecarStatus = 200,
  checkSidecar = true }, check) {
  const requested = [];
  const prefix = '/repos/fixture/project';
  const tagPath = prefix + '/commits/' + encodeURIComponent('tags/' + candidate.tag);
  const sidecarPath = '/fixture/project/releases/download/' + encodeURIComponent(candidate.tag) +
    '/' + encodeURIComponent(candidate.filename + '.sha256');
  const sidecarHeaders = [];
  const server = createServer((request, response) => {
    requested.push(request.url);
    response.setHeader('content-type', 'application/json');
    if (request.url === prefix + '/releases?per_page=100') {
      response.end(JSON.stringify([{
        tag_name: candidate.tag, target_commitish: targetCommitish,
        draft: false, prerelease: true, published_at: '2026-01-01T00:00:00Z',
        assets: [
          { name: candidate.filename, digest: 'sha256:' + candidate.sha256 },
          { name: candidate.filename + '.sha256', id: 47, browser_download_url: 'http://127.0.0.1:1/not-the-pinned-route' },
        ],
      }]));
    } else if (request.url === tagPath) {
      response.statusCode = tagStatus;
      response.end(JSON.stringify({ sha: taggedCommit }));
    } else if (request.url === sidecarPath) {
      sidecarHeaders.push({authorization: request.headers.authorization, accept: request.headers.accept});
      response.statusCode = sidecarStatus;
      response.setHeader('content-type', 'application/octet-stream');
      // Keep the oversize test chunked so the application must bound streamed bytes.
      response.write(sidecarBody);
      response.end();
    } else if (request.url === prefix + '/releases/assets/47') {
      response.statusCode = 403;
      response.end('{}');
    } else if (request.url === prefix + '/commits/main') {
      response.end(JSON.stringify({ sha: otherCommit }));
    } else {
      response.statusCode = 404;
      response.end('{}');
    }
  });
  server.listen(0, '127.0.0.1');
  try {
    await once(server, 'listening');
    const origin = 'http://127.0.0.1:' + server.address().port;
    const env = { GITHUB_API_URL: origin, GITHUB_SERVER_URL: origin, GITHUB_REPOSITORY: 'fixture/project', GITHUB_TOKEN: 'fixture-ci-token' };
    await check(runFixture(localized, env));
    assert.deepEqual(requested, [prefix + '/releases?per_page=100', tagPath,
      ...(checkSidecar ? [sidecarPath] : [])]);
    assert.deepEqual(sidecarHeaders, checkSidecar
      ? [{authorization: undefined, accept: 'application/octet-stream'}] : []);
  } finally {
    await new Promise((resolve, reject) => server.close((error) => error ? reject(error) : resolve()));
  }
}

test('live release uses the qualified tag and public sidecar, not the API binary route', async () => {
  await withReleaseApi({ targetCommitish: 'main', taggedCommit: candidate.sourceCommit }, async (result) => {
    assert.match((await result).stdout, /Live GitHub Release metadata agrees/);
  });
});

test('live release fails when an existing tag differs even if target_commitish matches', async () => {
  await withReleaseApi({ targetCommitish: candidate.sourceCommit, taggedCommit: otherCommit, checkSidecar: false }, async (result) => {
    await assert.rejects(result, (error) => {
      assert.match(error.stderr, /tag resolves to/);
      return true;
    });
  });
});

test('live release does not fall back to a matching target_commitish after tag lookup fails', async () => {
  await withReleaseApi({ targetCommitish: candidate.sourceCommit, tagStatus: 404, checkSidecar: false }, async (result) => {
    await assert.rejects(result, (error) => {
      assert.match(error.stderr, /GitHub API 404.*commits\/tags%2F/);
      return true;
    });
  });
});

for (const [kind, sidecarBody, problem] of [
  ['wrong hash', '0'.repeat(64) + '  ' + candidate.filename + '\n', /sidecar SHA-256 does not match/],
  ['wrong ZIP name', candidate.sha256 + '  other.zip\n', /sidecar ZIP filename does not match/],
  ['truncated', candidate.sha256.slice(0, 63) + '  ' + candidate.filename, /must contain exactly one checksum line/],
  ['multiple entries', candidate.sha256 + '  ' + candidate.filename + '\n' +
    candidate.sha256 + '  other.zip\n', /must contain exactly one checksum line/],
  ['oversize', 'A'.repeat(1025), /sidecar exceeds the 1024-byte limit/],
]) {
  test('live release rejects a ' + kind + ' checksum sidecar', async () => {
    await withReleaseApi({targetCommitish: 'main', taggedCommit: candidate.sourceCommit, sidecarBody}, async (result) => {
      await assert.rejects(result, (error) => {
        assert.match(error.stderr, problem);
        return true;
      });
    });
  });
}


test('live release still fails when the public checksum route cannot be read', async () => {
  await withReleaseApi({targetCommitish: 'main', taggedCommit: candidate.sourceCommit, sidecarStatus: 403}, async (result) => {
    await assert.rejects(result, (error) => {
      assert.match(error.stderr, /Could not download the published checksum sidecar: HTTP 403/);
      return true;
    });
  });
});
