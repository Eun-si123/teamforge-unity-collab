# TeamForge の現在の状況

**[v0.5.1-prealpha-wp5.1-r12](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r12) · 2026-12-26 UTC** — Windows テスト版です。実機の Windows PC 2 台での検証は未完了です。 **FIELD BLOCKED**. [Exact Release Validation](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51951473831)

**2026-12-27 UTC ソース更新（r12 未収録）：** 明示的に受け取ったスクリプトの移動、アセットパッケージの提案とインストール済みパッケージの通知、対応する動画・Sprite Atlas・.dae モデルの共有が拡張されました。一部のプロジェクト設定（ビルド Scene、入力、品質、時間、レンダーパイプライン、ソート）、Prefab オーバーライドの適用・取り消し、サブアセットと長いリストも対象が拡大しました。最後の2変更は両方の Unity 6.3 LTS と実験版 Editor で自動検査に合格しました。全アセット・ツール対応、動画のライブ再生、パッケージ自動導入、新 ZIP、実機 PC 2 台の検証を意味しません。 **FIELD BLOCKED**. [#1632](https://github.com/Eun-si123/teamforge-unity-collab/pull/1632) [#1633](https://github.com/Eun-si123/teamforge-unity-collab/pull/1633) [#1634](https://github.com/Eun-si123/teamforge-unity-collab/pull/1634) [#1640](https://github.com/Eun-si123/teamforge-unity-collab/pull/1640) [#1641](https://github.com/Eun-si123/teamforge-unity-collab/pull/1641) · [#1640 CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/52071309096) · [#1641 CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/52076774718)

2026-12-26 UTC ソース更新（r12 には未収録）：#1626 は独立した兄弟オブジェクト群の同時 Hierarchy 編集で不要な競合を減らします。実際の競合は引き続き調整が必要です。#1629 はスクリプトの共有提案、コードの事前確認と提示された正確な版の明示的な受け取りを追加しました。新版は再確認が必要です。DLL・パッケージ・削除・移動のみは対象外です。両 PR の実時間・ロック Editor 検査 6 件は成功し、実際に検査したマージツリーは main と一致。後者の両 6.3 LTS と実験版で受け取りと再コンパイル前後の編集復旧テストが成功しました。新 ZIP や実機 2 台の検証ではありません。 [#1626](https://github.com/Eun-si123/teamforge-unity-collab/pull/1626) · [#1629](https://github.com/Eun-si123/teamforge-unity-collab/pull/1629) · [CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51976333750) · [STATUS](STATUS.md). **FIELD BLOCKED**.

> 過去の記録（r11 以前） ↓

**2026-12-25 UTC:** ソース更新（新しい配布版ではありません）：#1615 が統合され、ローカルで削除しても共有 Hierarchy に残る Scene の元ファイルを途中参加時に取得できます。 #1569 は参加後に作成・保存したオブジェクトへの他メンバーの編集を個別 Play Mode から戻る際に保持します。 新しいパッケージや物理 PC 2 台の検証ではありません。詳細と制限は [STATUS](STATUS.md) を参照してください。FIELD BLOCKED。

**2026-12-25 UTC ソースの確認（新しい配布版ではありません）：** M5 の復旧・切り替え実装と Guest 引き継ぎ（[#1563](https://github.com/Eun-si123/teamforge-unity-collab/pull/1563)、[#1566](https://github.com/Eun-si123/teamforge-unity-collab/pull/1566)）は main に統合され、関連する Unity/Windows ソース CI が通過しました。標準 Prefab 配置、Component の追加・削除、インスタンス内の変更も一部統合済みです。任意のコンポーネント・アセットや物理 PC 2 台での完全な Unity 切り替えは未検証です。以下は日付時点の記録です。r11 は不変で **FIELD BLOCKED** のままです。[最新の根拠](STATUS.md)。

2026-12-25 の追加更新：#1598 と #1602 が main に統合されました。対応する Material・設定アセットの値、Scene Environment、Unity YAML アセットの作成、Prefab・アニメーション関連ファイルの保存変更を、機能を交渉した接続で共有します。エンコード済みアセットファイルメッセージの上限は 49,152 バイトで、大きいファイルや非対応ファイルは Project Baseline を待ちます。3 つのリアルタイム Editor CI で指定された 7 ケースがすべて成功しました（21/21）。任意のアセット、実際のスクリプト再コンパイル、新しい ZIP、物理 PC 2 台の検証ではありません。 [#1598](https://github.com/Eun-si123/teamforge-unity-collab/pull/1598) · [#1602](https://github.com/Eun-si123/teamforge-unity-collab/pull/1602) · [CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51773504411).

[#1607](https://github.com/Eun-si123/teamforge-unity-collab/pull/1607) が main に統合されました。対応する画像・音声・モデル・フォント、対象アセットの移動や名前変更、通常の Hierarchy 編集と Play Mode・コンパイル後の再接続を拡張しました。同時の名前変更や移動では一方の編集が失われる場合があります。[main の Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51793479092) は8件すべて成功。制限と未検証項目は [最新の英語 STATUS](STATUS.md) を参照してください。新しい配布版や物理 PC 2 台の検証ではありません。

その後 [#1608](https://github.com/Eun-si123/teamforge-unity-collab/pull/1608) が統合され、新規保存 Scene の対応範囲内の共有、Tilemap の描画、Scene の切り替えと再接続が拡張されました。[PR の Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51807214393) は8/8成功。サイズ制限とローカル Scene 削除時の未修正問題は [英語 STATUS](STATUS.md) を参照してください。新しい配布版や物理 PC 2 台の検証ではありません。

2026-12-25 UTC のソース更新：以下の PR がマージされ、main の Unity CI は8件すべて成功しました。対応する Tilemap、Play Mode 後の再接続、共有グループ削除時に残ったオブジェクトの保持、対応する Unity データアセットの保存時共有が拡張されました。新しいパッケージや物理 PC 2台での検証ではありません。[STATUS](STATUS.md) を参照してください。 [#1609](https://github.com/Eun-si123/teamforge-unity-collab/pull/1609) · [#1610](https://github.com/Eun-si123/teamforge-unity-collab/pull/1610) · [Unity CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/51829849791)

**リリース前に残っている実機検証：** 公開済み r11 の ZIP は自動検証に合格しましたが、実機で確認できるのは r11 に含まれる M1–M4 に限られます。その後のソース修正や新しい [Test Lab の編集比較](TEST_LAB.md#compare-selected-edits-between-editors) は含まれません。編集比較も含めて一度に検証するには、該当機能を含み、ZIP の検証を終えた新しい Windows 候補が利用可能になるまで待ち、2 台の実機で同じ候補を使います。両方で ZIP の SHA-256 を照合し、[実機検証チェックリスト](TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate) に沿って、通常の編集、保存後の再オープン、再接続、Coordinator の再起動、以前の Active コピーの保持を確認します。異なる候補の結果は混在させません。公開判定は **FIELD BLOCKED** のままです。

**2026-12-12 UTC:** ソースの更新（r11 には未収録）。[#1151](https://github.com/Eun-si123/teamforge-unity-collab/pull/1151) は Capsule と Cylinder の標準作成と対応 Collider を追加しました。Unity 3 バージョンの自動テストで、作成、元の CapsuleCollider の再利用、TeamForge の共有削除を確認しました。各形状を編集して保存・再表示する全手順、標準削除の全ケース、実際の URP/HDRP プロジェクト、物理 PC 2 台は未検証です。M5 は部分実装です。[#1149](https://github.com/Eun-si123/teamforge-unity-collab/pull/1149) の Host プレビューはアセットの移動候補を表示し、[#1150](https://github.com/Eun-si123/teamforge-unity-collab/pull/1150) は比較できた場合に保存済みのローカル変更件数を Guest に表示します。適用前に変更を検知すると旧プロジェクトを保ち、再確認を求めます。自動マージ、稼働中の永続 M4 セッションの基準切り替え、一般の Prefab の新規配置の同期には未対応です。最新配布 ZIP は r11 で、公開判定は **FIELD BLOCKED** のままです。 対応しない古いプラグインには互換性のない状態を送りません。

[#1218](https://github.com/Eun-si123/teamforge-unity-collab/pull/1218) · [#1219](https://github.com/Eun-si123/teamforge-unity-collab/pull/1219): main のソースのみ（r11 には未収録）：Unity 3 バージョンで、4 種類の標準形状の複製に無効状態、対応する組み込み Tag・Layer、Static 設定、Collider が保持されることを確認しました。プロジェクト独自の設定と物理 PC 2 台での検証は対象外です。 サーバーとの一連のテストに使ったのは設定を変更した Cube の複製で、4 種類すべてでは共有を許可する条件を確認しました。

**2026-12-11 の後続ソースチェックポイント（リリースではありません）:** [#1143](https://github.com/Eun-si123/teamforge-unity-collab/issues/1143) は未完了です。現時点のソースとテスト結果が対象とするワークフローは次のとおりです。

| 通常の Unity 操作 | 現在の対象範囲 | 確認済みの範囲 |
| --- | --- | --- |
| 保存済みの既存 Prefab インスタンスを編集する | 名前の変更、アクティブ状態のチェックボックス、Tag/Layer/Static は共有でき、プロパティのオーバーライドとして記録されます。展開せずに親の変更、並べ替え、削除ができるのは最外層のルートだけです。Unity 標準操作による新規インスタンスの作成、Prefab Mode 内での編集、Editor のクラッシュ時に進行中だったインスタンス編集の復旧は含みません。 | [#1170](https://github.com/Eun-si123/teamforge-unity-collab/pull/1170) の Unity 3 バージョンの EditMode テストでは、名前変更とオーバーライド、内部オブジェクトの配置変更の拒否、追いつき時の子先行・ルート先行双方の削除を確認しました。 |
| Guest がローカルの子を追加した状態で、共有された保存済み Prefab のルートを削除する | リアルタイム適用時も追いつき時も、ローカルで追加された子 GameObject を巻き込む前に TeamForge が削除を拒否します。拒否された操作の自動再試行や、未公開の Component・プロパティ編集すべての保護は行いません。 | [#1171](https://github.com/Eun-si123/teamforge-unity-collab/pull/1171) の Unity 3 バージョンの EditMode テストでは、Primitive Template Sync がない場合の両経路と、ローカルの追加分を削除した後の再試行を確認しました。 |
| 大規模な Hierarchy や、途中参加者向けの移動スナップショットを共有する | 分割送受信機能をネゴシエーション済みの Editor は、Hierarchy の初期データを送信し、1 メッセージに収まらない Hierarchy または Transform のスナップショットを受信できます。レコード数とバイト数には別々の上限があります。互換性と Collider の参加条件も別に適用され、すべての大規模 Scene が参加できるわけではありません。 | [#1166](https://github.com/Eun-si123/teamforge-unity-collab/pull/1166)、[#1168](https://github.com/Eun-si123/teamforge-unity-collab/pull/1168)：Unity のメッセージ振り分けとサーバー側の途中参加を確認しました。物理マシン上の 2 つの Editor による大規模 Scene 全体の検証は未実施です。 |

これらは `main` のソースと自動テストの結果であり、r11 パッケージの更新や、PC 2 台での新たな実機受け入れ検証ではありません。以下の以前のチェックポイントは旧上限を記録したものであり、現在の分割 Hierarchy の上限ではありません。

> 2026-12-11 のソース更新（新しいリリースではありません）：#1153 は GameObject のアクティブ チェックボックスを Editor 間で共有し、永続復旧でも保持します。#1155 は非アクティブなオブジェクトを表現できない旧版の Hierarchy Editor を拒否します。#1154 と #1157 により、Box/SphereCollider が 512 個までの実際の保存済み Scene が Collider 共同編集に参加できます。以前は Collider 約 250 個、または描画オブジェクト約 1,200 個で拒否されていました。#1156 により、1 つの Session で移動を共有できる異なるオブジェクトが 512 個から約 1,500 個に増え、永続チェックポイントの上限は 8 MiB になりました。Hierarchy 同期は 1 つの Session で GameObject を最大 2,048 個までしか保持しないため、それを超える Scene はまだ Collider 共同編集に参加できません。根拠は Node テストと、Editor 1 台と Node Peer による Unity CI のみです。この更新は以下の古い記述より優先されます。状態は引き続き FIELD BLOCKED です。[STATUS.md](STATUS.md)

> 2026-12-10 のソース更新（新しいリリースではありません）：M1–M5 の統合候補 #620 と #817 はマージされずにクローズされました（2026-12-05、2026-12-08）。そのため main には実行中の M4→M5 切り替えがなく、永続化された M4 Session を実行中の Coordinator は、Session を継続したまま Baseline を変更する要求を引き続き拒否します。#1124（2026-12-10 にマージ）以降、main のパッケージ版 Unity Host フローは M1–M4 を既定で有効にし、変更された Baseline を公開するときは以前の Session ストアを削除せずにアーカイブへ移動します。r11 にはこの変更がなく、Unity Editor 2 台や物理 PC での検証もまだありません。r11（2026-11-21）以降の新パッケージはなく、r10（2026-11-04）以降、物理 Windows PC 2 台でのテストも行われていません。#1144 はこの既定有効の経路を拡張しました。共有 Cube/Sphere の作成でレンダーパイプラインの既定マテリアルを使えます（最小構成の Scriptable Render Pipeline で検証しており、実際の URP/HDRP プロジェクトは未検証です）。また、共有された親の下に作った Cube/Sphere も親のレイヤーで共有され、Collider の値は ±100,000 まで受け付け、保存済み Scene を開いた Editor は接続すると自動で Collider 共同編集に参加します。マテリアルや Collider が対応する既定値と異なる複製は、他の Editor に空のオブジェクトとして送らず、ローカルに残します。この時点では、他のプリミティブ形状、Unity の標準操作による Prefab インスタンスの配置、複数 Scene の編集は未対応でした。根拠は Editor 1 台と Node Peer による Unity CI のみです。この更新は以下の古い記述より優先されます。状態は引き続き FIELD BLOCKED です。[STATUS.md](STATUS.md)

> 2026-11-26 のソース更新（新しいリリースではありません）：#643 の Transform ロック再取得修正と #617・#618 の実機証拠検証強化は main に統合済みです。M1–M4（選択式 SQLite 復旧を含む）は r11 に収録され、正確な ZIP の自動検証は合格しました。r10 は変更されていません。物理 Windows Editor 2 台、インストール済み ZIP の同一性、長時間負荷の新機能検証は未実施です。M5 は Host の保存変更プレビュー #586 と署名付き Guest 更新確認 #578 まで部分実装済みで、統合 #620 は未統合のドラフトです。稼働中の M4→M5 切り替えや任意の Prefab のライブ同期は未完成です。以下の旧記述は日付付きの翻訳記録であり、この更新が優先されます。状態は FIELD BLOCKED のままです。 [STATUS.md](STATUS.md)

> **2026-11-22 ソース更新（新しいリリースではありません）：** PR #578、#611、#610、#613、#608 はソースの main にマージ済みです。#612 もマージ済みで、Unity の通常操作を拡張する #607 はドラフトです。外部 Prefab のリアルタイム同期と Windows Editor 2 台での実機検証は未完了です。配布済み r11 ZIP は変更されず、公開準備状況は **FIELD BLOCKED** のままです。詳細は[英語の最新状況](STATUS.md)を参照してください。

> **r11 release update (2026-11-21):** [r11 Windows test ZIP](https://github.com/Eun-si123/teamforge-unity-collab/releases/tag/v0.5.1-prealpha-wp5.1-r11) passed exact ZIP validation, but new M1–M4 functions have NOT passed two-physical-PC Windows tests; **FIELD BLOCKED** remains. The text below is a dated translation snapshot; refer to the [current English STATUS](STATUS.md) for up-to-date claims.

[English](STATUS.md) · [仕組み](HOW_IT_WORKS.ja.md)

_英語の基準文書 `STATUS.md` の 2026-11-20 版と照合したプレビュー翻訳です。詳細な証拠・Issue・最新の判断では英語版を基準にしてください。_

**2026-11-20 ソース状況更新：** M4（#572）の選択式 SQLite Session 永続復旧が main に統合されました。r9/r10 の実際の Windows PC 2 台での基本協業・再接続テストはすでに実施され、PASS と報告されています。ただし新しい M4 はそのテスト対象外です。公開済み r10 ZIP は変更されず、リリース準備は **FIELD BLOCKED** のままです。


> **初期公開プレビューです。重要な Unity Project の唯一のコピーや復旧手段として TeamForge を使わないでください。** バックアップを維持し、できれば破棄可能な Project で試してください。

> **2026-10-20 r9 field evidence:** Published r9 passed exact-release validation; user-reported two-PC basic collaboration and Guest reconnect PASS. Full recovery/negative field gate remains BLOCKED. [Current detail](https://github.com/Eun-si123/teamforge-unity-collab/blob/main/docs/STATUS.md).
> **2026-11-04 r10 user-reported two-PC field signal (not a package certification):** Basic Host/Guest collaboration, receive/reconnect, access-code rejection and one long destination were reported PASS; separate installed ZIP hashes were **not** checked on both machines. The published r10 ZIP passed [automated Exact Release Validation #41630492102](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/41630492102), but an actual Guest Wi-Fi/NIC outage was **NOT RUN** ([#457](https://github.com/Eun-si123/teamforge-unity-collab/issues/457)) and repeated Launcher startup exposed a defect (fixed in later source [#456](https://github.com/Eun-si123/teamforge-unity-collab/pull/456), **not** in r10). Full field readiness is **FIELD BLOCKED**. [Dated evidence](PHYSICAL_FIELD_EVIDENCE_2026-11-04_R10.md).

## 現在の概要

- 製品系列: `0.5.1`
- ソース系列: `0.5.1-wp5.1-path-resilience`
- 最新公開候補: `v0.5.1-prealpha-wp5.1-r12`
- r12 ソース commit: `a35100dda4658c1cda5e661834a64db4d7413629`
- Windows ZIP: `Unity-TeamForge-0.5.1-WP5.1-path-resilience-candidate-r12-win-x64.zip`
- SHA-256: `29e31f1400686a4007df0e70999cbb4e221be6ebaab5388e4df370ed35421063`
- 対象: Windows x64
- リリース準備状態: **FIELD BLOCKED**
- Unity 系列: `6000.3`（記録済み test Editor: `6000.3.21f1`）
- Realtime / Project Transfer / Project Manifest: **v1**

## M1 ソース統合：Collider の共同編集

M1 は明示的に有効化するソース機能で、公開済み r10 ZIP には含まれません。保存済みの非 Prefab Scene にある BoxCollider/SphereCollider の trigger・center・size/radius を、署名付き Scene/meta の実データ検証 → Server Authority → WebSocket → Unity Editor の経路で共有します。最初の検証後は未保存の Scene でもサーバーの runtime ledger、共通 revision/history、GameObject lock を使って連続編集できます。Collider Collaboration ウィンドウでは、自分の変更だけを対象とする条件付き Undo/Redo と、未確定のローカル値を確認して明示的に再送する復旧ボックスを提供します。サーバー確定、Editor 適用報告、ディスク保存は別の状態です。

証拠は四段階に分けます。**実装**：M1 は [PR #533](https://github.com/Eun-si123/teamforge-unity-collab/pull/533) で main に統合済みです。**自動検証**：実際の Node WebSocket テストが通過しました。**Unity 統合**：[正確なソースの CI](https://github.com/Eun-si123/teamforge-unity-collab/actions/runs/43329700733) では Unity Editor 1 個と Node peer による Collider 編集・条件付き Undo・再接続が PASS（3 バージョン）。この Linux 環境での Unity 実行は NOT RUN です。**パッケージ・Windows 実機**：物理 Editor 2 台と新しい配布物の検証は **NOT RUN**。公開済み r10 ZIP は変更されず、準備状態は **FIELD BLOCKED** のままです。M2 の追加・削除 [#559](https://github.com/Eun-si123/teamforge-unity-collab/pull/559) と遅延参加修正 [#565](https://github.com/Eun-si123/teamforge-unity-collab/pull/565) は 2026-11-18 に main に統合され、オプトインのソース機能になりました。3 つの Unity バージョンで実際の Editor 1 個＋Node peer の CI は PASS ですが、物理 Editor 2 台・新しいパッケージは **NOT RUN**。公開済み r10 には含まれません。 2026-11-19、M3 の標準 Cube/Sphere 共有生成・削除は PR #569 で main のオプトイン・ソース機能になりました。実際の Editor 1 個と Node peer の Unity CI は 3 バージョンで PASS（PR 検査 40 件）。物理 Editor 2 台・新規パッケージは NOT RUN、公開 r10 には含まれず FIELD BLOCKED のままです。

上限は Session ごとに Scene 1 個、メモリ保持 Session 128 個、Collider 512 個／プロパティ 1536 個、有限値 ±100／0–100 です。未対応フィールドはローカル専用です。Component 追加・削除、Prefab、参加済み Collider の所有オブジェクトや祖先の削除は M2 が必要で、この M1 経路では拒否します。編集者は互換機能をネゴシエートして参加する必要があります。全 peer の切断後も従来の ledger はメモリに残りますが、**M4 を有効にしなければサーバー再起動で失われます**。統合済みの選択式 M4 では、確定済み Session 状態を SQLite に保存します。Unity 2 Editor、3 人 late join、保存・再読込、8 Editor の 1 時間 soak、正確な Windows 配布物は別途未検証です。M2/M3/M4 はソースに統合済みです。新機能の実機検証は別途必要です。[最新の英語 STATUS](STATUS.md) と [実行設定](../server/README.md)を参照してください。

## r8 の公開と検証範囲

r8 は 2026-10-10 に公開され、PR #209 の Direct Seed の状態確認、検証済み Existing-Active の安全な再起動、Project root の入れ子防止が含まれます。公開済み ZIP は Windows Exact Release Validation（run 38019297086）に**合格**しましたが、**r8 を使用した実際の Windows PC 2 台での検証はまだ行っていません**。状態は引き続き **FIELD BLOCKED** です。以下の r7 の検証結果は当時の履歴であり、r8 の実機検証を意味しません。後からマージされた PR #217・#219 は r8 の ZIP に含まれません。

## r7 の証拠範囲

r7 は 2026-10-03 にcommit d88ca4c41ecf1f9cc7aa5d349960f407f158ce9a から公開され、公開後の Windows **Exact Release Validation** に合格しました。Release ZIP の SHA-256 と manifest 内の全ファイル hash、韓国語文字と空白を含む新規展開パス、同梱 Runtime/Node、Launcher の fail-closed 動作、Windows path resilience と実 junction の自動検査を確認しています。

これは **正確なパッケージに対する自動証拠**です。その後の物理試験では r6 Host と exact r7 Guest を使用し、既存 managed root を `destination_contains_unmanaged_content` なしで再利用できました。信頼済み Host LAN の Windows profile を Public から Private に変更すると、Publisher trust → Project receive → Unity 起動まで進み、ユーザーから TeamForge 接続成功が報告されました。ただし両 PC が exact r7 の試験、新規の非管理者 UAC onboarding、Seed port fallback、異常 process loss 後の物理 Project identity recovery はまだ未証明です。そのため FIELD BLOCKED のままです。

2026-08-31 に二台の Windows 実機で行った正確な r5 の試験結果は、当時実行した reconnect、late join、receive/resume、long-path、lock contention、Seed `5091`/転送の履歴証拠として引き続き有効です。r7 の公開は r5 の bytes や過去の結果を書き換えません。

## 後続の r7-on-Host ブロッカーと r8 再検証

後続の実機試験では、Host Ready のまま Direct Project Peer が見つからない `baseline_unavailable`、既存の verified Project を開く際の長いパスの `DirectoryNotFoundException`が確認されました。Source review では、Project UUID ディレクトリを Projects root に選ぶと UUID が入れ子になる可能性も判明しました。

PR #209 は 2026-10-08 に `main` にマージされ、修正は公開済み **r8 ZIP に含まれます**。r8 の Windows Exact Release Validation（run 38019297086）は通過していますが、実際の Windows PC 2 台での再検証はまだ必要です。Direct Seed が失われたときの Ready 解除、長いパスでの Existing-Active 再起動、Project UUID ディレクトリを Projects root に選んだ場合の拒否を確認してください。元の Seed 消失原因は未確定で、以前の mixed r6/r7 PASS は当時の範囲にのみ有効です。状態は **FIELD BLOCKED** のままです。

[PR #209](https://github.com/Eun-si123/teamforge-unity-collab/pull/209) · [English evidence/status](https://eun-si123.github.io/teamforge-unity-collab/status/#later-r7-on-host-blockers-now-packaged-for-r8-retest)

## 現在の機能範囲

Presence、Selection、Transform 同期、基本 lock/ownership、対応する Same-Scene Hierarchy 操作、直接 P2P Project transfer、診断/復旧 UX、Windows path resilience は実装済みまたは安定化中です。r7 には post-r5 の Windows firewall onboarding、使用不可/競合 Seed port fallback、Windows Project identity crash recovery、追加 diagnostics、`TeamForge · Locked by <owner>` SceneView feedback が含まれます。

一般的な Component/Inspector 同期、Prefab/一般 Asset collaboration、自動 Internet NAT traversal/relay は未対応です。M4 の選択式 Session 永続復旧はソースに実装済みですが、新配布物と実際の二台の Editor では未検証です。

## 残る実地検証

1. 両方の PC で SHA-256 を確認し、同じ r12 ZIP で実機検証の手順を実施してください。 [Test Lab](TEST_LAB.md#suggested-one-batch-physical-validation-for-the-next-exact-windows-candidate)

### 過去の記録（r11 以前）

r11 で検証する場合は、r11 固有の確認に限る。

1. **正確な r11** を二台の Windows PC に新規展開し、Firewall onboarding/UAC、Private + `LocalSubnet` の狭い rule と lifecycle を確認する。
2. 優先 Seed port を使用不可/競合状態にし、fallback 後に実際に通知された endpoint が到達可能であること、Host Stop/Start と新規 Guest transfer を確認する。
3. Project identity 作成/更新中の異常な process loss 後に安全に再開できること、曖昧/競合 identity が引き続き fail closed になることを確認する。
4. Fresh Host → Fresh Guest → Unity realtime smoke を実行し、他 Peer が lock を持つときの表示が理解でき、release/takeover 後に正しく消えることを確認する。
5. #182 は間欠的 CI 監視として残し、再発時に retry/skip で隠さない。#79 は transient SceneView edit の UX follow-up として残す。

## 情報の基準

機能・blocker・証拠の詳細は [English STATUS](STATUS.md)、正確な選定値は [`release-contract.json`](../release-contract.json)、公開 byte identity は [`builds/README.md`](../builds/README.md) と GitHub Release SHA-256 を参照してください。
