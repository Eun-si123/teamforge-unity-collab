#!/usr/bin/env node
// Local, read-only pre-push gate for owner-directed Agent commits.
// Inspect the exact unpublished Git objects, including metadata and trailers.
// This intentionally does NOT impersonate or override independent contributors.
import {execFileSync,spawn} from 'node:child_process';

const owner = 'Eun-si123';
const ownerMail = '267835237+Eun-si123@users.noreply.github.com';
const aiMail = 'ai-assisted@users.noreply.github.com';
const norm = x => String(x || '').trim().toLowerCase();
const runGit = (...args) => execFileSync('git',args,{encoding:'utf8',stdio:['ignore','pipe','pipe'],maxBuffer:4*1024*1024});

export function inspectLocalCommit(item) {
  const problems=[];
  for(const field of ['author','committer']) {
    if (item[field]?.name !== owner || norm(item[field]?.email) !== norm(ownerMail))
      problems.push(field+': owner-directed Agent commit must use public owner handle and GitHub no-reply email');
  }
  const message=String(item.message || '');
  const coauthors=[];
  for (const line of message.split(/\r?\n/)) {
    const m=/^(Co-authored-by|Signed-off-by|Reviewed-by|Acked-by|Tested-by):\s*(.*?)\s*<([^<>\s]+@[^<>\s]+)>\s*$/i.exec(line.trim());
    if (/^(Co-authored-by|Signed-off-by|Reviewed-by|Acked-by|Tested-by):/i.test(line.trim()) && !m) {
      problems.push('malformed identity trailer');
      continue;
    }
    if (!m) continue;
    const display=m[2];const email=norm(m[3]);
    if (/^Co-authored-by:\s*Claude(?: (?:Opus|Sonnet|Haiku|Fable)(?: [0-9]+(?:\.[0-9]+){0,2})?(?: \(1M context\))?)? <noreply@anthropic\.com>$/i.test(line.trim())) continue;
    if (!email.endsWith('@users.noreply.github.com') && !['noreply@github.com','support@github.com'].includes(email))
      problems.push('identity trailer contains non-no-reply address (requires separate contributor-safe handling)');
    if (email === aiMail && !/(?:^|\s)Agent$/.test(display))
      problems.push('agent name does not end with Agent');
    if (email === norm(ownerMail) && display !== owner)
      problems.push('owner identity trailer does not use public handle');
    if (m[1].toLowerCase()==='co-authored-by' && email===aiMail && /(?:^|\s)Agent$/.test(display)) coauthors.push(display);
  }
  // Privacy scanning above still examines the full message. Credit, however,
  // must be recognized by Git in the actual trailer block, not just appear in
  // the body. Separate -m arguments can silently split a multi-author block.
  const parsed=execFileSync('git',['interpret-trailers','--parse','--no-divider'],{
    input:message,encoding:'utf8',stdio:['pipe','pipe','pipe'],maxBuffer:4*1024*1024
  });
  const recognized=new Set();
  for(const line of parsed.split(/\r?\n/)) {
    const m=/^Co-authored-by:\s*(.*?)\s*<([^<>\s]+@[^<>\s]+)>\s*$/i.exec(line);
    if(m && norm(m[2])===aiMail && /(?:^|\s)Agent$/.test(m[1])) recognized.add(m[1]);
  }
  if (!recognized.size) problems.push('missing distinct Agent co-author trailer');
  if(coauthors.some(name=>!recognized.has(name)))
    problems.push('Agent co-author is outside the Git trailer block; keep co-authors together at the end');
  return [...new Set(problems)];
}

export function parseCommit(raw) {
  const [an,ae,cn,ce,...message]=raw.split('\0');
  if (!an || !ae || !cn || !ce || !message.length) throw new Error('incomplete commit metadata');
  return {author:{name:an,email:ae},committer:{name:cn,email:ce},message:message.join('\0')};
}

// The supported Node 22/24 versions provide the native ESM entrypoint flag.
if (typeof import.meta.main !== 'boolean') {
  throw new Error('Pre-push identity check requires a supported Node.js runtime');
}
if (import.meta.main) {
  const baseFlag=process.argv.indexOf('--base');
  const base=baseFlag<0 ? '' : process.argv[baseFlag+1];
  if (!base || !/^[A-Za-z0-9_./^@{}~+-]+$/.test(base) || base.startsWith('-')) {
    console.error('Pre-push owner-Agent identity: specify a trusted --base ref, typically origin/main');
    process.exitCode=2;
  } else {
    try {
      // Pin both ends, then consume the entire Git range incrementally. A
      // successful exit from the enumerator is required even after valid rows.
      const baseHash=runGit('rev-parse','--verify',base+'^{commit}').trim();
      const headHash=runGit('rev-parse','--verify','HEAD^{commit}').trim();
      runGit('merge-base','--is-ancestor',baseHash,headHash);
      const range=baseHash+'..'+headHash;
      const expected=runGit('rev-list','--count',range).trim();
      const child=spawn('git',['rev-list','--reverse',range],{stdio:['ignore','pipe','ignore']});
      const completed=new Promise(resolve=>{
        child.once('error',()=>resolve(false));
        child.once('close',code=>resolve(code===0));
      });
      let failures=0,count=0,pending='';
      try {
        for await (const chunk of child.stdout) {
          const lines=(pending+chunk.toString('utf8')).split('\n');
          pending=lines.pop();
          for (const hash of lines) {
            if (hash.length!==headHash.length || !/^[0-9a-f]+$/.test(hash)) throw new Error('invalid commit hash');
            const raw=runGit('show','--no-patch','--format=%an%x00%ae%x00%cn%x00%ce%x00%B',hash);
            for (const reason of inspectLocalCommit(parseCommit(raw))) {
              console.error('Commit '+hash.slice(0,12)+': '+reason);
              failures++;
            }
            count++;
          }
          if (pending.length>headHash.length) throw new Error('invalid commit hash');
        }
        if (!await completed || pending || !count || String(count)!==expected) throw new Error('incomplete commit range');
      } finally {
        if (child.exitCode===null && child.signalCode===null) child.kill();
        await completed;
      }
      if (runGit('rev-parse','--verify',base+'^{commit}').trim()!==baseHash ||
          runGit('rev-parse','--verify','HEAD^{commit}').trim()!==headHash) throw new Error('commit range changed');
      if (failures) {
        console.error('Pre-push identity check blocked owner-directed Agent publication; sanitize unpublished commits before pushing.');
        process.exitCode=1;
      } else console.log('Pre-push identity check passed for '+count+' local owner-directed Agent commit(s).');
    } catch {
      console.error('Pre-push identity check could not establish a complete safe commit range');
      process.exitCode=2;
    }
  }
}
