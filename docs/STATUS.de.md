# Aktueller TeamForge-Status

**Späterer Quellcode-Stand vom 11.12.2026 (keine Veröffentlichung):** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) bleibt offen. Der aktuelle Quellcode und die Tests belegen folgende unterschiedliche Arbeitsabläufe:

| Übliche Aktion in Unity | Aktueller Funktionsumfang | Überprüfter Umfang |
| --- | --- | --- |
| Eine vorhandene gespeicherte Prefab-Instanz bearbeiten | Umbenennen, das Aktiv-Kontrollkästchen und Tag/Layer/Static lassen sich synchronisieren und als Eigenschafts-Overrides speichern. Ohne Entpacken kann nur das äußerste Wurzelobjekt einen anderen Parent oder eine andere Reihenfolge erhalten oder gelöscht werden. Das native Erstellen neuer Instanzen, die Bearbeitung im Prefab-Modus und die Wiederherstellung noch laufender Instanzänderungen nach einem Editor-Absturz sind nicht enthalten. | EditMode-Tests in drei Unity-Versionen für [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) decken Umbenennung und Overrides, die Ablehnung von Positionsänderungen innerhalb der Instanz sowie das Nachholen einer Löschung in beiden Reihenfolgen (Kind oder Wurzel zuerst) ab. |
| Das Wurzelobjekt eines gemeinsam genutzten, gespeicherten Prefabs löschen, nachdem ein Gast lokal ein Kindobjekt hinzugefügt hat | TeamForge lehnt die Löschung ab, bevor lokal hinzugefügte Kind-GameObjects entfernt werden, sowohl bei der Live-Anwendung als auch beim Nachholen. Der blockierte Vorgang wird nicht automatisch wiederholt; unveröffentlichte Komponenten- und Eigenschaftsänderungen sind dadurch nicht generell geschützt. | EditMode-Tests in drei Unity-Versionen für [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) decken beide Pfade ohne Primitive Template Sync und einen erneuten Versuch nach Entfernung des lokal hinzugefügten Objekts ab. |
| Eine große Hierarchie oder einen Transform-Snapshot für später Beitretende teilen | Editoren mit ausgehandelter Unterstützung für mehrteilige Nachrichten können Hierarchie-Initialdaten senden und Hierarchie- oder Transform-Snapshots empfangen, die größer als eine einzelne Nachricht sind. Separate Grenzwerte für Datensätze und Bytes gelten weiterhin. Kompatibilität und die Teilnahme an der Collider-Synchronisierung werden gesondert geprüft; nicht jede große Szene kann deshalb beitreten. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166), [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168): geprüft wurden die Weiterleitung von Nachrichten in Unity und der spätere Beitritt serverseitig. Die vollständige Zusammenarbeit an einer großen Szene mit zwei Editoren auf physischen PCs wurde nicht geprüft. |

Dies sind Quellcode- und automatisierte Testergebnisse des Hauptzweigs, kein aktualisiertes r11-Paket und keine neue Abnahme mit zwei PCs unter realen Bedingungen. Der frühere Stand unten dokumentiert die damalige Kapazität, nicht das aktuelle Limit für mehrteilige Hierarchien.

> Quellcode-Stand 11.12.2026 (kein neues Release): #1153 teilt das Aktiv-Kontrollkästchen eines GameObjects zwischen Editoren und erhält es bei der dauerhaften Wiederherstellung; #1155 lehnt einen älteren Hierarchy-Editor ab, der ein inaktives Objekt nicht darstellen kann. Mit #1154 und #1157 kann eine echte gespeicherte Scene mit bis zu 512 Box/SphereCollidern der Collider-Zusammenarbeit beitreten; vorher wurden schon etwa 250 Collider oder etwa 1.200 gerenderte Objekte abgelehnt. #1156 lässt eine Session Bewegungen von etwa 1.500 statt 512 verschiedenen Objekten teilen und hebt den dauerhaften Checkpoint auf 8 MiB an. Eine Scene mit mehr als 2.048 GameObjects kann der Collider-Zusammenarbeit weiterhin nicht beitreten, weil die Hierarchy-Synchronisierung höchstens 2.048 pro Session hält. Nachweis: nur Node-Tests und Unity-CI mit einem Editor und Node-Peers. Diese Aktualisierung hat Vorrang vor dem älteren Text unten. Status weiterhin FIELD BLOCKED. [STATUS.md](STATUS.md)

> Quellcode-Stand 10.12.2026 (kein neues Release): Die M1–M5-Integrationskandidaten #620 und #817 wurden ungemergt geschlossen (05.12. und 08.12.2026). main hat daher keinen laufenden M4→M5-Wechsel; ein Coordinator mit einer laufenden dauerhaften M4-Session lehnt einen Wechsel der Baseline im laufenden Betrieb weiterhin ab. Seit #1124 (gemergt am 10.12.2026) schaltet der paketierte Unity-Host-Ablauf in main M1–M4 standardmäßig ein und verschiebt beim Veröffentlichen einer geänderten Baseline den bisherigen Session-Speicher in ein Archiv, ohne etwas zu löschen; r11 enthält das nicht, und es gibt dafür noch keinen Nachweis mit zwei Unity-Editoren oder physischen PCs. Seit r11 (21.11.2026) gibt es kein neues Paket und seit r10 (04.11.2026) keinen Test mit zwei physischen Windows-PCs. #1144 erweitert diesen standardmäßig aktiven Ablauf: Gemeinsame Cube/Sphere-Erstellung funktioniert jetzt auch in URP- und HDRP-Projekten, ein unter einem gemeinsamen Elternobjekt erstellter Cube/Sphere wird mit dessen Layer geteilt, Collider-Werte bis ±100.000 werden angenommen, und ein Editor tritt der Collider-Zusammenarbeit nach dem Verbinden mit einer gespeicherten Scene automatisch bei. Eine Kopie mit geändertem Material oder Collider kommt bei anderen Editoren weiterhin als leeres Objekt an; andere Grundformen, Prefabs und das Bearbeiten mehrerer Scenes werden nicht unterstützt. Nachweis: nur Unity-CI mit einem Editor und Node-Peers. Diese Aktualisierung hat Vorrang vor dem älteren Text unten. Status weiterhin FIELD BLOCKED. [STATUS.md](STATUS.md)

> Quellcode-Stand 26.11.2026 (kein neues Release): #643 zur erneuten Transform-Sperrenübernahme sowie #617 und #618 zur Prüfung physischer Evidenz sind in main integriert. r11 enthält M1–M4 einschließlich optionaler SQLite-Wiederherstellung; die exakte automatische ZIP-Prüfung bestand. r10 bleibt unverändert. Tests neuer Funktionen mit zwei physischen Windows-Editoren, Identitätsprüfung der installierten ZIPs und Langzeittests stehen aus. M5 ist teilweise implementiert (Vorschau gespeicherter Host-Änderungen #586, signierte Guest-Update-Prüfung #578). Integration #620 bleibt ein nicht gemergter Entwurf; laufender M4→M5-Wechsel und Live-Synchronisierung beliebiger Prefabs sind nicht fertig. Diese Aktualisierung hat Vorrang vor der folgenden historischen Übersetzung. Status weiterhin FIELD BLOCKED. [STATUS.md](STATUS.md)

> **Quellcode-Stand vom 22.11.2026 (kein neues Release):** Die PRs #578, #611, #610, #613 und #608 sind in main gemergt. #612 ist ebenfalls gemergt; #607 zur nativen Unity-Bearbeitung ist weiterhin ein Entwurf. Die Echtzeit-Synchronisierung externer Prefabs und Tests mit zwei physischen Windows-Editoren sind noch nicht abgeschlossen. Das veröffentlichte r11-ZIP bleibt unverändert; der Status lautet weiterhin **FIELD BLOCKED**. Details stehen im [aktuellen englischen Status](STATUS.md).

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [Funktionsweise](HOW_IT_WORKS.de.md)

_Diese Vorschauübersetzung wurde mit dem englischen kanonischen `STATUS.md` vom 2026-11-20 abgeglichen. Für detaillierte Evidenz, Issues und aktuelle Entscheidungen ist die englische Fassung maßgeblich._

**Source-Stand 2026-11-20:** Die optionale M4-Session-Wiederherstellung über SQLite wurde mit PR #572 integriert. Die r9/r10-Tests mit zwei echten Windows-PCs für Basiskollaboration und Wiederverbindung wurden bereits durchgeführt und als PASS gemeldet; sie decken M4 nicht ab. Das veröffentlichte r10-Paket bleibt unverändert, der Release-Status **FIELD BLOCKED**.


> **Frühe öffentliche Vorschau: TeamForge darf nicht die einzige Kopie oder der einzige Wiederherstellungsweg für ein wichtiges Unity Project sein.** Backups beibehalten und möglichst mit entbehrlichen Test-Projects arbeiten.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## Aktueller Überblick

- Produktlinie: `0.5.1`
- Source lineage: `0.5.1-wp5.1-path-resilience`
- Neuester veröffentlichter Kandidat: `v0.5.1-prealpha-wp5.1-r11`
- r11 Source commit: `5868efe02975aa94b2acd79f5dec39a7b830aa26`
- Windows-ZIP: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r11-win-x64.zip`
- SHA-256: `28774bccb9fb20da0d72fce38d9bab7645dac1b876de182fbd33ee421170a989`
- Ziel: Windows x64
- Release-Bereitschaft: **FIELD BLOCKED**
- Unity-Linie: `6000.3` (aufgezeichneter Test-Editor: `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest: **v1**

## M1 im Quellcode: gemeinsame Collider-Bearbeitung

M1 muss im Quellcode ausdrücklich aktiviert werden und ist nicht im veröffentlichten r10-ZIP enthalten. BoxCollider/SphereCollider in gespeicherten Scenes ohne Prefab teilen trigger, center und size/radius über den tatsächlichen Pfad: Prüfung signierter Scene/meta-Bytes → Server Authority → WebSocket → Unity Editor. Nach der ersten Aufnahme verwenden fortlaufende ungespeicherte Änderungen das Server-Ledger, gemeinsame revision/history und den GameObject-Lock. Das Fenster Collider Collaboration bietet bedingtes Undo/Redo eigener Änderungen und einen Wiederherstellungseingang zur Prüfung und ausdrücklichen erneuten Übermittlung unbestätigter lokaler Werte. Server-Commit, Editor-Anwendungsbericht und Speichern auf Datenträger sind getrennte Zustände.

Die Evidenz hat vier Stufen. **Implementierung**: M1 wurde mit [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533) in main integriert. **Automatische Validierung**: echte Node-WebSocket-Tests bestehen. **Unity-Integration**: Die [CI für den exakten Quellstand](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) bestand Collider-Bearbeitung, bedingtes Undo und Wiederverbindung mit einem echten Unity Editor und einem Node-Peer in drei Editor-Versionen; lokal unter Linux bleibt Unity NOT RUN. **Paket und physische Windows-PCs**: Tests mit zwei physischen Editors und einem neuen Paket bleiben **NOT RUN**. Das veröffentlichte r10-ZIP ist unverändert; Freigabestatus **FIELD BLOCKED**. M2-Hinzufügen/-Entfernen [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) einschließlich Late-Join-Korrektur [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) wurde am 2026-11-18 in main integriert (Source-Opt-in, standardmäßig aus). CI mit einem realen Unity Editor und Node-Peer bestand auf drei Versionen; zwei physische Editors und ein neues Paket sind **NOT RUN**. Das veröffentlichte r10 enthält M1/M2 nicht. Am 2026-11-19 wurde M3 zur gemeinsamen Erstellung/Löschung eingebauter Cube/Sphere als Source-Opt-in mit PR #569 in main integriert. Reale Editor+Node-Peer-CI bestand auf drei Unity-Versionen (40 PR-Checks). Zwei physische Editors und neues Paket bleiben NOT RUN; veröffentlichtes r10 enthält M3 nicht, Status FIELD BLOCKED.

Grenzen: eine Scene je Session, 128 im Speicher gehaltene Sessions, 512 Collider/1536 Eigenschaften, endliche Werte ±100/0–100. Nicht unterstützte Felder bleiben lokal. Component-Hinzufügen/-Entfernen, Prefabs sowie das Löschen eines aufgenommenen Collider-Eigentümers oder seiner Vorfahren erfordern M2 und werden im aktiven M1-Pfad abgewiesen. Bearbeitende müssen die kompatible Fähigkeit aushandeln und beitreten. Das Ledger bleibt nach Trennung aller Peers im Speicher, geht jedoch **ohne aktivierten M4-Modus beim Serverneustart verloren**. Die optionale, inzwischen integrierte M4-Implementierung speichert bestätigte Session-Daten in SQLite. Zwei Unity Editors, late join mit drei Personen, Speichern/Neuöffnen, acht Editors über eine Stunde und das exakte Windows-Artefakt bleiben gesonderte Prüfungen. M2/M3/M4 sind inzwischen im Source integriert; physische Tests der neuen Funktionen bleiben separat. Siehe [englischen STATUS](STATUS.md) und [Betriebskonfiguration](../server/README.md).

## r8-Veröffentlichung und Evidenzgrenze

r8 wurde am 2026-10-10 veröffentlicht und enthält die Korrekturen aus PR #209 für Direct-Seed-Gesundheit, verifiziertes Existing-Active-Öffnen und die Ablehnung verschachtelter Project-Roots. Die veröffentlichte ZIP hat die Windows Exact Release Validation (Lauf 38019297086) bestanden; **ein Test mit r8 auf zwei physischen Windows-PCs steht noch aus**. Die Freigabe bleibt **FIELD BLOCKED**. Die nachfolgenden r7-Ergebnisse sind historische Nachweise und keine r8-Feldtests. Die später integrierten PRs #217 und #219 sind nicht Teil der r8-ZIP.

## Evidenzgrenze von r7

r7 wurde am 2026-10-03 aus Commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a veröffentlicht und bestand danach die Windows **Exact Release Validation**. Dabei wurde das Release-ZIP erneut heruntergeladen, SHA-256 und jeder Hash im release manifest geprüft, aus einem fremden Arbeitsverzeichnis in einen neuen Pfad mit koreanischen Zeichen und Leerzeichen entpackt sowie das gebündelte Runtime/Node, fail-closed Launcher-Verhalten, Windows path resilience und reale Junction-Prüfungen validiert.

Das ist **automatisierte Evidenz für genau dieses Paket**. In einem späteren physischen Test mit r6-Host und exaktem r7-Guest verwendete der Guest den vorhandenen managed root ohne `destination_contains_unmanaged_content`; nachdem das vertrauenswürdige Host-LAN-Profil von Public auf Private geändert wurde, lief der Ablauf über Publisher trust, Project receive und Unity-Start bis zu einer gemeldeten TeamForge-Verbindung weiter. Noch nicht bewiesen sind exact r7 auf beiden PCs, frisches nicht erhöhtes UAC-Onboarding, Seed-Port-Fallback oder physisches Project-identity-Recovery nach abnormalem Prozessverlust. Deshalb bleibt der Status FIELD BLOCKED.

Die physische r5-Evidenz vom 2026-08-31 bleibt für die damals tatsächlich ausgeführten reconnect-, late-join-, receive/resume-, long-path-, lock-contention- und Seed-`5091`/Transfer-Szenarien gültig. r7 ändert weder die r5-Bytes noch deren historische Ergebnisse.

## Spätere r7-on-Host-Blocker und erneute Prüfung mit r8

Spätere physische Tests zeigten `baseline_unavailable`, obwohl der Host ohne auffindbaren Direct Project Peer weiterhin Ready meldete, eine Long-Path-`DirectoryNotFoundException` beim Öffnen eines bestehenden verifizierten Projects. Die Source-Prüfung zeigte außerdem das Risiko verschachtelter UUIDs bei Auswahl eines einzelnen Project-Verzeichnisses als Projects root.

PR #209 wurde am 2026-10-08 in `main` integriert; die Korrekturen sind im veröffentlichten **r8-ZIP enthalten**. Die Windows Exact Release Validation von r8 (Lauf 38019297086) bestand, aber der erneute Test auf zwei physischen Windows-PCs steht aus. Zu prüfen sind das Zurücknehmen von Ready bei fehlendem Direct Seed, Existing-Active über den kurzen Pfad und die Ablehnung eines Project-UUID-Verzeichnisses als Projects root. Die ursprüngliche Ursache des Seed-Verlusts ist ungeklärt. Der frühere gemischte r6/r7-PASS gilt nur für seinen damaligen Umfang; der Status bleibt **FIELD BLOCKED**.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## Aktueller Funktionsumfang

Presence, Selection, Transform-Synchronisierung, grundlegendes lock/ownership, unterstützte Same-Scene-Hierarchy-Operationen, direkter P2P Project transfer, Diagnose/Recovery-UX und Windows path resilience sind implementiert oder in Stabilisierung. r7 enthält außerdem Windows firewall onboarding nach r5, Fallback bei belegtem/nicht verfügbarem Seed port, Windows Project identity crash recovery, zusätzliche Diagnostics und `TeamForge · Locked by <owner>`-Feedback in SceneView.

Allgemeine Component/Inspector-Synchronisierung, Prefab/allgemeine Asset collaboration und automatisches Internet NAT traversal/relay bleiben nicht unterstützt. Optionale M4-Session-Persistenz ist im Source implementiert, jedoch noch nicht auf zwei physischen Windows-Editoren oder in einem neuen Release geprüft.

## Noch ausstehende Feldprüfung

1. **Exaktes r11** frisch auf zwei Windows-PCs entpacken und Firewall onboarding/UAC, enge Regeln für Private + `LocalSubnet` sowie deren lifecycle prüfen.
2. Belegung/Nichtverfügbarkeit des bevorzugten Seed ports erzwingen; tatsächliche Erreichbarkeit des nach Fallback angekündigten Endpoints sowie Host Stop/Start und Fresh Guest transfer prüfen.
3. Abnormalen Prozessverlust während Project identity simulieren und sichere Recovery sowie weiterhin fail-closed Verhalten bei mehrdeutigen/konfligierenden Identitäten bestätigen.
4. Fresh Host → Fresh Guest → Unity realtime smoke durchführen; foreign-lock Feedback muss verständlich sein und nach release/takeover verschwinden.
5. #182 als intermittierende CI-Beobachtung behalten und nicht durch retry/skip verdecken; #79 bleibt UX-Follow-up für transienten SceneView-Edit.

## Maßgebliche Quellen

Details zu Fähigkeiten, Blockern und Evidenz: [English STATUS](STATUS.md); exakte Auswahlen: [`release-contract.json`](../release-contract.json); veröffentlichte Byte-Identität: [`builds/README.md`](../builds/README.md) plus GitHub-Release-SHA-256.
