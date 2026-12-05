#!/usr/bin/env node
import path from "node:path";
import {isDeepStrictEqual} from "node:util";
import {previewOfflineGuestRebind} from "./guest-transition-rebind.mjs";
import {createGuestTransitionRecoveryCopy} from "./guest-transition-recovery-copy.mjs";
import { fileURLToPath } from "node:url";
import {inspectGuestTransition} from "./guest-transition-inspection.mjs";
import {prepareGuestParticipantIdentity,reviewOrSignLocalGuestReceipt,selectLocalGuestRecoveryVersion} from "./guest-participant-identity.mjs";
import { PRODUCT_VERSION } from "./constants.mjs";
import { TeamForgePeerError, fail } from "./errors.mjs";
import { guestErrorInfo, TeamForgeGuestOrchestrator } from "./guest-orchestrator.mjs";

const MAXIMUM_FRAME_BYTES = 1_048_576;
const FRAME_KEYS = Object.freeze({
  health: ["id", "type"],
  prepare_transition_identity: ["id","type","managedRoot","stateRoot","projectUuid","baselineRevision","manifestHash"],
  preview_transition_selection: ["id","type","managedRoot","stateRoot","challenge"],
  select_transition_version: ["id","type","managedRoot","stateRoot","challenge","review","currentHostDecisionAttested","allWritersStoppedAttested"],
  preview_transition_receipt: ["id","type","managedRoot","stateRoot","challenge"],
  sign_transition_receipt: ["id","type","managedRoot","stateRoot","challenge","review"],
  inspect_transition: ["id","type","managedRoot","stateRoot","projectId","projectUuid","transitionId","previousDescriptorHash","candidateDescriptorHash"],
  preview_transition_rebind: ["id","type","managedRoot","stateRoot","projectId","projectUuid","transitionId","previousDescriptorHash","candidateDescriptorHash","targetSide"],
  preview_recovery_copy: ["id","type","managedRoot","stateRoot","projectId","projectUuid","transitionId","previousDescriptorHash","candidateDescriptorHash","recoveryParent","targetSide"],
  create_recovery_copy: ["id","type","managedRoot","stateRoot","projectId","projectUuid","transitionId","previousDescriptorHash","candidateDescriptorHash","recoveryParent","targetSide","review"],
  inspect: ["id", "invite", "managedRoot", "stateRoot", "type"],
  start: ["authenticationToken", "id", "invite", "managedRoot", "reviewProjectUpdate", "stateRoot", "type"],
  trust: ["approved", "challengeId", "id", "type"],
  review_project_update: ["approved", "challengeId", "id", "type"],
  pause: ["id", "type"],
  resume: ["id", "type"],
  cancel: ["id", "type"],
  shutdown: ["id", "type"],
});
const OPTIONAL_START_KEYS = new Set(["authenticationToken", "reviewProjectUpdate"]);

function exactKeys(frame, expected) {
  return Object.keys(frame).every((key) => expected.includes(key)) &&
    expected.every((key) => OPTIONAL_START_KEYS.has(key) || Object.hasOwn(frame, key));
}

function validateFrame(frame) {
  if (!frame || typeof frame !== "object" || Array.isArray(frame) ||
      typeof frame.id !== "string" || frame.id.length < 1 || frame.id.length > 128 ||
      /[\u0000-\u001f\u007f]/u.test(frame.id) || !Object.hasOwn(FRAME_KEYS, frame.type) ||
      !exactKeys(frame, FRAME_KEYS[frame.type])) {
    fail("invalid_guest_request", "Guest bridge request fields are invalid.");
  }
  if (["inspect", "start"].includes(frame.type) &&
      (![frame.invite, frame.managedRoot, frame.stateRoot].every((value) => typeof value === "string"))) {
    fail("invalid_guest_request", "Guest inspect/start request values are invalid.");
  }
  if (frame.type === "start" && Object.hasOwn(frame, "reviewProjectUpdate") &&
      typeof frame.reviewProjectUpdate !== "boolean") {
    fail("invalid_guest_request", "Guest Project update review option must be a boolean.");
  }
  if (["trust", "review_project_update"].includes(frame.type) &&
      (typeof frame.challengeId !== "string" || typeof frame.approved !== "boolean")) {
    fail("invalid_guest_request", "Guest review response is invalid.");
  }
  return frame;
}

function parseFrame(line) {
  if (typeof line !== "string" || Buffer.byteLength(line, "utf8") > MAXIMUM_FRAME_BYTES) {
    fail("invalid_guest_request", "Guest bridge request is too large.");
  }
  try {
    return validateFrame(JSON.parse(line));
  } catch (error) {
    if (error?.code) throw error;
    fail("invalid_guest_request", "Guest bridge request is not valid JSON.");
  }
}

// Decode LF/CR/CRLF byte frames without asking readline to retain an
// arbitrarily large line. An oversized frame is discarded until its delimiter;
// no request bytes or partial UTF-8 characters enter diagnostics.
async function* readGuestFrames(input) {
  const frameBuffer = Buffer.alloc(MAXIMUM_FRAME_BYTES);
  let bytes = 0;
  let oversized = false;
  let skipLineFeed = false;
  for await (const value of input) {
    const chunk = Buffer.isBuffer(value) ? value : Buffer.from(value);
    if (chunk.length === 0) continue;
    let cursor = 0;
    if (skipLineFeed) {
      if (chunk[0] === 10) cursor = 1;
      skipLineFeed = false;
    }
    while (cursor < chunk.length) {
      let end = cursor;
      while (end < chunk.length && chunk[end] !== 10 && chunk[end] !== 13) end++;
      if (!oversized) {
        const length = end - cursor;
        if (bytes + length > MAXIMUM_FRAME_BYTES) {
          bytes = 0;
          oversized = true;
        } else if (length) {
          chunk.copy(frameBuffer, bytes, cursor, end);
          bytes += length;
        }
      }
      if (end === chunk.length) break;
      const carriageReturn = chunk[end] === 13;
      yield oversized
        ? { oversized: true }
        : { line: frameBuffer.toString("utf8", 0, bytes) };
      bytes = 0;
      oversized = false;
      cursor = end + 1;
      if (carriageReturn) {
        if (cursor < chunk.length && chunk[cursor] === 10) cursor++;
        else if (cursor === chunk.length) skipLineFeed = true;
      }
    }
  }
  if (oversized) yield { oversized: true };
  else if (bytes > 0) yield { line: frameBuffer.toString("utf8", 0, bytes) };
}

export async function runGuestBridge({
  input = process.stdin,
  output = process.stdout,
  forbiddenRoots = [],
  orchestrator = new TeamForgeGuestOrchestrator({ forbiddenRoots }),
} = {}) {
  const operations = new Set();
  let activeStartId = "";
  let localOperationBusy=false;
  let copyCancellation=null;
  let receiptCancellation=null;
  let closing = false;
  let closeResolve;
  const closed = new Promise((resolve) => { closeResolve = resolve; });
  const write = (value) => output.write(`${JSON.stringify(value)}\n`);
  const finishIfIdle = () => {
    if (closing && operations.size === 0) closeResolve();
  };
  const track = (promise) => {
    operations.add(promise);
    promise.finally(() => {
      operations.delete(promise);
      finishIfIdle();
    }).catch(() => {});
  };
  const guestEvent = ({ operationId, ...event }) => {
    // A prior run can still have an asynchronous callback after the next start.
    // Only the currently active orchestrator run may own the bridge request ID.
    if (activeStartId && operationId && operationId === orchestrator.active?.operationId) {
      write({ id: activeStartId, ...event });
    }
  };
  orchestrator.on("guestEvent", guestEvent);

  const terminalError = (id, error, secrets = []) => write({
    id,
    event: "error",
    error: guestErrorInfo(error, { secrets, diagnostics: orchestrator.diagnostics?.() ?? {} }),
  });
  const command = (frame) => {
    if (frame.type === "start") {
      const id = frame.id;
      if (activeStartId || localOperationBusy) {
        // The orchestrator rejects overlapping receives, but changing this ID
        // before that rejection would misattribute or drop the first run's events.
        terminalError(id, new TeamForgePeerError(
          "guest_operation_busy", "Another Guest receive operation is already running.",
        ));
        return;
      }
      activeStartId = id;
      const promise = orchestrator.start({
        invite: frame.invite,
        managedRoot: frame.managedRoot,
        stateRoot: frame.stateRoot,
        authenticationToken: frame.authenticationToken ?? "",
        reviewProjectUpdate: frame.reviewProjectUpdate ?? false,
      }).then((result) => {
        write({ id, event: "complete", result });
      }).catch((error) => {
        terminalError(id, error, [frame.authenticationToken ?? ""]);
      }).finally(() => {
        if (activeStartId === id) activeStartId = "";
      });
      track(promise);
      return;
    }
    const promise = (async () => {
      try {
        let result;
        switch (frame.type) {
          case "health":
            result = {
              ready: true,
              bridge: "teamforge-guest-bridge-v1",
              productVersion: PRODUCT_VERSION,
              backend: "project-peer",
              runtimeStrategy: "bundled-verified-only",
            };
            break;
          case "prepare_transition_identity":
            if(activeStartId||localOperationBusy||orchestrator.active)
              fail("guest_operation_busy","Finish the current Guest operation first.");
            localOperationBusy=true;
            try{
              result=await prepareGuestParticipantIdentity({managedRoot:frame.managedRoot,stateRoot:frame.stateRoot,
                projectUuid:frame.projectUuid,baselineRevision:frame.baselineRevision,manifestHash:frame.manifestHash,forbiddenRoots});
            }catch(error){
              // Do not return filesystem paths or key-parser details.
              fail(error?.code==="guest_participant_identity_busy"?error.code:"guest_participant_identity_unavailable",
                "Could not prepare the local participant identity. Existing keys were preserved.");
            }finally{localOperationBusy=false;}
            break;
          case "preview_transition_selection":
          case "select_transition_version": {
            if(activeStartId||localOperationBusy||orchestrator.active)
              fail("guest_operation_busy","Finish the current Guest operation first.");
            localOperationBusy=true;
            receiptCancellation=new AbortController();
            try{
              const preview=frame.type==="preview_transition_selection";
              if(!preview&&(frame.currentHostDecisionAttested!==true||frame.allWritersStoppedAttested!==true))
                fail("guest_transition_selection_review_required","Explicit offline recovery confirmation is required.");
              let review;
              const selected=await selectLocalGuestRecoveryVersion({managedRoot:frame.managedRoot,stateRoot:frame.stateRoot,
                challenge:frame.challenge,forbiddenRoots,signal:receiptCancellation.signal,
                approve:async summary=>{
                  review=summary;
                  return !preview&&isDeepStrictEqual(summary,frame.review);
                }});
              if(preview&&selected.status==="guest_transition_rebind_declined"&&review)
                result={...selected,status:"guest_transition_selection_review",review};
              else if(!preview&&selected.status==="guest_transition_rebind_declined")
                result={...selected,status:"guest_transition_selection_review_changed"};
              else if(!preview&&["guest_transition_rebound","guest_transition_already_selected"].includes(selected.status))
                result=selected;
              else fail("guest_transition_selection_review_required","The exact offline review is unavailable.");
            }catch{
              fail("guest_transition_selection_unavailable",
                "Selection could not complete or be confirmed. Preserve both versions, keep writers stopped and inspect recovery with your Host.");
            }finally{receiptCancellation=null;localOperationBusy=false;}
            break;
          }
          case "preview_transition_receipt":
          case "sign_transition_receipt": {
            if(activeStartId||localOperationBusy||orchestrator.active)
              fail("guest_operation_busy","Finish the current Guest operation first.");
            localOperationBusy=true;
            receiptCancellation=new AbortController();
            try{
              const sign=frame.type==="sign_transition_receipt";
              const data=await reviewOrSignLocalGuestReceipt({managedRoot:frame.managedRoot,stateRoot:frame.stateRoot,
                challenge:frame.challenge,review:frame.review,sign,forbiddenRoots,signal:receiptCancellation.signal});
              result=sign?{status:"guest_transition_receipt_signed",receipt:data,editorResumePermitted:false}
                :{status:"guest_transition_receipt_review",review:data,editorResumePermitted:false};
            }catch{
              fail("guest_transition_receipt_unavailable",
                "Could not verify the signed Host round and selected saved version with the enrolled local key. No Project change was attempted.");
            }finally{receiptCancellation=null;localOperationBusy=false;}
            break;
          }
          case "inspect_transition":
            if(activeStartId||localOperationBusy||orchestrator.active)
              fail("guest_operation_busy","Finish the current Guest operation first.");
            localOperationBusy=true;
            try{
              result=await inspectGuestTransition({managedRoot:frame.managedRoot,stateRoot:frame.stateRoot,
                projectId:frame.projectId,projectUuid:frame.projectUuid,transitionId:frame.transitionId,
                previousDescriptorHash:frame.previousDescriptorHash,candidateDescriptorHash:frame.candidateDescriptorHash,
                forbiddenRoots});
            }catch{
              fail("guest_transition_inspection_unavailable",
                "Could not inspect the saved Project transition. No repair was attempted.");
            }finally{localOperationBusy=false;}
            break;
          case "preview_transition_rebind": {
            if(activeStartId||localOperationBusy||orchestrator.active)
              fail("guest_operation_busy","Finish the current Guest operation first.");
            localOperationBusy=true;
            try{
              const {managedRoot,stateRoot,projectId,projectUuid,transitionId,
                previousDescriptorHash,candidateDescriptorHash,targetSide}=frame;
              result=await previewOfflineGuestRebind({
                request:{managedRoot,stateRoot,projectId,projectUuid,transitionId,
                  previousDescriptorHash,candidateDescriptorHash},targetSide,forbiddenRoots,
              });
            }catch(error){
              if(error?.code==="guest_transition_saved_work_review_required")
                fail(error.code,"Saved files differ. Preserve local work and use separate-copy review.");
              fail("guest_transition_rebind_review_unavailable",
                "Could not verify both retained Project versions. No selection or repair was attempted.");
            }finally{localOperationBusy=false;}
            break;
          }
          case "preview_recovery_copy":
          case "create_recovery_copy": {
            if(activeStartId||localOperationBusy||orchestrator.active)
              fail("guest_operation_busy","Finish the current Guest operation first.");
            localOperationBusy=true;
            try{
              const {managedRoot,stateRoot,projectId,projectUuid,transitionId,
                previousDescriptorHash,candidateDescriptorHash,recoveryParent,targetSide}=frame;
              let review;
              const preview=frame.type==="preview_recovery_copy";
              copyCancellation=new AbortController();
              const copy=await createGuestTransitionRecoveryCopy({
                request:{managedRoot,stateRoot,projectId,projectUuid,transitionId,previousDescriptorHash,candidateDescriptorHash},
                recoveryParent,targetSide,forbiddenRoots,signal:copyCancellation.signal,
                approve:async summary=>{
                  review=summary;
                  // Never create a directory for preview, or if a new review
                  // disagrees with what the local user explicitly approved.
                  return !preview && isDeepStrictEqual(summary,frame.review);
                },
              });
              if(preview && copy.status==="guest_recovery_declined" && review)
                result={status:"guest_recovery_copy_review",review};
              else if(!preview && copy.status==="guest_recovery_declined")
                result={status:"guest_recovery_copy_review_changed",editorResumePermitted:false};
              else if(!preview && ["guest_recovery_copy_created","guest_recovery_copy_incomplete"].includes(copy.status))
                result={status:copy.status,recoveryRoot:copy.recoveryRoot,review,
                  originalPreserved:true,editorResumePermitted:false};
              else fail("guest_recovery_review_required","The recovery copy could not be verified.");
            }catch{
              fail("guest_recovery_review_required","Could not verify the separate recovery copy. Keep all existing files and review the selected folder.");
            }finally{copyCancellation=null;localOperationBusy=false;}
            break;
          }
          case "inspect":
            result = await orchestrator.inspect({
              invite: frame.invite,
              managedRoot: frame.managedRoot,
              stateRoot: frame.stateRoot,
            });
            break;
          case "trust":
            result = orchestrator.trust({ challengeId: frame.challengeId, approved: frame.approved });
            break;
          case "review_project_update":
            result = orchestrator.reviewProjectUpdate({ challengeId: frame.challengeId, approved: frame.approved });
            break;
          case "pause": result = orchestrator.pause(); break;
          case "resume": result = orchestrator.resume(); break;
          case "cancel": result = orchestrator.cancel(); break;
          case "shutdown":
            copyCancellation?.abort();
            receiptCancellation?.abort();
            result = orchestrator.cancel();
            closing = true;
            break;
          default: fail("invalid_guest_request", "Guest bridge request type is unsupported.");
        }
        write({ id: frame.id, event: "complete", result });
      } catch (error) {
        terminalError(frame.id, error);
      }
    })();
    track(promise);
  };

  try {
    // Do not await command operations here: pause/cancel/trust must remain
    // responsive while a Guest receive is still in progress.
    for await (const next of readGuestFrames(input)) {
      if (closing) break;
      let frame;
      try {
        if (next.oversized) {
          fail("invalid_guest_request", "Guest bridge request is too large.");
        }
        frame = parseFrame(next.line);
      } catch (error) {
        terminalError("", error);
        continue;
      }
      command(frame);
      if (closing) break; // shutdown must not wait for stdin EOF.
    }
  } finally {
    closing = true;
    orchestrator.cancel();
    finishIfIdle();
    await closed;
  }
  orchestrator.off("guestEvent", guestEvent);
}

const isMain = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (isMain) {
  runGuestBridge().catch((error) => {
    process.stderr.write(`TeamForge Guest bridge stopped: ${error?.code ?? "guest_bridge_failed"}\n`);
    process.exitCode = 1;
  });
}
