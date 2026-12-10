import { execFileSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";

function fieldFailure(code){return Object.assign(new Error(code),{code});}
export function cleanFieldGuestHead(repoRoot){return inspectFieldSourceHead(repoRoot, "guest");}
export function inspectFieldSourceHead(repoRoot, side, {allowUntracked=false}={}){
  if(side!=="host"&&side!=="guest")throw fieldFailure("source_head_unavailable");
  // Show that this script belongs to this checkout, not an enclosing checkout
  // or one selected by inherited Git environment variables.
  const env={...process.env};
  for(const name of ["GIT_DIR","GIT_WORK_TREE","GIT_INDEX_FILE","GIT_COMMON_DIR",
    "GIT_OBJECT_DIRECTORY","GIT_ALTERNATE_OBJECT_DIRECTORIES"])delete env[name];
  const git=(...args)=>execFileSync("git",["--no-optional-locks","--no-replace-objects",
    "-c","core.fsmonitor=false",...args],{
    cwd:repoRoot,env,encoding:"utf8",timeout:2500,windowsHide:true,stdio:["ignore","pipe","ignore"],
  });
  let head,changes,checkedHead;
  try{
    const entry=fs.lstatSync(path.join(repoRoot,".git"));
    if(!entry.isDirectory()&&!entry.isFile())throw fieldFailure("source_head_unavailable");
    if(git("rev-parse","--is-inside-work-tree","--show-prefix").trimEnd()!=="true"){
      throw fieldFailure("source_head_unavailable");
    }
    head=git("rev-parse","--verify","HEAD").trim();
    changes=git("status","--porcelain=v1",allowUntracked?"--untracked-files=no":"--untracked-files=normal","--ignore-submodules=none");
    checkedHead=git("rev-parse","--verify","HEAD").trim();
  }catch{
    throw fieldFailure("source_head_unavailable");
  }
  if(!/^[0-9a-f]{40}$/u.test(head))throw fieldFailure("source_head_unavailable");
  if(head!==checkedHead)throw fieldFailure(side+"_source_changed");
  if(changes)throw fieldFailure(side+"_source_dirty");
  return head;
}
