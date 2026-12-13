// Explicit local whole-Scene resolution, never a publication or admission.
// Tokens bind a choice to exact captured/signed inputs, not a mutable report.
import { sha256 } from "./hash.mjs";
import { fail, throwIfDownloadCancelled } from "./errors.mjs";

const offerLimit=200;
export function applyRecoverySceneChoices(plan,semanticReview,{
  previousDescriptorHash,currentDescriptorHash,localManifestHash,takeGuestTokens,signal,
}) {
  const conflicts=new Set(plan.conflicts.map(row=>row.path));
  const reasons=new Map(semanticReview.unresolved.map(row=>[row.path,row.reason]));
  const preserved=new Map(plan.recovery.map(file=>[file.path,file]));
  const candidate=new Map(plan.files.map(file=>[file.path,file]));
  const offers=[], selected=[], replacedHost=[], replacements=new Map();
  const offered=new Map();
  let eligible=0;
  for(const entry of plan.mergeCandidates) {
    throwIfDownloadCancelled(signal);
    // Limit initial resolution to same-path Scenes, not Prefab sources,
    // moves, metadata/deletion conflicts, or dependency-blocked assets.
    if (!/\.unity$/iu.test(entry.name)||!conflicts.has(entry.name)||!reasons.has(entry.name)) continue;
    const meta=entry.name+".meta";
    const guest=preserved.get(entry.name),host=candidate.get(entry.name);
    const guestMeta=preserved.get(meta),hostMeta=candidate.get(meta);
    if (!guest||!host||!guestMeta||!hostMeta||
        guest.fileHash!==entry.local.fileHash||host.fileHash!==entry.host.fileHash||
        guestMeta.fileHash!==hostMeta.fileHash) continue;
    eligible++;
    if(offers.length===offerLimit) continue;
    const token=sha256(Buffer.from(JSON.stringify(["teamforge-scene-choice-v1",previousDescriptorHash,
      currentDescriptorHash,localManifestHash,entry.name,entry.base.fileHash,guest.fileHash,host.fileHash,guestMeta.fileHash])));
    const row={path:entry.name,token,reason:reasons.get(entry.name),guestHash:guest.fileHash,hostHash:host.fileHash,metaHash:guestMeta.fileHash};
    offers.push(row);
    offered.set(token,{row,guest,host,hostMeta});
  }
  // Validate the entire batch first. A changed source snapshot, resolved
  // conflict or ineligible path invalidates the old offer.
  if(takeGuestTokens.some(token=>!offered.has(token)))
    fail("stale_recovery_choice","A selected Scene no longer matches the offered recovery choice. Review a fresh draft first.");
  for(const token of takeGuestTokens) {
    throwIfDownloadCancelled(signal);
    const {row,guest,host,hostMeta}=offered.get(token);
    replacements.set(row.path,guest);
    replacedHost.push(host,hostMeta);
    selected.push({...row,choice:"take_guest_whole_scene",requiresUnityReview:true});
  }
  plan.files=plan.files.map(file=>replacements.get(file.path)??file);
  plan.conflicts=plan.conflicts.filter(row=>!replacements.has(row.path));
  semanticReview.unresolved=semanticReview.unresolved.filter(row=>!replacements.has(row.path));
  // Keep original Guest conflict copies, even after selection. Neither
  // input is lost; Host's exact signed Scene is separately materialized.
  return {replacedHost,report:{eligible,omitted:eligible-offers.length,
    offers:offers.filter(row=>!replacements.has(row.path)),selected,requiresUnityReview:true}};
}
