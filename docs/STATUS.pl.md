# Aktualny stan TeamForge

**Późniejszy stan kodu źródłowego z 2026-12-11 (nie jest to wydanie):** Zgłoszenie [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) pozostaje otwarte. Obecny kod i wyniki testów obejmują następujące odrębne scenariusze:

| Zwykła operacja w Unity | Obecny zakres | Zakres weryfikacji |
| --- | --- | --- |
| Edycja istniejącej zapisanej instancji Prefab | Zmiany nazwy, pola aktywności oraz ustawień Tag, Layer i Static mogą być współdzielone i zapisywane jako nadpisania właściwości. Bez rozpakowania można zmieniać rodzica lub kolejność oraz usuwać wyłącznie najbardziej zewnętrzny korzeń instancji. Zakres nie obejmuje tworzenia nowych instancji zwykłymi narzędziami Unity, edycji w Prefab Mode ani odzyskiwania niezakończonych zmian instancji po awarii edytora. | Testy EditMode w trzech wersjach Unity w [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) obejmują zmianę nazwy i nadpisanie, odmowę zmiany położenia wewnętrznego obiektu oraz zastosowanie usunięcia przy synchronizacji zaległości, zarówno gdy potomek jest pierwszy, jak i gdy korzeń jest pierwszy. |
| Usunięcie wspólnego zapisanego korzenia Prefab, gdy Guest dodał lokalny obiekt potomny | TeamForge odmawia usunięcia, zanim lokalnie dodane potomne GameObjects zostaną usunięte, zarówno przy zastosowaniu na żywo, jak i przy nadrabianiu zmian. Nie ponawia automatycznie zablokowanej operacji ani nie chroni wszystkich nieopublikowanych zmian komponentów lub właściwości. | Testy EditMode w trzech wersjach Unity w [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) obejmują obie ścieżki bez Primitive Template Sync oraz ponowienie po usunięciu lokalnego dodatku. |
| Udostępnienie dużej hierarchii lub migawki ruchów uczestnikowi dołączającemu później | Edytory, które uzgodniły obsługę części, mogą wysyłać dane początkowe Hierarchy i odbierać migawki Hierarchy lub Transform przekraczające rozmiar jednej wiadomości, z osobnymi limitami liczby rekordów i bajtów. Zgodność i dopuszczenie do synchronizacji Collider pozostają odrębne; nie gwarantuje to dołączenia każdej dużej sceny. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166), [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168): testy przekazywania wiadomości w Unity i późnego dołączania na serwerze, bez pełnego testu dużej sceny w dwóch edytorach na fizycznych komputerach. |

To stan głównej gałęzi i wyniki automatyczne, a nie zaktualizowana paczka r11 ani nowa weryfikacja w warunkach rzeczywistych na dwóch komputerach. Wcześniejszy zapis poniżej dokumentuje dawną pojemność, nie aktualny limit Hierarchy dzielonej na części.

> Aktualizacja kodu z 11.12.2026 (nie nowe wydanie): #1153 udostępnia między edytorami pole wyboru aktywności GameObject i zachowuje je przy trwałym odzyskiwaniu; #1155 odrzuca starszy edytor Hierarchy, który nie potrafi przedstawić nieaktywnego obiektu. Dzięki #1154 i #1157 prawdziwa zapisana Scene z maksymalnie 512 Box/SphereColliderami może dołączyć do współpracy nad Colliderami; wcześniej odrzucano już około 250 Colliderów lub około 1200 renderowanych obiektów. #1156 pozwala jednej Session udostępniać przesunięcia około 1500 różnych obiektów zamiast 512 i podnosi trwały punkt kontrolny do 8 MiB. Scene z ponad 2048 GameObjectami nadal nie może dołączyć do współpracy nad Colliderami, ponieważ synchronizacja Hierarchy mieści najwyżej 2048 na Session. Dowód: tylko testy Node i Unity CI z jednym edytorem i peerami Node. Ta aktualizacja ma pierwszeństwo przed starszym tekstem poniżej. Status nadal FIELD BLOCKED. [STATUS.md](STATUS.md)

> Aktualizacja kodu z 10.12.2026 (nie nowe wydanie): kandydaci integracji M1–M5 #620 i #817 zostali zamknięci bez scalenia (05.12 i 08.12.2026), więc main nie ma działającego przejścia M4→M5; Coordinator z działającą trwałą sesją M4 nadal odrzuca zmianę Baseline w trakcie tej sesji. Od #1124 (scalonego 10.12.2026) spakowany przepływ Host w Unity w main domyślnie włącza M1–M4, a przy publikowaniu zmienionej Baseline przenosi poprzedni magazyn Sesji do archiwum, niczego nie usuwając; r11 nie zawiera tej zmiany i nie ma jeszcze dowodów z dwóch edytorów Unity ani fizycznych komputerów. Od r11 (21.11.2026) nie ma nowego pakietu, a od r10 (04.11.2026) nie było testu na dwóch fizycznych komputerach z Windows. #1144 rozszerza ten domyślnie włączony przepływ: współdzielone tworzenie Cube/Sphere działa teraz także w projektach URP i HDRP, Cube/Sphere utworzony pod współdzielonym rodzicem jest współdzielony z warstwą rodzica, akceptowane są wartości Collider do ±100 000, a Editor po połączeniu z zapisaną Scene automatycznie dołącza do współpracy nad Collider. Kopia utworzona w Unity, której materiał lub Collider różni się od obsługiwanej wartości domyślnej, pozostaje lokalna i nie jest wysyłana do innych edytorów jako pusty obiekt. Ten etap nie obejmował innych kształtów podstawowych, umieszczania instancji Prefab za pomocą standardowych narzędzi Unity ani edycji wielu Scene. Dowód: tylko Unity CI z jednym edytorem i peerami Node. Ta aktualizacja ma pierwszeństwo przed starszym tekstem poniżej. Status nadal FIELD BLOCKED. [STATUS.md](STATUS.md)

> Aktualizacja kodu z 26.11.2026 (nie nowe wydanie): #643 naprawia ponowne przejęcie blokady Transform, a #617 i #618 wzmacniają walidację dowodów fizycznych. Wszystkie trzy PR są scalone z main. r11 zawiera M1–M4 wraz z opcjonalnym odzyskiwaniem SQLite i przeszedł automatyczną walidację dokładnego ZIP; r10 pozostaje bez zmian. Testy nowych funkcji na dwóch fizycznych edytorach Windows, tożsamości zainstalowanego ZIP i długotrwałe testy nie zostały wykonane. M5 jest częściowy: podgląd zapisanych zmian Hosta #586 i przegląd podpisanej aktualizacji Guesta #578. Integracja #620 pozostaje niescalonym szkicem; przejście M4→M5 podczas pracy i synchronizacja dowolnych Prefabów na żywo nie są ukończone. Ta aktualizacja ma pierwszeństwo przed historycznym tłumaczeniem poniżej. Stan: FIELD BLOCKED. [STATUS.md](STATUS.md)

> **Stan kodu źródłowego z 22.11.2026 (to nie nowe wydanie):** PR #578, #611, #610, #613 i #608 zostały scalone z gałęzią main. PR #612 również został scalony, a #607 dotyczący natywnej edycji w Unity pozostaje wersją roboczą. Synchronizacja zewnętrznych Prefabów w czasie rzeczywistym i testy na dwóch fizycznych komputerach z Windows nie są ukończone. Opublikowany ZIP r11 nie uległ zmianie; stan to nadal **FIELD BLOCKED**. Zobacz [aktualny stan po angielsku](STATUS.md).

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [Jak to działa](HOW_IT_WORKS.pl.md)

_To tłumaczenie podglądowe porównano z kanonicznym angielskim `STATUS.md` z 2026-11-20. W sprawie szczegółowych dowodów, Issues i bieżących decyzji źródłem prawdy pozostaje wersja angielska._

**Aktualizacja źródła 2026-11-20:** M4 (#572) wprowadza opcjonalne odzyskiwanie Session przez SQLite. Testy r9/r10 na dwóch prawdziwych PC z Windows dla podstawowej współpracy i ponownego połączenia już wykonano i zgłoszono PASS; nie obejmowały M4. Wydany pakiet r10 pozostaje bez zmian, stan **FIELD BLOCKED**.


> **Wczesny publiczny podgląd: nie używaj TeamForge jako jedynej kopii ani jedynego sposobu odzyskania ważnego Unity Project.** Zachowuj backupy i najlepiej testuj na Projectach, które można usunąć.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## Aktualne podsumowanie

- Linia produktu: `0.5.1`
- Source lineage: `0.5.1-wp5.1-path-resilience`
- Najnowszy opublikowany kandydat: `v0.5.1-prealpha-wp5.1-r11`
- Source commit r11: `5868efe02975aa94b2acd79f5dec39a7b830aa26`
- Windows ZIP: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r11-win-x64.zip`
- SHA-256: `28774bccb9fb20da0d72fce38d9bab7645dac1b876de182fbd33ee421170a989`
- Target: Windows x64
- Gotowość wydania: **FIELD BLOCKED**
- Linia Unity: `6000.3` (zapisany test Editor: `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest: **v1**

## Integracja M1 w kodzie źródłowym: wspólna edycja Collider

M1 wymaga jawnego włączenia w źródłach i nie znajduje się w opublikowanym ZIP r10. Udostępnia trigger, center oraz size/radius komponentów BoxCollider/SphereCollider w zapisanej Scene bez Prefab przez rzeczywistą ścieżkę: weryfikacja podpisanych bajtów Scene/meta → Server Authority → WebSocket → Unity Editor. Po pierwszym przyjęciu ciągłe zmiany bez zapisu korzystają z ledger serwera, wspólnych revision/history i blokady GameObject. Okno Collider Collaboration udostępnia warunkowe Undo/Redo własnych zmian oraz skrzynkę odzyskiwania do przeglądania i jawnego ponownego wysyłania niepotwierdzonych wartości lokalnych. Commit serwera, raport zastosowania w Editor i zapis na dysku to oddzielne stany.

Dowody obejmują cztery etapy. **Implementacja**: M1 scalono z main przez [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533). **Walidacja automatyczna**: rzeczywiste testy Node WebSocket przeszły. **Integracja Unity**: [CI dla dokładnego stanu źródeł](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) zaliczyło edycję Collider, warunkowe Undo i ponowne połączenie z jednym prawdziwym Edytorem i peerem Node w trzech wersjach Unity; lokalne uruchomienie Unity na Linuksie pozostaje NOT RUN. **Pakiet i fizyczne Windows**: testy dwóch fizycznych Editorów oraz nowej paczki pozostają **NOT RUN**. Opublikowany ZIP r10 pozostaje bez zmian, stan **FIELD BLOCKED**. Dodawanie/usuwanie M2 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) oraz poprawkę późnego dołączania [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) scalono z main 2026-11-18 jako domyślnie wyłączoną funkcję źródłową. CI z jednym rzeczywistym Edytorem i peerem Node przeszło na trzech wersjach Unity; dwa fizyczne Editory i nowy pakiet pozostają **NOT RUN**. Opublikowane r10 nie zawiera M1/M2. 2026-11-19 M3 dodawania/usuwania wspólnych wbudowanych Cube/Sphere scalono z main przez PR #569 jako opcjonalną funkcję źródłową. CI z rzeczywistym Edytorem i peerem Node przeszło na trzech wersjach Unity (40 kontroli PR). Dwa fizyczne Editory i nowy pakiet: NOT RUN; wydane r10 nie zawiera M3, stan FIELD BLOCKED.

Limity: jedna Scene na Session, 128 Session przechowywanych w pamięci, 512 Collider/1536 właściwości i skończone wartości ±100/0–100. Nieobsługiwane pola pozostają lokalne. Dodawanie/usuwanie Component, Prefab oraz usunięcie właściciela przyjętego Collider lub jego przodków wymagają M2 i są odrzucane w aktywnej ścieżce M1. Edytujący muszą wynegocjować zgodną funkcję i do niej dołączyć. Ledger pozostaje w pamięci po rozłączeniu wszystkich peerów, ale **restart serwera usuwa go bez włączonego M4**. Opcjonalny M4, już scalony ze źródłem, zapisuje potwierdzony stan Session w SQLite. Dwa Unity Editors, late join trzech osób, zapis/ponowne otwarcie, osiem Editors przez godzinę i dokładny artefakt Windows wymagają osobnych sprawdzeń. M2/M3/M4 są już scalone ze źródłem; testy fizyczne nowych funkcji są odrębne. Zobacz [angielski STATUS](STATUS.md) i [konfigurację](../server/README.md).

## Wydanie r8 i zakres dowodów

r8 opublikowano 2026-10-10; zawiera poprawki PR #209 dotyczące stanu Direct Seed, bezpiecznego otwierania zweryfikowanego Existing-Active oraz odrzucania zagnieżdżonych katalogów projektu. Opublikowany ZIP przeszedł Windows Exact Release Validation (uruchomienie 38019297086), lecz **r8 nie został jeszcze sprawdzony na dwóch fizycznych komputerach z Windows**; stan nadal to **FIELD BLOCKED**. Poniższe wyniki r7 są historyczne i nie dowodzą poprawności r8 w terenie. PR #217 i #219 połączono później, więc nie ma ich w ZIP r8.

## Granica dowodów r7

r7 opublikowano 2026-10-03 z commitu d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a, a następnie przeszedł Windows **Exact Release Validation**. Automatyzacja ponownie pobrała ZIP Release, sprawdziła SHA-256 i każdy hash z release manifest, wykonała świeże rozpakowanie do ścieżki z koreańskimi znakami i spacjami z innego katalogu roboczego oraz zweryfikowała spakowany Runtime/Node, zachowanie fail-closed Launchera, Windows path resilience i prawdziwe junctions.

To jest **automatyczny dowód dla dokładnie tego pakietu**. W późniejszym teście fizycznym z Hostem r6 i dokładnym Guestem r7 istniejący managed root został ponownie użyty bez `destination_contains_unmanaged_content`; po zmianie zaufanego profilu LAN Hosta z Public na Private przepływ przeszedł przez Publisher trust, Project receive i uruchomienie Unity aż do zgłoszonego połączenia TeamForge. Nadal nie dowodzi to exact r7 na obu PC, świeżego UAC bez podniesionych uprawnień, fallbacku portu Seed ani fizycznego Project identity recovery po nietypowej utracie procesu. Dlatego stan pozostaje FIELD BLOCKED.

Fizyczne dowody r5 z 2026-08-31 pozostają ważne dla faktycznie wykonanych wtedy scenariuszy: reconnect, late join, receive/resume, long path, lock contention oraz Seed `5091`/transfer. Publikacja r7 nie zmienia bajtów ani historycznych wyników r5.

## Późniejsze blokery r7-on-Host i ponowne testy r8

Późniejsze testy fizyczne ujawniły `baseline_unavailable`, gdy Host nadal pokazywał Ready bez dostępnego Direct Project Peer, błąd długiej ścieżki `DirectoryNotFoundException` przy otwieraniu istniejącego zweryfikowanego Project. Przegląd Source wykazał też ryzyko zagnieżdżonych UUID po wybraniu katalogu pojedynczego Project jako Projects root.

PR #209 scalono z `main` dnia 2026-10-08; poprawki są **zawarte w opublikowanym ZIP r8**. r8 przeszedł Windows Exact Release Validation (uruchomienie 38019297086), ale nadal wymaga testów na dwóch fizycznych komputerach Windows: cofnięcia Ready po utracie Direct Seed, ponownego otwarcia Existing-Active przez krótką ścieżkę oraz odrzucenia katalogu Project UUID jako Projects root. Pierwotna przyczyna utraty Seed pozostaje niepotwierdzona. Wcześniejszy mieszany PASS r6/r7 zachowuje tylko swój pierwotny zakres; stan pozostaje **FIELD BLOCKED**.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## Aktualny zakres funkcji

Presence, Selection, synchronizacja Transform, podstawowe lock/ownership, wspierane operacje Same-Scene Hierarchy, bezpośredni P2P Project transfer, UX diagnostyki/odzyskiwania i Windows path resilience są zaimplementowane lub stabilizowane. r7 zawiera również Windows firewall onboarding po r5, fallback przy zajętym/niedostępnym Seed port, Windows Project identity crash recovery, dodatkową diagnostykę i komunikat SceneView `TeamForge · Locked by <owner>`.

Ogólna synchronizacja Component/Inspector, Prefab/ogólne Asset collaboration oraz automatyczny Internet NAT traversal/relay nadal nie są wspierane. Opcjonalny M4 do trwałego przechowywania Session jest w źródle, ale nie został sprawdzony na dwóch fizycznych Editorach ani w nowym pakiecie.

## Pozostała walidacja fizyczna

1. Świeżo rozpakować **dokładne r11** na dwóch Windows PC i sprawdzić Firewall onboarding/UAC, wąskie reguły Private + `LocalSubnet` oraz ich lifecycle.
2. Wymusić konflikt/niedostępność preferowanego Seed port; sprawdzić rzeczywistą osiągalność endpointu ogłoszonego po fallback, a także Host Stop/Start i Fresh Guest transfer.
3. Zasymulować nietypową utratę procesu podczas Project identity i potwierdzić bezpieczne recovery oraz dalsze fail closed dla niejednoznacznych/sprzecznych identity.
4. Wykonać Fresh Host → Fresh Guest → Unity realtime smoke oraz sprawdzić czy foreign-lock feedback jest jasny i znika po release/takeover.
5. #182 pozostaje obserwacją sporadycznego CI bez maskowania retry/skip; #79 pozostaje UX follow-up dla przejściowego ruchu SceneView.

## Źródła odniesienia

Szczegóły możliwości, blockerów i dowodów: [English STATUS](STATUS.md); dokładne wybory: [`release-contract.json`](../release-contract.json); tożsamość opublikowanych bajtów: [`builds/README.md`](../builds/README.md) i SHA-256 GitHub Release.
