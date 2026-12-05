#!/usr/bin/env node
// Offline read-only review. Save/close Unity and stop competing writers first.
import {previewOfflineGuestRebind} from "./guest-transition-rebind.mjs";
const args=process.argv.slice(2);
if(args.length!==8){
  process.stderr.write("Usage: node project-peer/src/guest-transition-rebind-preview-cli.mjs <managed-root> <launcher-state-root> <project-id> <project-uuid> <transition-id> <previous-descriptor-hash> <candidate-descriptor-hash> <previous|candidate>\n");
  process.exitCode=2;
}else{
  const [managedRoot,stateRoot,projectId,projectUuid,transitionId,previousDescriptorHash,candidateDescriptorHash,targetSide]=args;
  try{
    const result=await previewOfflineGuestRebind({request:{managedRoot,stateRoot,projectId,projectUuid,
      transitionId,previousDescriptorHash,candidateDescriptorHash},targetSide});
    process.stdout.write(JSON.stringify(result,null,2)+"\n");
  }catch(error){
    process.stderr.write(error?.code==="guest_transition_saved_work_review_required"
      ?"Saved files differ. Preserve local work and use separate-copy review.\n"
      :"Both retained Project versions could not be verified. No selection or repair was attempted.\n");
    process.exitCode=1;
  }
}
