# TeamForge Wire Protocol v1

Protocol v1은 UTF-8 JSON Text WebSocket 메시지만 사용한다. 서버 기본 경로는 `/ws`지만 서버 환경 변수와 Unity의 상대 Realtime Path로 변경할 수 있다. Phase 1~4는 호환 불가능한 Envelope 변경 없이 Capability별 메시지를 추가했으므로 Protocol Version은 `1`을 유지한다. Phase 3 Project Coordinator와 별도 Payload 전송은 [Project Transfer Protocol v1](protocol-project-transfer-v1.md)에 정의한다.

## 공통 Envelope

| 필드 | 형식 | 설명 |
| --- | --- | --- |
| `type` | string | 메시지 종류 |
| `protocolVersion` | integer | 현재 `1` |
| `requestId` | string | 요청·응답 상관관계 ID; Server Event는 빈 문자열 가능 |

Client의 첫 애플리케이션 메시지는 항상 `hello`다. Version 불일치, Binary, 잘못된 JSON은 Protocol Error 후 연결을 닫는다.

Upgrade 뒤 기본 10초 안에 Hello가 없으면 Server가 연결을 종료한다. Hello 이후 Server는 기본 15초마다 WebSocket Ping Control Frame을 보내고 45초 동안 Pong이 없으면 연결·Presence·Lock을 정리한다. 이 Control Frame은 아래 JSON Ping/Pong RTT 메시지와 별개다.

## Hello와 기능 협상

```json
{
  "type": "hello",
  "protocolVersion": 1,
  "requestId": "d63b...",
  "userName": "Editor A",
  "projectId": "sample-project",
  "sessionId": "phase-1",
  "supportsPresence": true,
  "supportsTransformSync": true,
  "supportsProjectTransfer": true,
  "supportsHierarchySync": true,
  "userId": "d16ab76ce4604e979c8be85fe566655d",
  "userColor": "#64B5F6"
}
```

응답:

```json
{
  "type": "hello_ack",
  "protocolVersion": 1,
  "requestId": "d63b...",
  "connectionId": "server-generated-uuid",
  "serverVersion": "0.5.0",
  "serverTimestampUnixMs": 1785600000000,
  "presenceEnabled": true,
  "transformSyncEnabled": true,
  "projectTransferEnabled": true,
  "hierarchySyncEnabled": true,
  "userId": "d16ab76ce4604e979c8be85fe566655d",
  "userColor": "#64B5F6"
}
```

`supportsPresence`가 없거나 `false`인 Phase 0 Client에는 `hello_ack` 뒤 Presence Event를 보내지 않는다. `supportsTransformSync`가 없거나 `false`인 Phase 1 Client에는 Transform/Lock Event를 보내지 않는다. `supportsProjectTransfer`가 없거나 `false`인 Phase 0~2 Client에는 Project Registry/Peer Event를 보내지 않는다. Transform Sync는 Presence를 요구하지만 Project Transfer는 Project가 없는 Standalone Peer를 위해 Presence 없이도 협상할 수 있다. `supportsHierarchySync`는 Presence와 Transform Sync를 모두 요구한다. Hierarchy-capable Client는 Hello 뒤 Presence Snapshot, Hierarchy Snapshot, Transform Snapshot 순서로 authoritative 상태를 받는다. Phase 4 authoritative Scene에서는 Hierarchy를 협상하지 않은 Phase 2-only Client의 Transform/Lock 권한 요청을 거부한다.

## Ping/Pong

```json
{
  "type": "ping",
  "protocolVersion": 1,
  "requestId": "990a...",
  "clientTimestampUnixMs": 1785600000000
}
```

```json
{
  "type": "pong",
  "protocolVersion": 1,
  "requestId": "990a...",
  "clientTimestampUnixMs": 1785600000000,
  "serverTimestampUnixMs": 1785600000001
}
```

RTT는 벽시계 차이가 아니라 Client의 단조 증가 `Stopwatch`로 계산한다.

## Presence Snapshot과 Event

Hello Ack 직후 Server는 참여 Client에게 같은 Project/Session의 전체 상태를 보낸다.

```json
{
  "type": "presence_snapshot",
  "protocolVersion": 1,
  "requestId": "d63b...",
  "members": [
    {
      "userId": "editor-a",
      "connectionId": "connection-a",
      "displayName": "Editor A",
      "color": "#64B5F6",
      "sceneId": "scene-asset-guid",
      "sceneName": "SampleScene",
      "selectedObjectId": "GlobalObjectId_V1-2-...",
      "selectedObjectName": "Cube",
      "selectedAsset": "0123456789abcdef0123456789abcdef",
      "hasSceneView": true,
      "cameraPosition": { "x": 1, "y": 2, "z": 3 },
      "cameraRotation": { "x": 0, "y": 0, "z": 0, "w": 1 },
      "cameraPivot": { "x": 0, "y": 0, "z": 0 },
      "cameraSize": 10,
      "cameraOrthographic": false,
      "activity": "Selecting",
      "lastHeartbeatUnixMs": 1785600000000
    }
  ],
  "serverTimestampUnixMs": 1785600000000
}
```

증분 Event:

- `user_joined`: `presence` 한 건 포함
- `presence_updated`: `presence` 한 건 포함
- `user_left`: `userId`, `connectionId`, `serverTimestampUnixMs` 포함

표시 이름과 색상은 Hello에서 고정되고 Presence Update가 임의로 다른 사용자 ID를 수정할 수 없다.

## Presence Update

Client는 전체 현재 상태를 보내므로 패킷 하나가 유실되거나 늦어져도 다음 Update/Heartbeat가 최신 상태를 덮는다.

```json
{
  "type": "presence_update",
  "protocolVersion": 1,
  "requestId": "4cc1...",
  "userId": "editor-a",
  "sceneId": "scene-asset-guid",
  "sceneName": "SampleScene",
  "selectedObjectId": "GlobalObjectId_V1-2-...",
  "selectedObjectName": "Cube",
  "selectedAsset": "0123456789abcdef0123456789abcdef",
  "hasSceneView": true,
  "cameraPosition": { "x": 1, "y": 2, "z": 3 },
  "cameraRotation": { "x": 0, "y": 0, "z": 0, "w": 1 },
  "cameraPivot": { "x": 0, "y": 0, "z": 0 },
  "cameraSize": 10,
  "cameraOrthographic": false,
  "activity": "Selecting"
}
```

`selectedAsset`은 그 사람이 열고 있는 Project 파일의 GUID이다. 없거나 비어 있으면 열어 둔 파일이 없는 것이다.

Server는 문자열 길이, `#RRGGBB`, 유한 숫자, 좌표/Camera Size 안전 한도, 사용자 ID 일치를 확인한다. `lastHeartbeatUnixMs`는 Client 값이 아니라 Server 수신 시각으로 기록한다.

## Phase 2 Transform Snapshot

Transform-capable Client는 Hello Ack와 Presence Snapshot 다음에 transform_snapshot을 받는다.

| 필드 | 형식 | 설명 |
| --- | --- | --- |
| serverRevision | non-negative integer | 현재 Session 전역 Revision |
| transforms | array | Object별 최신 transform_applied 한 건 |
| locks | array | 아직 만료되지 않은 Object Lock |
| serverTimestampUnixMs | integer | 서버 Snapshot 시각 |

Snapshot은 활성 Session의 메모리 상태다. 마지막 사용자가 나가거나 Server가 재시작하면 사라지며 영속 복구를 의미하지 않는다. Server 기본 Snapshot 상한은 900 KiB이고 Unity 수신 상한 1 MiB보다 작다. 상한을 넘길 Operation은 Revision 증가 전에 거부한다.

## Object Lock

Client는 저장 Scene Object를 편집하기 전에 lock_request를 보낸다. 공통 Target 필드는 userId, sceneId, objectId다.

- lock_granted: 요청자에게 lockState 반환
- lock_denied: 요청자에게 reason과 현재 lockState 반환
- lock_state_changed: 다른 Transform-capable Client에게 새/갱신 Lock 전파
- lock_release: 소유 Client의 명시적 해제 요청
- lock_released: 해제, 연결 종료, 동일 사용자 새 연결, Lease 만료를 전파

lockState는 sceneId, objectId, ownerUserId, ownerConnectionId, ownerDisplayName, ownerColor, expiresAtUnixMs를 포함한다. Server 기본 Lease는 15초이며 설정할 수 있다. User ID가 같아도 현재 Connection ID가 다르면 Lock 소유자가 아니다.

### 여러 오브젝트를 한 프레임에 (#1143)

여러 오브젝트를 선택해 움직이면 Editor는 한 틱에 오브젝트마다 Lock 요청, Transform, 해제를 보낸다. 한 프레임씩 보내면 수십 개 선택만으로 연결별 메시지 빈도 제한(기본 초당 60개)에 걸려 연결이 `rate_limited`로 닫혔다.

Hello의 optional `supportsRealtimeBatch: true`를 Transform Sync와 함께 보낸 Client에게 `hello_ack`은 `realtimeBatchEnabled: true`, `maxRealtimeBatchItems`(연결 Lock 상한의 2배, 최소 16), `maxLocksPerConnection`(이 연결이 동시에 잡을 수 있는 Lock 수)을 알린다. 이 변경 이후 Server는 `realtimeBatchItemsPerRateUnit`(빈도 단위 1개가 덮는 배치 항목 수)와 `rateLimitPerSecond`(이 연결의 초당 빈도 단위)도 함께 보낸다. 둘은 함께 오거나 함께 빠지며, 이전 Server에는 없다. 요청하지 않은 Client의 `hello_ack` 모양은 바뀌지 않는다.

협상한 Client는 `lock_request`, `lock_release`, `transform_update`를 `realtime_batch` 한 메시지에 담아 보낼 수 있다. Server가 Hierarchy Sync도 협상한 Client에게 `realtimeBatchHierarchy: true`를 알리면 `kind`가 `create_object`, `reparent_object`, `rename_object` 또는 `set_`으로 시작하는 `hierarchy_operation`도 담을 수 있다(`primitiveTemplate`이나 `expectedHierarchyRevision`이 있는 것은 제외). 붙여넣기처럼 한꺼번에 생긴 오브젝트는 부모부터 순서대로 담으며, 모두 같은 `baseRevision`을 써도 된다. 같은 배치의 앞선 생성과 이동은 보낸 Client가 이미 아는 변경으로 보고(여러 개를 한 목록에서 빼면 뒤에 있는 것의 자리가 바뀐다), 그 사이에 다른 Client가 같은 부모의 자식 목록을 바꿨으면 그 부모와 관계있는 생성과 이동만 `stale_revision`으로 거부한다.

| 필드 | 형식 | 설명 |
| --- | --- | --- |
| `requestId` | string ≤128 | 배치 자체의 오류 응답에만 쓰인다 |
| `messages` | object array | 1~`maxRealtimeBatchItems`개의 위 메시지. 각 항목은 단독 메시지와 같은 모양이고 자기 `requestId`를 가진다 |

Server는 각 항목을 단독 프레임으로 온 것처럼 주어진 순서대로 처리한다. 검증, 권한 검사, 영속 커밋, 응답이 모두 같고, 배치는 원자적이지 않다. 한 항목의 거부는 그 항목의 `requestId`로만 응답하고 나머지 항목은 계속 처리된다. 반면 항목 중 하나라도 Envelope가 잘못됐거나 허용되지 않은 type(중첩 배치 포함)이거나 개수가 범위를 벗어나면 어떤 항목도 처리하지 않고 `invalid_realtime_batch`로 답한다. 협상하지 않은 연결의 배치는 `realtime_batch_not_negotiated`로 답하고 처리하지 않는다. 빈도 제한에는 항목 16개마다 1개로 계산된다(16개 이하 배치는 1개). 이전 Server는 8개마다 1개로 계산했으므로, 8개 기준으로 보내는 Client는 두 Server 모두에서 허용 범위 안에 있다.

Durable Session에서는 한 배치가 확정한 편집을 체크포인트 한 번에 함께 저장한다. 각 편집은 자기 revision과 작업 기록을 그대로 가지며, 배치 안 항목의 응답과 브로드캐스트는 순서대로 모였다가 그 체크포인트가 디스크에 기록된 뒤에 나간다(J5). 저장이 실패하면 그 배치의 응답은 하나도 나가지 않고 Session은 `durable_storage_unavailable`로 멈춘다. 비동기 durable 승인을 기다린 항목은 배치가 끝난 뒤 순서대로 각자 저장된다.

Unity Editor는 Transform 서비스의 한 틱(선택 변경, 매 Update, 연결 종료 직전) 동안 보내는 위 세 type 메시지를 모아 `maxRealtimeBatchItems`와 프레임 크기 한도 안에서 묶어 보낸다. 그 사이 다른 type을 보내면 모인 메시지를 먼저 보내므로 연결 위 순서는 호출 순서와 같다. 한 번에 추적하는 선택 수는 협상한 Server의 `maxLocksPerConnection`(최대 256)이고, 배치를 협상하지 않은 Server와는 예전처럼 8이다. 배치를 협상하면 추적 중인 오브젝트는 공유 틱에만 Transform을 보내고, 틱 간격은 `max(1/R, ceil(N/K)/B)`초다(N은 추적 수, R은 `TransformUpdatesPerSecond`). Server가 빈도 수치를 알리면 K는 `realtimeBatchItemsPerRateUnit`, B는 `max(R, floor(rateLimitPerSecond/3))`이다. 끄는 동안 Transform 갱신에 Server 예산의 3분의 1까지 쓰고, 나머지는 선택 변경 때의 Lock·해제 배치와 다른 메시지에 남긴다. 기본 Server(16개당 1단위, 초당 60단위)에서 128개는 0.4초, 64개는 0.2초마다 갱신된다. 수치를 알리지 않는 이전 Server에서는 K=8, B=R이라 초당 비용이 한 오브젝트일 때와 같다.

## Transform Update와 Revision

transform_update 필드:

| 필드 | 설명 |
| --- | --- |
| operationId | Client 생성 멱등 ID |
| userId | Hello에서 협상한 사용자 ID |
| sceneId / objectId | 저장 Scene과 GlobalObjectId |
| baseRevision | Client가 마지막으로 관측한 Server Revision |
| localPosition | x/y/z |
| localRotation | x/y/z/w, 사용할 수 있는 Quaternion |
| localScale | x/y/z |

Server는 현재 Connection이 해당 Object Lock을 소유할 때만 승인한다. 승인 시 Session Revision을 1 증가시키고 모든 Transform-capable Client에 transform_applied를 방송한다. 응답에는 원 요청 필드와 serverRevision, serverTimestampUnixMs가 포함된다.

같은 `operationId`의 동일한 User/Target/Base Revision/Position/Rotation/Scale 재전송은 이전 `transform_applied`를 현재 `requestId`와 함께 요청자에게 다시 보내며 Revision을 증가시키지 않는다. 의미 Payload가 하나라도 다르면 `operation_id_conflict`다. `baseRevision`이 Server보다 미래면 `revision_ahead`로 거부한다. 오래된 Session `baseRevision`은 Object Lock이 동시 쓰기를 직렬화하고 10Hz Pipeline이 RTT Ack를 기다리지 않으므로 Phase 2에서 허용한다. Lock 인계 뒤 오래된 상태까지 막는 Object Revision/Lock Token은 아직 없다.

## Phase 4 Hierarchy Snapshot과 Seed

Hierarchy Sync는 저장된 깨끗한 Scene에서 초기 authoritative seed를 만들고, 이후 late join Client에 `hierarchy_snapshot`을 보낸다. Hierarchy와 Transform은 같은 Session `serverRevision`을 공유한다.

`hierarchy_snapshot` 필드:

| 필드 | 형식 | 설명 |
| --- | --- | --- |
| `serverRevision` | non-negative integer | 현재 Session 전역 Revision |
| `sceneIds` | string array | authoritative hierarchy로 알려진 Scene ID. Object가 0개인 Scene도 포함 |
| `objects` | object array | 현재 authoritative hierarchy object records |
| `tombstones` | object array | 삭제된 identity records |
| `serverTimestampUnixMs` | integer | Server snapshot 시각 |

Object record는 `sceneId`, `objectId`, `name`, `parentObjectId`, `siblingIndex`, `localPosition`, `localRotation`, `localScale`, `createdRevision`, `hierarchyRevision`을 가진다. 협상된 Session에서는 optional `activeState`와 `tag`/`layer`/`staticFlags`도 가질 수 있다(아래 GameObject active state, GameObject Tag·Layer·Static 참고). 저장 baseline Object는 `GlobalObjectId`를 사용하고, active Session에서 새로 만든 Object는 `tf:<32 lowercase hex>` logical ID를 사용한다. Object name/Hierarchy path/Instance ID는 identity가 아니다. `name`은 빈칸만이 아닌 1–128자의 출력 가능한 문자다. Unity는 어떤 이름이든 허용하므로 Editor는 제어 문자를 빈칸으로 바꾸고 앞의 128자만 보내며, 남는 글자가 없으면 `(no name)`을 보낸다(#1143). 자기 Object의 이름이 같은 규칙으로 record의 `name`이 되면 그 이름을 바꾸지 않는다.

`hierarchy_seed`는 `userId`, `sceneId`, `baseRevision`, clean saved Object records를 포함한다. 초기 clean seed의 Object ID는 logical `tf:` ID가 아니어야 한다. 같은 의미의 seed 재전송은 idempotent하게 처리되며, authoritative state와 다른 seed는 fail-closed conflict다.

### 큰 Hierarchy 조각 전송 (#1143)

Hello의 optional `supportsMessageParts: true`는 Hierarchy Sync가 협상된 Connection에서 `hello_ack`의 `messagePartsEnabled`로 답한다. 켜지면 `maxAssembledMessageBytes`(기본 16 MiB, `TEAMFORGE_MAX_HIERARCHY_ASSEMBLED_BYTES`, 16 KiB~16 MiB)도 함께 알린다. 이 값이 한 메시지 Hierarchy 예산보다 크지 않은 서버는 `messagePartsEnabled: false`로 답한다. 요청하지 않은 Client의 `hello_ack` 모양은 바뀌지 않는다.

한 메시지 예산을 넘는 `hierarchy_snapshot`·`transform_snapshot`(Server→Client)과 `hierarchy_seed`(Client→Server)는 원래 메시지의 JSON 텍스트를 잘라 연속된 `message_part` 메시지로 보낸다.

| 필드 | 형식 | 설명 |
| --- | --- | --- |
| `transferId` | 32 lowercase hex | 한 전송의 식별자 |
| `partIndex` | integer | 0부터 시작, `partCount` 미만 |
| `partCount` | integer | 2~1,024 |
| `text` | non-empty string | 원래 JSON 텍스트의 이 조각. 서로게이트 쌍을 가르지 않는다 |

받는 쪽은 조각을 순서대로 모아 하나의 JSON으로 파싱한 뒤 원래 메시지와 똑같이 처리한다. 그래서 Scene은 전부 적용되거나 전혀 적용되지 않는다. 한 연결에는 한 번에 한 전송만 있고, `partIndex` 0은 끝나지 않은 이전 전송을 버린다. 순서가 어긋나거나 다른 전송의 조각, 예산을 넘는 크기, 조각으로 보낼 수 없는 메시지 type(Server가 받는 쪽은 `hierarchy_seed`만 허용)은 protocol error(`invalid_message_part`, `invalid_envelope`)로 연결을 닫는다. 협상하지 않은 연결의 `message_part`는 `message_parts_not_negotiated`로 닫는다. Server는 한 Snapshot의 조각을 다른 메시지 없이 연달아 보낸다. Unity Client는 seed 조각을 순서대로 보내지만 그 사이에 다른 메시지가 끼어들 수 있고, Server는 그 메시지를 평소처럼 처리한다. Unity Client는 짝 없는 서로게이트를 한 메시지로 보낼 때와 같게 U+FFFD로 바꿔 보낸다. 각 조각은 그 연결의 `maxOutboundMessageBytes`(Server→Client) 또는 `maxInboundMessageBytes`(Client→Server) 안에 들어간다.

Session의 Hierarchy 예산은 그 Session의 모든 Hierarchy Client가 조각 전송을 협상했을 때만 `maxAssembledMessageBytes`이고, 아니면 한 메시지 예산이다. 구버전 Client가 있는 동안 그보다 큰 seed·operation은 `hierarchy_snapshot_size_limit`으로 거부되고, 한 메시지보다 큰 Hierarchy를 가진 Session에 들어오는 구버전 Client는 `hierarchy_snapshot_too_large` 오류 뒤 1009로 닫힌다.

늦게 들어온 Client가 받는 `transform_snapshot`(확정된 Transform과 Lock)도 같다. 그 Session에서 Transform을 받는 모든 Client가 조각 전송을 협상했을 때만 예산이 `maxAssembledMessageBytes`이고, 아니면 `maxSnapshotBytes` 한 메시지다. 구버전 Client가 있는 동안 그보다 커지는 이동·Lock·편집은 `snapshot_size_limit`으로 거부되고, 한 메시지보다 큰 Transform snapshot을 가진 Session에 들어오는 구버전 Client는 `snapshot_too_large` 오류를 받는다. 보관하는 Transform 수 상한(`TEAMFORGE_MAX_RETAINED_TRANSFORMS`)은 기본 8,192이다.

## Phase 4 Hierarchy Operations

Client `hierarchy_operation`은 다음 공통 필드를 가진다.

- `operationId`
- `userId`
- `kind`
- `sceneId` / `objectId`
- `baseRevision`

Operation kind는 `create_object`, `delete_object`, `rename_object`, `reparent_object`, `reorder_sibling`, `set_active_state`, `set_object_settings`이다. Create/reparent는 authoritative local Transform을 함께 보낸다.

### GameObject active state (#1143)

Hello의 optional `supportsHierarchyActiveState: true`는 Hierarchy Sync가 협상된 Connection에서 `hello_ack`의 `hierarchyActiveStateEnabled: true`로 확인된다. 협상된 Client만 seed record, `create_object`, `set_active_state`에 `activeState`(`"active"` 또는 `"inactive"`, GameObject `activeSelf`)를 보낼 수 있고, 협상하지 않은 Connection이 보내면 `hierarchy_active_state_not_negotiated` error로 거부된다. 빈 문자열은 값이 없는 것으로 취급한다.

Object record의 `activeState`가 없으면 "추적하지 않음"이며 active로 해석하지 않는다. 구버전 Editor의 seed가 다른 Editor의 비활성 Object를 켜지 않게 하기 위한 경계다. `set_active_state`와 `activeState: "inactive"`인 `create_object`는 같은 Session에 이 capability가 없는 Hierarchy Client가 있으면 `hierarchy_active_state_peer_unsupported` conflict로 거부된다. 다른 Hierarchy 편집은 기존 `activeState`를 유지하며, durable checkpoint 복구도 같은 값을 검증해 복원한다.

### GameObject Tag·Layer·Static (#1143)

Hello의 optional `supportsHierarchyObjectSettings: true`는 Hierarchy Sync가 협상된 Connection에서 `hello_ack`의 `hierarchyObjectSettingsEnabled: true`로 확인된다. 협상된 Client만 seed record, `create_object`, `set_object_settings`에 `tag`(Tag Manager 이름, 앞뒤 공백 없음, 최대 128자), `layer`(0–31), `staticFlags`(0 이상의 `StaticEditorFlags` 비트값)를 함께 보낼 수 있다. 협상하지 않은 Connection이 보내면 `hierarchy_object_settings_not_negotiated` error로 거부된다. `set_object_settings`는 세 값을 모두 요구하고, 다른 operation kind는 이 값을 가질 수 없다.

`tag`가 없거나 빈 문자열이면 세 값 모두 "추적하지 않음"이다. JsonUtility는 int를 항상 0으로 쓰므로, 구버전 record를 Untagged/Default/비 Static으로 덮어쓰지 않기 위한 경계다. 저장된 Scene의 값은 모든 Editor의 Project 사본에 이미 있으므로 seed는 이 capability가 없는 Hierarchy Client가 있어도 받아들인다. 그런 Client는 새 Object를 Unity 기본값(Untagged, layer 0, 비 Static)으로 만들기 때문에, Session 중의 변경인 `set_object_settings`와 기본값이 아닌 값을 가진 `create_object`는 그런 Client가 있으면 `hierarchy_object_settings_peer_unsupported` conflict로 거부된다. 받아들여진 두 경우는 record에 `objectSettingsChanged: true`로 표시되고, 기본값으로 만든 Object는 표시하지 않는다. 표시된 record가 있는 Session에는 이 capability가 없는 Hierarchy Client의 hello가 `hierarchy_object_settings_upgrade_required` protocol error로 거부된다. 다른 Hierarchy 편집은 기존 값을 유지하며, durable checkpoint 복구도 같은 값과 표시를 검증해 복원한다. 받는 Editor의 Tag Manager에 없는 tag는 다른 tag로 바꾸지 않고, Object를 바꾸기 전에 적용을 거부한다.

### UI 레이아웃(RectTransform) (#1143)

Hello의 optional `supportsRectTransformLayout: true`는 Transform Sync가 협상된 Connection에서 `hello_ack`의 `rectTransformLayoutEnabled: true`로 확인된다. 협상된 Client만 `transform_update`에 `rectLayout`을 함께 보낼 수 있다. `rectLayout`은 정확히 `anchoredPosition`(x, y, z), `anchorMin`, `anchorMax`, `pivot`, `sizeDelta`(각각 x, y)만 갖고, 모든 값은 유한하고 절댓값 1,000,000,000 이하이다. 협상하지 않은 Connection이 보내면 `rect_transform_layout_not_negotiated`로 거부한다. Unity의 JsonUtility는 중첩 객체를 생략할 수 없으므로, `rectLayout`이 있는 행에는 `hasRectLayout: true`가 함께 실린다. Editor는 이 값이 true일 때만 `rectLayout`을 읽는다. 보낼 때 `hasRectLayout`은 boolean이어야 한다. false이면 함께 온 `rectLayout`(JsonUtility가 항상 쓰는 0 값)은 무시되고 보통 Transform으로 처리된다. 생략하면 `rectLayout`이 있는지로 판단한다.

Screen Space Canvas의 크기는 Editor마다 Game view 크기를 따르므로, 같은 `localPosition`이 Editor마다 다른 자리에 놓인다. `rectLayout`은 Scene 파일에 저장되는, 해상도와 무관한 값이다. Server는 받은 `rectLayout`을 `transform_applied`, `transform_snapshot`, durable checkpoint에 그대로 싣는다. 협상하지 않은 Editor는 이 필드를 무시하고 예전처럼 `localPosition`을 적용한다. `rectLayout` 없이 온 Transform은 이전 `rectLayout`을 남기지 않는다. 받은 쪽의 GameObject가 일반 Transform이면 RectTransform으로 바꾸고 `rectLayout`을 적용한다(Prefab instance 제외).

협상된 Client는 `create_object`와 `reparent_object`에도 같은 `hasRectLayout`/`rectLayout`을 실을 수 있다. layout이 실린 `create_object`는 새 GameObject를 RectTransform과 함께 만들라는 뜻이므로, 별도의 optional Hello `supportsRectTransformCreate: true`(RectTransform layout과 Hierarchy Sync가 함께 협상된 경우에만 `hello_ack`의 `rectTransformCreateEnabled: true`)가 필요하다. 협상하지 않은 Connection이 보내면 `rect_transform_create_not_negotiated`, Session에 이 capability가 없는 Hierarchy Editor가 있으면 `hierarchy_conflict` 사유 `hierarchy_rect_transform_create_peer_unsupported`로 거부한다. 이 Session에서 만든 UI 객체(logical ID 행에 layout이 있는 경우)가 있으면, 이 capability 없이 Hierarchy Sync를 요청하는 Hello는 `rect_transform_create_upgrade_required`로 거부한다. 현재 Unity Editor는 RectTransform 외 다른 Component가 없는 빈 UI 객체만 이 경로로 공유하고, 다른 UI 객체는 계속 로컬에 남긴다. 다른 Hierarchy operation에 실리면 `invalid_hierarchy_operation`, 협상하지 않은 Connection이 실으면 `rect_transform_layout_not_negotiated`로 거부한다. Server는 이 값을 Hierarchy 행에 저장해 `hierarchy_applied`의 `changedObjects`, `hierarchy_snapshot`, durable checkpoint, 그 객체의 retained Transform 행에 함께 싣고, operation fingerprint에도 넣는다. 이후 `transform_update`도 Hierarchy 행의 layout을 같은 값으로 바꾼다. layout 없이 온 생성·부모 변경·Transform은 이전 layout을 지운다. Scene seed는 layout을 싣지 않으며, 같은 Scene을 다시 seed할 때의 동일성 비교에서도 layout은 빠진다.

Session 중 Unity의 Light 메뉴로 만든 Light는 optional Hello `supportsLightCreate: true`(Hierarchy Sync가 함께 협상된 경우에만 `hello_ack`의 `lightCreateEnabled: true`)로 공유한다(#1143). `create_object`에 `hasLight: true`와 `light`를 싣는다. `light`는 `type`(`directional`, `point`, `spot`), `color`(`r`, `g`, `b` 각각 0~1), `intensity`(0~1,000,000), `range`(0~1,000,000), `spotAngle`(1~179), `shadows`(`none`, `hard`, `soft`), `mode`(`realtime`, `mixed`, `baked`)만 가지며 다른 필드는 거부한다. RectTransform layout, `primitiveTemplate`, Prefab 배치가 함께 실리거나 다른 operation에 실리면 `invalid_hierarchy_operation`으로 거부한다. 협상하지 않은 Connection이 보내면 `light_create_not_negotiated`, Session에 이 capability가 없는 Hierarchy Editor가 있으면 `hierarchy_conflict` 사유 `hierarchy_light_create_peer_unsupported`, Session에서 만든 Light 행이 있으면 capability 없이 Hierarchy Sync를 요청하는 Hello는 `light_create_upgrade_required`로 거부한다. Server는 값을 logical ID 행에 저장해 `changedObjects`, snapshot, durable checkpoint에 싣고 operation fingerprint에도 넣는다. 수신 Editor는 Light Component를 가진 GameObject를 만들고 값을 적용한다. 현재 Unity Editor는 Transform과 Light(URP가 붙이는 Light 데이터 포함)만 가진 새 객체를 이 경로로 공유하고, Area Light나 다른 Component가 있는 객체는 로컬에 남긴다.

이렇게 만든 Light의 값을 나중에 바꾸면 optional Hello `supportsLightEdit: true`(Light 생성이 함께 협상된 경우에만 `hello_ack`의 `lightEditEnabled: true`)로 공유한다. operation kind `set_light`는 같은 `hasLight: true`와 `light` 전체를 싣고, Server는 그 행의 값을 바꾸고 `hierarchy_applied`로 방송한다. Light 값이 없는 행이면 `hierarchy_conflict` 사유 `hierarchy_light_not_shared`, 협상하지 않은 Connection이면 `light_edit_not_negotiated`, Session에 이 capability가 없는 Hierarchy Editor가 있으면 `hierarchy_light_edit_peer_unsupported`로 거부한다. 수신 Editor는 자기 Light가 마지막으로 공유된 값 그대로일 때만 새 값을 적용하고, 아직 보내지 않은 자기 변경이 있으면 그것을 남겨 다음 scan에서 보낸다.

Session 전부터 Scene에 저장된 Light도 같은 방식으로 값을 공유한다. `supportsLightEdit`을 협상한 Editor는 `hierarchy_seed` 행에 그 Light의 `hasLight: true`와 `light`를 싣고(만든 Light처럼 logical id가 아닌 저장 id에만 허용), 협상하지 않은 Connection의 seed에 Light 값이 있으면 `light_edit_not_negotiated`로 거부한다. Light 값을 모르는 이전 Editor의 seed는 같은 Scene이면 Light 값만 다른 같은 Hierarchy로 보고 idempotent로 받는다. 저장된 Light의 값이 이 Session에서 `set_light`로 바뀐 뒤에는 Light 생성·수정 capability가 모두 없는 Hierarchy Editor의 Hello를 `light_edit_upgrade_required`로 닫는다. 그 Editor는 저장된 값을 그대로 둘 것이기 때문이다. 바뀌었다는 표시는 Server의 durable checkpoint에만 남고 Editor에게 보내는 행에는 없다. 깨끗한 상태로 다시 연 Scene은 파일 값이 공유 값보다 오래됐을 수 있으므로 공유 값을 그대로 적용한다.

Camera는 optional Hello `supportsCamera: true`(Hierarchy Sync가 함께 협상된 경우에만 `hello_ack`의 `cameraEnabled: true`) 하나로 생성·값 변경·저장된 Camera를 모두 다룬다. 행과 operation은 `hasCamera: true`와 `camera`(`projection` perspective/orthographic, `fieldOfView` 0 초과 179 이하, `orthographicSize` 0 이상, `nearClipPlane` 0 초과, `nearClipPlane`보다 큰 `farClipPlane`, `clearFlags` skybox/solidColor/depth/nothing, 0~1의 `backgroundColor` r/g/b/a, `depth`, `audioListener`)를 싣는다. Unity의 Camera 메뉴로 만든 Camera는 일반 `create_object`에, 값 변경은 operation kind `set_camera`에, Session 전부터 저장된 Camera는 `hierarchy_seed` 행(저장 id에만 허용)에 싣는다. 협상하지 않은 Connection은 `camera_not_negotiated`, Session에 이 capability가 없는 Hierarchy Editor가 있으면 `hierarchy_camera_peer_unsupported`, Camera 값이 없는 행의 `set_camera`는 `hierarchy_camera_not_shared`로 거부한다. `audioListener`는 새 Camera를 만들 때 Audio Listener를 함께 붙일지만 정하고 이후 변경에는 쓰지 않는다. Session에서 만든 Camera나 값이 바뀐 저장 Camera가 있으면 이 capability가 없는 Hierarchy Editor의 Hello를 `camera_upgrade_required`로 닫는다. 수신 Editor가 값을 적용하는 조건과 깨끗하게 다시 연 Scene의 처리는 Light와 같다.

Renderer가 어떤 Material asset을 쓰는지는 optional Hello `supportsRendererMaterials: true`(Hierarchy Sync가 함께 협상된 경우에만 `hello_ack`의 `rendererMaterialsEnabled: true`)로 공유한다(#1143). `hierarchy_seed` 행과 operation kind `set_materials`는 `hasMaterials: true`와 `materials`를 싣는다. `materials`는 최대 128개 slot의 문자열 배열이고, 각 slot은 `<소문자 32자리 asset GUID>:<0이 아닌 local file id>` 또는 비어 있는 slot을 뜻하는 빈 문자열이다. asset 경로, 이름, 색 같은 Material 내용은 싣지 않는다. 공유 primitive와 배치한 Prefab은 template이나 asset이 첫 Material을 정하므로 행에 값이 없어도 `set_materials`를 받으며, `create_object`에는 실을 수 없다. 협상하지 않은 Connection은 `renderer_materials_not_negotiated`, Session에 이 capability가 없는 Hierarchy Editor가 있으면 `hierarchy_renderer_materials_peer_unsupported`로 거부하고, `set_materials`로 바뀐 행이 생긴 뒤에는 그런 Editor의 Hello를 `renderer_materials_upgrade_required`로 닫는다. Material 때문에만 snapshot 한도를 넘는 seed는 `materials` 없이 받는다. 수신 Editor의 Project에 그 asset이 아직 없으면 자기 Material을 유지하고 되돌려 보내지 않으며, asset이 들어오면 적용한다.

공유 오브젝트에 추가·변경·삭제하는 Component는 종류마다 capability 하나로 공유한다(#1143). Rigidbody는 `supportsRigidbody`/`rigidbodyEnabled`, `hasRigidbody`와 `rigidbody`, operation kind `set_rigidbody`를 쓰고, Audio Source는 `supportsAudioSource`/`audioSourceEnabled`, `hasAudioSource`와 `audioSource`, `set_audio_source`를 쓴다. 값의 `present: true`는 그 Component가 있다는 뜻이고 `server/src/attached-components.mjs`의 필드 전체를 함께 싣는다. `present: false`는 삭제했다는 뜻이며 Server는 나머지 필드를 버린다. 행에 값이 없으면 "없음"이 아니라 "보고되지 않음"이므로, 수신 Editor는 자기 Scene에 이미 있는 Component를 지우지 않고 누군가 바꿀 때 공유한다. seed는 있는 Component만 싣는다. Audio Clip과 Mixer Group은 Material과 같은 `<asset GUID>:<local file id>` 참조로만 싣는다. 만든 오브젝트의 Component는 `create_object`가 아니라 바로 뒤의 operation으로 보낸다. 거부 사유는 Material과 같은 모양으로 `rigidbody_not_negotiated`, `hierarchy_rigidbody_peer_unsupported`, `rigidbody_upgrade_required`와 `audio_source_*`이다. Unity package는 `anyComponentEnabled`인 Session에서 이 둘과 Light, Camera도 아래의 `componentEdits`로 보낸다. 그래야 한 오브젝트의 여러 Audio Source, 직접 그린 거리 곡선, Light와 Camera의 Culling Mask 같은 값까지 빠짐없이 간다. 행에 이미 `rigidbody`, `audioSource`, `light`, `camera`가 있는 오브젝트만 그 필드를 계속 쓴다.

그 밖의 모든 Component(사용자가 만든 스크립트 포함)는 바뀐 Inspector 값과 추가·삭제를 공유한다(#1143). capability는 `supportsAnyComponent`/`anyComponentEnabled`, 필드는 `hasComponentEdits`와 `componentEdits`, operation kind는 `set_component_edits`다. 값은 `[{ type, index, count, whole, values: [{ path, kind, value }] }]`이고, `type`은 `네임스페이스.타입, 어셈블리`, `index`와 `count`는 그 오브젝트에 있는 같은 타입 중 몇 번째인지와 모두 몇 개인지, `path`는 Unity serialized property 경로다. `kind`는 `boolean`, `integer`, `number`, `text`, `reference`, `curve`, `gradient`이며 `value`는 항상 문자열이다. `[SerializeReference]` 필드가 가진 객체는 `<필드 경로>.@type`의 `text`로 나타내며, 값은 `네임스페이스.타입, 어셈블리`, 비었으면 빈 문자열, 다른 필드와 같은 객체이면 `=<그 필드 경로>`이다. `@type`이 오면 그 경로 아래의 이전 값은 모두 버리므로 새 객체의 값을 모두 함께 보낸다. 수신 Editor는 그 필드에 들어갈 수 있는 `[Serializable]` 타입만 만든다. `reference`는 빈 문자열, `asset:<asset GUID>:<local file id>`, `object:<공유 ID>`, `component:<공유 ID>|<index>|<type>`만 받는다. 스크립트 코드나 타입 정의는 보내지 않는다. Server는 행에 있는 값과 경로별로 합치므로 서로 다른 속성을 동시에 고치면 둘 다 남고, 같은 속성은 나중에 도착한 값이 이긴다. 그래서 다른 operation과 달리 오래된 `baseRevision`도 받는다. 다만 목록의 길이(`.Array.size`)를 바꾸는 수정은 그 뒤에 오브젝트가 바뀌었으면 `stale_revision`으로 거부하며, 보낸 Editor는 상대가 더한 원소 뒤에 자기 것을 붙여 다시 보낸다. 배열 크기가 줄면 그 뒤 원소의 값은 버린다. Tilemap에 칠한 칸은 Unity의 내부 번호가 Editor마다 다르므로 serialized property 대신 16×16칸마다 `tiles[<x>,<y>,<z>]` 값 하나로 보낸다. 값은 `<타일>;<타일>;…|<번호>*<개수>,…`이고 타일은 base64로 줄인 asset GUID와 그 칸의 색·변형·flag이며, 빈 문자열은 그 구역이 비었다는 뜻이다. 한도는 행마다 Component 64개와 256 KB, 값마다 16,384자, 경로마다 256자이고, 넘으면 `hierarchy_component_edits_limit`로 거부한다. 수신 Editor는 타입이 없거나 개수가 다르거나 asset이 아직 없는 값을 적용하지 않고 알린 뒤, 프로젝트나 오브젝트가 바뀔 때 다시 시도한다. 거부된 수정은 보낸 사람의 Scene에 그대로 남는다. 누군가 Component를 추가하거나 삭제하면 그 타입의 항목을 `whole: true`로 바꾼다. 그 오브젝트에 있는 같은 타입 전부를 모든 값과 함께 싣고(Unity 내장 Component는 새로 추가했을 때의 기본값과 다른 값만 싣고, 받는 Editor가 나머지를 기본값으로 채운다), 하나도 남지 않으면 `count: 0`, `values: []`인 항목 하나만 싣는다. Server는 그 타입의 이전 항목을 통째로 바꾸고, 그 뒤 개수가 다른 값 수정은 `hierarchy_component_structure_changed`로 거부하며 보낸 Editor는 최신 상태를 적용한 다음 다시 보낸다. 새 오브젝트는 `create_object`로 먼저 만들고 Component는 바로 뒤의 `set_component_edits`로 보낸다. 어느 쪽으로 보낼지는 행만 보고 정한다. 행에 `rigidbody`, `audioSource`, `light`, `camera`가 있으면 그 필드로, 없으면 이 경로로 공유한다. 누군가 행에 있던 Light나 Camera를 삭제하면 `count: 0` 항목으로 보내고, Server는 그 행의 `light`나 `camera`를 함께 지운다. Scene에 저장돼 있던 Box·Sphere·Capsule Collider(Collider 협업이 켜진 Session에서 `component_scene_required`나 `hello_ack`가 알린 그 Scene의 것만)와 공유 primitive의 Collider는 Collider 협업 경로로, 나머지는 이 경로로 공유한다. 이 경로가 켜져 있으면 Editor는 새 Session에서 Collider 협업에 스스로 참여하지 않으므로, Collider는 모든 Scene에서 값 전체와 추가·삭제까지 이 경로로 공유된다. 이미 그 Scene이 정해진 Session에서는 그대로 참여한다.

Session 중 Scene에 놓은 Prefab instance는 optional Hello `supportsPrefabInstanceCreate: true`(RectTransform layout과 Hierarchy Sync가 함께 협상된 경우에만 `hello_ack`의 `prefabInstanceCreateEnabled: true`)로 공유한다(#1143, #600). `create_object`에 instance root의 `prefabAssetGuid`(소문자 hex 32자)와 Unity가 그 instance 안에 만드는 모든 객체 목록 `prefabParts`를 싣는다. `prefabParts`는 부모가 먼저 오고 같은 부모의 자식은 sibling index 순서인 배열이며, 각 항목은 새 logical `objectId`, `name`, `parentObjectId`(root 또는 앞선 항목), `siblingIndex`(같은 부모의 앞선 항목 수), Transform, 선택적 `activeState`, Tag/Layer/Static, RectTransform layout만 가진다. Server는 root 행에 `prefabAssetGuid`, 각 항목 행에 `prefabPart: true`를 저장해 한 revision으로 commit하고 `changedObjects`, snapshot, checkpoint에 싣는다. Prefab 안의 객체는 asset이 위치를 정하므로 그 행의 삭제·부모 변경·순서 변경과 그 안으로의 생성·이동은 `hierarchy_conflict` 사유 `prefab_instance_structure`로 거부한다(이름, 활성 상태, 설정, root의 이동·삭제는 허용). 협상하지 않은 Connection이 보내면 `prefab_instance_create_not_negotiated`, Session에 이 capability가 없는 Hierarchy Editor가 있으면 `hierarchy_prefab_instance_peer_unsupported`, Session에 이렇게 놓은 Prefab이 있으면 capability 없이 Hierarchy Sync를 요청하는 Hello는 `prefab_instance_create_upgrade_required`로 거부한다. 수신 Editor는 아무것도 만들기 전에 자기 Project의 asset이 같은 구조를 만드는지 확인하고, asset이 없거나 구조가 다르면 그 반영을 거부한다. 통과하면 asset을 instantiate하고 각 항목을 부모와 sibling index로 이미 만들어진 객체에 연결한다. 현재 Unity Editor는 `Assets/` 아래 Prefab의 outermost instance 중 root의 위치·이름과 원본 순서를 유지하는 자식 이름 외 override가 없고 다른 Prefab instance 안에 놓이지 않은 것만 이 경로로 공유하고, 나머지는 기존처럼 로컬 Prefab slot으로 남긴다.

송신 Editor가 `supportsPrefabSourceOrder`를 요청하고 Server가 Prefab 배치와 함께 `prefabSourceOrderEnabled`를 승인하면 자식이 있는 배치에만 `prefabSourceOrderHash`가 필수다. 원본 asset의 GameObject를 root부터 자식 순서대로 전위 순회한다. 각 객체의 GUID, 부호 있는 10진 local file ID, 10진 직계 자식 수를 `GUID:fileID:childCount\n` 형식으로 이어 붙인다. 줄마다 끝에 LF를 넣고 UTF-8 바이트의 SHA-256을 소문자 hex 64자로 쓴다. 이름과 인스턴스의 logical ID는 제외한다. Server는 이 값을 재시도 판정과 root 행, snapshot, checkpoint에 보존한다.

수신 Editor는 이 값이 있는 첫 배치와 이미 연결된 root의 재접속에서 로컬 원본과 비교한다. 다르면 첫 인스턴스 생성 또는 연결 전에, 재접속에서는 live row 적용 전에 중단한다. 로컬 변경을 따로 보관하고 같은 버전의 원본으로 복원한 뒤 다시 참가해야 한다. 서명된 Scene 입장만으로 로컬 Prefab의 순서까지 보장되지는 않는다. 이전 송신기나 Server가 만든 값 없는 행에는 기존 구조 검사만 적용되며, 이전 수신기는 새 값을 검사하지 않는다. 이 검사는 원본의 모든 속성이나 개별 인스턴스의 override까지 대조하지 않는다.

일반 Prefab의 개별 자식 localScale 첫 배치는 별도 optional Hello `supportsPrefabChildScale: true`로 요청하고, source-order 및 기존 배치 capability까지 협상한 경우에만 `prefabChildScaleEnabled: true`를 받는다. 해당 편집이 있는 `create_object`만 `prefabChildScaleIds`를 싣는다. 유효한 원본 순서 증명이 필수이며 목록은 `prefabParts` 순서의 중복 없는 비어 있지 않은 logical ID 부분집합이고 RectTransform은 제외된다. Server는 선택된 행만 `prefabChildScale: true`로 표시하고 값과 표시를 fingerprint, 승인·snapshot·checkpoint에 보존한다. 협상하지 않은 송신은 `prefab_child_scale_not_negotiated`, 해당 capability가 없는 현재 Hierarchy Editor가 있으면 `hierarchy_prefab_child_scale_peer_unsupported`로 원자적으로 거부한다. 첫 승인 이후 해당 Session의 구버전 Hierarchy Hello는 `prefab_child_scale_upgrade_required`로 거부한다(마지막 marked instance를 삭제한 이후에도 유지). 이 Session의 realtime checkpoint 부분은 최초 사용 시 version 2가 되고 이후에도 version 2로 저장된다. 미사용 Session은 기존 version 1을 유지한다. 기존 version 1만 지원하는 Coordinator는 version 2를 읽지 못하므로 새 필드를 잃어버린 채 시작하지 않는다. DB 자체의 스키마 버전은 그대로다. 이 Session을 다시 열 때는 지원하는 Coordinator를 사용해야 하며 포맷을 강제로 낮추지 않는다.

별도 optional Hello `supportsPrefabChildActive: true`는 witnessed child-scale 및 Hierarchy active-state capability와 함께 요청하고, Coordinator가 `prefabChildActiveEnabled: true`를 회신한 때에만 일반 Prefab의 단일 비-RectTransform 자식 checkbox 첫 배치를 공유한다. `prefabChildActiveIds`는 원본 순서 증명이 있는 placement의 정확한 logical ID 하나이며 해당 part는 `activeState: "active"` 또는 `"inactive"`를 명시해야 한다 (`activeSelf`, 부모에 의해 비활성화된 상태와 구분). Server는 해당 행에 `prefabChildActive: true`를 보존하고 현재 또는 이후 참가하는 미지원 Hierarchy Editor를 거부한다. 값과 표시는 fingerprint, 승인·snapshot·checkpoint에 보존한다. 첫 사용 시 realtime checkpoint version 3이 되고 모든 marked instance가 삭제된 뒤에도 유지된다. Version 3을 지원하지 않는 Coordinator를 사용해 포맷을 내려가지 않는다. 새 sender는 명시적 단일 원본 자식 속성 override만 허용한다. 다른 지원 변경과 섞였거나 원본 증명이 맞지 않으면 전체 배치를 로컬에 보존한다. 그 후 정상 checkbox 수정은 기존 `set_active_state`를 사용한다. 과거 create 응답은 최신 값을 덮지 않는다.


Editor는 일반 regular Prefab의 원본 Transform과 실제 인스턴스 자식의 정확한 대응, 원본 순서, 유효한 scale과 native `m_LocalScale` 변경 기록을 검사한다. 첫 live 작성에 표시된 자식에만 localScale을 적용하며 위치·회전이나 다른 자식의 scale은 덮어쓰지 않는다. 기존 root의 지원 범위(위치·회전·이름, 검증된 root scale/비활성화/일부 설정)와 자식 이름 변경을 함께 쓸 수 있지만 자식 position/rotation, RectTransform, variant 및 중첩 구조나 임의 Component 변경은 이 확장에서 제외된다. 오래된 동일 배치 receipt는 최신 논리 identity 및 revision이 확인된 경우 무시하고, 확인할 수 없다면 Scene을 보존하여 동기화를 중지한다. source-order 증명은 원본의 ID와 순서를 검증하는 것이지 모든 원본 속성의 동일성을 증명하지 않는다.

Project asset의 값(Material, ScriptableObject, Physics Material, Terrain Layer, Lighting Settings)은 별도 optional Hello `supportsAssetEdits: true`(Presence 필요)에 Coordinator가 `assetEditsEnabled: true`를 회신했을 때만 오간다(#1143). Scene에 속하지 않으므로 Hierarchy revision이나 lock을 쓰지 않고, 속성마다 Coordinator에 마지막으로 도착한 값이 남는다. Client는 바뀐 값만 `asset_edit`(`requestId`, `userId`, `asset` = `"<asset GUID>:<local file id>"`, `assetType` = `"<type>, <assembly>"`, `values[] {path, kind, value}`)로 보내고, Coordinator는 저장한 뒤 보낸 사람을 포함한 모든 capable 연결에 같은 순서로 `asset_edit_applied`를 보낸다. 사용자 Layer의 이름은 `asset` `7eaf0e9e1a9e4a3e8d10000000001143:1`의 `layers.Array.data[<번호>]`로, Rendering Layer의 이름은 `m_RenderingLayers.Array.data[<번호>]`로, Sorting Layer 목록은 같은 `asset`의 `m_SortingLayers`(뒤에서 앞 순서로 한 줄에 `<uniqueID> <이름>`)로 보내며, 두 사람이 동시에 바꾼 목록은 수신 Editor가 합쳐 다시 보낸다. 같은 GUID의 `:3`, `:4`, `:5`는 Physics, Physics 2D, NavMesh의 Project Settings 값이다. `:7`, `:8`, `:9`는 Time, Input Manager, Quality 값이며, 지금 보고 있는 Quality 단계(`m_CurrentQuality`)는 보내지 않는다. `:10`은 Graphics Settings의 기본 Render Pipeline(`m_CustomRenderPipeline`)과 Transparency Sort(`m_TransparencySortMode`, `m_TransparencySortAxis`)이고, 나머지 값은 Unity와 Pipeline이 스스로 쓰므로 보내지 않는다. `:6`의 `m_Scenes`는 Build Settings의 Scene 목록으로, 빌드 순서대로 한 줄에 `<Scene GUID> <켜져 있으면 1, 아니면 0>`이고 Sorting Layer 목록처럼 합친다. 아직 파일이 없는 Editor를 위해 `m_Scenes.places`에 `<Scene GUID> <path>`를 함께 싣는다. 두 목록은 Session에서 처음 바뀔 때 바뀌기 전 목록을 `<path>.before`에 함께 실어, 처음 바꾼 것이 삭제여도 다른 Project에서 같은 줄이 빠진다. `values`는 Component 값과 같은 텍스트 형식이지만 reference는 다른 asset만 가리킬 수 있고, 없어진 속성은 `kind: "gone"`, 빈 `value`로 보낸다. Material의 path는 목록 위치 대신 속성 이름을 쓴다(`float:_Metallic`, `color:_Color.r`, `texture:_MainTex`, `texture:_MainTex.scale.x`, `keywords` 등). Scene의 Environment 설정(Skybox, Ambient, 안개 등)도 같은 메시지로 오가며 `asset`은 `"<Scene GUID>:2"`, `assetType`은 `RenderSettings`다. 구운 조명 데이터(`m_LightingDataAsset`)와 Lighting Settings asset(`m_LightingSettings`)은 `"<Scene GUID>:3"`, `LightmapSettings`로 보내고, 가리키는 파일은 다른 asset처럼 따로 간다. Occlusion Culling을 구울 때의 값과 구운 데이터(`m_OcclusionCullingData`)는 `"<Scene GUID>:1"`, `UnityEngine.Object`다. 사용자 Layer의 이름은 어느 Project에도 없는 고정 reference `7eaf0e9e1a9e4a3e8d10000000001143:1`의 값(`layers.Array.data[<번호>]`, `kind: "text"`)으로 보낸다. 수신 Editor는 비어 있거나 이 Session에서 받은 이름만 바꾸고, 이전 버전의 Editor는 아직 없는 asset으로 보고 아무것도 하지 않는다. 접속하면 `hello_ack` 뒤에 `asset_edits_snapshot`(`assets[]`, `more`)이 바뀐 asset이 없어도 한 번 이상 오고, `more: false`가 마지막이다. asset 하나의 값은 524,288 bytes(메시지 하나에 들어가야 함), Session 전체는 asset 4,096개와 4 MiB까지다. 거부 code는 `asset_edits_not_negotiated`, `invalid_asset_edit`, `asset_edit_identity_mismatch`, `asset_type_changed`, `asset_edits_limit`, `asset_list_outdated`이다. Editor는 받은 값을 메모리의 asset에 쓰고 파일은 사용자가 Project를 저장할 때 기록하며, 아직 없는 asset의 값은 그 asset이 생기면 적용한다. 모두가 가진 `.asset` 파일 안에 새로 넣은 ScriptableObject(Volume Profile의 override, Renderer Feature 등)는 `asset`이 `"<그 파일의 GUID>:<새 local file id>"`인 첫 `asset_edit`의 값 옆에 `m_Script`(`kind: "text"`, 값은 `assetType`과 같음), `m_Name`, `m_ObjectHideFlags`를 실어 알린다. 그 파일은 있고 그 local file id는 없는 Editor는 같은 id로 object를 만든 뒤 값을 쓰고, script나 파일이 아직 없으면 생길 때까지 기다린다. 파일에서 뺀 것은 `m_Script`, `kind: "gone"`으로 보내며, 받은 Editor는 main asset이 아닐 때만 지운다. 두 경우에는 받은 Editor가 그 파일을 바로 저장한다. `asset_edit`의 optional `listSizes[] {path, kind: "integer", value}`(최대 8,192개)는 이 편집이 닿는 배열마다 보낸 사람이 알던 `.Array.size`이다. Coordinator가 가진 크기와 다르면 `asset_list_outdated`로 거절하고 아무것도 저장하지 않는다. Coordinator에 아직 없는 크기는 비교하지 않으며, `listSizes`가 없는 이전 버전의 편집은 그대로 받는다. 거절된 Editor는 먼저 도착한 상대의 배열에 맞춰 다시 보낸다. 한쪽이 배열 끝에 추가만 했으면 그 항목을 상대 배열의 뒤로 옮기고, 둘 다 다른 방식으로 바꿨으면 나중 값이 남는다. 협상하지 않은 연결에는 아무것도 보내지 않고 나머지 협업은 그대로다.

Session 중 새로 만든 asset 파일(`.mat`, `.asset`, `.prefab`, `.physicMaterial`, `.physicsMaterial2D`, `.terrainlayer`, `.lighting`, `.signal`, `.guiskin`, `.brush`, `.scenetemplate`, `.anim`, `.controller`, `.overrideController`, `.mask`, `.playable`, `.mixer`, `.renderTexture`, `.preset`, `.shadervariants`, `.flare`, `.fontsettings`, `.giparams`)과 Scene 파일(`.unity`)은 optional Hello `supportsAssetFiles: true`(`supportsAssetEdits`가 함께 협상된 경우에만 `assetFilesEnabled: true`)로 다른 사람의 Project에도 같은 GUID로 만든다(#1143). `asset_file`은 `asset`(`"<asset GUID>:<main object의 local file id>"`), `path`, `data`(파일 전체의 gzip을 base64로 쓴 것)를 싣는다. Coordinator와 수신 Editor가 각각 다시 검사하며 `path`는 `Assets/` 아래의 위 확장자만, 풀어낸 파일은 1 MiB 이하의 Unity YAML이면서 Material, MonoBehaviour(ScriptableObject), Physics Material, Terrain Layer, Lighting Settings 객체만 허용한다. `.prefab`과 `.anim`부터 `.giparams`까지의 파일은 스크립트(MonoScript)를 뺀 모든 객체를 허용한다. `.unity`도 같지만 `changedFrom`으로 바꿀 수 없다. 새 Scene을 처음 저장한 Editor는 `hierarchy_seed`가 받아들여진 뒤 그 seed를 읽은 파일 그대로를 보내며, 이후의 변경은 그 Scene의 `hierarchy_operation`으로만 간다. 스크립트, Texture, importer가 만드는 asset은 이 메시지로 받지 않는다. 한 GUID의 첫 파일만 남고(`outcome: "added"`, 이미 있으면 `"kept"`), 이후 Material과 ScriptableObject 같은 asset의 값은 `asset_edit`으로 바뀐다. Prefab과 `.anim`부터 `.giparams`까지는 저장한 파일이 바뀌면 `changedFrom`(바꾸기 전 파일의 줄바꿈을 `\n`으로 맞춘 텍스트 SHA-256의 앞 32자리 소문자 hex)과 함께 새 파일 전체를 보낸다. Coordinator가 가진 파일이 그 hash와 같거나 아직 없으면 받아들이고(`"changed"` 또는 `"added"`), 다르면 `asset_file_outdated`로 거절한다. 방송과 snapshot의 `replaces[]`는 이 파일이 대신한 파일들의 hash(최대 32개, 첫 번째는 Project Baseline의 파일)이며, 수신 Editor는 자기 파일이 그중 하나가 아니면 옆에 `(mine)` 사본을 남기고 바꾼다. 같은 GUID의 파일이 `Assets/` 밖에 있거나 확장자가 다르면 쓰지 않는다. Prefab의 구조, 이름, 자리가 바뀌면 바꾼 Editor가 열린 Scene의 인스턴스를 `delete_object`와 `create_object`로 다시 공유한다. 그 Editor가 Scene을 열어 두지 않았으면 수신 Editor가 차례로 기다렸다가 대신한다. 빈 `data`는 파일을 거둬들여(`"removed"`) 나중에 접속하는 사람에게 보내지 않지만, 이미 만든 사람의 파일은 지우지 않는다. 단, 이미 Hierarchy를 공유한 Scene의 원본 파일은 늦게 참여하는 Editor가 저장된 오브젝트 ID를 해석하는 데 필요하므로 거둬들이지 않고 `"kept"`를 응답한다. 로컬 파일 삭제가 공유 Scene 전체의 삭제를 뜻하지는 않는다. 새 Prefab의 인스턴스를 만드는 Editor는 `asset_file_applied`를 받은 뒤에 `create_object`를 보낸다. 접속하면 `hierarchy_snapshot`보다 먼저 `asset_files_snapshot`(`files[]`)이 0번 이상 온다. 수신 Editor는 그 GUID가 이미 있으면 아무것도 쓰지 않고, 같은 경로에 다른 파일이 있으면 새 이름으로 만든다. 메시지에 실린 파일 하나는 49,152 bytes(Scene, Prefab처럼 통째로 바뀌는 파일은 524,288 bytes, 푼 텍스트는 8 MiB), Session 전체는 4,096개와 4 MiB까지다. 거부 code는 `asset_files_not_negotiated`, `invalid_asset_file`, `asset_file_identity_mismatch`, `asset_files_limit`, `asset_file_outdated`이다.

Session 중에 넣거나 바꾼 이미지(`.png`, `.jpg`, `.jpeg`, `.tga`, `.tif`, `.tiff`, `.psd`, `.exr`, `.hdr`, `.bmp`, `.gif`), 소리(`.wav`, `.mp3`, `.ogg`, `.aif`, `.aiff`, `.flac`), 영상(`.mp4`, `.m4v`, `.mov`, `.webm`, `.avi`), 모델(`.fbx`, `.obj`와 그 색을 적은 `.mtl`, `.dae`, glTFast 패키지가 읽는 `.glb`), Sprite Atlas(`.spriteatlasv2`, `.spriteatlas`), 폰트(`.ttf`, `.otf`), 텍스트(`.txt`, `.json`, `.xml`, `.yaml`, `.csv`, `.md`, `.html`, `.htm`, `.bytes`), shader(`.shader`, `.hlsl`, `.cginc`, `.compute`, `.shadergraph`, `.shadersubgraph`), UI Toolkit의 `.uxml`·`.uss`·`.tss`, Unity 6.3부터 직접 읽는 `.svg`, VFX Graph(`.vfx`), 2D 패키지가 읽는 `.aseprite`·`.ase`·`.psb`, `.inputactions`와 저장한 Terrain·NavMesh·Mesh·텍스처·구운 조명·구운 Occlusion Culling 데이터와 `asset_file`에 넣기에는 큰 새 ScriptableObject(`.asset`)는 optional Hello `supportsAssetMedia: true`(`supportsAssetFiles`가 함께 협상된 경우에만 `assetMediaEnabled: true`, `maxAssetMediaFileBytes`, `maxAssetMediaChunkBytes`)로 다른 사람의 Project에도 같은 자리에 같은 GUID와 import 설정으로 만든다(#1143). 공유 상태와 checkpoint에는 `asset`(GUID), `path`, `sha256`, `size`, `meta`(`.meta` 파일 전체의 gzip을 base64로 쓴 것)만 남고, 내용은 checkpoint와 snapshot에 싣지 않는다.

- `asset_media`는 위 값과, 바꾼 파일이면 `changedFrom`(바꾸기 전 버전의 hash)을 싣는다. 버전의 hash는 `sha256 + "\n" + 줄바꿈을 \n으로 맞춘 .meta 텍스트`의 SHA-256 앞 32자리 소문자 hex이므로, import 설정만 바꿔도 새 버전이다. 빈 `sha256`은 파일을 거둬들인다(`"removed"`). 이때 `changedFrom`을 실으면 그 버전일 때만 거둬들이고, 그사이 팀원이 바꿨으면 `asset_media_outdated`로 답한다. `asset_file`의 빈 `data`도 `.prefab`처럼 통째로 바뀌는 파일이면 같은 규칙으로 `asset_file_outdated`를 답한다. 이미 만든 사람의 파일은 지우지 않는다.
- Coordinator에 그 내용이 없으면 `asset_media_wanted`(`requestId`, `sha256`, `offset`)로 다음 자리를 묻고, Editor는 `asset_media_chunk`(`requestId`, `sha256`, `offset`, base64 `data`) 하나로 답한다. 모두 도착해 SHA-256이 맞으면 `asset_media_applied`(`outcome`: `"added"`, `"changed"`, `"kept"`)를 방송한다. 받은 Editor는 `asset_media_get`(`requestId`, `sha256`, `offset`, `length`)으로 한 번에 한 조각씩 받아 간다. 어느 쪽이든 답이 와야 다음 조각을 보내므로 이동과 다른 편집이 그 사이에 오간다. Editor는 왕복 시간에 맞춰 조각을 16 KiB부터 `maxAssetMediaChunkBytes`(기본 512 KiB)까지 조절한다.
- 연결이 끊기면 Coordinator는 받은 부분을 2분 동안 두고, 같은 `asset_media`가 다시 오면 이어서 묻는다. 받던 Editor는 `Library/TeamForge/Media`에 있는 부분부터 이어 받고, 다 받은 뒤 SHA-256을 확인하고 쓴다. Coordinator가 다시 시작하면 받던 파일은 처음부터 다시 받는다.
- 처음 온 버전이 남는다. 같은 버전에서 만든 다음 것은 내용을 보내는 중이라도 `asset_media_outdated`로 거절한다. `replaces[]`와 `(mine)` 사본, 같은 경로에 다른 파일이 있을 때의 새 이름, `Assets/` 밖이나 다른 확장자를 거절하는 규칙은 `asset_file`과 같다. `(mine)` 사본은 만든 사람의 Project에만 있다가, 그 사람이 고치거나 이름을 바꾸면 새 asset으로 보낸다. 수신 Editor는 링크를 지나는 폴더에는 쓰지 않는다.
- 접속하면 `asset_files_snapshot`과 `hierarchy_snapshot`보다 먼저 `asset_media_snapshot`(`files[]`)이 0번 이상 온다. 아직 받지 못한 모델이나 그 모델이 든 Prefab의 인스턴스를 싣는 Hierarchy 메시지는 수신 Editor가 그 파일을 import할 때까지 순서대로 미루고, 다른 오브젝트의 이동은 그대로 적용한다. 미루는 동안 보내는 편집의 `baseRevision`은 미룬 첫 변경의 바로 앞 Revision을 넘지 않으므로, 아직 보지 못한 변경을 덮어쓰지 않는다. Play Mode, 컴파일, 드래그 중에는 import하지 않는다.
- `path`는 `asset_file`의 규칙에 더해 Unicode NFC여야 하고 Project Baseline이 싣지 않는 `secrets`, `node_modules` 폴더 아래이거나 `credentials.*`, `*server-token*` 같은 이름일 수 없다. 파일의 첫 부분은 확장자의 종류에 맞아야 한다(이미지끼리, 소리끼리는 서로 달라도 된다). `.asset`은 이런 데이터로 시작하는 Unity 텍스트이거나 Unity 버전이 적힌 binary 파일이어야 한다. 큰 ScriptableObject는 처음 한 번만 보내고, 이미 있는 것은 바꾸지 않는다. 그 뒤의 값은 `asset_edit`로 간다. `.meta`는 그 GUID와 Unity의 기본 importer(`TextureImporter`, `AudioImporter`, `ModelImporter`, `TrueTypeFontImporter`, `NativeFormatImporter`, `TextScriptImporter`, `ShaderImporter`, `ShaderIncludeImporter`, `ComputeShaderImporter`) 하나만 담은 1 MiB 이하의 텍스트여야 한다. `.shadergraph`, `.shadersubgraph`, `.uxml`, `.uss`, `.inputactions`는 `ScriptedImporter`이며 `script:`가 Unity 패키지의 그 importer여야 하고, `.inputactions`가 C# 스크립트를 쓰는 설정(`generateWrapperCode: 1`)이면 쓰는 자리(`wrapperCodePath`)가 비었거나 `Assets/` 안의 `.cs`여야 하고, 아래의 스크립트와 똑같이 사용자가 받기를 눌러야 들어간다. `Assets/StreamingAssets/` 아래의 파일은 모두 `DefaultImporter`이다.
- 내용은 Session마다 SHA-256 이름으로 한 번만 둔다. 메모리 Session은 메모리에, durable Session은 데이터베이스 옆 `<데이터베이스 파일 이름>.media` 폴더에(Host가 관리하는 `generations/<descriptor hash>`의 데이터베이스이면 `generations` 옆 `media/<descriptor hash>` 폴더에) 두고, 다시 시작한 뒤 처음 읽을 때 SHA-256을 확인하며, 아무 파일도 가리키지 않으면 checkpoint를 쓴 뒤 지운다. 내용이 없거나 상했으면 `asset_media_unavailable`로 답하고, 같은 파일을 가진 사람이 다시 보낼 수 있다.
- C# 스크립트(`.cs`)와 `.asmdef`, `.asmref`는 optional Hello `supportsAssetScripts: true`에 `assetScriptsEnabled: true`를 받은 연결끼리만 같은 메시지로 오간다. 받은 컴퓨터에서 실행되는 파일이므로 수신 Editor는 사용자가 TeamForge 창에서 받기를 누른 버전만 `asset_media_get`으로 받고, 그 전에는 내용을 내려받지도 쓰지도 않는다. 그 뒤에 바뀐 버전은 다시 묻는다. 받은 것은 모두 모아 한 번에 import하며, 파일 이름이 바뀌었으면 자기 폴더 안에서 이름을 함께 바꾼다. 새 스크립트의 자리에 다른 파일이 있으면 번호를 붙이지 않고, 그 자리가 빌 때까지 받을 수 없다고 알린다. 여기서도 바꾼 파일이면 둘이 함께 시작한 버전과 견주어 서로 다른 줄에 한 일을 합친 뒤 다음 버전으로 보낸다(다른 글 파일도 같다). 같은 줄을 바꿨거나 견줄 버전이 없으면 내 것을 컴파일되지 않는 `(mine).txt` 사본으로 남긴다. Coordinator는 보낸 연결의 `userName`을 `by`로 적어 방송과 snapshot에 싣고, 협상하지 않은 연결에는 스크립트를 보내지 않으며 그런 연결이 보내면 `asset_scripts_not_negotiated`로 거절한다. 보내는 Editor는 Project가 컴파일될 때만 보낸다. `.meta`는 `MonoImporter`, `AssemblyDefinitionImporter`, `AssemblyDefinitionReferenceImporter` 중 그 확장자의 것이거나 importer가 없는 두 줄이어야 한다. `asset_moves`로는 옮기지 않으며, `.dll`은 공유하지 않는다.
- 거부 code는 `asset_media_not_negotiated`, `invalid_asset_media`, `asset_media_identity_mismatch`, `asset_media_too_large`, `asset_media_limit`, `asset_media_disk_full`, `asset_media_outdated`, `asset_media_not_wanted`, `asset_media_unavailable`이다.

Project 창에서 이름을 바꾸거나 옮긴 asset은 optional Hello `supportsAssetMoves: true`(`supportsAssetFiles`가 함께 협상된 경우에만 `assetMovesEnabled: true`)로 다른 사람의 Project에서도 같은 자리로 옮긴다(#1143). `asset_moves`(`requestId`, `userId`, `moves[] {asset, path}`)는 서로 다른 asset 1~50개의 GUID와 새 경로를 싣고, Coordinator는 저장한 뒤 보낸 사람을 포함한 모든 capable 연결에 같은 순서로 `asset_moves_applied`(`connectionId`, `moves[]`, `outcome: "moved"`)를 보낸다. 모두 이미 그 자리이면 보낸 사람에게만 `"kept"`로 답한다. asset마다 마지막에 도착한 자리가 남으며, `asset_file`과 `asset_media`가 싣는 `path`보다 우선한다. 빈 `path`는 옮긴 기록을 지운다. 새 자리를 공유할 수 없게 된 asset(예: `.dll`이 든 폴더와 함께 옮긴 것)에 쓰고, 다른 사람의 파일은 그대로 둔다. 접속하면 다른 asset snapshot보다 먼저 `asset_moves_snapshot`(`moves[]`)이 0번 이상 온다. `path`는 `asset_file`의 규칙에 더해 Unicode NFC여야 하고 `secrets`, `node_modules` 폴더 아래일 수 없으며, 위의 asset·media 파일이거나 `.txt`, `.json`, `.shadergraph`, `.spriteatlas`, `.blend`, `.mp4` 같은 데이터 파일이어야 한다. Scene도 옮긴다. Project Baseline이 적은 Scene 경로보다 이 자리가 우선하고, 다시 접속하는 Guest는 그 Scene을 GUID로 찾는다. 스크립트의 이동은 `assetScriptsEnabled`인 연결만 보내고 받으며, 한 `asset_moves`에 다른 파일과 섞지 않는다. 받은 Editor는 저절로 옮기지 않고 목록에 보여 준 뒤 사용자가 받으면 옮긴다. 보내는 Editor는 자기 Project가 컴파일된 뒤에 보낸다. 수신 Editor는 다시 검사하고, 확장자가 다르거나 `Assets/` 밖이거나 링크를 지나는 자리이면 옮기지 않는다. 그 자리에 다른 파일이 있으면 번호를 붙인 이름으로 옮기고 다시 알리지 않는다. 비게 된 폴더는 지운다. Session 전체는 4,096개와 1 MiB까지다. 거부 code는 `asset_moves_not_negotiated`, `invalid_asset_moves`, `asset_moves_identity_mismatch`, `asset_moves_limit`이다.

Project 창에서 지운 asset은 optional Hello `supportsAssetDeletes: true`(`supportsAssetFiles`가 함께 협상된 경우에만 `assetDeletesEnabled: true`)로 알리기만 한다(#1143). 다른 사람의 파일은 저절로 지우지 않는다. `asset_deletes`(`requestId`, `userId`, `deletes[] {asset, path}`)는 서로 다른 asset 1~50개의 GUID와 지울 때의 경로를 싣는다. Coordinator는 저장한 뒤 보낸 사람을 포함한 모든 capable 연결에 `asset_deletes_applied`(`connectionId`, 실제로 바뀐 `deletes[] {asset, path, by}`, `outcome: "deleted"`)를 보내고, `by`에는 보낸 연결의 이름을 직접 적는다. 바뀐 것이 없으면 보낸 사람에게만 `kept`로 답한다. 빈 `path`는 그 파일이 돌아왔다는 뜻이며, 누가 같은 GUID의 파일을 다시 공유해도 목록에서 빠진다. 늦게 들어온 사람은 파일보다 먼저 `asset_deletes_snapshot`을 받는다. 경로는 `asset_moves`의 규칙을 따르며, Session마다 4,096개와 1.5 MB까지다. 받은 Editor는 아직 가지고 있는 파일만 TeamForge 창에 보여 주고, 사용자가 휴지통으로 보내거나 그대로 둔다. 거부 code는 `asset_deletes_not_negotiated`, `invalid_asset_deletes`, `asset_deletes_identity_mismatch`, `asset_deletes_limit`이다.

Session 중에 설치·변경·제거한 Unity 패키지도 optional Hello `supportsAssetPackages: true`(`supportsAssetFiles`가 함께 협상된 경우에만 `assetPackagesEnabled: true`)로 알리기만 한다(#1143). `asset_packages`(`requestId`, `userId`, `packages[] {name, version}`)는 서로 다른 패키지 1~50개의 이름과 레지스트리 버전을 싣고, 빈 `version`은 제거했다는 뜻이다. 주소·파일 경로·git은 이름이나 버전으로 받지 않는다. Coordinator는 저장한 뒤 보낸 사람을 포함한 모든 capable 연결에 `asset_packages_applied`(`connectionId`, 실제로 바뀐 `packages[] {name, version, by}`, `outcome: "changed"`)를 보내고, `by`에는 보낸 연결의 이름을 직접 적는다. 바뀐 것이 없으면 보낸 사람에게만 `kept`로 답한다. 늦게 들어온 사람은 `asset_packages_snapshot`을 받는다. Session마다 256개까지다. 받은 Editor는 자기 Project와 다른 것만 TeamForge 창에 보여 주고, 사용자가 눌러야 Unity Package Manager가 자기 Project의 레지스트리에서 설치한다. 거부 code는 `asset_packages_not_negotiated`, `invalid_asset_packages`, `asset_packages_identity_mismatch`, `asset_packages_limit`이다.

별도 optional Hello `supportsPrefabOverrides: true`(child-activation capability 필요)에 Coordinator가 `prefabOverridesEnabled: true`를 회신하면 여러 가지가 바뀐 인스턴스와 안쪽 오브젝트의 삭제를 공유한다. 그런 `create_object`는 `prefabOverrides: true`를 싣고, 모든 part의 행이 그 인스턴스의 값(이름·pose·Active·설정)이다. 원본에 있지만 이 인스턴스에 없는 오브젝트는 `prefabRemoved`에 원본에서의 자리(`"1/0"`처럼 root부터의 child index)로 적고, 이때 `prefabSourceOrderHash`가 필수다. 함께 사라진 자식은 다시 적지 않는다. 배치된 인스턴스의 part를 `delete_object`하면 Server가 root 행의 `prefabRemoved`에 원본 기준 자리를 더하고 root 행도 `changedObjects`에 싣는다. Scene에 저장돼 있던 인스턴스의 안쪽 삭제는 Server가 구분할 수 없으므로 Editor가 `delete_object`에 `prefabOverrides: true`를 싣는다. 협상하지 않은 송신은 `prefab_overrides_not_negotiated`, 지원하지 않는 Hierarchy Editor가 있으면 `hierarchy_prefab_overrides_peer_unsupported`로 거부한다. 첫 사용 이후 realtime checkpoint는 version 4이고, 지원하지 않는 Hierarchy Hello는 `prefab_overrides_upgrade_required`로 거부한다. Component의 값·추가·제거는 배치 뒤에 기존 Component operation으로 따라간다. 인스턴스 안에 넣은 오브젝트는 `prefabPart`가 아닌 보통 행이며, 인스턴스가 공유된 뒤 `create_object`나 `reparent_object`로 따라간다. part 사이에도 들어갈 수 있으므로 part의 `siblingIndex`는 연속이 아닐 수 있고, 원본에서의 자리는 `prefabPart` 형제들 사이의 순서로 센다. part나 배치된 root를 부모로 하는 생성·이동에도 같은 capability 검사가 적용된다.

오브젝트가 많은 부모에서 하나를 만들거나 지우거나 옮기면 뒤의 형제가 모두 한 자리씩 밀린다. optional Hello `supportsSiblingShifts: true`를 보낸 연결은 자리와 `hierarchyRevision`만 바뀐 형제가 8개 이상이면 그 행들을 `changedObjects`로 받지 않고 `siblingShifts[] {parentObjectId, first, count, by}`로 받는다(#1143). 이 operation 전에 그 부모 아래 `first`번째 자리부터 이어지던 형제 `count`개가 `by`만큼 옮겨졌고 `hierarchyRevision`이 `serverRevision`이 되었다는 뜻이다. 모든 shift는 operation 전의 자리를 기준으로 하고, 편집한 오브젝트 자신은 언제나 행으로 온다. 가진 행의 수가 `count`와 다르면 Client는 이 메시지를 적용하지 않고 다시 접속해 snapshot을 받는다. capability가 없는 연결과 `replayed` 응답은 전처럼 모든 행을 받는다.

Hierarchy operation은 편집이 의존하는 상태가 `baseRevision` 뒤에 바뀌었으면 `stale_revision`으로 거부된다(#1143). 이름·Active·설정·Component 값은 대상 오브젝트의 행, 생성·부모·순서 변경은 여기에 더해 오브젝트가 들어가거나 나오는 부모의 자식 목록, 삭제는 지워지는 오브젝트들의 자식 목록, 부모 변경은 대상의 Transform까지 본다. 다른 부모 아래에서 일어난 생성이나 삭제는 거부 이유가 아니므로, 한 사람이 오브젝트를 많이 붙여넣는 동안에도 다른 사람은 계속 만들고 옮길 수 있다. 새 부모가 그사이 지워졌거나 대상 아래로 옮겨졌으면 `stale_revision`이다. 다른 오브젝트의 이동이나 값 변경은 Revision을 올려도 거부 이유가 아니다. 공유 Primitive의 생성·삭제도 같은 규칙이며, 삭제는 대상과 그 자식의 Collider가 `baseRevision` 뒤에 바뀌었어도 `stale_revision`으로 거부된다. `delete_object`에 현재 `componentEpoch`를 실으면 공유 Collider가 있는 오브젝트를 그 Collider와 함께 지운다. 기본 도형인지는 상관없고, 다른 삭제처럼 자기 Lock은 필요 없으며 다른 사람의 Lock은 `subtree_locked_by_other_user`로 막는다. `componentEpoch`가 없으면 `component_structure_sync_required`로 거부된다. 삭제된 `objectId`는 다시 쓰이지 않으므로, 삭제를 Undo한 Editor는 그 오브젝트를 새 `objectId`로 다시 생성한다. 검토 후 재제출(`expectedHierarchyRevision`)은 여전히 **정확한** `baseRevision == serverRevision`을 요구한다. Editor는 `stale_revision`을 받으면 먼저 도착한 변경을 적용한 뒤 남아 있는 자신의 편집을 새 Revision으로 다시 보낸다. 새 Scene의 `hierarchy_seed`도 뒤처진 `baseRevision`을 허용한다. `hierarchy_applied.baseRevision`은 보낸 쪽 값이 아니라 실제로 적용된 직전 Revision이다. 승인되면 Session Revision을 1 증가시키고 `hierarchy_applied`를 Hierarchy-capable Client에 방송한다. 응답에는 `changedObjects`, `deletedObjectIds`, 새 `serverRevision`이 포함된다.

구조 충돌/안전 거부는 `hierarchy_conflict` 또는 공통 `error`로 fail closed한다. 주요 사유는 stale revision, missing parent, parent cycle, reused/deleted logical ID, unseeded Scene, 다른 Connection이 가진 target/parent/subtree lock, object/snapshot safety limit이다.

Sibling order는 Server에서 deterministic canonical index로 재번호화한다. Delete는 authoritative subtree를 함께 제거하고 Tombstone을 남기며 해당 identity의 retained Transform/Lock과 stale Presence selection을 정리한다. Tombstone된 identity는 같은 Session에서 다시 Create할 수 없다.

## Phase 4 Older-client Authority Guard

Scene이 Phase 4 hierarchy seed를 받아 authoritative `sceneIds`에 들어간 뒤, Hierarchy capability가 없는 Phase 2 Client의 해당 Scene Transform/Lock authority request는 거부된다. 이는 older Client가 이해하지 못하는 create/delete/reparent 상태 위에 stale Transform을 쓰는 것을 막기 위한 호환성 경계다. Presence/RTT 등 협상된 구버전 기능은 계속 동작한다.

## Error

```json
{
  "type": "error",
  "protocolVersion": 1,
  "requestId": "optional-correlated-id",
  "code": "presence_identity_mismatch",
  "message": "Presence updates can only modify the identity negotiated by this connection."
}
```

주요 Phase 4 오류에는 `invalid_hierarchy_seed`, `invalid_hierarchy_operation`, `hierarchy_identity_mismatch`, `hierarchy_sync_not_negotiated`, `hierarchy_sync_required`, `hierarchy_object_deleted`, `hierarchy_object_missing`이 있다.

주요 Presence 오류는 `invalid_presence`, `presence_not_negotiated`, `presence_identity_mismatch`, `presence_not_registered`, `session_superseded`다. Phase 2 오류는 `invalid_lock_request`, `lock_identity_mismatch`, `lock_not_owned`, `invalid_transform`, `transform_identity_mismatch`, `lock_required`, `revision_ahead`, `operation_id_conflict`, `connection_lock_limit`, `session_lock_limit`, `session_object_limit`, `snapshot_size_limit`, `snapshot_too_large`, `invalid_realtime_batch`, `realtime_batch_not_negotiated`다.

## 제한과 향후 호환

- Server 최대 **송신** 메시지 크기 기본값: 1,048,576 bytes(`TEAMFORGE_MAX_MESSAGE_BYTES`), 설정 가능하지만 Unity 수신 상한 1 MiB를 넘을 수 없다.
- Server 최대 **수신** 메시지 크기 기본값: `maxMessageBytes`와 같고(`TEAMFORGE_MAX_INBOUND_MESSAGE_BYTES`), 최대 16 MiB까지 따로 올릴 수 있다. Editor가 한 번에 보내는 큰 Scene Seed를 받기 위한 값이며 Unity 수신 상한과는 무관하다(#658).
- Unity Client 최대 수신 안전 한도: 1 MiB. 이 한도를 넘는 메시지는 Transport가 수신 바이트 수와 함께 Fault를 낸다.
- Server Transform Snapshot 기본 상한: 900 KiB(`TEAMFORGE_MAX_SNAPSHOT_BYTES`)
- Server Hierarchy 기본 상한: 16,384 objects, 16,384 tombstones, 한 메시지 1 MiB snapshot(`TEAMFORGE_MAX_HIERARCHY_SNAPSHOT_BYTES`), 조각 전송을 협상한 Session은 16 MiB(`TEAMFORGE_MAX_HIERARCHY_ASSEMBLED_BYTES`), depth 256, name 128 characters
- Snapshot 예산과 `maxMessageBytes`는 같은 WebSocket 메시지 한 건을 재는 값이므로, 실제 적용되는 상한은 둘 중 작은 값이다. 예산이 더 큰 설정은 거부되지 않고 기동 시 경고하며, 그 Operation은 작은 상한으로 거부된다(#658).
- Hello에는 선택 필드 `maxReceivedMessageBytes`(1024~16,777,216)를 실을 수 있다. 서버는 이 연결로 보내는 한 건의 메시지를 `min(maxMessageBytes, 선언값)`으로 제한하고, 넘는 메시지는 보내지 않고 `outbound_message_budget_exceeded` 오류 뒤 1009로 닫는다. 선언이 없으면 Unity Editor 상한 1 MiB를 적용한다. Hello Ack은 `maxInboundMessageBytes`, `maxOutboundMessageBytes`, `maxHierarchySnapshotBytes`, `maxSnapshotBytes`(모두 실제 적용값)를 함께 알린다.
- Server 연결별 메시지 빈도 기본값: 초당 60개, 설정 가능
- Session 최신 Transform 16,384개, Connection Lock 128개(`TEAMFORGE_MAX_LOCKS_PER_CONNECTION`), Session Lock 512개가 기본 상한이다. 여러 오브젝트 선택을 위해 Connection Lock 기본값이 8개에서 64개로, 다시 128개로 올랐다(#1143). 128개 선택의 잡기·이동·놓기 한 주기는 1초 안에 빈도 단위 60개 중 33개를 쓴다.
- 이미지·소리·모델·폰트 파일 하나는 64 MiB(`TEAMFORGE_MAX_ASSET_MEDIA_FILE_BYTES`, 0이면 끔), Session 전체는 512 MiB(`TEAMFORGE_MAX_ASSET_MEDIA_SESSION_BYTES`)와 4,096개, 그 상태(`.meta` 포함)는 2 MiB까지다(#1143). Session을 디스크에 저장하는 Host에서는 두 변수를 정하지 않으면 파일 하나 256 MiB, Session 전체 4 GiB까지이고, 디스크에 1 GiB가 남지 않게 되는 파일은 `asset_media_disk_full`로 거부한다. 보내는 중인 파일도 Session 전체에 센다. 메모리 Session은 이만큼 메모리를 쓸 수 있다.
- 느린 Client의 Server 발신 Buffer가 기본 1 MiB를 넘으면 해당 연결을 종료한다.
- Presence, Phase 2 Transform/Lock, Phase 4 Hierarchy/Tombstone Snapshot은 메모리 전용이다. Server restart recovery는 Phase 5 범위다.
- 알 수 없는 Server 메시지는 경고 후 무시한다.
- Scene Operation을 추가할 때 `type`을 늘리고, 호환 불가능한 Envelope 변경에만 `protocolVersion`을 올린다.
- 신뢰할 수 없는 타입 이름이나 임의 CLR 타입을 역직렬화하지 않는다.
