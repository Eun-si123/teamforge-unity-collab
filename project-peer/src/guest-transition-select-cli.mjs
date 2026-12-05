#!/usr/bin/env node
// Local offline selection only. Requires an explicit current Host decision
// and stopped writers; a signed but revoked round is not detectable offline.
import path from "node:path";
import {fileURLToPath} from "node:url";
import {addAbortSignal} from "node:stream";
import {isDeepStrictEqual as equal} from "node:util";
import {readStoredMetadataJson} from "./stored-metadata-reader.mjs";
import {selectLocalGuestRecoveryVersion} from "./guest-participant-identity.mjs";

const MAX_INPUT_BYTES=1_048_576;
const refuse=()=>{throw new Error("Offline selection unavailable.");};
const write=value=>process.stdout.write(JSON.stringify(value)+"\n");
const absolute=value=>typeof value==="string"&&path.isAbsolute(value)&&path.normalize(value)===value;
const forbiddenRoots=[path.resolve(path.dirname(fileURLToPath(import.meta.url)),"../..")];

async function main(){
  const [managedRoot,stateRoot,challengePath,attestation,...extra]=process.argv.slice(2);
  if(extra.length||![managedRoot,stateRoot,challengePath].every(absolute)||attestation!=="--all-writers-stopped"){
    process.stderr.write("Usage: node project-peer/src/guest-transition-select-cli.mjs <absolute-managed-root> <absolute-state-root> <absolute-public-challenge-json> --all-writers-stopped\n");
    process.exitCode=2;return;
  }
  const controller=new AbortController();
  const stop=()=>controller.abort();
  let timer;
  process.once("SIGINT",stop);
  process.once("SIGTERM",stop);
  try{
    const challenge=await readStoredMetadataJson(challengePath,MAX_INPUT_BYTES);
    const result=await selectLocalGuestRecoveryVersion({managedRoot,stateRoot,challenge,forbiddenRoots,
      signal:controller.signal,approve:async review=>{
        timer=setTimeout(stop,Math.max(0,review.expiresAtUnixMs-Date.now()));
        write({status:"guest_transition_selection_review",review,editorResumePermitted:false});
        process.stderr.write("Confirm this exact decision is still current with your stopped Host. Review the retained versions; both saved trees must match. To select, submit JSON with review (exact object above), currentHostDecisionAttested:true and allWritersStoppedAttested:true, then EOF. Empty input declines. No Editor resume is authorized.\n");
        let count=0;
        const chunks=[];
        for await(const chunk of addAbortSignal(controller.signal,process.stdin)){
          count+=chunk.length;if(count>MAX_INPUT_BYTES) refuse();
          chunks.push(chunk);
        }
        controller.signal.throwIfAborted();
        if(!count)return false;
        const confirm=JSON.parse(new TextDecoder("utf-8",{fatal:true}).decode(Buffer.concat(chunks)));
        if(!confirm||typeof confirm!=="object"||Array.isArray(confirm)||
          !equal(Object.keys(confirm).sort(),["allWritersStoppedAttested","currentHostDecisionAttested","review"])||
          confirm.currentHostDecisionAttested!==true||confirm.allWritersStoppedAttested!==true||
          !equal(confirm.review,review)) refuse();
        return true;
      }});
    write(result);
  }catch{
    // An interrupted write can leave durable intent or a changed pointer.
    // Do not claim unchanged state; inspect, preserve, retry exact recovery.
    process.stderr.write("Offline selection did not complete or could not be confirmed. Preserve both versions and local work, keep writers stopped, and inspect the exact recovery intent and current selection with your Host.\n");
    process.exitCode=1;
  }finally{
    clearTimeout(timer);
    process.removeListener("SIGINT",stop);process.removeListener("SIGTERM",stop);
  }
}
await main();
