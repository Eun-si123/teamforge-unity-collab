#!/usr/bin/env python3
"""Require this run's real Collider Editor test and Node peer completion."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

TEST = ("EunSung.TeamForge.Tests.TeamForgeColliderLiveE2ETests."
        "RealServer_ContinuousColliderUndoRemoteApplyAndReconnectRecovery")


def read_bounded(file: Path, maximum: int) -> bytes:
    if file.is_symlink() or not file.is_file():
        raise ValueError("Missing nonredirected Collider evidence file: " + file.name)
    with file.open("rb") as stream:
        data = stream.read(maximum + 1)
    if not data or len(data) > maximum:
        raise ValueError("Invalid Collider evidence size: " + file.name)
    return data


def verify_prefab_placement(evidence: Path, expected_editor: str) -> None:
    def receipt(name):
        data = json.loads(read_bounded(evidence / (name + ".json"), 16384))
        if not isinstance(data, dict):
            raise ValueError("Invalid Prefab evidence record: " + name)
        return data

    request = receipt("request")
    scene = request.get("scenePath")
    if (request.get("unityVersion") != expected_editor or not isinstance(scene, str) or
            not scene.endswith(".unity") or request.get("prefabPath") != scene[:-6] + ".prefab"):
        raise ValueError("Missing actual Prefab fixture request")

    for role in ("active-sender", "sender"):
        active = role == "active-sender"
        placement = receipt("prefab-active-create" if active else "prefab-create")
        admitted = receipt("prefab-" + role + "-admitted")
        ids = admitted.get("ids")
        sources = admitted.get("sourceIds")
        root = admitted.get("rootSourceId")
        guid = admitted.get("guid")
        parts = placement.get("prefabParts")
        marker = "prefabChildActiveIds" if active else "prefabChildScaleIds"
        other = "prefabChildScaleIds" if active else "prefabChildActiveIds"
        if (not isinstance(ids, list) or len(ids) != 2 or
                any(not isinstance(v, str) or not v.startswith("tf:") for v in ids) or ids[0] == ids[1] or
                not isinstance(sources, list) or len(sources) != 2 or
                any(not isinstance(v, str) or not re.fullmatch(r"-?[0-9]+", v) for v in [root, *sources]) or
                len(set([root, *sources])) != 3 or not isinstance(guid, str) or
                not re.fullmatch(r"[0-9a-f]{32}", guid) or not isinstance(parts, list) or len(parts) != 2 or
                any(not isinstance(part, dict) for part in parts)):
            raise ValueError("Invalid Prefab sender identity evidence")
        order = "".join(f"{guid}:{v}:{2 if i == 0 else 0}\n" for i, v in enumerate([root, *sources]))
        if (placement.get("kind") != "create_object" or not admitted.get("operationId") or
                placement.get("operationId") != admitted.get("operationId") or
                placement.get("prefabAssetGuid") != guid or
                placement.get("prefabSourceOrderHash") != hashlib.sha256(order.encode()).hexdigest() or
                [part.get("objectId") for part in parts] != ids or
                placement.get(marker) != [ids[1 if active else 0]] or other in placement or
                placement.get("activeState") != ("active" if active else "inactive") or
                [part.get("activeState") for part in parts] != ["active", "active" if active else "inactive"]):
            raise ValueError("Prefab sender evidence does not identify the expected child override")

    for role in ("active-matching", "matching", "reordered"):
        sent = receipt("prefab-" + role + "-sent")
        revision = sent.get("serverRevision")
        if (sent.get("operationId") != "place-" + role or sent.get("signedScene") is not True or
                sent.get("matchesSignedPrefab") is not (role != "reordered") or
                type(revision) is not int or revision <= 0):
            raise ValueError("Incomplete signed Prefab receiver evidence: " + role)
    print("PASS: actual native Prefab sender and signed matching/reordered Editor fixture "
          "(one Editor + Node peer; not two-PC evidence)")


def verify(results: Path, evidence: Path, source_sha: str, expected_editor: str, *, require_automatic_reconnect: bool = False,
           require_prefab_placement: bool = False) -> None:
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+[abfp][0-9]+", expected_editor):
        raise ValueError("An exact Unity Editor version is required")
    raw = read_bounded(results, 16 * 1024 * 1024)
    if b"<!DOCTYPE" in raw.upper() or b"<!ENTITY" in raw.upper():
        raise ValueError("Disallowed NUnit XML declaration")
    root = ET.fromstring(raw)
    all_cases = list(root.iter("test-case"))
    cases = [case for case in all_cases if case.get("fullname") == TEST]
    if (root.tag != "test-run" or len(cases) != 1 or cases[0].get("result") != "Passed" or
            root.get("failed") != "0" or root.get("inconclusive") != "0" or
            root.get("total") != str(len(all_cases))):
        raise ValueError("Actual production Collider Unity test did not execute and pass exactly once")
    editor = json.loads(read_bounded(evidence / "result.json", 16384))
    peer = json.loads(read_bounded(evidence / "fixture-result.json", 16384))
    remote = json.loads(read_bounded(evidence / "peer-result.json", 16384))
    if editor.get("unityVersion") != expected_editor or peer.get("unityVersion") != expected_editor:
        raise ValueError("Collider evidence does not match the expected Unity Editor " + expected_editor)
    if (editor.get("passed") is not True or editor.get("editorCount") != 1 or
            editor.get("nodePeerCount") != 1 or
            any(editor.get(check) is not True for check in (
                "continuousEdit", "conditionalUndoRedo", "remoteApply", "nativeUndoConflict",
                "pendingAckLossRecovery", "reconnectRecovery")) or
            peer.get("passed") is not True or peer.get("remoteCommitted") is not True or
            peer.get("evidenceClass") != "one-unity-editor-plus-node-peer" or
            peer.get("sourceSha") != source_sha or not source_sha or
            remote.get("remoteCommitted") is not True):
        raise ValueError("Collider Editor/peer evidence is incomplete or inconsistent")
    if require_automatic_reconnect:
        interrupted = json.loads(read_bounded(evidence / "relay-interrupted.json", 16384))
        released = json.loads(read_bounded(evidence / "relay-released.json", 16384))
        blocked = released.get("blockedAttempts")
        if (editor.get("automaticReconnect") is not True or interrupted.get("closed") is not True or
                released.get("released") is not True or type(blocked) is not int or blocked <= 0):
            raise ValueError("Automatic Collider reconnect evidence is incomplete")
        print("PASS: automatic reconnect after isolated loopback relay interruption (not physical NIC evidence)")
    if require_prefab_placement:
        verify_prefab_placement(evidence, expected_editor)
    print("PASS: production Collider roundtrip, conditional Undo/Redo and reconnect; "
          "one Unity Editor + Node peer (not two-Editor field evidence)")


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--results", type=Path, required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--source-sha", required=True)
    parser.add_argument("--editor", required=True, help="Exact Editor version selected for this run")
    parser.add_argument("--require-automatic-reconnect", action="store_true")
    parser.add_argument("--require-prefab-placement", action="store_true")
    args = parser.parse_args()
    try:
        verify(args.results, args.evidence, args.source_sha, args.editor, require_automatic_reconnect=args.require_automatic_reconnect,
               require_prefab_placement=args.require_prefab_placement)
    except (OSError, ValueError, ET.ParseError) as error:
        print("Collider E2E evidence refused: " + str(error), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
