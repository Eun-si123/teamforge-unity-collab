#!/usr/bin/env node
// Shipped local Host operator entrypoint. Uses the same managed-root DB
// location as Host startup. No network endpoint, automatic repair or resume.
import path from "node:path";
import {lstat} from "node:fs/promises";
import {assertNoRedirectedDirectorySegments,assertOrdinaryLocalPathSyntax}
  from "../../project-peer/src/filesystem-safety.mjs";
import {runOfflineTransitionInspection} from "./inspect-transition-recovery-cli.mjs";
import {runOfflineGuestReconciliation} from "./reconcile-transition-guests-cli.mjs";
import {runForwardTransitionRecovery} from "./forward-transition-recovery-cli.mjs";

async function main(args){
  const [command,managedRoot,...rest]=args;
  const inspect=command==="inspect"&&(rest.length===0||rest.length===2&&rest[0]==="--guest-request");
  const reconcile=command==="reconcile"&&rest.length===2&&rest[1]==="--all-writers-stopped";
  const forwardInspect=command==="inspect-forward"&&rest.length===1;
  const forwardRecover=command==="recover-forward"&&rest.length===4&&rest[3]==="--all-writers-stopped";
  if((!inspect&&!reconcile&&!forwardInspect&&!forwardRecover)||!managedRoot||!path.isAbsolute(managedRoot)||path.normalize(managedRoot)!==managedRoot){
    process.stderr.write("Usage: host-recovery-cli.mjs inspect <absolute-host-managed-root> [--guest-request <transition-id>]\n"+
      "       host-recovery-cli.mjs reconcile <absolute-host-managed-root> <transition-id> --all-writers-stopped\n"+
      "       host-recovery-cli.mjs inspect-forward <absolute-host-managed-root> <project-uuid>\n"+
      "       host-recovery-cli.mjs recover-forward <absolute-host-managed-root> <project-uuid> <cancel-precommit|finish-pointer|release-finalized> <transition-id> --all-writers-stopped\n");
    process.exitCode=2;return;
  }
  let filePath;
  try{
    assertOrdinaryLocalPathSyntax(managedRoot);
    filePath=path.join(managedRoot,".teamforge","sessions.sqlite");
    await assertNoRedirectedDirectorySegments(path.dirname(filePath));
    const stat=await lstat(filePath);
    if(!stat.isFile()||stat.isSymbolicLink()||stat.nlink!==1) throw Error("Invalid durable database.");
  }catch{
    process.stderr.write("Existing managed Host recovery database unavailable. No project or database was created or repaired.\n");
    process.exitCode=1;return;
  }
  const forwarded=[filePath,managedRoot,...rest];
  if(forwardInspect||forwardRecover) await runForwardTransitionRecovery(forwarded);
  else if(inspect) await runOfflineTransitionInspection(forwarded);
  else await runOfflineGuestReconciliation(forwarded);
}

if(import.meta.main) await main(process.argv.slice(2));
