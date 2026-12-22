// A bounded human-readable inventory of a detached draft. JSON remains the
// completion marker and detailed evidence. This never grants merge/rejoin
// permission or treats the displayed related paths as independent choices.
import { throwIfDownloadCancelled } from "./errors.mjs";

const limit = 1024 * 1024;
const rowLimit = 200;
const pathsPerGroup = 12;
const unit = value => value.replace(/\.meta$/iu,"").toLowerCase();
const quote = value => JSON.stringify(value).replace(/[\p{Cc}\p{Cf}\u2028\u2029]/gu,
  char=>"\\u{"+char.codePointAt(0).toString(16)+"}");

export function createRecoveryReviewGuide(report, plan, signal) {
  const lines = [];
  let bytes = 0, truncated = false;
  function add(line = "") {
    const size = Buffer.byteLength(line+"\n");
    if (bytes+size > limit-512) {truncated=true;return false;}
    lines.push(line);
    bytes+=size;
    return true;
  }
  function section(title,rows,format) {
    add(); add(title+" ("+rows.length+")");
    let shown=0;
    for (const row of rows) {
      throwIfDownloadCancelled(signal);
      if (shown===rowLimit || !add(format(row))) break;
      shown++;
    }
    if (shown<rows.length) {
      truncated=true;
      add("  "+(rows.length-shown)+" additional entries not shown.");
    }
  }
  const candidate=new Map(), local=new Map();
  for (const [index,files] of [[candidate,plan.files],[local,plan.recovery]]) {
    for (const file of files) {
      throwIfDownloadCancelled(signal);
      const key=unit(file.path);
      if(!index.has(key)) index.set(key,[]);
      index.get(key).push(file.path);
    }
  }
  const groups=new Map();
  for (const row of report.conflicts) {
    throwIfDownloadCancelled(signal);
    const key=plan.reviewRoot(unit(row.path));
    if(!groups.has(key)) groups.set(key,[]);
    groups.get(key).push(row);
  }
  const semantic=new Map(report.semanticReview.unresolved.map(row=>[row.path,row.reason]));
  add("TEAMFORGE — REVIEW YOUR RECOVERED WORK");
  add("Detached draft, NOT an approved or joined project.");
  add("Older revision "+report.previousRevision+" -> current signed revision "+report.currentRevision);
  add("Applied paths: "+report.applied.length+" | Already equal: "+report.alreadyEqual.length+
    " | Remaining conflicting paths: "+report.conflicts.length+" | Scene/Prefab text merges: "+report.semanticReview.merged.length);
  add("Possible reference issues: "+report.referenceReview.potentialIssues+
    " | Unverified reference occurrences: "+report.referenceReview.unverified);
  add();
  add("1. Keep both original projects. Newer unsent edits and unsaved Editor state are NOT included.");
  add("2. Review candidate/ (the proposed project) and unmerged-local/ (preserved Guest files, if any).");
  add("3. Compare related asset and .meta files together. A deleted Guest path is a proposed deletion, not a missing backup.");
  add("4. Resolve renames, folder changes, GUIDs and dependencies together; the groups below are only review hints, not safe independent actions.");
  add("5. Review all text merges, ID mappings, references, script/package trust and Unity import/compile before using the draft.");
  add("6. Do not copy this draft over a managed Project or add a signed identity marker. It is not an automatic rejoin.");
  add();
  add("CONFLICT REVIEW GROUPS ("+groups.size+")");
  let shownGroups=0;
  for (const [root,rows] of groups) {
    throwIfDownloadCancelled(signal);
    if (shownGroups===rowLimit) break;
    const keys=plan.reviewAliases(root)??[root];
    const describe=(index,prefix)=>{
      let total=0;
      const names=[];
      for (const key of keys) {
        for (const name of index.get(key)??[]) {
          total++;
          if(names.length<pathsPerGroup) names.push(quote(prefix+"/"+name));
        }
      }
      if(total>names.length) truncated=true;
      return total ? names.join(", ")+(total>names.length?" (+"+(total-names.length)+" more)":"") : "(none at these related paths)";
    };
    const details=rows.slice(0,pathsPerGroup).map(row=>"  "+quote(row.path)+
      (row.localDeleted?" — Guest deletion":" — Guest change")+
      (semantic.has(row.path)?" ["+semantic.get(row.path)+"]":row.reason?" ["+row.reason+"]":""));
    if(rows.length>details.length) {
      truncated=true;
      details.push("  "+(rows.length-details.length)+" additional conflicting paths in this group.");
    }
    if(!add(["Group "+(shownGroups+1),...details,"  Candidate: "+describe(candidate,"candidate"),
      "  Preserved: "+describe(local,"unmerged-local"),""].join("\n"))) break;
    shownGroups++;
  }
  if(shownGroups<groups.size) {truncated=true;add((groups.size-shownGroups)+" additional groups not shown.");}
  if (report.sceneChoiceReview) {
    section("EXPLICIT WHOLE-SCENE CHOICES — new draft only",report.sceneChoiceReview.offers,row=>
      "  "+quote(row.path)+" ["+row.reason+"]\n  Take Guest token: "+row.token);
    if(report.sceneChoiceReview.omitted) add("  Additional eligible choices not offered: "+report.sceneChoiceReview.omitted);
    add("Advanced CLI: repeat recovery with --take-guest TOKEN[,TOKEN] after comparing the exact files.");
    add("Include all previously selected tokens again if you want to retain their choices in the new draft.");
    add("This replaces whole Scenes only in a new detached draft; it does not merge properties or join a session.");
    section("SELECTED GUEST SCENES — review again",report.sceneChoiceReview.selected,row=>
      "  "+quote(row.path)+" — Guest selected; exact Host file and .meta in replaced-host/.");
  }
  section("TEXT MERGES — inspect before use",report.semanticReview.merged,row=>
    "  "+quote(row.path)+" ["+row.kind+"]"+(row.remappedFileIds?.length?
      " — "+row.remappedFileIds.length+" ID remaps; original Guest review copy retained. See JSON mappings.":""));
  section("PREFAB DEPENDENCY CONFLICTS (sample)",report.prefabDependencyReview.samples,row=>
    "  "+quote(row.dependentPath??row.unit)+" ["+row.reason+"; depth "+row.dependencyDepth+"]");
  if(report.prefabDependencyReview.omittedSamples) add("  Additional dependency samples omitted in JSON: "+report.prefabDependencyReview.omittedSamples);
  section("POSSIBLE REFERENCE ISSUES (sample)",report.referenceReview.issueSamples,row=>
    "  "+quote(row.source)+":"+row.line+" ["+row.status+"; "+(row.kind==="enabledBuildScene"?"enabled build scene":
      row.kind==="buildConfigObject"?"build config "+quote(row.configKey):
      row.kind==="assemblyDefinitionReference"?"assembly definition reference":
      row.kind==="modelMaterialRemap"?(/\.fbx\.meta$/iu.test(row.source)?"FBX":"model")+" material remap":"fileID "+row.fileId)+"]"+
      (row.status==="knownGuidNotIndexed" && row.priorPaths?.length ? " — previously: "+row.priorPaths.slice(0,5).map(quote).join(", ") : ""));
  if(report.referenceReview.omittedIssueSamples) add("  Additional reference samples omitted in JSON: "+report.referenceReview.omittedIssueSamples);
  const names=report.referenceReview.assemblyNameReview;
  if(names?.duplicateNames){
    section("DUPLICATE ASSEMBLY NAMES — candidate definitions",names.samples,row=>
      "  "+quote(row.name)+" — "+row.paths.map(quote).join(", ")+
      (row.definitionCount>row.paths.length?" (+"+(row.definitionCount-row.paths.length)+" more)":""));
    if(names.omittedSamples) add("  Additional duplicate-name groups omitted: "+names.omittedSamples);
    add("  Review assembly names and their references in Unity before compiling. No definition was renamed.");
  }
  const cycles=report.referenceReview.assemblyCycleReview;
  if(cycles?.groupCount){
    section("CIRCULAR ASSEMBLY REFERENCES — candidate GUID-linked groups",cycles.samples,row=>
      "  "+row.definitionCount+" definition(s): "+row.paths.map(quote).join(", ")+
      (row.definitionCount>row.paths.length?" (additional paths omitted)":""));
    if(cycles.omittedSamples) add("  Additional circular groups omitted: "+cycles.omittedSamples);
    add("Review the listed definitions and platform constraints in Unity. No reference was rewritten.");
  }
  const pathReview=report.referenceReview.buildScenePathReview;
  if(pathReview?.mismatchCount){
    section("BUILD SCENE PATH ADVISORIES — GUID still resolves",pathReview.samples,row=>
      "  "+quote(row.source)+":"+row.line+" — saved path: "+quote(row.declaredPath)+"; GUID resolves to: "+quote(row.target)+
      (row.declaredPathOccupiedByDifferentGuid?"; saved path is now occupied by a different Scene GUID. Review both Scenes in Unity.":""));
    if(pathReview.omittedSamples) add("  Additional build scene path advisories omitted in JSON: "+pathReview.omittedSamples);
    add("  Check the Scene list in Unity; this does not establish a missing reference or build failure.");
  }
  add();
  add("Reference coverage: "+JSON.stringify(report.referenceReview.coverage));
  add("Prefab dependency coverage: "+JSON.stringify(report.prefabDependencyReview.coverage));
  add("Unidentified metadata: "+report.guidReview.unidentifiedMetadata.length+
    " | Duplicate GUID groups: "+report.guidReview.duplicateGuids.length);
  // Reserve space for this unconditional footer even when a section hits
  // the byte budget. Paths are escaped plain text, never links or commands.
  lines.push("",truncated?"Preview limited; not all groups or paths are shown.":"Review inventory complete within the preview limits.",
    "See recovery-review.json for detailed conflict paths, merge reasons, mappings and recorded coverage.",
    "The guide records creation-time evidence only. Later edits to the draft are not verified by it.");
  return {text:lines.join("\n")+"\n",groups:groups.size,shownGroups,truncated};
}
