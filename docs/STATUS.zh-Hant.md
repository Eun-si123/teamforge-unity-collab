# TeamForge 目前狀態

**[v0.5.1-prealpha-wp5.1-r12](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r12) · 2026-12-26 UTC** — 這是 Windows 測試預發行版，尚未在兩台實體 Windows 電腦上完成協作驗證。 **FIELD BLOCKED**. [Exact Release Validation](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51951473831)

**2026-12-27 UTC 原始碼更新（未包含在 r12 內）：** 後續合併擴大明確接受後的指令碼移動、資源套件提議與已安裝套件通知，以及符合條件的影片、Sprite Atlas 和 .dae 模型共享。部分專案設定（建置 Scene、輸入、品質、時間、渲染管線和排序）、Prefab 覆寫的套用與還原、子資源和長清單也擴大支援範圍。最近兩項改動通過兩個 Unity 6.3 LTS 與實驗 Editor 的自動化檢查。這不代表所有資源或工具相容、即時影片播放、自動安裝套件、新 ZIP 或兩台實體 PC 驗證。 **FIELD BLOCKED**. [#1632](https://github.com/Eun-si123/teamforge-unity-collab/pull/1632) [#1633](https://github.com/Eun-si123/teamforge-unity-collab/pull/1633) [#1634](https://github.com/Eun-si123/teamforge-unity-collab/pull/1634) [#1640](https://github.com/Eun-si123/teamforge-unity-collab/pull/1640) [#1641](https://github.com/Eun-si123/teamforge-unity-collab/pull/1641) · [#1640 CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/52071309096) · [#1641 CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/52076774718)

2026-12-26 UTC 原始碼更新（未包含在 r12）：#1626 減少獨立同層物件群組並行編輯時不必要的 Hierarchy 修訂衝突，真正的衝突仍須協調。#1629 新增即時指令碼分享邀請，可預覽程式碼並明確接受所提供的確切版本；新版本需要重新確認。不含 DLL、套件、刪除及僅移動。兩個 PR 各六項即時與鎖定 Editor 檢查通過，測試合併樹與 main 相符；兩個 6.3 LTS 與實驗 Editor 的接受和重新編譯後編輯復原測試通過。不是新 ZIP 或兩台實體 PC 的驗證。 [#1626](https://github.com/Eun-si123/teamforge-unity-collab/pull/1626) · [#1629](https://github.com/Eun-si123/teamforge-unity-collab/pull/1629) · [CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51976333750) · [STATUS](STATUS.md). **FIELD BLOCKED**.

> 歷史紀錄（r11 及更早版本） ↓

**2026-12-25 UTC:** 原始碼更新（不是新發行版）：#1615 已合併，本機刪除但仍在共享 Hierarchy 的 Scene 原始檔可供稍後加入者取得。 #1569 保留加入後建立並儲存的物件在個人 Play Mode 期間收到的隊友編輯，返回後套用至正確物件。 並非新安裝包或兩台實體 PC 驗證。詳情及限制見 [STATUS](STATUS.md)。FIELD BLOCKED。

**2026-12-25 UTC 原始碼檢查點（非新版發行）：** M5 復原、版本切換實作及 Guest 交接（[#1563](https://github.com/Eun-si123/teamforge-unity-collab/pull/1563)、[#1566](https://github.com/Eun-si123/teamforge-unity-collab/pull/1566)）已合併至 main，相關 Unity 與 Windows 原始碼 CI 通過。原生 Prefab 配置、Component 新增移除及實例內變更亦有合併實作。任意元件及資產相容性、兩台實體 PC 的完整 Unity 切換尚未驗證。以下舊日期為歷史記錄；r11 未改變，仍為 **FIELD BLOCKED**。最新證據見 [STATUS.md](STATUS.md)。

2026-12-25 後續更新：#1598 和 #1602 已合入 main。協商支援此功能的連線可共享受支援的 Material/設定資產值、Scene Environment、Unity YAML 資產的建立，以及 Prefab/動畫相關檔案儲存後的變更。編碼後的資產檔案訊息仍限 49,152 位元組；較大或不支援的檔案須等待 Project Baseline。三個即時 Editor CI 均通過七項指定測試（21/21）。這不代表任意資產、實際指令碼重新編譯、新 ZIP 或兩台實體 PC 的驗證。 [#1598](https://github.com/Eun-si123/teamforge-unity-collab/pull/1598) · [#1602](https://github.com/Eun-si123/teamforge-unity-collab/pull/1602) · [CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51773504411).

[#1607](https://github.com/Eun-si123/teamforge-unity-collab/pull/1607) 已合併至 main。擴展了支援媒體的共享、符合條件的資產移動與重新命名、一般 Hierarchy 編輯，以及 Play Mode 或編譯後的重新連線。同時重新命名或移動可能遺失其中一方的編輯。[main 的 Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51793479092) 8/8 通過。限制與待驗證事項參閱[英文 STATUS](STATUS.md)；並非新發行套件或兩台實體 PC 驗證。

隨後 [#1608](https://github.com/Eun-si123/teamforge-unity-collab/pull/1608) 合併，擴展了符合條件的新建 Scene 首次儲存共享、Tilemap 繪製、Scene 切換及重新連線。[PR 的 Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51807214393) 8/8 通過。大小限制和本機刪除 Scene 時尚未合併的修正見[英文 STATUS](STATUS.md)。並非新發行套件或兩台實體 PC 驗證。

2026-12-25 UTC 原始碼更新：以下 PR 已合併，main 的 Unity CI 八項全部通過。擴充了 Tilemap、Play Mode 後重新連線、刪除共享群組時保留剩餘物件，以及儲存時共享受支援的 Unity 資料資產。不代表新安裝套件或兩台實體 PC 的驗證。參見 [STATUS](STATUS.md)。 [#1609](https://github.com/Eun-si123/teamforge-unity-collab/pull/1609) · [#1610](https://github.com/Eun-si123/teamforge-unity-collab/pull/1610) · [Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51829849791)

**發行前待完成的實機驗證：** 已發佈的 r11 ZIP 通過自動驗證，但只能用來測試 r11 本身包含的 M1–M4。它不包含後續原始碼修正或新版的 [Test Lab 編輯比對](TEST_LAB.md#compare-selected-edits-between-editors)。若要在同一輪實機測試中納入編輯比對，請等到包含該功能、且 ZIP 已通過驗證的新版 Windows 候選版本可用後，再於兩台實體電腦上使用同一候選版本。核對兩台電腦上的 ZIP SHA-256，並依[實機檢查清單](TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate)實際檢查一般編輯、儲存後重新開啟、重新連線、Coordinator 重新啟動，以及保留原有的 Active 副本。不要合併不同候選版本的觀察結果。發行狀態仍為 **FIELD BLOCKED**。

**2026-12-12 UTC:** 原始碼更新（未納入 r11）。[#1151](https://github.com/Eun-si123/teamforge-unity-collab/pull/1151) 新增透過 Unity 原生操作建立 Capsule 和 Cylinder，並支援相應的 Collider 類型。三個 Unity 版本的自動測試驗證了建立、沿用原有的 CapsuleCollider，以及透過 TeamForge 共享刪除。尚未驗證兩種形狀各自編輯、儲存及重新開啟的完整流程、所有原生刪除動作、實際 URP/HDRP 專案或兩台實體電腦。M5 仍為部分實作：[#1149](https://github.com/Eun-si123/teamforge-unity-collab/pull/1149) 在 Host 預覽中顯示可能移動的資產；[#1150](https://github.com/Eun-si123/teamforge-unity-collab/pull/1150) 在比對成功時向 Guest 顯示已儲存的本機變更數量。啟用前若檢查到檔案變動，會保留原專案並要求重新審查。尚不支援自動合併、執行中的持久化 M4 工作階段就地切換基準版本，以及一般 Prefab 的即時配置共享。最新發佈的 ZIP 仍是 r11，狀態維持 **FIELD BLOCKED**。 不支援此類型的舊版外掛不會收到不相容的狀態。

[#1218](https://github.com/Eun-si123/teamforge-unity-collab/pull/1218) · [#1219](https://github.com/Eun-si123/teamforge-unity-collab/pull/1219): 僅限 main 原始碼（未納入 r11）：三個 Unity 版本的測試確認，複製四種原生基本形狀時可保留停用狀態、受支援的內建 Tag 和 Layer、Static 設定及 Collider。不包含專案自訂設定，也未使用兩台實體電腦驗證。 伺服器端到端測試使用了調整過設定的 Cube 副本，並對四種形狀分別檢查了准入條件。

**2026-12-11 後續原始碼檢查點（不是發行版本）:** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) 仍處於開啟狀態。目前的原始碼與測試證據涵蓋以下不同的工作流程：

| 一般 Unity 操作 | 目前支援範圍 | 已驗證範圍 |
| --- | --- | --- |
| 編輯已儲存的既有 Prefab 實例 | 可共享重新命名、啟用核取方塊與 Tag/Layer/Static，並記錄為屬性覆寫。不必解包即可變更父層、重新排序或刪除的，只有最外層根物件。不包含透過 Unity 原生操作建立新實例、在 Prefab Mode 中編輯，或在 Editor 當機後復原進行中的實例編輯。 | [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) 在三個 Unity 版本上的 EditMode 測試，涵蓋重新命名與覆寫記錄、拒絕變更內部物件的階層位置，以及補同步時先收到子物件或先收到根物件的兩種刪除順序。 |
| 刪除已儲存的共享 Prefab 根物件，而 Guest 已在本機新增子物件 | 即時套用及補同步時，TeamForge 都會在本機新增的子 GameObject 被一併刪除之前拒絕刪除。遭阻擋的操作不會自動重試，也不會保護所有尚未發布的 Component 或屬性編輯。 | [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) 在三個 Unity 版本上的 EditMode 測試，涵蓋未啟用 Primitive Template Sync 的兩條路徑，以及移除本機新增物件後的重試。 |
| 共享大型 Hierarchy 或供稍後加入者使用的移動狀態快照 | 已協商支援分段傳輸的 Editor 可以傳送 Hierarchy 的初始資料，並接收超出單則訊息大小的 Hierarchy 或 Transform 快照，但須符合各自的記錄數與位元組數限制。相容性和 Collider 的參與條件另行適用，不保證每個大型 Scene 都能加入。 | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166)、[#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168)：已驗證 Unity 訊息派送與伺服器端稍後加入；尚未使用在兩台實體電腦上執行的 Editor 完整驗證大型 Scene。 |

這些是 `main` 分支的原始碼和自動測試結果，不代表更新了 r11 套件，也不代表完成了新的雙 PC 實地驗收。下方先前的檢查點記錄的是舊容量，不是目前分段 Hierarchy 的上限。

> 2026-12-11 原始碼更新（不是新發行版）：#1153 在各 Editor 之間共享 GameObject 的啟用核取方塊，並在持久復原時保留；#1155 會拒絕無法表示未啟用物件的舊版 Hierarchy Editor。藉由 #1154 與 #1157，含最多 512 個 Box/SphereCollider 的真實已儲存 Scene 可以加入 Collider 協作；先前約 250 個 Collider 或約 1,200 個算繪物件就會被拒絕。#1156 讓一個 Session 可共享約 1,500 個（原為 512 個）不同物件的移動，並將持久檢查點上限提高到 8 MiB。由於 Hierarchy 同步在一個 Session 中最多容納 2,048 個 GameObject，超過此數的 Scene 仍無法加入 Collider 協作。依據僅為 Node 測試與單一 Editor 加 Node Peer 的 Unity CI。本更新優先於下方較舊的內容。狀態仍為 FIELD BLOCKED。[STATUS.md](STATUS.md)

> 2026-12-10 原始碼更新（不是新發行版）：M1–M5 整合候選 #620 與 #817 均未合併即關閉（2026-12-05、2026-12-08），因此 main 中沒有執行中的 M4→M5 切換；正在執行持久化 M4 Session 的 Coordinator 仍會拒絕在該工作階段中直接變更 Baseline。自 #1124（2026-12-10 合併）起，main 中封裝的 Unity Host 流程預設啟用 M1–M4，並在發布已變更的 Baseline 時將先前的 Session 儲存移入封存而不刪除任何內容；r11 不含此變更，目前也還沒有兩台 Unity Editor 或實體電腦的驗證。自 r11（2026-11-21）以來沒有新套件，自 r10（2026-11-04）以來也沒有在兩台實體 Windows 電腦上測試。#1144 擴充了這個預設啟用的流程：共享 Cube/Sphere 可使用算圖管線的預設材質；測試採用最小化的 Scriptable Render Pipeline，並未在實際 URP/HDRP 專案中執行；在共享父物件下建立的 Cube/Sphere 也會共享，並沿用父物件的圖層；Collider 數值上限提高到 ±100,000；開啟已儲存 Scene 的 Editor 連線後會自動加入 Collider 協作。用 Unity 原生操作複製的物件若有不同於支援預設值的材質或 Collider，會保留在本機，不會當作空物件傳送給其他 Editor。此階段不包含其他基本形狀、用 Unity 原生操作放置新的 Prefab 實例，以及多 Scene 編輯。依據僅為單一 Editor 加 Node Peer 的 Unity CI。本更新優先於下方較舊的內容。狀態仍為 FIELD BLOCKED。[STATUS.md](STATUS.md)

> 2026-11-26 原始碼更新（不是新發行版）：Transform 鎖重新取得修正 #643、實機證據驗證強化 #617 與 #618 已合併至 main。r11 包含 M1–M4（含選用 SQLite 復原），且已通過精確 ZIP 自動驗證；r10 維持不變。新功能的兩台實體 Windows Editor、已安裝 ZIP 身分及長時間負載驗證仍未執行。M5 已部分實作：Host 已儲存變更預覽 #586 與簽署的 Guest 更新審查 #578。整合 #620 仍為未合併草稿；運作中的 M4→M5 轉換與任意 Prefab 即時同步尚未完成。以下舊文是附日期的翻譯快照，以本更新為準。狀態仍為 FIELD BLOCKED。 [STATUS.md](STATUS.md)

> **2026-11-22 原始碼進度（並非新版發行）：** #578、#611、#610、#613 與 #608 已合併至 main；#612 亦已合併，Unity 原生編輯 #607 仍為草稿。外部 Prefab 的即時同步及兩台實體 Windows Editor 的驗證尚未完成。已發布的 r11 ZIP 沒有變更，準備狀態仍為 **FIELD BLOCKED**。詳情請參閱[最新英文狀態](STATUS.md)。

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [運作方式](HOW_IT_WORKS.zh-Hant.md)

_這份預覽翻譯已與 2026-11-20 版英文權威文件 `STATUS.md` 對照。詳細證據、Issues 與最新判斷仍以英文版為準。_

**2026-11-20 原始碼狀態更新：** M4（#572）的選擇式 SQLite Session 持久復原已合併至 main。r9/r10 使用兩台實體 Windows PC 進行的基本協作、重新連線測試早已執行，並由測試者回報 PASS；這些結果未涵蓋新 M4。已發布 r10 ZIP 不變，發布準備度仍為 **FIELD BLOCKED**。


> **早期公開預覽：不要把 TeamForge 當成重要 Unity Project 的唯一副本或唯一復原方式。** 請保留備份，並優先使用可丟棄的測試 Project。

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## 目前摘要

- 產品線：`0.5.1`
- Source lineage：`0.5.1-wp5.1-path-resilience`
- 最新已發布候選：`v0.5.1-prealpha-wp5.1-r12`
- r12 Source commit：`a35100dda4658c1cda5e661834a64db4d7413629`
- Windows ZIP：`Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r12-win-x64.zip`
- SHA-256：`29e31f1400686a4007df0e70999cbb4e221be6ebaab5388e4df370ed35421063`
- 目標：Windows x64
- 發布準備狀態：**FIELD BLOCKED**
- Unity 系列：`6000.3`（已記錄測試 Editor：`6000.3.21f1`）
- Realtime / Project Transfer / Project Manifest：**v1**

## M1 原始碼整合：Collider 共同編輯

M1 需要明確啟用原始碼選項，不包含在已發布的 r10 ZIP。它將已儲存、非 Prefab Scene 中 BoxCollider/SphereCollider 的 trigger、center、size/radius 接上實際的簽章 Scene/meta 資料驗證 → Server Authority → WebSocket → Unity Editor 路徑。首次驗證後，未儲存的 Scene 可透過伺服器 runtime ledger、共同 revision/history 和 GameObject lock 連續編輯。Collider Collaboration 視窗提供只針對自己變更的條件式 Undo/Redo，以及供使用者檢視未確認本機值並明確重新提交的復原收件匣。伺服器提交、Editor 套用回報與磁碟儲存分別顯示。

證據分成四個階段。**實作**：M1 已透過 [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533) 合併至 main。**自動驗證**：實際 Node WebSocket 測試通過。**Unity 整合**：[準確原始碼的 CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) 在三個 Unity 版本上通過一個真實 Editor＋Node peer 的 Collider 編輯、條件式 Undo 與重新連線；本地 Linux 上的 Unity 執行仍是 NOT RUN。**封裝及 Windows 實機**：兩台實體 Editor 和新封裝驗證仍是 **NOT RUN**。已發布的 r10 ZIP 未變，狀態仍是 **FIELD BLOCKED**。M2 元件新增/移除 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) 與晚加入修正 [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) 已於 2026-11-18 合併至 main，屬於預設關閉的原始碼功能。三個 Unity 版本中一個真實 Editor＋Node peer 的 CI 通過，但兩台實體 Editor 與新封裝驗證仍是 **NOT RUN**，已發布的 r10 不包含 M1/M2。 2026-11-19，M3 內建 Cube/Sphere 共同建立與刪除已透過 PR #569 合併至 main，屬於須明確啟用的原始碼功能。三個 Unity 版本中真實 Editor 1 個與 Node peer 的 CI 通過（40 項 PR 檢查）。兩台實體 Editor 與新封裝仍是 NOT RUN；已發布 r10 不含 M3，狀態仍為 FIELD BLOCKED。

目前限制為每個 Session 一個 Scene、最多保留 128 個記憶體 Session、512 個 Collider／1536 個屬性，數值須有限且位於 ±100／0–100。未支援欄位僅在本機生效；Component 新增刪除、Prefab、已加入 Collider 的所屬物件或祖先刪除需要 M2，活動 M1 路徑會拒絕這些操作。編輯者必須協商並加入相容能力。所有 peer 離線後 ledger 仍留在記憶體，但**未啟用 M4 時，伺服器重新啟動仍會遺失記憶體狀態**。現已合併的選擇式 M4 會將確認後的 Session 狀態保存至 SQLite。本機復原箱不代表伺服器持久化。兩個 Unity Editor、三人 late join、儲存重開、8 Editor 一小時 soak 與確切 Windows 套件驗證仍是獨立待驗項目。M2/M3/M4 已合併至原始碼；新功能的實體雙機驗證仍須另行進行。詳見[最新英文 STATUS](STATUS.md)及[執行設定](../server/README.md)。

## r8 發布及驗證範圍

r8 於 2026-10-10 發布，包含 PR #209 的 Direct Seed 健康狀態檢查、已驗證 Existing-Active 的安全重新開啟，以及拒絕巢狀 Project 根目錄等修正。已發布 ZIP 通過 Windows Exact Release Validation（執行 38019297086），但**尚未在兩台實際 Windows 電腦上完成 r8 測試**；發布狀態仍為 **FIELD BLOCKED**。下方 r7 測試結果僅為歷史證據，不能當作 r8 實機驗證。之後合併的 PR #217 與 #219 不包含在 r8 ZIP 中。

## r7 的證據邊界

r7 於 2026-10-03 從 commit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a 發布，之後通過 Windows **Exact Release Validation**。自動流程重新下載 Release ZIP，驗證 SHA-256 與 release manifest 中每個檔案的 hash，從不同 working directory 解壓到含韓文字元與空格的新路徑，並驗證封裝 Runtime/Node、Launcher fail-closed 行為、Windows path resilience 與真實 junction 測試。

這是**針對確切發布套件的自動化證據**。後續一次使用 r6 Host 與確切 r7 Guest 的實體雙機測試中，Guest 重用了既有 managed root，未再出現 `destination_contains_unmanaged_content`；將可信任 Host LAN 的 Windows profile 從 Public 改為 Private 後，流程繼續通過 Publisher trust、Project receive 與 Unity 啟動，並由使用者回報 TeamForge 已成功連線。不過，這仍未證明兩台機器都使用 exact r7、全新非管理員 UAC onboarding、Seed port fallback，或異常 process loss 後的實體 Project identity recovery。因此狀態仍為 FIELD BLOCKED。

2026-08-31 使用確切 r5 在兩台 Windows 電腦取得的實體證據，對當時實際執行的 reconnect、late join、receive/resume、long path、lock contention 與 Seed `5091`/transfer 情境仍然有效。發布 r7 不會改寫 r5 的 bytes 或既有結果。

## 後續 r7-on-Host 阻礙與 r8 重測

後續實體測試發現 Host 顯示 Ready 時缺少可探索的 Direct Project Peer（`baseline_unavailable`）；開啟既有已驗證 Project 時出現長路徑 `DirectoryNotFoundException`。Source 檢查也發現，將個別 Project UUID 目錄選為 Projects root 可能產生巢狀 UUID。

PR #209 已於 2026-10-08 合併至 `main`，修正**已包含在發布的 r8 ZIP 中**。r8 的 Windows Exact Release Validation（執行 38019297086）已通過，但仍需在兩台 Windows 實機重新測試：Direct Seed 消失時撤回 Ready、透過短路徑重新開啟 Existing-Active，以及拒絕將 Project UUID 目錄選為 Projects root。最初 Seed 消失的原因尚未確認。先前 mixed r6/r7 PASS 僅適用於原本測試範圍，狀態仍為 **FIELD BLOCKED**。

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## 目前功能範圍

Presence、Selection、Transform 同步、基本 lock/ownership、受支援的 Same-Scene Hierarchy 操作、直接 P2P Project transfer、診斷/復原 UX 與 Windows path resilience 已實作或正在穩定化。r7 也包含 post-r5 Windows firewall onboarding、Seed port 忙碌/不可用時的 fallback、Windows Project identity crash recovery、額外 diagnostics，以及 SceneView `TeamForge · Locked by <owner>` 提示。

一般 Component/Inspector 同步、Prefab/一般 Asset collaboration、自動 Internet NAT traversal/relay 仍不支援。M4 選擇式 Session 持久復原已在原始碼實作，但尚未通過新的雙機及發行套件驗證。

## 尚待實機驗證

1. 在兩台電腦上分別核對 SHA-256，再用同一份 r12 ZIP 依清單進行實地驗證。 [Test Lab](TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate)

### 歷史紀錄（r11 及更早版本）

若使用 r11，本清單只適用於 r11 本身的驗證。

1. 在兩台 Windows PC 上全新解壓**確切 r11**，驗證 Firewall onboarding/UAC、限制為 Private + `LocalSubnet` 的窄 rule 與其 lifecycle。
2. 人為造成偏好的 Seed port 衝突/不可用，確認 fallback 後實際公布的 endpoint 可從另一台機器到達，並測試 Host Stop/Start 與 Fresh Guest transfer。
3. 在 Project identity 期間模擬異常 process loss，確認能安全 recovery，且模糊/衝突 identity 仍維持 fail closed。
4. 執行 Fresh Host → Fresh Guest → Unity realtime smoke；確認 foreign-lock feedback 容易理解，並在 release/takeover 後正確消失。
5. #182 維持為間歇 CI 監看，不以 retry/skip 隱藏；#79 繼續追蹤 transient SceneView edit 的 UX。

## 參考來源

功能、blocker 與證據細節請看 [English STATUS](STATUS.md)；精確選定值請看 [`release-contract.json`](../release-contract.json)；發布 byte identity 請看 [`builds/README.md`](../builds/README.md) 與 GitHub Release SHA-256。
