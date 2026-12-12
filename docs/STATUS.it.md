# Stato attuale di TeamForge

**Aggiornamento successivo sul codice sorgente dell’11 dicembre 2026 (non è un rilascio):** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) è ancora aperta. Il codice attuale e i risultati dei test riguardano questi flussi di lavoro distinti:

| Operazione abituale in Unity | Funzionalità attuali | Verifiche effettuate |
| --- | --- | --- |
| Modificare un’istanza di Prefab esistente e salvata | Il nome, la casella di attivazione e i valori Tag/Layer/Static possono essere condivisi e registrati come override delle proprietà. Senza eseguire Unpack, solo la radice più esterna può essere spostata sotto un altro oggetto, riordinata o eliminata. Non sono incluse la creazione nativa di nuove istanze, la modifica in Prefab Mode e il recupero delle modifiche all’istanza in corso dopo un arresto anomalo dell’Editor. | I test EditMode di [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170), eseguiti su tre versioni di Unity, coprono la rinomina e gli override, il rifiuto delle modifiche alla collocazione degli oggetti interni e il recupero di una cancellazione partendo dal figlio o dalla radice. |
| Eliminare la radice di un Prefab condiviso e salvato quando un Guest ha aggiunto un figlio in locale | TeamForge rifiuta l’eliminazione prima di rimuovere i GameObject figli aggiunti in locale, sia durante l’applicazione in tempo reale sia durante il riallineamento. L’operazione bloccata non viene ripetuta automaticamente e la protezione non si estende a tutte le modifiche non pubblicate a componenti o proprietà. | I test EditMode di [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) su tre versioni di Unity coprono entrambi i percorsi senza Primitive Template Sync e la ripetizione dell’operazione dopo aver rimosso l’aggiunta locale. |
| Condividere una gerarchia grande o un’istantanea dei movimenti per chi si collega più tardi | Gli Editor che hanno negoziato la funzionalità per i messaggi in più parti possono inviare lo stato iniziale della gerarchia e ricevere istantanee della gerarchia o dei Transform che non entrano in un solo messaggio. Si applicano limiti distinti per record e byte. La compatibilità e l’accesso alla sincronizzazione dei Collider si valutano a parte: non è garantito l’accesso a ogni scena di grandi dimensioni. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166), [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168): verificati lo smistamento dei messaggi in Unity e l’accesso tardivo lato server. Non è stato provato l’intero flusso su una scena grande con due Editor su PC fisici. |

Sono risultati del codice del ramo principale e di test automatici, non un aggiornamento del pacchetto r11 né una nuova verifica sul campo con due PC. Il resoconto precedente qui sotto documenta la capacità di allora, non il limite attuale delle gerarchie trasmesse in più parti.

> Aggiornamento del codice dell’11/12/2026 (non una nuova release): #1153 condivide tra gli Editor la casella di attivazione di un GameObject e la mantiene nel ripristino persistente; #1155 rifiuta un Editor Hierarchy precedente che non può rappresentare un oggetto inattivo. Con #1154 e #1157, una vera Scene salvata con fino a 512 Box/SphereCollider può unirsi alla collaborazione sui Collider; prima venivano già rifiutati circa 250 Collider o circa 1.200 oggetti renderizzati. #1156 consente a una Session di condividere gli spostamenti di circa 1.500 oggetti diversi invece di 512 e porta il checkpoint persistente a 8 MiB. Una Scene con più di 2.048 GameObject non può ancora unirsi alla collaborazione sui Collider, perché la sincronizzazione della Hierarchy ne contiene al massimo 2.048 per Session. Prova: solo test Node e Unity CI con un Editor e peer Node. Questo aggiornamento prevale sul testo precedente. Stato: FIELD BLOCKED. [STATUS.md](STATUS.md)

> Aggiornamento del codice del 10/12/2026 (non una nuova release): i candidati di integrazione M1–M5 #620 e #817 sono stati chiusi senza merge (05/12 e 08/12/2026), quindi main non ha una transizione M4→M5 in esecuzione; un Coordinator con una Session M4 persistente già in esecuzione rifiuta ancora di cambiare la Baseline durante la sessione. Da #1124 (unita il 10/12/2026), il flusso Host Unity pacchettizzato in main attiva M1–M4 per impostazione predefinita e, quando pubblica una Baseline modificata, sposta il precedente archivio della Session in una cartella di archiviazione senza eliminare nulla; r11 non include questa modifica e non ci sono ancora prove con due Unity Editor o PC fisici. Nessun pacchetto dopo r11 (21/11/2026) e nessun test su due PC Windows fisici dopo r10 (04/11/2026). #1144 estende questo flusso attivo per impostazione predefinita: la creazione condivisa di Cube/Sphere ora funziona anche nei progetti URP e HDRP, un Cube/Sphere creato sotto un genitore condiviso viene condiviso con il layer del genitore, sono accettati valori di Collider fino a ±100.000 e un Editor si unisce automaticamente alla collaborazione sui Collider una volta connesso con una Scene salvata. Una copia effettuata in Unity, con un materiale o un Collider diverso da quello predefinito supportato, rimane in locale anziché essere inviata agli altri Editor come oggetto vuoto. In quella fase non erano supportati altre forme primitive, il posizionamento di istanze di Prefab con gli strumenti nativi di Unity e la modifica di più Scene. Prova: solo Unity CI con un Editor e peer Node. Questo aggiornamento prevale sul testo precedente. Stato: FIELD BLOCKED. [STATUS.md](STATUS.md)

> Aggiornamento del codice del 26/11/2026 (non una nuova release): #643 corregge la riacquisizione del lock Transform; #617 e #618 rafforzano la validazione delle evidenze fisiche. Le tre PR sono integrate in main. r11 include M1–M4, compreso il recupero SQLite opzionale, e ha superato la validazione automatica dello ZIP esatto; r10 resta invariato. I test delle nuove funzioni con due Editor Windows fisici, dell’identità dello ZIP installato e di lunga durata non sono stati eseguiti. M5 è parziale: anteprima delle modifiche salvate dell’Host #586 e revisione dell’aggiornamento firmato del Guest #578. L’integrazione #620 è ancora una bozza non unita; il passaggio M4→M5 durante l’esecuzione e la sincronizzazione live di Prefab arbitrari non sono completi. Questo aggiornamento prevale sulla traduzione storica sottostante. Stato: FIELD BLOCKED. [STATUS.md](STATUS.md)

> **Aggiornamento del codice sorgente del 22/11/2026 (non è una nuova versione):** Le PR #578, #611, #610, #613 e #608 sono state unite in main. Anche la #612 è stata unita e la #607, relativa alla modifica nativa in Unity, resta una bozza. La sincronizzazione in tempo reale dei Prefab esterni e le prove con due PC Windows non sono complete. Lo ZIP r11 pubblicato non cambia; lo stato rimane **FIELD BLOCKED**. Vedi lo [stato aggiornato in inglese](STATUS.md).

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [Come funziona](HOW_IT_WORKS.it.md)

_Questa traduzione di anteprima è stata confrontata con il documento canonico inglese `STATUS.md` del 2026-11-20. Per prove dettagliate, Issue e decisioni correnti, fa fede la versione inglese._

**Aggiornamento del codice 2026-11-20:** M4 (#572) integra il recupero facoltativo delle Session via SQLite. I test r9/r10 su due PC Windows reali per collaborazione di base e riconnessione sono già stati eseguiti e segnalati PASS; non verificavano M4. Il pacchetto r10 rimane invariato e lo stato è **FIELD BLOCKED**.


> **Anteprima pubblica iniziale: non usare TeamForge come unica copia o unico meccanismo di recupero di un Unity Project importante.** Mantieni backup e preferisci Projects di prova sacrificabili.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## Riepilogo attuale

- Linea prodotto: `0.5.1`
- Source lineage: `0.5.1-wp5.1-path-resilience`
- Ultimo candidato pubblicato: `v0.5.1-prealpha-wp5.1-r11`
- Source commit r11: `5868efe02975aa94b2acd79f5dec39a7b830aa26`
- ZIP Windows: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r11-win-x64.zip`
- SHA-256: `28774bccb9fb20da0d72fce38d9bab7645dac1b876de182fbd33ee421170a989`
- Target: Windows x64
- Stato di release: **FIELD BLOCKED**
- Linea Unity: `6000.3` (Editor di test registrato: `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest: **v1**

## Integrazione M1 nei sorgenti: modifica condivisa dei Collider

M1 richiede l’attivazione esplicita nei sorgenti e non è incluso nel ZIP r10 pubblicato. Condivide trigger, center e size/radius di BoxCollider/SphereCollider in Scene salvate senza Prefab tramite il percorso reale: verifica dei byte Scene/meta firmati → Server Authority → WebSocket → Unity Editor. Dopo l’ammissione iniziale, le modifiche continue senza salvataggio usano il ledger del server, revision/history comuni e il lock GameObject. La finestra Collider Collaboration offre Undo/Redo condizionale delle proprie modifiche e una casella di recupero per esaminare e reinviare esplicitamente i valori locali non confermati. Commit del server, rapporto di applicazione dell’Editor e salvataggio su disco sono stati distinti.

Le prove hanno quattro fasi. **Implementazione**: M1 è stato integrato in main tramite [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533). **Validazione automatica**: i test reali Node WebSocket passano. **Integrazione Unity**: la [CI del sorgente esatto](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) ha superato modifica Collider, Undo condizionale e riconnessione con un Editor reale e un peer Node su tre versioni di Unity; Unity localmente su Linux resta NOT RUN. **Pacchetto e Windows fisico**: due Editor fisici e un nuovo pacchetto restano **NOT RUN**. Lo ZIP r10 pubblicato non cambia e lo stato resta **FIELD BLOCKED**. Aggiunta/rimozione M2 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) e correzione late join [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) sono state integrate in main il 2026-11-18 come funzione sorgente opt-in, disattivata per impostazione predefinita. La CI con un Editor reale e peer Node ha superato tre versioni Unity; due Editor fisici e un nuovo pacchetto restano **NOT RUN**. Il r10 pubblicato non include M1/M2. Il 2026-11-19 M3 per creazione/eliminazione condivisa di Cube/Sphere integrati è stato unito a main con PR #569, come funzione sorgente opt-in. La CI con Editor reale e peer Node ha superato tre versioni Unity (40 controlli PR). Due Editor fisici e nuovo pacchetto restano NOT RUN; r10 pubblicato non contiene M3, stato FIELD BLOCKED.

Limiti: una Scene per Session, 128 Session conservate in memoria, 512 Collider/1536 proprietà e valori finiti ±100/0–100. I campi non supportati restano locali. Aggiungere/rimuovere Component, Prefab e cancellare il proprietario di un Collider ammesso o i suoi antenati richiedono M2 e vengono rifiutati nel percorso M1 attivo. Gli editor devono negoziare e aderire alla capacità compatibile. Il ledger resta in memoria dopo la disconnessione di tutti i peer, ma **si perde al riavvio del server se M4 non è abilitato**. La modalità M4 facoltativa ora integrata salva in SQLite lo stato confermato delle Session. Due Unity Editor, late join a tre, salvataggio/riapertura, otto Editor per un’ora e l’artefatto Windows esatto restano verifiche separate. M2/M3/M4 sono ora integrati nel codice; le prove fisiche delle nuove funzionalità restano separate. Vedi lo [STATUS inglese](STATUS.md) e la [configurazione](../server/README.md).

## Pubblicazione r8 e limiti delle prove

r8 è stato pubblicato il 2026-10-10 e contiene le correzioni del PR #209 per la disponibilità di Direct Seed, l'apertura verificata di Existing-Active e il rifiuto delle cartelle radice annidate. Lo ZIP pubblicato ha superato Windows Exact Release Validation (esecuzione 38019297086), ma **r8 non è ancora stato provato su due PC Windows fisici**; lo stato rimane **FIELD BLOCKED**. Le prove r7 seguenti sono storiche e non dimostrano l'esito delle correzioni r8 sul campo. I PR #217 e #219 sono successivi e non sono inclusi nello ZIP r8.

## Limite delle prove r7

r7 è stato pubblicato il 2026-10-03 dal commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a e ha poi superato la **Exact Release Validation** Windows. L’automazione ha riscaricato il ZIP del Release, verificato SHA-256 e ogni hash del release manifest, eseguito un’estrazione nuova in un percorso con caratteri coreani e spazi da una directory di lavoro diversa e verificato Runtime/Node incluso, comportamento fail-closed del Launcher, Windows path resilience e junction reali.

Questa è **evidenza automatizzata sul pacchetto esatto**. In un successivo test fisico con Host r6 e Guest r7 esatto, il Guest ha riutilizzato il managed root esistente senza `destination_contains_unmanaged_content`; dopo aver cambiato il profilo della LAN fidata dell’Host da Public a Private, il flusso è proseguito attraverso Publisher trust, Project receive e apertura di Unity fino a una connessione TeamForge riportata dall’utente. Non dimostra ancora r7 esatto su entrambi i PC, un nuovo onboarding UAC senza elevazione, il fallback della porta Seed o il recupero fisico di Project identity dopo perdita anomala del processo. Per questo resta FIELD BLOCKED.

L’evidenza fisica r5 del 2026-08-31 resta valida per gli scenari realmente eseguiti: reconnect, late join, receive/resume, long path, lock contention e Seed `5091`/trasferimento. La pubblicazione di r7 non modifica i byte o i risultati storici di r5.

## Blocchi r7-on-Host successivi e nuovi test con r8

I test fisici successivi hanno mostrato `baseline_unavailable` mentre Host restava Ready senza un Direct Project Peer individuabile, una `DirectoryNotFoundException` dovuta a percorsi lunghi aprendo un Project verificato esistente. La revisione del Source ha inoltre individuato il rischio di UUID annidati scegliendo la cartella di un singolo Project come Projects root.

La PR #209 è stata integrata in `main` il 2026-10-08; le correzioni sono **incluse nel ZIP r8 pubblicato**. r8 ha superato Windows Exact Release Validation (esecuzione 38019297086), ma occorrono ancora test su due PC Windows fisici: rimuovere Ready quando manca il Direct Seed, riaprire Existing-Active tramite il percorso breve e rifiutare una cartella Project UUID come Projects root. La causa iniziale della scomparsa del Seed resta incerta. Il PASS misto r6/r7 precedente vale solo per il suo ambito originario; lo stato resta **FIELD BLOCKED**.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## Ambito attuale

Presence, Selection, sincronizzazione Transform, lock/ownership di base, operazioni Same-Scene Hierarchy supportate, Project transfer P2P diretto, UX diagnostica/recupero e Windows path resilience sono implementati o in stabilizzazione. r7 include inoltre Windows firewall onboarding post-r5, fallback per Seed port occupata/non disponibile, Windows Project identity crash recovery, diagnostica aggiuntiva e feedback SceneView `TeamForge · Locked by <owner>`.

La sincronizzazione generale Component/Inspector, Prefab/Asset generici e il NAT traversal/relay Internet automatico non sono ancora supportati. La persistenza Session M4 facoltativa è nel codice, ma senza test su due Editor fisici o nuovo pacchetto.

## Verifica fisica rimanente

1. Estrarre **r11 esatto** su due PC Windows puliti e verificare Firewall onboarding/UAC, regole ristrette a Private + `LocalSubnet` e relativo lifecycle.
2. Forzare conflitto/non disponibilità della Seed port preferita; verificare che l’endpoint annunciato dopo fallback sia realmente raggiungibile, insieme a Host Stop/Start e Fresh Guest transfer.
3. Simulare perdita anomala del processo durante Project identity e confermare recovery sicura mantenendo fail closed per identità ambigue/conflittuali.
4. Eseguire Fresh Host → Fresh Guest → Unity realtime smoke e controllare che il feedback foreign-lock sia chiaro e scompaia dopo release/takeover.
5. Mantenere #182 come monitoraggio CI intermittente senza mascherarlo con retry/skip; #79 resta il follow-up UX per movimento SceneView transitorio.

## Fonti di riferimento

Dettagli su capacità, blocker ed evidenze: [English STATUS](STATUS.md); selezioni esatte: [`release-contract.json`](../release-contract.json); identità dei byte pubblicati: [`builds/README.md`](../builds/README.md) e SHA-256 del GitHub Release.
