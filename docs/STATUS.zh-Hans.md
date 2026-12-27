# TeamForge 当前状态

**[v0.5.1-prealpha-wp5.1-r12](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r12) · 2026-12-26 UTC** — 这是 Windows 测试预发行版，尚未在两台真实 Windows 电脑上完成协作验证。 **FIELD BLOCKED**. [Exact Release Validation](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51951473831)

**2026-12-27 UTC 源码更新（未包含在 r12 内）：** 后续合并扩大了明确接受后的脚本移动、资源包提议与已安装包通知，以及合适的视频、Sprite Atlas 和 .dae 模型共享。部分项目设置（构建 Scene、输入、质量、时间、渲染管线和排序）、Prefab 覆盖的应用与还原、子资源和长列表也扩大了支持范围。最近两项改动通过两个 Unity 6.3 LTS 及实验 Editor 的自动化检查。这不代表所有资源或工具兼容、实时视频播放、自动安装包、新 ZIP 或两台实体 PC 验证。 **FIELD BLOCKED**. [#1632](https://github.com/Eun-si123/teamforge-unity-collab/pull/1632) [#1633](https://github.com/Eun-si123/teamforge-unity-collab/pull/1633) [#1634](https://github.com/Eun-si123/teamforge-unity-collab/pull/1634) [#1640](https://github.com/Eun-si123/teamforge-unity-collab/pull/1640) [#1641](https://github.com/Eun-si123/teamforge-unity-collab/pull/1641) · [#1640 CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/52071309096) · [#1641 CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/52076774718)

**2026-12-26 UTC 源码更新（未包含在 r12 中）：** [#1626](https://github.com/Eun-si123/teamforge-unity-collab/pull/1626) 减少独立同级对象组并行编辑时不必要的 Hierarchy 修订冲突，真正的冲突仍需协调。[#1629](https://github.com/Eun-si123/teamforge-unity-collab/pull/1629) 添加实时脚本共享提议：接收者可以预览代码并明确接受所提议的确切版本；新版本需重新确认。协商支持的连接可共享脚本和程序集定义；DLL、包、删除和仅移动脚本不属于此实时功能。[决策与限制](decisions/live-scripts.md)。实际测试的合并树与各自 main 合并提交一致。[#1626 Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51956289791) 与 [#1629 Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51976333750) 的六项实时与锁定 Editor 检查均通过；后者的三个 EditMode 结果确认脚本提议、接受和重新编译前后的编辑合并用例在两个 Unity 6.3 LTS 及实验 Editor 均通过。这是源码和自动化证据，而非新 ZIP 或两台实体 PC 的验证。发布仍为 **FIELD BLOCKED**。

> 历史记录（r11 及更早版本） ↓

**2026-12-25 UTC:** 源码更新（不是新发行版）：#1615 已合并，本地删除但仍在共享 Hierarchy 中的 Scene 源文件可供后续加入者获取。 #1569 保留加入后创建并保存的对象在私有 Play Mode 期间收到的队友编辑，退出后应用到正确对象。 并非新安装包或两台实体 PC 的验证。详情及限制见 [STATUS](STATUS.md)。FIELD BLOCKED。

**2026-12-25 UTC 源码检查点（不是新发行版）：** M5 恢复与版本切换实现、Guest 交接 ([#1563](https://github.com/Eun-si123/teamforge-unity-collab/pull/1563)、[#1566](https://github.com/Eun-si123/teamforge-unity-collab/pull/1566)) 已合入 main，相关 Unity 和 Windows 源码 CI 通过。原生 Prefab 放置、Component 增删及 Prefab 实例内部改动也已有合并实现。任意组件与资源兼容性、两台实体 PC 上的完整 Unity 切换仍未验证。下方旧日期为历史检查点；r11 未改变，发布仍为 **FIELD BLOCKED**。最新证据见 [STATUS.md](STATUS.md)。

2026-12-25 后续更新：#1598 和 #1602 已合入 main。协商支持该功能的连接可共享受支持的 Material/设置资源值、Scene Environment、Unity YAML 资源的创建，以及 Prefab/动画相关文件保存后的变更。编码后的资源文件消息仍限 49,152 字节；较大或不受支持的文件需等待 Project Baseline。三个实时 Editor CI 均通过七项指定测试（21/21）。这不代表任意资源、实际脚本重新编译、新 ZIP 或两台实体 PC 的验证。 [#1598](https://github.com/Eun-si123/teamforge-unity-collab/pull/1598) · [#1602](https://github.com/Eun-si123/teamforge-unity-collab/pull/1602) · [CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51773504411).

[#1607](https://github.com/Eun-si123/teamforge-unity-collab/pull/1607) 已合并到 main。扩展了受支持媒体的共享、符合条件的资源移动和重命名、常规 Hierarchy 编辑以及 Play Mode 或编译后的重新连接。同时重命名或移动可能丢失其中一方的编辑。[main 的 Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51793479092) 8/8 通过。限制及待验证事项参见[英文 STATUS](STATUS.md)；并非新发布包或两台物理 PC 验证。

随后 [#1608](https://github.com/Eun-si123/teamforge-unity-collab/pull/1608) 合并，扩展了符合条件的新建 Scene 首次保存共享、Tilemap 绘制、Scene 切换及重新连接。[PR 的 Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51807214393) 8/8 通过。大小限制和本地删除 Scene 时尚未合并的修复见[英文 STATUS](STATUS.md)。并非新发布包或两台物理 PC 验证。

2026-12-25 UTC 源码更新：以下 PR 已合并，main 的 Unity CI 八项全部通过。扩展了 Tilemap、Play Mode 后重新连接、删除共享组时保留剩余对象，以及保存时共享受支持的 Unity 数据资源。不代表新安装包或两台实体 PC 的验证。参见 [STATUS](STATUS.md)。 [#1609](https://github.com/Eun-si123/teamforge-unity-collab/pull/1609) · [#1610](https://github.com/Eun-si123/teamforge-unity-collab/pull/1610) · [Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51829849791)

**历史记录（r11 及更早版本）:** **发布前的实地验证：** r11 ZIP 已通过自动验证，只能验证该版本内的 M1–M4。它不包含之后的源码修复或新的 [Test Lab 编辑对比](TEST_LAB.md#compare-selected-edits-between-editors)。如需一次完成包含编辑对比的实地验证，请待包含该功能且通过 ZIP 核验的新 Windows 候选版本发布后，在两台电脑上使用同一版本。核对两端 ZIP 的 SHA-256，并按[实地检查清单](TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate)实际检查常规编辑、保存后重新打开、重新连接、Coordinator 重启及保留原有 Active 副本。不要合并不同候选版本的观察结果。发布仍处于 **FIELD BLOCKED**。

**2026-12-11 后续源码检查点（不是发布版本）:** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) 仍处于开放状态。当前源码与测试证据涵盖以下不同的工作流程：

| 常规 Unity 操作 | 当前支持范围 | 已验证范围 |
| --- | --- | --- |
| 编辑已有且已保存的 Prefab 实例 | 可共享重命名、激活复选框及 Tag/Layer/Static，并将其记录为属性覆盖。无需解包即可更改父级、重新排序或删除的，只有最外层根对象。不包括使用 Unity 原生操作创建新实例、在 Prefab Mode 中编辑，或在 Editor 崩溃后恢复正在进行的实例编辑。 | [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) 在三个 Unity 版本中的 EditMode 测试覆盖了重命名及覆盖记录、拒绝更改内部对象的层级位置，以及补同步时先收到子对象或先收到根对象两种删除顺序。 |
| 删除共享且已保存的 Prefab 根对象，而 Guest 已在本地添加子对象 | 实时应用及补同步时，TeamForge 都会在本地新增的子 GameObject 被一并删除之前拒绝删除。被阻止的操作不会自动重试，也不会保护所有未发布的 Component 或属性编辑。 | [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) 在三个 Unity 版本中的 EditMode 测试覆盖了未启用 Primitive Template Sync 的两条路径，以及移除本地新增对象后的重试。 |
| 共享大型 Hierarchy 或供稍后加入者使用的移动状态快照 | 协商支持分片传输的 Editor 可发送 Hierarchy 的初始数据，并接收大小超出单条消息的 Hierarchy 或 Transform 快照，且须满足各自的记录数与字节数限制。兼容性和 Collider 的参与条件另行适用，不保证每个大型 Scene 都能加入。 | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166)、[#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168)：验证了 Unity 消息分发及服务器端稍后加入；尚未使用运行于两台实体电脑上的 Editor 完整验证大型 Scene。 |

这些是 `main` 分支的源码和自动测试结果，不代表更新了 r11 软件包，也不代表完成了新的双 PC 实地验收。下方先前的检查点记录的是旧容量，并非当前分片 Hierarchy 的上限。

> 2026-12-11 源码更新（不是新发行版）：#1153 在各 Editor 之间共享 GameObject 的启用复选框，并在持久恢复时保留；#1155 会拒绝无法表示未启用对象的旧版 Hierarchy Editor。借助 #1154 和 #1157，含最多 512 个 Box/SphereCollider 的真实已保存 Scene 可以加入 Collider 协作；此前约 250 个 Collider 或约 1,200 个渲染对象就会被拒绝。#1156 让一个 Session 可共享约 1,500 个（原为 512 个）不同对象的移动，并将持久检查点上限提高到 8 MiB。由于 Hierarchy 同步在一个 Session 中最多容纳 2,048 个 GameObject，超过此数的 Scene 仍无法加入 Collider 协作。依据仅为 Node 测试和单个 Editor 加 Node Peer 的 Unity CI。本更新优先于下方较旧的内容。状态仍为 FIELD BLOCKED。[STATUS.md](STATUS.md)

> 2026-12-10 源码更新（不是新发行版）：M1–M5 集成候选 #620 和 #817 均未合并即关闭（2026-12-05、2026-12-08），因此 main 中没有运行中的 M4→M5 切换；正在运行持久化 M4 Session 的 Coordinator 仍会拒绝在该会话中直接更改 Baseline。自 #1124（2026-12-10 合并）起，main 中打包的 Unity Host 流程默认启用 M1–M4，并在发布已更改的 Baseline 时将之前的 Session 存储移入归档而不删除任何内容；r11 不含此更改，目前也还没有两台 Unity Editor 或实体电脑的验证。自 r11（2026-11-21）以来没有新包，自 r10（2026-11-04）以来也没有在两台实体 Windows 电脑上测试。#1144 扩展了这一默认启用的流程：共享 Cube/Sphere 可以使用渲染管线的默认材质；测试采用最小化的 Scriptable Render Pipeline，并未在实际 URP/HDRP 项目中运行；在共享父对象下创建的 Cube/Sphere 也会共享，并沿用父对象的层；Collider 数值上限提高到 ±100,000；打开已保存 Scene 的 Editor 连接后会自动加入 Collider 协作。材质或 Collider 与支持的默认值不同的原生副本会保留在本地，不会作为空对象发送到其他 Editor。其他基本形状、通过 Unity 原生操作放置新的 Prefab 实例 和多 Scene 编辑不在这一阶段的范围内。依据仅为单个 Editor 加 Node Peer 的 Unity CI。本更新优先于下方较旧的内容。状态仍为 FIELD BLOCKED。[STATUS.md](STATUS.md)

> 2026-11-26 源码更新（不是新发行版）：Transform 锁重新获取修复 #643、实机证据验证强化 #617 和 #618 已合入 main。r11 包含 M1–M4（包括可选 SQLite 恢复），精确 ZIP 自动验证已通过；r10 保持不变。新功能的双物理 Windows Editor、已安装 ZIP 身份以及长时间负载验证仍未执行。M5 已部分实现 Host 保存变更预览 #586 和签名 Guest 更新审查 #578；集成 #620 仍为未合并草稿。运行中的 M4→M5 切换和任意 Prefab 实时同步尚未完成。以下旧文为带日期的翻译快照，以本更新为准。状态仍为 FIELD BLOCKED。 [STATUS.md](STATUS.md)

> **2026-11-22 源码进展（不是新发行版）：** [#578](https://github.com/Eun-si123/teamforge-unity-collab/pull/578)、[#611](https://github.com/Eun-si123/teamforge-unity-collab/pull/611)、[#610](https://github.com/Eun-si123/teamforge-unity-collab/pull/610)、[#613](https://github.com/Eun-si123/teamforge-unity-collab/pull/613)、[#608](https://github.com/Eun-si123/teamforge-unity-collab/pull/608) 和 [#612](https://github.com/Eun-si123/teamforge-unity-collab/pull/612) 已合并到源码 main。Unity 原生编辑 [#607](https://github.com/Eun-si123/teamforge-unity-collab/pull/607) 仍是草稿；外部 Prefab 实时协作([#600](https://github.com/Eun-si123/teamforge-unity-collab/pull/600))和两台 Windows Editor 的实机验证仍未完成。已发布的 r11 ZIP 没有改变，发布准备状态仍为 **FIELD BLOCKED**。详情请参阅[最新英文状态](STATUS.md)。

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [工作原理](HOW_IT_WORKS.zh-Hans.md)

_这是与 2026-11-20 源码状态的英文权威文档 `STATUS.md` 对照后的预览翻译。涉及详细证据、Issue 和最新判断时，以英文版为准。_

> **早期公开预览：不要把 TeamForge 当作重要 Unity Project 的唯一副本或唯一恢复手段。** 请保留备份，并优先使用可丢弃的测试 Project。

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## 当前概览

**2026-12-12 UTC 源码进展（不包含在 r11 中）：**
- **M3：** [#1151](https://github.com/Eun-si123/teamforge-unity-collab/pull/1151) 新增通过 Unity 原生操作创建 Capsule 和 Cylinder，并支持相应的 Collider 类型。三个 Unity Editor 版本验证了原生创建、沿用原有 CapsuleCollider，以及通过 TeamForge 共享删除；尚未证明两种形状各自编辑后保存再打开的完整流程。不支持该类型的旧版插件不会收到不兼容的状态。尚未验证所有原生删除操作、实际 URP/HDRP 项目或两台物理电脑。
- [#1218](https://github.com/Eun-si123/teamforge-unity-collab/pull/1218) · [#1219](https://github.com/Eun-si123/teamforge-unity-collab/pull/1219): 仅限 main 源码（不含在 r11 中）：三个 Unity 版本的测试确认，复制四种原生基本形状时可以保留停用状态、受支持的内置 Tag 和 Layer、Static 设置及 Collider。不涵盖项目自定义设置，也未在两台物理电脑上验证。 服务端端到端测试使用了调整过设置的 Cube 副本，并对四种形状分别检查了准入条件。
- **M5 仍为部分实现：** [#1149](https://github.com/Eun-si123/teamforge-unity-collab/pull/1149) 在 Host 预览中显示可能发生移动的资源。[#1150](https://github.com/Eun-si123/teamforge-unity-collab/pull/1150) 比对成功时，在更新前向 Guest 显示本地已保存改动的数量；若激活前复查发现文件发生变化，则保留原项目并要求重新审查。它不会自动合并两个项目，运行中的持久化 M4 会话仍不能原地切换基准版本。
- **历史记录（r11 及更早版本）:** 原生创建普通 Prefab 实例并实时共享仍未实现。r11 仍为最新已发布 ZIP，发布准备状态仍为 **FIELD BLOCKED**。

**2026-11-20 源码状态更新：**M1/M2/M3 和需要显式启用的 M4 Session 持久恢复已经合并至 `main`。**r9/r10 在两台真实 Windows 电脑上的基础协作、重连测试已执行并报告 PASS**；这些历史结果不代表后来 M1–M4 的新功能已在两台物理 Editor 上测试。截至 2026-11-20，r10 是当时的发行候选；它后来已由 r11 取代。发布准备状态仍为 **FIELD BLOCKED**。

- 产品线：`0.5.1`
- Source lineage：`0.5.1-wp5.1-path-resilience`
- 最新已发布候选：`v0.5.1-prealpha-wp5.1-r12`
- r12 Source commit：`a35100dda4658c1cda5e661834a64db4d7413629`
- Windows ZIP：`Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r12-win-x64.zip`
- SHA-256：`29e31f1400686a4007df0e70999cbb4e221be6ebaab5388e4df370ed35421063`
- 目标：Windows x64
- 发布准备状态：**FIELD BLOCKED**
- Unity 系列：`6000.3`（已记录测试 Editor：`6000.3.21f1`）
- Realtime / Project Transfer / Project Manifest：**v1**

## M1 源码集成：Collider 共同编辑

M1 需要明确启用源码选项，不包含在已发布的 r10 ZIP 中。它将已保存、非 Prefab Scene 中 BoxCollider/SphereCollider 的 trigger、center、size/radius 接入真实的签名 Scene/meta 数据验证 → Server Authority → WebSocket → Unity Editor 路径。首次验证后，未保存的 Scene 可依靠服务器运行时 ledger、共同 revision/history 和 GameObject lock 连续编辑。Collider Collaboration 窗口提供仅针对本人变更的条件式 Undo/Redo，以及供用户查看未确认本地值并明确重新提交的恢复收件箱。服务器提交、Editor 应用报告和磁盘保存分别显示。

证据分为四个阶段。**实现**：M1 已通过 [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533) 合并到 main。**自动验证**：真实 Node WebSocket 测试通过。**Unity 集成**：[精确源码的 CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) 已在三个 Unity 版本中通过一个真实 Editor＋Node peer 的 Collider 编辑、条件 Undo 和重连测试；本 Linux 环境中的 Unity 执行仍为 NOT RUN。**打包与 Windows 实机**：两个物理 Editor 和新发布包验证仍为 **NOT RUN**。已发布的 r10 ZIP 未变，状态仍是 **FIELD BLOCKED**。M2 组件增删 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) 与晚加入修复 [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) 已于 2026-11-18 合并至 main，属于默认关闭的源码功能。三个 Unity 版本中一个真实 Editor＋Node peer 的 CI 已通过，但两个物理 Editor、新发布包仍为 **NOT RUN**，已发布 r10 不包含它。 2026-11-19，M3 内置 Cube/Sphere 的共享创建与删除通过 PR #569 合并到 main，属于需手动开启的源码功能。一个真实 Editor 与 Node peer 的三个版本 Unity CI 通过（40 项 PR 检查）。两台物理 Editor 和新安装包仍为 NOT RUN，已发布 r10 不含 M3，状态仍为 FIELD BLOCKED。

当前限制为每个 Session 一个 Scene、最多保留 128 个内存 Session、512 个 Collider／1536 个属性，数值须有限且位于 ±100／0–100。未支持字段仅在本地生效；Component 增删、Prefab、已加入 Collider 的所属对象或祖先删除需要 M2，活动 M1 路径会拒绝这些操作。编辑者必须协商并加入兼容能力。所有 peer 断开后 ledger 仍保留在内存，在未启用 M4 的原模式下，**服务器重启会丢失内存状态**；现在的可选 M4 模式会将已确认 Session 状态保存到 SQLite。本地恢复箱本身不等于服务器持久化。两个 Unity Editor、三人 late join、保存重开、8 Editor 一小时 soak 和确切 Windows 包验证仍是独立待验项目。M2/M3/M4 已合入源码；本地未确认 Transform 的单独恢复流程仍在 PR #574 中。详见[最新英文 STATUS](STATUS.md)和[运行设置](../server/README.md)。

## M4 源码集成：Coordinator 重启后恢复持久化 Session

2026-11-20，[PR #572](https://github.com/Eun-si123/teamforge-unity-collab/pull/572) 已合并到 `main`（`f3b33413ecaa7f06c87e99734694d336a8acf4c6`）。这不是 r10 已发布 ZIP 的功能。通过 `TEAMFORGE_DURABLE_SESSION_DB` 和经过批准的 `TEAMFORGE_COMPONENT_PROJECT_ROOT` 配置，Coordinator 在确认前以 SQLite 事务保存已接受的 Hierarchy、Transform、Collider 状态及操作结果；重新打开相同的已签名 Session 时使用新 authority epoch，且不恢复旧连接、Presence 和锁。[配置说明](../server/README.md#m4-coordinator-restart-recovery)。

**自动化验证：**已合并的 M4 PR 通过了 36 项 CI 检查，包括 Node/SQLite、进程重启及三个 Unity 版本的真实 Editor + Node peer E2E。**实机范围：**之前 r9/r10 的双 Windows PC 基础协作、重连和 Host 重启已报告 PASS（[r10 记录](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md)），但新 M4 SQLite Session 持久恢复的物理双机测试、新发行包与长时间负载测试仍为 **NOT RUN**。准备状态保持 **FIELD BLOCKED**。

## r8 发布及验证范围

r8 于 2026-10-10 发布，包含 PR #209 的 Direct Seed 健康状态检查、已验证 Existing-Active 的安全重新打开，以及拒绝嵌套 Project 根目录等修复。已发布 ZIP 通过 Windows Exact Release Validation（运行 38019297086），但**尚未在两台真实 Windows 电脑上完成 r8 测试**；发布状态仍为 **FIELD BLOCKED**。下方 r7 测试结果仅是历史证据，不代表 r8 实机验证。之后合并的 PR #217 和 #219 不包含在 r8 ZIP 中。

## r7 的证据边界

r7 于 2026-10-03 从 commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a 发布，并在发布后通过 Windows **Exact Release Validation**。自动流程重新下载 Release ZIP，验证 SHA-256 和 release manifest 中每个文件的 hash，在包含韩文字符与空格的新路径中从不同工作目录解压，并验证打包 Runtime/Node、Launcher fail-closed 行为、Windows path resilience 与真实 junction 检查。

这些属于 **精确包的自动化证据**。随后一次使用 r6 Host 与精确 r7 Guest 的真实双机测试中，Guest 复用了已有 managed root，未再出现 `destination_contains_unmanaged_content`；将可信 Host LAN 的 Windows profile 从 Public 改为 Private 后，流程继续通过 Publisher trust、Project receive 与 Unity 启动，并由用户报告 TeamForge 已成功连接。不过，这仍未证明两台机器都使用 exact r7、全新非管理员 UAC onboarding、Seed port fallback，或异常 process loss 后的真实 Project identity recovery。因此状态仍是 FIELD BLOCKED。

2026-08-31 使用精确 r5 在两台 Windows 电脑上获得的 reconnect、late join、receive/resume、long-path、lock contention，以及 Seed `5091`/传输结果仍是有效历史物理证据。发布 r7 不会改写 r5 的 bytes 或既有结果。

## 当前功能范围

Presence、Selection、Transform 同步、基础 lock/ownership、受支持的 Same-Scene Hierarchy 操作、直接 P2P Project transfer、诊断/恢复 UX、Windows path resilience 已实现或处于稳定化阶段。r7 还包含 post-r5 Windows firewall onboarding、不可用/冲突 Seed port fallback、Windows Project identity crash recovery、额外 diagnostics，以及 `TeamForge · Locked by <owner>` SceneView 提示。

尚不支持任意 Component/Inspector 同步、通用 Prefab/Asset 协作或自动互联网 NAT 穿透与中继；上文列出的已有 Prefab 实例编辑是有限例外。r11 Windows ZIP 包含 M4 Session 持久恢复并通过软件包自动验证，使用 r11 Host 时仍需显式启用；当前 main 的内置 Host 流程默认开启 M1–M4（[#1124](https://github.com/Eun-si123/teamforge-unity-collab/pull/1124)）。尚未在两台运行 Unity Editor 的实体 Windows 电脑上进行 M4 实地验收。

## 后续 r7-on-Host 阻塞与 r8 重测

[同一现场会话的后续记录](PHYSICAL_FIELD_EVIDENCE_2026-10-04.md#later-r7-on-host-follow-up-new-blockers-exposed)还发现：Host 显示 Ready 时没有可发现的 Direct Project Peer（`baseline_unavailable`）；打开已有 verified Project 绕过短 execution alias，出现长路径 `DirectoryNotFoundException`；Source 审查还发现，选用单个 Project UUID 目录作为 Projects root 可能形成嵌套 UUID。

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) 已于 2026-10-08 合并到 `main`，修复**已包含在发布的 r8 ZIP 中**。r8 的 Windows Exact Release Validation（运行 38019297086）已通过，但仍需在两台真实 Windows PC 上重新测试：Direct Seed 丢失时撤销 Ready、通过短路径重新打开 Existing-Active，以及拒绝将 Project UUID 目录选为 Projects root。最初 Seed 丢失的原因尚未确认。先前 mixed r6/r7 PASS 仅对原测试范围有效，状态仍为 **FIELD BLOCKED**。

## 剩余现场验证

1. 在两台电脑上分别核对 SHA-256，然后使用同一份 r12 ZIP 按清单进行实地验证。 [Test Lab](TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate)

### 历史记录（r11 及更早版本）

1. 在两台 Windows PC 上全新解压**精确 r11**，验证 Firewall onboarding/UAC，以及限定为 Private + `LocalSubnet` 的窄 rule 与其 lifecycle。
2. 人为占用或禁用首选 Seed port，确认 fallback 后实际公布的 endpoint 可从另一台机器访问，并测试 Host Stop/Start 与 Fresh Guest transfer。
3. 在 Project identity 创建/更新期间模拟异常 process loss，确认可以安全恢复，同时模糊/冲突 identity 继续 fail closed。
4. 执行 Fresh Host → Fresh Guest → Unity realtime smoke；同时确认另一 Peer 持有 lock 时提示清晰，并在 release/takeover 后正确消失。
5. #182 保留为间歇 CI 监视，不用 retry/skip 掩盖复发；#79 继续跟踪 transient SceneView edit 的 UX。

## 信息来源

功能、blocker 与证据详情见 [English STATUS](STATUS.md)；精确版本/Runtime/Protocol 见 [`release-contract.json`](../release-contract.json)；发布 byte identity 见 [`builds/README.md`](../builds/README.md) 与 GitHub Release SHA-256。
