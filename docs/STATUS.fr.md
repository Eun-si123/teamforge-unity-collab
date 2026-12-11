# État actuel de TeamForge

**Point d’étape ultérieur sur le code source du 11 décembre 2026 (pas une nouvelle version) :** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) reste ouvert. Le code et les essais actuels couvrent les scénarios distincts suivants :

| Action courante dans Unity | Périmètre actuel | Vérifications réalisées |
| --- | --- | --- |
| Modifier une instance existante et enregistrée de Prefab | Le nom, la case d’activation et les valeurs Tag/Layer/Static peuvent être synchronisés et enregistrés comme overrides de propriétés. Sans déballer l’instance, seule sa racine la plus externe peut être rattachée à un autre parent, réordonnée ou supprimée. La création native de nouvelles instances, l’édition en Prefab Mode et la récupération des modifications en cours après un plantage de l’éditeur ne sont pas couvertes. | Les essais EditMode de [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) sur trois versions d’Unity couvrent le renommage et son override, le refus du repositionnement interne et le rattrapage d’une suppression quand l’enfant ou la racine est traité en premier. |
| Supprimer la racine d’un Prefab partagé et enregistré alors qu’un invité a ajouté un enfant localement | TeamForge refuse la suppression avant d’effacer les GameObjects enfants ajoutés localement, aussi bien en direct qu’au rattrapage. L’opération bloquée n’est pas relancée automatiquement et cette protection ne couvre pas toutes les modifications non publiées de composants ou de propriétés. | Les essais EditMode de [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) sur trois versions d’Unity couvrent les deux chemins sans Primitive Template Sync ainsi qu’une nouvelle tentative après retrait de l’ajout local. |
| Partager une grande hiérarchie ou un instantané des déplacements pour les arrivées tardives | Les éditeurs qui ont négocié la prise en charge des messages en plusieurs parties peuvent envoyer l’état initial d’une hiérarchie et recevoir des instantanés de hiérarchie ou de Transform qui dépassent la taille d’un message. Les limites en nombre d’enregistrements et en octets sont distinctes. La compatibilité et l’admission à la synchronisation des Collider restent distinctes ; rien ne garantit l’admission de toutes les grandes scènes. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166), [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168) : le traitement des messages dans Unity et les arrivées tardives côté serveur ont été vérifiés, mais pas un scénario complet de grande scène avec deux éditeurs sur des PC physiques. |

Il s’agit de résultats issus du code de la branche principale et de tests automatisés, et non d’un paquet r11 mis à jour ou d’une nouvelle validation sur le terrain avec deux PC. Le point d’étape précédent ci-dessous indique l’ancienne capacité, et non la limite actuelle des hiérarchies transmises en plusieurs parties.

> Mise à jour du code du 11/12/2026 (pas de nouvelle version) : #1153 partage entre éditeurs la case d’activation d’un GameObject et la conserve lors de la récupération durable ; #1155 refuse un ancien éditeur Hierarchy qui ne peut pas représenter un objet inactif. Avec #1154 et #1157, une vraie Scene enregistrée comptant jusqu’à 512 Box/SphereColliders peut rejoindre la collaboration Collider ; auparavant, environ 250 Colliders ou environ 1 200 objets rendus étaient déjà refusés. #1156 permet à une Session de partager les déplacements d’environ 1 500 objets différents au lieu de 512 et porte le point de contrôle durable à 8 Mio. Une Scene de plus de 2 048 GameObjects ne peut toujours pas rejoindre la collaboration Collider, car la synchronisation Hierarchy en contient au plus 2 048 par Session. Preuve : uniquement des tests Node et la CI Unity avec un éditeur et des pairs Node. Cette mise à jour prévaut sur le texte plus ancien ci-dessous. Statut : FIELD BLOCKED. [STATUS.md](STATUS.md)

> Mise à jour du code du 10/12/2026 (pas de nouvelle version) : les candidats d’intégration M1–M5 #620 et #817 ont été fermés sans fusion (05/12 et 08/12/2026). main n’a donc aucune transition M4→M5 en cours d’exécution ; un Coordinateur qui exécute déjà une session M4 durable refuse toujours de changer la Baseline en cours de session. Depuis #1124 (fusionné le 10/12/2026), le flux Host Unity empaqueté de main active M1–M4 par défaut et, lors de la publication d’une Baseline modifiée, déplace l’ancien stockage de Session vers une archive sans rien supprimer ; r11 ne contient pas ce changement, et il n’existe encore aucune preuve avec deux éditeurs Unity ou des PC physiques. Aucun paquet depuis r11 (21/11/2026) et aucun test sur deux PC Windows physiques depuis r10 (04/11/2026). #1144 étend ce flux activé par défaut : la création partagée de Cube/Sphere fonctionne désormais aussi dans les projets URP et HDRP, un Cube/Sphere créé sous un parent partagé est partagé avec le calque du parent, les valeurs de Collider jusqu’à ±100 000 sont acceptées, et un éditeur rejoint automatiquement la collaboration Collider une fois connecté avec une Scene enregistrée. Une copie dont le matériau ou le Collider a été modifié arrive encore chez les autres éditeurs comme un objet vide ; les autres formes primitives, les Prefabs et l’édition de plusieurs Scenes ne sont pas pris en charge. Preuve : uniquement la CI Unity avec un éditeur et des pairs Node. Cette mise à jour prévaut sur le texte plus ancien ci-dessous. Statut : FIELD BLOCKED. [STATUS.md](STATUS.md)

> Mise à jour du code du 26/11/2026 (pas de nouvelle version) : #643 corrige la réacquisition du verrou Transform, #617 et #618 renforcent la validation des preuves physiques ; ces PR sont fusionnées dans main. r11 contient M1–M4, dont la récupération SQLite facultative, et a réussi la validation automatique du ZIP exact ; r10 reste inchangé. Les tests des nouvelles fonctions avec deux Editors Windows physiques, l’identité du ZIP installé et les essais prolongés restent non exécutés. M5 est partiel : aperçu des modifications enregistrées du Host #586 et revue de mise à jour signée du Guest #578. L’intégration #620 reste un brouillon non fusionné ; la transition M4→M5 en cours d’exécution et la synchronisation en direct de Prefabs arbitraires sont inachevées. Cette mise à jour prévaut sur la traduction historique ci-dessous. Statut : FIELD BLOCKED. [STATUS.md](STATUS.md)

> **État du code source au 22/11/2026 (pas une nouvelle version) :** Les PR #578, #611, #610, #613 et #608 ont été fusionnées dans main. La #612 a également été fusionnée et la #607, concernant l'édition native dans Unity, reste un brouillon. La synchronisation en temps réel des Prefabs externes et les essais sur deux machines Windows ne sont pas terminés. L'archive r11 publiée reste inchangée et le statut est toujours **FIELD BLOCKED**. Voir l'[état actuel en anglais](STATUS.md).

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [Fonctionnement](HOW_IT_WORKS.fr.md)

_Cette traduction d’aperçu a été comparée au document canonique anglais `STATUS.md` du 2026-11-20. Pour les preuves détaillées, les Issues et les décisions actuelles, la version anglaise fait foi._

**Mise à jour du code, 2026-11-20 :** M4 (#572) intègre la récupération facultative des Sessions via SQLite. Les tests r9/r10 sur deux véritables PC Windows ont déjà été réalisés, avec des résultats PASS signalés pour la collaboration de base et la reconnexion ; ils ne testaient pas M4. Le package r10 reste inchangé, état **FIELD BLOCKED**.


> **Aperçu public précoce : n’utilisez pas TeamForge comme unique copie ou unique mécanisme de récupération d’un Unity Project important.** Gardez des sauvegardes et privilégiez des Projects de test jetables.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## Résumé actuel

- Ligne produit : `0.5.1`
- Source lineage : `0.5.1-wp5.1-path-resilience`
- Dernier candidat publié : `v0.5.1-prealpha-wp5.1-r11`
- Source commit r11 : `5868efe02975aa94b2acd79f5dec39a7b830aa26`
- ZIP Windows : `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r11-win-x64.zip`
- SHA-256 : `28774bccb9fb20da0d72fce38d9bab7645dac1b876de182fbd33ee421170a989`
- Cible : Windows x64
- État de préparation : **FIELD BLOCKED**
- Ligne Unity : `6000.3` (Editor de test enregistré : `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest : **v1**

## Intégration M1 dans les sources : édition partagée de Collider

M1 nécessite une activation explicite dans les sources et ne figure pas dans le ZIP r10 publié. Les propriétés trigger, center et size/radius de BoxCollider/SphereCollider dans une Scene enregistrée sans Prefab suivent le chemin réel : vérification des octets Scene/meta signés → Server Authority → WebSocket → Unity Editor. Après l’admission initiale, les modifications continues sans enregistrement utilisent le ledger serveur, les revision/history communes et le verrou GameObject. La fenêtre Collider Collaboration propose un Undo/Redo conditionnel des changements propres et une boîte de récupération permettant d’examiner puis de renvoyer explicitement les valeurs locales non confirmées. Commit serveur, rapport d’application Editor et sauvegarde disque sont des états distincts.

Les preuves comportent quatre étapes. **Implémentation** : M1 a été fusionné dans main via la [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533). **Validation automatique** : les vrais tests Node WebSocket passent. **Intégration Unity** : la [CI de la source exacte](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) a validé les modifications de Collider, l’Undo conditionnel et la reconnexion avec un véritable Editor et un peer Node sur trois versions de Unity ; Unity reste NOT RUN localement sous Linux. **Paquet et Windows physique** : deux Editors physiques et un nouvel artefact restent **NOT RUN**. Le ZIP r10 publié n’a pas changé, l’état reste **FIELD BLOCKED**. L’ajout/suppression M2 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) et le correctif de connexion tardive [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) ont été fusionnés dans main le 2026-11-18 en tant que fonction source désactivée par défaut. La CI avec un véritable Editor et un peer Node passe sur trois versions Unity ; deux Editors physiques et un nouveau paquet restent **NOT RUN**. Le r10 publié ne contient pas M1/M2. Le 2026-11-19, M3 pour créer/supprimer les Cube/Sphere intégrés a été fusionné dans main via PR #569, en source opt-in. La CI avec un Editor réel et un peer Node passe sur trois versions Unity (40 contrôles PR). Deux Editors physiques et un nouveau paquet restent NOT RUN ; le r10 publié ne contient pas M3, état FIELD BLOCKED.

Limites : une Scene par Session, 128 Sessions conservées en mémoire, 512 Colliders/1536 propriétés et valeurs finies ±100/0–100. Les champs non pris en charge restent locaux. Ajouter/supprimer des Components, les Prefabs et supprimer le propriétaire d’un Collider admis ou ses ancêtres nécessitent M2 et sont refusés dans ce chemin M1 actif. Les éditeurs doivent négocier et rejoindre la capacité compatible. Le ledger reste en mémoire après la déconnexion de tous les peers, mais **un redémarrage serveur le perd lorsque M4 est désactivé**. Le mode M4 facultatif, désormais intégré au code, stocke les Sessions confirmées dans SQLite. Deux Unity Editors, late join à trois, sauvegarde/réouverture, huit Editors pendant une heure et l’artefact Windows exact restent des validations séparées. M2/M3/M4 sont désormais intégrés au code ; la validation physique des nouvelles fonctions reste distincte. Voir le [STATUS anglais](STATUS.md) et la [configuration](../server/README.md).

## Publication r8 et limites des preuves

r8 a été publié le 2026-10-10 avec les correctifs du PR #209 concernant la santé du Direct Seed, l'ouverture vérifiée d'Existing-Active et le refus des racines de projet imbriquées. Le ZIP publié a réussi la Windows Exact Release Validation (exécution 38019297086), mais **aucun essai r8 sur deux PC Windows physiques n'a encore été effectué** ; l'état reste **FIELD BLOCKED**. Les résultats r7 ci-dessous sont historiques et ne prouvent pas les corrections r8 sur le terrain. Les PR #217 et #219 ont été fusionnées plus tard et ne figurent pas dans le ZIP r8.

## Limite des preuves r7

r7 a été publié le 2026-10-03 depuis le commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a, puis a réussi la **Exact Release Validation** Windows. Le workflow a retéléchargé le ZIP du Release, vérifié son SHA-256 et tous les hashes du release manifest, effectué une extraction neuve dans un chemin contenant des caractères coréens et des espaces depuis un autre répertoire de travail, puis vérifié Runtime/Node empaqueté, le comportement fail-closed du Launcher, Windows path resilience et de vraies junctions.

Il s’agit de **preuves automatisées sur le paquet exact**. Lors d’un essai physique ultérieur avec Host r6 et Guest r7 exact, le Guest a réutilisé le managed root existant sans `destination_contains_unmanaged_content` ; après passage du profil LAN de confiance du Host de Public à Private, le flux a progressé via Publisher trust, Project receive et l’ouverture de Unity jusqu’à une connexion TeamForge signalée par l’utilisateur. Cela ne prouve pas encore r7 exact sur les deux PC, un onboarding UAC neuf sans élévation, le fallback du port Seed ni la récupération physique de Project identity après perte anormale du processus. L’état reste donc FIELD BLOCKED.

Les preuves physiques r5 du 2026-08-31 restent valides pour les scénarios réellement exécutés : reconnect, late join, receive/resume, long path, lock contention et Seed `5091`/transfert. La publication de r7 ne modifie ni les bytes r5 ni ces résultats historiques.

## Blocages r7-on-Host ultérieurs et nouveaux essais avec r8

Les essais physiques ultérieurs ont révélé `baseline_unavailable` alors que le Host affichait Ready sans Direct Project Peer découvrable, une `DirectoryNotFoundException` liée aux chemins longs lors de l’ouverture d’un Project vérifié existant. La revue du Source a aussi identifié un risque d’UUID imbriqués lorsqu’un répertoire de Project est choisi comme Projects root.

La PR #209 a été fusionnée dans `main` le 2026-10-08 ; ses correctifs sont **inclus dans le ZIP r8 publié**. r8 a réussi Windows Exact Release Validation (exécution 38019297086), mais les essais sur deux PC Windows physiques restent à faire : retirer Ready en cas de perte du Direct Seed, rouvrir Existing-Active via le chemin court et refuser un dossier Project UUID comme Projects root. La cause initiale de la disparition du Seed reste inconnue. Le PASS mixte r6/r7 antérieur garde sa portée initiale ; l’état reste **FIELD BLOCKED**.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## Périmètre actuel

Presence, Selection, synchronisation Transform, lock/ownership de base, opérations Same-Scene Hierarchy prises en charge, Project transfer P2P direct, UX de diagnostic/récupération et Windows path resilience sont implémentés ou en stabilisation. r7 ajoute le Windows firewall onboarding post-r5, le fallback de Seed port occupé/indisponible, Windows Project identity crash recovery, des diagnostics supplémentaires et le feedback SceneView `TeamForge · Locked by <owner>`.

La synchronisation Component/Inspector générale, Prefab/Asset générique et le NAT traversal/relay Internet automatique restent non pris en charge. La persistance facultative M4 est implémentée dans le code, sans validation physique sur deux Editors ni nouveau package.

## Validation terrain restante

1. Extraire **r11 exact** sur deux PC Windows propres et tester Firewall onboarding/UAC, les règles limitées à Private + `LocalSubnet` et leur lifecycle.
2. Forcer l’indisponibilité/le conflit du Seed port préféré ; vérifier que l’endpoint réellement annoncé après fallback est joignable, puis Host Stop/Start et Fresh Guest transfer.
3. Simuler une perte anormale de processus pendant Project identity et confirmer une recovery sûre, avec fail closed maintenu pour les identités ambiguës/conflictuelles.
4. Exécuter Fresh Host → Fresh Guest → Unity realtime smoke ; vérifier que le feedback foreign-lock est compréhensible et disparaît après release/takeover.
5. Garder #182 comme surveillance CI intermittente sans la masquer par retry/skip ; #79 reste le suivi UX du mouvement SceneView transitoire.

## Sources de référence

Détails capacités/blockers/preuves : [English STATUS](STATUS.md) ; sélections exactes : [`release-contract.json`](../release-contract.json) ; identité des bytes publiés : [`builds/README.md`](../builds/README.md) et SHA-256 du GitHub Release.
