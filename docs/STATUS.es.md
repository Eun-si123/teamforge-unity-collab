# Estado actual de TeamForge

**Estado posterior del código fuente del 11 de diciembre de 2026 (no es una publicación):** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) sigue abierto. El código y las pruebas actuales cubren estos flujos de trabajo diferenciados:

| Acción habitual en Unity | Alcance actual | Alcance verificado |
| --- | --- | --- |
| Editar una instancia guardada de un Prefab existente | Se pueden compartir los cambios de nombre, de la casilla de activación y de Tag/Layer/Static, y registrarlos como modificaciones de propiedades de la instancia. Solo se puede cambiar el objeto padre, reordenar o eliminar la raíz más externa sin desempaquetar la instancia. No se incluye la creación nativa de nuevas instancias, la edición en Prefab Mode ni la recuperación de cambios de instancia en curso tras un cierre inesperado del Editor. | Las pruebas EditMode de [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) en tres versiones de Unity cubren los cambios de nombre y el registro de modificaciones, el rechazo de cambios de posición dentro de la instancia y la aplicación de eliminaciones pendientes tanto si llega primero el hijo como si llega primero la raíz. |
| Eliminar la raíz de un Prefab compartido y guardado cuando un invitado ha añadido un hijo local | TeamForge rechaza la eliminación antes de borrar los GameObjects hijos añadidos localmente, tanto en la aplicación en directo como al ponerse al día. No reintenta automáticamente la operación bloqueada ni protege todas las modificaciones de componentes o propiedades que todavía no se han publicado. | Las pruebas EditMode de [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) en tres versiones de Unity cubren ambas vías sin Primitive Template Sync y un nuevo intento tras quitar el objeto añadido localmente. |
| Compartir una jerarquía grande o una instantánea de movimientos con quien se incorpora más tarde | Los editores que negocian la capacidad de enviar mensajes por partes pueden enviar los datos iniciales de la jerarquía y recibir instantáneas de jerarquía o de Transform que superen un solo mensaje, con límites separados de registros y bytes. La compatibilidad y la incorporación a la sincronización de Collider se comprueban por separado; no se garantiza que todas las escenas grandes puedan incorporarse. | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166), [#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168): se comprobó la gestión de mensajes en Unity y la incorporación tardía en el servidor; no se verificó la colaboración completa en una escena grande con dos editores en equipos físicos. |

Son resultados del código de la rama principal y de pruebas automatizadas, no una actualización del paquete r11 ni una nueva validación de campo con dos equipos. El estado anterior que figura a continuación documenta la capacidad de entonces, no el límite actual de las jerarquías transmitidas por partes.

> Actualización del código del 11-12-2026 (no es una nueva versión): #1153 comparte entre Editores la casilla de activación de un GameObject y la conserva en la recuperación persistente; #1155 rechaza un Editor de Hierarchy antiguo que no puede representar un objeto inactivo. Con #1154 y #1157, una Scene guardada real con hasta 512 Box/SphereColliders puede unirse a la colaboración de Collider; antes ya se rechazaban unos 250 Colliders o unos 1.200 objetos renderizados. #1156 permite que una Session comparta movimientos de unos 1.500 objetos distintos en lugar de 512 y eleva el punto de control persistente a 8 MiB. Una Scene con más de 2.048 GameObjects aún no puede unirse a la colaboración de Collider, porque la sincronización de Hierarchy admite como máximo 2.048 por Session. Evidencia: solo pruebas de Node y Unity CI con un Editor y pares Node. Esta actualización prevalece sobre el texto anterior. Estado: FIELD BLOCKED. [STATUS.md](STATUS.md)

> Actualización del código del 10-12-2026 (no es una nueva versión): los candidatos de integración M1–M5 #620 y #817 se cerraron sin fusionar (05-12 y 08-12-2026), así que main no tiene una transición M4→M5 en ejecución; un Coordinator con una sesión M4 persistente en curso sigue rechazando cambiar la Baseline dentro de esa misma sesión. Desde #1124 (fusionado el 10-12-2026), el flujo Host empaquetado de Unity en main activa M1–M4 por defecto y, al publicar una Baseline modificada, mueve el almacén de Session anterior a un archivo sin borrar nada; r11 no incluye este cambio y aún no hay pruebas con dos Editores de Unity ni con PC físicos. No hay paquete nuevo desde r11 (21-11-2026) ni prueba con dos PC Windows físicos desde r10 (04-11-2026). #1144 amplía este flujo activado por defecto: la creación compartida de Cube/Sphere ahora también funciona en proyectos URP y HDRP, un Cube/Sphere creado bajo un padre compartido se comparte con la capa del padre, se aceptan valores de Collider de hasta ±100.000 y un Editor se une automáticamente a la colaboración de Collider al conectarse con una Scene guardada. Una copia nativa cuyo material o Collider difiere del valor predeterminado admitido se conserva localmente, en lugar de enviarse a otros Editores como un objeto vacío. En ese punto aún no se admitían otras formas primitivas, la colocación de instancias de Prefab con las herramientas nativas de Unity ni la edición de varias Scenes. Evidencia: solo Unity CI con un Editor y pares Node. Esta actualización prevalece sobre el texto anterior. Estado: FIELD BLOCKED. [STATUS.md](STATUS.md)

> Actualización del código del 26-11-2026 (no es una nueva versión): #643 (recuperación del bloqueo Transform) y #617/#618 (validación de evidencias físicas) están integradas en main. r11 incluye M1–M4, incluida la recuperación SQLite opcional, y pasó la validación automática del ZIP exacto; r10 no cambió. Las pruebas de las nuevas funciones con dos Editores físicos Windows, la identidad del ZIP instalado y las pruebas prolongadas siguen sin realizarse. M5 está parcialmente implementado: vista previa de cambios guardados del Host #586 y revisión de actualización firmada del Guest #578. La integración #620 sigue en borrador sin fusionar; la transición M4→M5 durante la ejecución y la sincronización en vivo de Prefabs arbitrarios no están completas. Esta actualización prevalece sobre la traducción histórica que sigue. El estado sigue siendo FIELD BLOCKED. [STATUS.md](STATUS.md)

> **Actualización del código fuente, 22-11-2026 (no es una nueva versión):** Los PR #578, #611, #610, #613 y #608 ya están integrados en main. El #612 también se ha integrado y el #607, sobre la edición nativa de Unity, continúa como borrador. La sincronización en tiempo real de Prefabs externos y las pruebas con dos equipos Windows todavía no están completas. El ZIP r11 publicado no ha cambiado; el estado sigue siendo **FIELD BLOCKED**. Consulta el [estado actualizado en inglés](STATUS.md).

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [Cómo funciona](HOW_IT_WORKS.es.md)

_Esta traducción de vista previa se revisó frente a la versión del 2026-11-20 del documento canónico `STATUS.md` en inglés. Para evidencia detallada, Issues y decisiones actuales, prevalece la versión inglesa._

**Actualización del código, 2026-11-20:** M4 (#572) incorpora recuperación opcional de Sessions mediante SQLite. Las pruebas r9/r10 con dos PCs Windows reales para colaboración básica y reconexión ya se realizaron y se notificaron como PASS; no cubrieron M4. El paquete publicado r10 no cambia y la preparación sigue **FIELD BLOCKED**.


> **Vista previa pública temprana: no uses TeamForge como única copia ni único mecanismo de recuperación de un Unity Project importante.** Mantén copias de seguridad y, de ser posible, prueba con Projects desechables.

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## Resumen actual

- Línea de producto: `0.5.1`
- Source lineage: `0.5.1-wp5.1-path-resilience`
- Último candidato publicado: `v0.5.1-prealpha-wp5.1-r11`
- Source commit de r11: `5868efe02975aa94b2acd79f5dec39a7b830aa26`
- ZIP de Windows: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r11-win-x64.zip`
- SHA-256: `28774bccb9fb20da0d72fce38d9bab7645dac1b876de182fbd33ee421170a989`
- Objetivo: Windows x64
- Preparación de lanzamiento: **FIELD BLOCKED**
- Línea de Unity: `6000.3` (Editor de prueba registrado: `6000.3.21f1`)
- Realtime / Project Transfer / Project Manifest: **v1**

## Integración M1 en el código fuente: edición compartida de Collider

M1 se activa explícitamente desde el código fuente y no forma parte del ZIP r10 publicado. Comparte trigger, center y size/radius de BoxCollider/SphereCollider en Scenes guardadas sin Prefab mediante la ruta real: verificación de bytes Scene/meta firmados → Server Authority → WebSocket → Unity Editor. Tras la admisión inicial, las ediciones continuas sin guardar usan el ledger del servidor, revision/history comunes y el lock de GameObject. La ventana Collider Collaboration ofrece Undo/Redo condicional de los cambios propios y una bandeja de recuperación para revisar y reenviar explícitamente valores locales sin confirmar. El commit del servidor, el informe de aplicación del Editor y el guardado en disco son estados distintos.

La evidencia se divide en cuatro etapas. **Implementación**: M1 se fusionó en main mediante [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533). **Validación automática**: pasan las pruebas reales de Node WebSocket. **Integración Unity**: el [CI del código exacto](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) pasó la edición de Collider, Undo condicional y reconexión con un Editor real y un peer Node en tres versiones de Unity; la ejecución local de Unity en Linux sigue NOT RUN. **Paquete y Windows físico**: la prueba con dos Editors físicos y un nuevo paquete sigue **NOT RUN**. El ZIP r10 publicado no cambia y el estado sigue **FIELD BLOCKED**. La adición/eliminación M2 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) y la corrección de incorporación tardía [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) se fusionaron en main el 2026-11-18 como función de código fuente con activación explícita. El CI pasó con un Editor real y un peer Node en tres versiones de Unity; dos Editors físicos y un paquete nuevo siguen **NOT RUN**. El r10 publicado no incluye M1/M2. El 2026-11-19, M3 para crear y eliminar Cube/Sphere integrados se fusionó a main en PR #569 como función de código fuente opt-in. Pasó el CI con un Editor real y un peer Node en tres versiones Unity (40 verificaciones PR). Dos Editors físicos y un paquete nuevo siguen NOT RUN; el r10 publicado no lo incluye y el estado sigue FIELD BLOCKED.

Límites: una Scene por Session, 128 Sessions retenidas en memoria, 512 Colliders/1536 propiedades y valores finitos ±100/0–100. Los campos no admitidos son locales. Añadir/eliminar Components, Prefabs y eliminar el objeto propietario de un Collider admitido o sus ancestros requieren M2 y se rechazan en esta ruta M1. Los editores deben negociar y unirse a la capacidad compatible. El ledger permanece al desconectarse todos los peers, pero **se pierde al reiniciar el servidor si M4 no está habilitado**. El modo opcional M4 ya integrado guarda en SQLite el estado confirmado de la Session. Dos Unity Editors, late join de tres usuarios, guardar/reabrir, ocho Editors durante una hora y el artefacto Windows exacto siguen pendientes por separado. M2/M3/M4 ya están integrados en el código; sus pruebas físicas siguen siendo independientes. Consulta [STATUS en inglés](STATUS.md) y la [configuración](../server/README.md).

## Publicación r8 y alcance de la evidencia

r8 se publicó el 2026-10-10 e incorpora las correcciones de PR #209 para comprobar Direct Seed, abrir un Existing-Active verificado y rechazar raíces de proyecto anidadas. El ZIP publicado superó Windows Exact Release Validation (ejecución 38019297086), pero **todavía no se ha probado r8 en dos PC Windows físicos**; el estado sigue **FIELD BLOCKED**. Las pruebas de r7 que se describen más abajo son históricas, no pruebas de campo de r8. Los PR #217 y #219 se integraron después y no están en el ZIP r8.

## Límite de evidencia de r7

r7 se publicó el 2026-10-03 desde el commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a y después superó la **Exact Release Validation** de Windows. La automatización volvió a descargar el ZIP del Release, verificó su SHA-256 y todos los hashes del release manifest, hizo una extracción nueva en una ruta con caracteres coreanos y espacios desde otro directorio de trabajo, y verificó Runtime/Node empaquetado, comportamiento fail-closed del Launcher, Windows path resilience y junctions reales.

Esto es **evidencia automatizada del paquete exacto**. En una prueba física posterior con Host r6 y Guest r7 exacto, el Guest reutilizó el managed root existente sin `destination_contains_unmanaged_content`; después de cambiar la red LAN confiable del Host de Public a Private, el flujo avanzó por Publisher trust, Project receive y apertura de Unity hasta una conexión de TeamForge informada por el usuario. Aún no prueba r7 exacto en ambos PCs, onboarding UAC nuevo sin elevación, fallback del puerto Seed ni recuperación física de Project identity tras pérdida anormal del proceso. Por eso sigue **FIELD BLOCKED**.

La evidencia física de r5 del 2026-08-31 sigue siendo válida para los escenarios que realmente se ejecutaron entonces: reconnect, late join, receive/resume, long path, lock contention y Seed `5091`/transferencia. Publicar r7 no cambia los bytes ni los resultados históricos de r5.

## Bloqueos posteriores de r7-on-Host y nuevas pruebas con r8

Las pruebas físicas posteriores detectaron `baseline_unavailable` aunque el Host mostraba Ready sin un Direct Project Peer disponible, un `DirectoryNotFoundException` por rutas largas al abrir un Project verificado existente. La revisión del Source también identificó el riesgo de UUID anidados al elegir el directorio de un Project como Projects root.

PR #209 se integró en `main` el 2026-10-08; sus correcciones están **incluidas en el ZIP r8 publicado**. r8 superó Windows Exact Release Validation (ejecución 38019297086), pero falta repetir las pruebas en dos PC Windows físicos: retirar Ready cuando desaparece Direct Seed, reabrir Existing-Active mediante la ruta corta y rechazar un directorio Project UUID como Projects root. La causa original de la pérdida de Seed sigue sin confirmarse. El PASS mixto r6/r7 anterior conserva solo su alcance original; el estado sigue **FIELD BLOCKED**.

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## Alcance actual

Presence, Selection, sincronización Transform, lock/ownership básico, operaciones Same-Scene Hierarchy compatibles, Project transfer P2P directo, UX de diagnóstico/recuperación y Windows path resilience están implementados o en estabilización. r7 incluye además firewall onboarding de Windows posterior a r5, fallback de Seed port ocupado/no disponible, Windows Project identity crash recovery, diagnósticos adicionales y el aviso SceneView `TeamForge · Locked by <owner>`.

La sincronización general Component/Inspector, Prefab/Asset general y el NAT traversal/relay automático de Internet siguen sin ser funciones compatibles. La persistencia opcional M4 está implementada en el código, pero falta validarla en dos Editors físicos y un nuevo paquete.

## Validación física pendiente

1. Extraer **r11 exacto** en dos PCs Windows nuevos y comprobar Firewall onboarding/UAC, reglas limitadas a Private + `LocalSubnet` y su lifecycle.
2. Forzar conflicto/no disponibilidad del Seed port preferido; comprobar que el endpoint anunciado tras fallback sea realmente accesible, además de Host Stop/Start y Fresh Guest transfer.
3. Simular pérdida anormal del proceso durante Project identity y confirmar recuperación segura, manteniendo fail closed ante identidades ambiguas o conflictivas.
4. Ejecutar Fresh Host → Fresh Guest → Unity realtime smoke y comprobar que el feedback de foreign lock sea claro y desaparezca tras release/takeover.
5. Mantener #182 como vigilancia de CI intermitente sin ocultarlo con retry/skip; #79 sigue como seguimiento UX del movimiento local transitorio en SceneView.

## Fuente de verdad

Para detalles de capacidades, bloqueos y evidencia usa [English STATUS](STATUS.md); para selecciones exactas [`release-contract.json`](../release-contract.json); para identidad de bytes publicados [`builds/README.md`](../builds/README.md) y el SHA-256 del GitHub Release.
