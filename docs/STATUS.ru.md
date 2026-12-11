# Текущее состояние TeamForge

**Более позднее состояние исходного кода от 2026-12-11 (не выпуск):** Задача [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) остаётся открытой. Текущий код и результаты проверок охватывают следующие отдельные сценарии:

| Обычное действие в Unity | Текущая область поддержки | Границы проверки |
| --- | --- | --- |
| Редактирование существующего сохранённого экземпляра Prefab | Можно синхронизировать переименование, флажок активности и параметры Tag, Layer и Static с записью переопределений свойств. Без распаковки можно изменить родителя или порядок либо удалить только самый внешний корневой объект экземпляра. Создание новых экземпляров штатными средствами Unity, редактирование в Prefab Mode и восстановление незавершённых изменений экземпляра после сбоя редактора сюда не входят. | Тесты EditMode на трёх версиях Unity в [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) покрывают переименование и запись переопределения, отклонение изменения размещения внутреннего объекта и применение пропущенного удаления как при порядке «сначала дочерний объект», так и при порядке «сначала корень». |
| Удаление общего сохранённого корня Prefab, когда Guest добавил локальный дочерний объект | TeamForge отклоняет удаление до того, как будут затронуты локально добавленные дочерние GameObjects, и при применении в реальном времени, и при получении пропущенных изменений. Заблокированная операция не повторяется автоматически, и это не защищает все неопубликованные изменения компонентов или свойств. | Тесты EditMode на трёх версиях Unity в [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) охватывают оба пути без Primitive Template Sync и повторную попытку после удаления локально добавленного объекта. |
| Передача большой Hierarchy или снимка перемещений поздно подключившемуся участнику | Редакторы, согласовавшие поддержку передачи по частям, могут отправлять начальные данные Hierarchy и принимать снимки Hierarchy или Transform, не помещающиеся в одно сообщение, с отдельными ограничениями по числу записей и объёму в байтах. Совместимость и допуск к синхронизации Collider проверяются отдельно; это не гарантирует подключение любой большой сцены. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166), [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168): проверены обработка сообщений в Unity и позднее подключение на сервере; полного теста большой сцены в двух редакторах на физических компьютерах не проводилось. |

Это результаты для исходного кода основной ветки и автоматических проверок, а не обновлённый пакет r11 или новая проверка в реальных условиях на двух ПК. Приведённый ниже более ранний снимок фиксирует прежнюю ёмкость, а не текущий лимит Hierarchy с передачей по частям.

> Обновление исходного кода от 11.12.2026 (не новый релиз): #1153 передаёт между Editor флажок активности GameObject и сохраняет его при долговременном восстановлении; #1155 отклоняет старый Hierarchy Editor, который не может представить неактивный объект. Благодаря #1154 и #1157 реальная сохранённая Scene, в которой до 512 Box/SphereCollider, может присоединиться к совместной работе с Collider; раньше уже около 250 Collider или около 1 200 отрисовываемых объектов отклонялись. #1156 позволяет одной Session передавать перемещения примерно 1 500 разных объектов вместо 512 и повышает долговременную контрольную точку до 8 МиБ. Scene, где больше 2 048 GameObject, по-прежнему не может присоединиться к совместной работе с Collider, поскольку синхронизация Hierarchy вмещает не более 2 048 на Session. Подтверждение: только тесты Node и Unity CI с одним Editor и Node-пирами. Это обновление имеет приоритет над более старым текстом ниже. Статус: FIELD BLOCKED. [STATUS.md](STATUS.md)

> Обновление исходного кода от 10.12.2026 (не новый релиз): кандидаты интеграции M1–M5 #620 и #817 закрыты без слияния (05.12 и 08.12.2026), поэтому в main нет работающего перехода M4→M5; Coordinator с уже запущенной сохраняемой Session M4 по-прежнему отклоняет смену Baseline без завершения этой сессии. С #1124 (слит 10.12.2026) упакованный сценарий Host в Unity в main включает M1–M4 по умолчанию, а при публикации изменённого Baseline переносит прежнее хранилище Session в архив, ничего не удаляя; в r11 этого изменения нет, и проверок на двух Unity Editor или физических ПК пока нет. Новых пакетов после r11 (21.11.2026) нет, а тестов на двух физических ПК с Windows не было после r10 (04.11.2026). #1144 расширяет этот включённый по умолчанию сценарий: общее создание Cube/Sphere теперь работает и в проектах URP и HDRP, Cube/Sphere, созданный под общим родителем, становится общим и получает слой родителя, принимаются значения Collider до ±100 000, а Editor после подключения с сохранённой Scene автоматически присоединяется к совместной работе над Collider. Копия с изменённым материалом или Collider по-прежнему приходит в другие Editor пустым объектом; другие примитивы, Prefab и редактирование нескольких Scene не поддерживаются. Подтверждение: только Unity CI с одним Editor и Node-пирами. Это обновление имеет приоритет над более старым текстом ниже. Статус: FIELD BLOCKED. [STATUS.md](STATUS.md)

> Обновление исходного кода от 26.11.2026 (не новый релиз): исправление повторного получения блокировки Transform #643 и усиление проверки физических доказательств #617, #618 объединены с main. r11 включает M1–M4, в том числе опциональное восстановление SQLite, и прошёл автоматическую проверку точного ZIP; r10 не изменился. Проверки новых функций на двух физических Windows Editor, идентичности установленных ZIP и длительной нагрузки ещё не выполнены. M5 реализован частично: предварительный просмотр сохранённых изменений Host #586 и проверка подписанного обновления Guest #578. Интеграция #620 остаётся неслитым черновиком; переключение M4→M5 во время работы и живая синхронизация произвольных Prefab не завершены. Это обновление имеет приоритет над историческим переводом ниже. Статус: FIELD BLOCKED. [STATUS.md](STATUS.md)

> **Обновление исходного кода от 22.11.2026 (не новый релиз):** PR #578, #611, #610, #613 и #608 уже объединены с main. PR #612 также объединён, а #607 по нативному редактированию в Unity — черновиком. Синхронизация внешних Prefab в реальном времени и испытания на двух физических ПК с Windows ещё не завершены. Опубликованный ZIP r11 не изменился; статус по-прежнему **FIELD BLOCKED**. См. [актуальное состояние на английском](STATUS.md).

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [Как это работает](HOW_IT_WORKS.ru.md)

_Этот предварительный перевод сверён с каноническим английским `STATUS.md` от 2026-11-20. Для подробных доказательств, Issues и текущих решений источником истины остаётся английская версия._

**Обновление исходного кода 2026-11-20:** M4 (#572) добавил опциональное восстановление Session через SQLite. Тесты r9/r10 на двух реальных Windows-PC для базовой совместной работы и повторного подключения уже проведены и отмечены PASS; новый M4 в них не проверялся. Опубликованный r10 остаётся неизменным, готовность выпуска — **FIELD BLOCKED**.


> **Ранняя публичная предварительная версия: не используйте TeamForge как единственную копию или единственный способ восстановления важного Unity Project.** Сохраняйте резервные копии и по возможности тестируйте на Project, который можно удалить.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## Текущая сводка

- Линия продукта: `0.5.1`
- Source lineage: `0.5.1-wp5.1-path-resilience`
- Последний опубликованный кандидат: `v0.5.1-prealpha-wp5.1-r11`
- Source commit r11: `5868efe02975aa94b2acd79f5dec39a7b830aa26`
- Windows ZIP: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r11-win-x64.zip`
- SHA-256: `28774bccb9fb20da0d72fce38d9bab7645dac1b876de182fbd33ee421170a989`
- Цель: Windows x64
- Готовность релиза: **FIELD BLOCKED**
- Линия Unity: `6000.3` (зафиксированный тестовый Editor: `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest: **v1**

## Интеграция M1 в исходном коде: совместное редактирование Collider

M1 включается явно в исходниках и не входит в опубликованный ZIP r10. Поля trigger, center и size/radius компонентов BoxCollider/SphereCollider в сохранённой Scene без Prefab проходят реальный путь: проверка подписанных байтов Scene/meta → Server Authority → WebSocket → Unity Editor. После первоначального допуска непрерывные несохранённые изменения используют ledger сервера, общие revision/history и блокировку GameObject. Окно Collider Collaboration предоставляет условные Undo/Redo собственных изменений и ящик восстановления для просмотра и явной повторной отправки неподтверждённых локальных значений. Commit сервера, отчёт о применении в Editor и запись на диск — отдельные состояния.

Доказательства разделены на четыре этапа. **Реализация**: M1 объединён с main через [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533). **Автоматическая проверка**: реальные тесты Node WebSocket проходят. **Интеграция Unity**: [CI для точного исходного коммита](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) прошёл редактирование Collider, условный Undo и переподключение с одним реальным Editor и peer Node в трёх версиях Unity; локальный Unity в Linux остаётся NOT RUN. **Пакет и физические Windows-ПК**: испытания с двумя физическими Editor и нового пакета остаются **NOT RUN**. Опубликованный ZIP r10 не изменён, статус **FIELD BLOCKED**. Добавление/удаление M2 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) и исправление позднего входа [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) объединены с main 2026-11-18 как отключённая по умолчанию функция исходников. CI с одним реальным Editor и Node peer прошёл на трёх версиях Unity; два физических Editor и новый пакет остаются **NOT RUN**. Опубликованный r10 не содержит M1/M2. 2026-11-19 M3 создания/удаления общих встроенных Cube/Sphere объединён с main через PR #569 как опциональная функция исходников. CI с реальным Editor и Node peer прошёл на трёх версиях Unity (40 проверок PR). Два физических Editor и новый пакет — NOT RUN; опубликованный r10 не содержит M3, статус FIELD BLOCKED.

Пределы: одна Scene на Session, 128 Session в памяти, 512 Collider/1536 свойств, конечные значения ±100/0–100. Неподдерживаемые поля остаются локальными. Добавление/удаление Component, Prefab, удаление владельца допущенного Collider или его предков требуют M2 и отклоняются в активном пути M1. Редакторы должны согласовать совместимую возможность и присоединиться к ней. Ledger остаётся в памяти после отключения всех peer, но **теряется при перезапуске сервера, если M4 не включён**. Опциональный M4, уже объединённый с исходным кодом, сохраняет подтверждённое состояние Session в SQLite. Два Unity Editor, late join трёх участников, сохранение/открытие, восемь Editor в течение часа и точный Windows-артефакт остаются отдельными непроведёнными проверками. M2/M3/M4 уже включены в исходный код; физические испытания новых возможностей проводятся отдельно. См. [английский STATUS](STATUS.md) и [настройку запуска](../server/README.md).

## Выпуск r8 и границы проверки

r8 опубликован 2026-10-10 и включает исправления PR #209: проверку доступности Direct Seed, безопасный запуск проверенного Existing-Active и отказ от вложенного корня проекта. Опубликованный ZIP прошёл Windows Exact Release Validation (запуск 38019297086), однако **r8 ещё не проверен на двух физических ПК с Windows**. Статус остаётся **FIELD BLOCKED**. Описанные ниже результаты r7 относятся к прежней сборке и не являются полевой проверкой r8. PR #217 и #219 объединены позже и не входят в ZIP r8.

## Граница доказательств r7

r7 опубликован 2026-10-03 из commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a и затем прошёл Windows **Exact Release Validation**. Автоматизация повторно скачала ZIP Release, проверила SHA-256 и каждый hash в release manifest, выполнила чистую распаковку в путь с корейскими символами и пробелами из другого рабочего каталога, а также проверила упакованный Runtime/Node, fail-closed поведение Launcher, Windows path resilience и реальные junction.

Это **автоматизированное доказательство для точного опубликованного пакета**. В последующем физическом тесте с Host r6 и точным Guest r7 существующий managed root был повторно использован без `destination_contains_unmanaged_content`; после смены профиля доверенной LAN на Host с Public на Private поток прошёл через Publisher trust, Project receive и запуск Unity до сообщённого пользователем подключения TeamForge. Это всё ещё не доказывает exact r7 на обоих PC, новое UAC-onboarding без повышенных прав, fallback порта Seed или физический Project identity recovery после аварийной потери process. Поэтому состояние остаётся FIELD BLOCKED.

Физические доказательства r5 от 2026-08-31 остаются действительными для реально выполненных тогда сценариев: reconnect, late join, receive/resume, long path, lock contention и Seed `5091`/transfer. Публикация r7 не меняет bytes или исторические результаты r5.

## Последующие блокеры r7-on-Host и повторные испытания r8

Последующие физические тесты выявили `baseline_unavailable`, когда Host продолжал показывать Ready без обнаруживаемого Direct Project Peer, ошибку длинного пути `DirectoryNotFoundException` при открытии существующего проверенного Project. Проверка Source также выявила риск вложенных UUID при выборе каталога отдельного Project в качестве Projects root.

PR #209 объединён с `main` 2026-10-08; исправления **включены в опубликованный ZIP r8**. r8 прошёл Windows Exact Release Validation (запуск 38019297086), но повторные испытания на двух физических ПК Windows ещё нужны: снятие Ready при потере Direct Seed, повторное открытие Existing-Active через короткий путь и отказ при выборе каталога Project UUID как Projects root. Первоначальная причина исчезновения Seed не установлена. Прежний смешанный PASS r6/r7 действителен только в исходном объёме; статус остаётся **FIELD BLOCKED**.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## Текущий охват

Presence, Selection, синхронизация Transform, базовые lock/ownership, поддерживаемые операции Same-Scene Hierarchy, прямой P2P Project transfer, UX диагностики/восстановления и Windows path resilience реализованы или стабилизируются. r7 также включает post-r5 Windows firewall onboarding, fallback при занятом/недоступном Seed port, Windows Project identity crash recovery, дополнительные diagnostics и SceneView feedback `TeamForge · Locked by <owner>`.

Общая синхронизация Component/Inspector, Prefab/общие Asset collaboration и автоматический Internet NAT traversal/relay пока не поддерживаются. Опциональное постоянное хранение Session M4 реализовано в исходном коде, но не подтверждено на двух физических Editor или новом пакете.

## Оставшаяся физическая проверка

1. Чисто распаковать **точный r11** на двух Windows PC и проверить Firewall onboarding/UAC, узкие правила Private + `LocalSubnet` и их lifecycle.
2. Создать конфликт/недоступность предпочтительного Seed port; подтвердить реальную доступность endpoint, объявленного после fallback, а также Host Stop/Start и Fresh Guest transfer.
3. Смоделировать аварийную потерю process во время Project identity и подтвердить безопасное recovery, сохраняя fail closed для неоднозначных/конфликтующих identity.
4. Выполнить Fresh Host → Fresh Guest → Unity realtime smoke; проверить понятность foreign-lock feedback и его исчезновение после release/takeover.
5. Оставить #182 как наблюдение за периодическим CI без маскировки retry/skip; #79 остаётся UX follow-up для временного движения SceneView.

## Источники

Подробности возможностей, blocker и доказательств: [English STATUS](STATUS.md); точные версии/Runtime/Protocol: [`release-contract.json`](../release-contract.json); идентичность опубликованных bytes: [`builds/README.md`](../builds/README.md) и SHA-256 GitHub Release.
