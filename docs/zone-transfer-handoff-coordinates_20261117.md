# ゾーン転送時のハンドオフ座標 調査まとめ（引き継ぎ用）

- 作成日: 2026-11-17
- 種別: 調査記録（製品コード変更なし・照合訂正反映済み）
- 対象: SeamlessMMO / ゾーン転送（Zone Transfer）の出現座標
- 想定読者: この会話の文脈を持たない別のAI・開発者

---

## 0. 30秒で分かる要約

- ゾーン転送で使われる出現座標は**「転送要求を出した瞬間の退出位置」**。入り口座標ではない（コードで確認済み）。
- 症状「境界から出た瞬間に入り口へ戻る」は、**要求時点の座標で固定されるため、到着までの移動分（実測3〜5m）が後ろにずれる**ことで説明できる。
- **prewarm は座標合わせをしていない**。Legacy 経路（`ClientJoin`）では「転送先にアバターを先に作って物理停止しておき、成立時に本転送の座標で上書きする」仕組みであり、現行の Remote 経路（`GatewayProgressMode.Remote` / `ClientJoin2`）では Gateway の `CompletePrewarm` が即リターンするため事前生成自体が行われない。
- パケットには**位置1点と瞬間速度しか入っておらず、時刻・移動量がない**。クライアントも位置を送らないため、突き合わせる経路が存在しない。
- 改善するなら「成立時に送信元の最新位置を転送先へ一報する」が、サーバー主権を保てて実装も小さい（Remote 経路では `TransferDrain` / ハンドオフ整合との調整が必要）。

---

## 1. 依頼と調査範囲

**依頼**：「ゾーン遷移エリアに入って出るとき、入り口の座標に移動していないか。ちゃんと出た座標になっているか」

**範囲**：読み取り調査のみ。製品コードへの変更はしていない。以下の結論はすべてソースとログに基づく。推測には「推測」と明記した。

---

## 2. 用語

| 用語 | 意味 |
|---|---|
| ハンドオフ座標 | 転送先でプレイヤーを配置する座標 |
| prewarm（プレウォーム） | Legacy 経路で転送先ゾーンにアバターを事前生成し、物理停止で待機させる仕組み（現行 Remote 経路では Gateway 側で無効化） |
| 要求時座標 | `RequestZoneTransfer` を呼んだ瞬間に取得した位置 |
| 成立時 | Legacy 経路では転送先が `TransferReady` を返しリンク切替した瞬間。Remote 経路では `ZoneTransferCommit2Packet` 後に転送先が `ActivatePreparedRemoteTransferAsync` を完了して `ZoneTransferActivated2Packet` を返し、Gateway がリンク・binding を切り替えた瞬間 |
| seam | ゾーンの所有権が切り替わる境界線（StarterTown は x=-10） |
| 境界帯 | 物理判定用の箱。StarterTown は幅4m（x=-12〜-8） |

---

## 3. 現行の転送座標フロー（確定事実）

### 3-1. 境界トリガー経由（一般ゾーン）

1. `unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs:102-108`
   前フレーム境界内にいたセッションのうち、今回外に出たものを抽出。`TryGetEntityPosition` で**現在位置（＝退出位置）**を取得。
2. 同 `:402-418` — 入口位置 `insidePosition` は `exitDelta = exitPosition - insidePosition` の算出（`:402`）から `Debug.Log` の出力（`:412, 418`）にのみ使用。実際の方向判定 `IsExitTowardTransfer`（`:408, 479-488`）は境界ボックスの退出面 `transferExitPlane` と `exitPosition` のみで判定する。
3. 同 `:417-419`
   ```csharp
   Vector3 handoffPosition = exitPosition;
   gatewayConnecter.RequestZoneTransfer(sessionId, handoffPosition, GetEntityVelocity(entityId), targetZoneName);
   ```
   → **入口座標は転送に渡らない。**
4. `GatewayConnector.cs:4100-4136` — `ZoneTransferRequestPacket.SpawnX/Y/Z` にそのまま格納。
5. `backend/gateway/GatewayServer/GatewayServer.cs:7568-7667`（`OnZoneTransferRequest`） — `PendingJoin` に保持し、`CompleteHandoff`（`:8569-8582`）で Remote / Legacy 経路へ分岐。
6. `GatewayServer.cs:10316-10329`（`TryTranslateJoin`） — 送信元フレーム→転送先フレームへ**一度だけ**変換（Remote 経路は `GatewayTransferOrchestrationHostBinding.cs:141-142`、Legacy 経路は `GatewayServer.cs:8609` から呼ばれる）。
7. **現行 Remote 経路（`GatewayProgressMode.Remote` / `ClientJoin2Packet`）**：
   - `backend/gateway/GatewayServer/GatewayTransferOrchestrationHostBinding.cs:121-183`（`TryBeginRemoteTransfer`） — 変換後座標を `ClientJoin2Packet.SpawnX/Y/Z` に固定し、準備完了後に送信（`:203-204`）。
   - 転送先 `GatewayConnector.cs:2706-2752`（`ActivatePreparedRemoteTransferAsync`） — `join.SpawnX/Y/Z` で実体を生成し `movement.Teleport(spawn)` で配置（`:2714, 2722`）。**`SnapToGround(0.5f)` は行わない。**
8. **Legacy 経路（`ClientJoinPacket`）**：
   - `GatewayServer.cs:8615-8630` — `ClientJoinPacket` で送信。
   - 転送先 `GatewayConnector.cs:3589-3648`（`ActivatePrewarmedPlayer`、または非 prewarm 時は `SpawnPlayerAsync` `:3512-3528`） — `movement.Teleport(spawnPos)` で配置。`ActivatePrewarmedPlayer` では `velocity.y <= 0` のとき `SnapToGround(0.5f)`（`:3630-3631`）により**Y のみ最大0.5m補正、X/Z は保持**。

### 3-2. StarterTown の router 経由（別系統）

`unity/Assets/_Server/Scripts/StarterTownZoneRouter.cs:83-113`

- 位置の所有権で転送先を決定（`ResolveTransferTarget` `:268-275`）。
- `_gateway.RequestZoneTransfer(sessionId, currentPosition, velocity, transferTarget)` — **現在位置**を渡す。
- 境界帯の出口面を待たず、**seam（x=-10）を越えた時点**で転送する。
- 再試行は3秒後（`:14 RetryPendingTransferAfterSeconds = 3f`）。

> 補足：`GatewayServer.cs:7606-7613` により、転送保留中の重複要求は**破棄または延期**される。二重配置は Gateway レベルでは防がれている。

### 3-3. クライアント側の受け取り

`unity/Assets/_Client/Scripts/System/ClientEntitySystem.cs:11, 246-249`

```csharp
private const float MaxSmoothTransferDistance = 2f;
Vector3 reusePosition = Vector3.Distance(currentPosition, position) <= MaxSmoothTransferDistance
    ? currentPosition   // 2m以内 → クライアントの現在位置を維持
    : position;         // 2m超   → サーバー指定位置へ移動（＝見た目の巻き戻り）
```

転送直後の補正は `ClientMovementSystem.cs:17-20, 224-225` により、0.18秒停止 → 0.8秒ブレンド（最大3m/s）。

---

## 4. prewarm の実際の役割（よくある誤解の訂正）

### 現行 Remote 経路（`GatewayProgressMode.Remote`）

- 送信元ゾーン（`ZoneBoundaryTrigger` / `StarterTownZoneRouter`）からは依然として `RequestZonePrewarm` が送信されるが、Gateway 側の `CompletePrewarm`（`GatewayServer.cs:8811-8812`）が先頭で即 `return` するため、**Remote 転送では事前アバター生成・停止自体を行わない**。
- 理由も同コメント（`:8807-8810`）に明記されている通り、Legacy `ClientJoin` で先行生成すると後続の `ClientJoin2` が重複セッション（`DuplicateSession`）として拒否されるため。

### Legacy 経路（`ClientJoinPacket`）

| 項目 | 実際 |
|---|---|
| 何をする | 転送先にアバターを**先に生成**し、`SetSimulationPaused(true)` で停止（`GatewayConnector.cs:3528`） |
| どこに置く | **境界進入時の座標**（`ZoneBoundaryTrigger.cs:224-227`）または 30m 手前（`StarterTownZoneRouter.cs:127-135, 13`） |
| 成立時 | その座標を**捨てて**、本転送の座標で上書き（`GatewayConnector.cs:3628`） |
| Gateway が保持するか | **保持して後続へ流用しない**。`CompletePrewarm`（`GatewayServer.cs:8804-8851`）は `session` に `PrewarmZonePeer` / `Id` / `Name` のみを記録し（`:8825-8827`）、座標は `TryTranslateJoin` で変換して `ClientJoinPacket(IsPrewarm=true)` へ詰めて送るだけ（`:8831-8848`） |
| クライアントは関知するか | **しない**。`unity/Assets/_Client` に prewarm の参照は存在しない |

設計意図はコードのコメントに明記されている（`GatewayConnector.cs:3626-3627`）。

```
// プレウォーム中は停止しているため、旧 Zone が確定した退出位置から一度だけ開始する。
```

`git log -S "prewarmPosition"` を全履歴に実行したが**ヒットなし**。「prewarm 座標を成立時に使う」実装は過去にも存在しない。

---

## 5. 症状「入り口に戻る」のメカニズム（3種類のズレ）

| # | 比べているもの | 閾値 | 超えたとき |
|---|---|---|---|
| **1. 転送時のズレ** | クライアントが今表示している位置 ↔ サーバーが決めた出現位置 | **2m** | 出現位置へ飛ぶ（今回の症状） |
| **2. サーバー内のズレ** | 要求時の座標 ↔ 成立時の実際の位置 | ― | その差がそのまま戻り量になる |
| **3. 毎フレームのズレ** | 予測位置 ↔ サーバースナップショット位置 | 0.12m / 4m | 0.12秒かけて寄せる / 4m以上で即テレポート（`ClientMovementSystem.cs:397, 402, 16`） |

**ズレが生まれる理由**

1. **時間差（主因）** — 要求を出してから成立まで歩き続ける。実測3〜5m（Outbox 遅延時はさらに増大）。
2. **サンプリング** — サーバーは `FixedUpdate` でしか位置を見ない（最大1ステップ分）。
3. **Y補正（Legacy 経路のみ）** — Legacy 経路の `ActivatePrewarmedPlayer`（`GatewayConnector.cs:3630-3631`）では成立時に `SnapToGround(0.5f)` で縦だけ最大0.5m動く（現行の Remote 経路 `ActivatePreparedRemoteTransferAsync` にはこの接地補正はない）。
4. 座標系変換は誤差ではない（正しく変換される。StarterTown は原点共通で実質0）。

**なぜ「入り口」に見えるか**
StarterTown は境界帯の出口ではなく seam で切るため、送られる座標が帯の**内側の縁**（x≈-9.9）になる。帯の真ん中まで歩いても、出現位置は帯の入口付近になる。

---

## 6. 実ログの証拠

対象：`outputs/b2-main-local-20261010/followthrough/incident-0742/logs/`（2026-10-09）

### 6-1. StarterTown → StarterTownEast の実転送座標

| セッション | 1回目（成立に使われた座標） | 2回目（3秒後の現在地） | 差 |
|---|---|---|---|
| 4dca0610 | -9.83 | -6.45 | 3.4m |
| 321e07dc | -9.91 | -5.38 | 4.5m |
| 41cb6e0b | -9.97 | -5.16 | 4.8m |
| 96e3fcfc | -9.87 | -5.67 | 4.2m |

- 2回目は `velocity=(0,0,0)`（＝移動終了後）。3秒リトライの挙動と一致。
- いずれも**入り口（x=-12側）ではなく、seam 直後**。

### 6-2. 転送先が同じ座標でスポーンしている

`StarterTownEast.out.log` では、`ClientJoin2 received: ... purpose=Transfer`（`:464, 583, 1289, 1431`）の後、StarterTownEast 自身が **`StarterTown` 向け**の prewarm 送信ログを出している（`:524, 623, 1329, 1471`）：

```text
[GatewayConnector] ZoneTransferRequest sent: sessionId=4dca0610-..., targetZoneName=StarterTown, isPrewarm=True, pos=(-9.83, 18.54, 93.00), velocity=(5.96, 0.69, -0.01)
```

これは転送先が受信した prewarm ではなく、**StarterTownEast 上に生成された直後の最初の `FixedUpdate` で、StarterTownEast 側の `StarterTownZoneRouter` が「境界 x=-10 から 30m 以内にいる」と判定し、元の `StarterTown` へ向けて送信した prewarm 要求の現在座標**である。記録値が **-9.83 / -9.91 / -9.97 / -9.87 と 1 回目の要求座標に完全一致**しているため、**成立時のスポーンには 1 回目の座標が使われた**ことが確定する。

### 6-3. 逆向き転送も正常

East → StarterTown の実転送は `-10.13` と `-14.45`。西へ歩いて出た位置であり、入り口座標への巻き戻しではない。

### 6-4. 2回目リクエストの Gateway 側での破棄（ログで確認済み）

`Gateway.out.log:73-76` に、セッション `96e3fcfc` の 1 回目（`-9.87`）と 2 回目（`-5.67`）の処理が記録されている：

```text
73: ZoneTransfer: request session=96e3fcfc-..., sourceZone=21/StarterTown, target=StarterTownEast, prewarm=False, pos=(-9.87,17.90,85.96)
74: ZoneTransfer: request session=96e3fcfc-..., sourceZone=23/StarterTownEast, target=StarterTown, prewarm=True, pos=(-9.87,17.90,85.96)
75: ZoneTransfer: request session=96e3fcfc-..., sourceZone=21/StarterTownEast, target=StarterTownEast, prewarm=False, pos=(-5.67,18.28,87.31)
76: ZoneTransfer: ignored request from non-authoritative zone session=96e3fcfc-..., sourceZone=21, currentZone=23
```

1 回目の要求で Gateway 上の権威ゾーンが `23 (StarterTownEast)` へ切り替わった後も、元ゾーン（`21: StarterTown`）の退役が `ZoneVisited` の永続化待ち等で遅れる間に 3 秒リトライが発火して 2 回目（`-5.67`）が送られ、`GatewayServer.cs:7587-7591`（`session.ZonePeer != peer`）によって **非権威ゾーンからの要求として破棄**されている。

### 6-5. `handoffPos=` ログの注意点と未取得ログ

- `GatewayConnector.cs:3647` の
  ```
  Client prewarm activated: ... position=..., handoffPos=...
  ```
  は **Legacy 経路（`ActivatePrewarmedPlayer`）専用**であり、2026-10-09 のログを含む **現行 Remote 経路（`ClientJoin2` → `ActivatePreparedRemoteTransferAsync` `:2706-2752`）ではそもそも出力されない**（当時のビルド未搭載が理由ではない）。
- さらに Legacy 経路であっても `:3628` で `movement.Teleport(spawnPos)` を実行した直後（`:3631` の `SnapToGround` 後）に出力するため、`position` と `handoffPos` の差は接地補正による Y 差しか出ず、要求時〜成立時の水平移動差（3〜5m）は記録されない。Remote 経路で実測差を記録するには、`ActivatePreparedRemoteTransferAsync` 周辺のログ追加またはクライアント側の毎フレーム位置記録が必要（クライアント側毎フレーム計測は別調査 `outputs/zone-transfer-investigation-20261010/README.md` で実施済み）。

---

## 7. 現行プロトコルで送られていないもの

`unity/Assets/_Server/Scripts/Packets/GatewayControlPackets.cs:693-705`（`ZoneTransferRequestPacket`）のフィールドは以下**のみ**。

```
SessionId / TargetZoneName / IsPrewarm / SpawnX,Y,Z / VelocityX,Y,Z
```

- **移動量（差分）のフィールドがない**
- **時刻（いつ撮ったか）のフィールドがない** → 受け取り側で経過分を再現できない
- コメントも「境界通過時のワールド座標。**新ゾーンでそのまま使用する**」

クライアント→サーバーの入力も `unity/Assets/_Shared/Scripts/Packets/MovementPackets.cs:11-18` の通り、**座標を持たない**（InputX/Y, IsJumping, IsSprinting のみ）。

> 結果：最新位置を知っているのは「送信元サーバー」と「クライアント」だけ。どちらも相手に伝えないため、突き合わせが発生しない。

なお Gateway は要求時刻を記録している（`GatewayServer.cs:7618 TransferStartTimeTicks`）が、用途は**メトリクスとタイムアウトのみ**（`8716-8720`）。位置補正には未使用。

---

## 8. サーバー主権とクライアント位置送信の可否

**結論：主権は守れる。** ただし「命令」ではなく「報告」として扱い、採用判断をサーバーが持つことが条件。

現在の主権の実体は**サーバー側で積分する移動仕様・速度上限**（`unity/Assets/_Shared/Scripts/Player/PlayerMovement.cs:10-11, 428-429` — 通常移動 `moveSpeed = 6f`、ダッシュ `sprintSpeed = 10f`、および `:348-366` の回避 `Dodge` は `ClampDodgeDistance` により最大 `12f` の即時移動）。サーバーは入力だけを受け取り自前で積分するため、チートしてもこれらサーバー側の移動規則が上限となる（単純な「6m/s 一律上限」ではない点に注意）。位置を受け取るとこの上限が消える。

**守るための4条件**

| 条件 | 内容 |
|---|---|
| ① 単発 | 転送ウィンドウ中のみ有効。通常移動では受け取らない |
| ② 範囲 | `最大速度（ダッシュ 10m/s や回避・スキル移動を考慮） × 経過時間 + 余裕` 以内のみ採用、超過は棄却 |
| ③ 所属 | 主張位置が転送先ゾーン領域内（かつ seam 付近）であること |
| ④ 最終決定はサーバー | `finalPos = serverPos + Clamp(clientPos - serverPos)` をサーバーが計算し、接地・コリジョンも再適用 |

**注意点**

- `unity/Assets/_Server/Scripts` にはクライアント申告位置を検証するコードが**現状存在しない**（検索してヒットなし）。新規実装になる。
- 時刻フィールドの追加が必要。
- 余裕（margin）や想定上限速度の設計を誤ると（例：6m/s 前提でダッシュを弾く等）、棄却が増えて「戻る」症状が再発する。

---

## 9. 改善案（実装は未着手）

| 案 | 内容 | 精度 | 変更規模 | 主権 |
|---|---|---|---|---|
| **① 成立時に最終位置を一報** | 送信元が確定位置を転送先へ送り、配置直前に反映 | ◎ | パケット1種追加 | 完全に維持 |
| **② Gateway で前進計算** | `位置 + 速度 × 経過時間`（材料は既にある） | △ 速度変化に弱い／行き過ぎリスク | 小 | 維持 |
| **③ クライアント位置を報告** | 4条件付きでクランプ採用 | ○ | 中（検証新規） | 条件付きで維持 |
| **④ クライアント常時維持** | 2m判定を外し常にクライアント位置を採用 | ○ 見た目は最良 | 小 | 低下（乖離し得る） |

**推奨順：① → ② → ③ → ④**
理由：症状の原因が「サーバーが既に知っているのに送っていない」ことなので、①が最も筋が良く、攻撃面も増えない。なお現行 Remote 経路で ① を実装する場合は、`TransferDrain`（元ゾーンの freeze 時点）や `ZoneTransferSkillHandoff` / `ClientJoin2` フローとの整合設計が必要（`outputs/zone-transfer-investigation-20261010/README.md` の修正方針も参照）。

---

## 10. 未検証・グレーゾーン（および照合で確定した点）

1. **クライアント実後退量（`incident-0742` 単体では未計測 / 別調査で実測あり）**：`incident-0742` のログにはクライアント座標の毎フレーム記録が無いが、同日の別調査 `outputs/zone-transfer-investigation-20261010/README.md` では実 Windows Unity Player 上の `LocalEntity.transform` を毎フレーム実測済み（連続走行で **3.125〜4.003m**、Outbox 5秒待機中の短時間往復で最大 **29.898m** の 1 フレーム後退、要求から `Activated` まで約 0.596 秒・Client owner spawn 反映まで約 0.637 秒）。ただし 2m 閾値境界の挙動や改善案実装後の実測は未実施。
2. **`handoff 位置 == 退出位置` を直接検証する自動テストは存在しない。** 近いテストは以下のみ。
   - `unity/Assets/Tests/EditMode/ZoneBoundaryTriggerTests.cs` — 転送面・方向判定
   - `unity/Assets/Tests/EditMode/GatewayConnectorTests.cs` — 転送時の座標保持
3. **（照合で確定）`StarterTownZoneRouter` と `ZoneBoundaryTrigger` は同一シーンで同時有効にならない。** `unity/Assets/Editor/StarterTownZones/StarterTownZoneStage3Installer.cs:270-275` で `StarterTownZoneRouter` を付与する際にシーン内の全 `ZoneBoundaryTrigger` を `boundary.enabled = false` で無効化し、同 `:673` の `ValidateGeneratedScene` でも有効な `ZoneBoundaryTrigger` が残っていれば失敗する検証が入っている。
4. **（照合で確定）2回目リクエストの Gateway 側処理は `Gateway.out.log:73-76` で確認済み。** §6-4 の通り、元ゾーン（zone 21）から 3 秒後に送られた 2 回目要求（`-5.67`）は、Gateway 上で既に権威が `currentZone=23` へ移っていたため `GatewayServer.cs:7587-7591` により `ignored request from non-authoritative zone` として破棄されている。

---

## 11. 次に読むべきファイル

| 目的 | ファイル |
|---|---|
| 転送要求の発生源 | `unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs`（102-108, 224-227, 402-419, 479-488, 511-521） |
| StarterTown の独自経路 | `unity/Assets/_Server/Scripts/StarterTownZoneRouter.cs`（13-14, 83-113, 127-135, 268-318） |
| StarterTown シーン構成・検証 | `unity/Assets/Editor/StarterTownZones/StarterTownZoneStage3Installer.cs`（270-275, 673） |
| 転送先の配置（Remote / Legacy） | `unity/Assets/_Server/Scripts/GatewayConnector.cs`（2706-2752, 3485-3529, 3589-3648, 3952-3966, 4100-4136） |
| Gateway の調停・変換・prewarm | `backend/gateway/GatewayServer/GatewayServer.cs`（7568-7667, 8569-8633, 8716-8720, 8804-8851, 10316-10329） |
| Gateway Remote 転送制御 | `backend/gateway/GatewayServer/GatewayTransferOrchestrationHostBinding.cs`（121-183, 201-220, 249-276, 374-412） |
| クライアントの受け取り | `unity/Assets/_Client/Scripts/System/ClientEntitySystem.cs`（11, 219-268） |
| クライアントの補正 | `unity/Assets/_Client/Scripts/System/ClientMovementSystem.cs`（13-20, 206-226, 384-416） |
| 移動速度・回避上限 | `unity/Assets/_Shared/Scripts/Player/PlayerMovement.cs`（10-11, 348-366, 428-429） |
| パケット定義 | `unity/Assets/_Server/Scripts/Packets/GatewayControlPackets.cs`（693-705）、`unity/Assets/_Shared/Scripts/Packets/MovementPackets.cs`（11-35） |
| 全体フロー・関連調査資料 | `docs/server_transition_flow.md`、`outputs/zone-transfer-investigation-20261010/README.md` |
| 実ログ | `outputs/b2-main-local-20261010/followthrough/incident-0742/logs/StarterTown*.out.log`、`Gateway.out.log`（45-47, 71-76） |

---

## 12. 注意事項

- 本調査は読み取り中心であり、**製品コードへの変更は加えていない**（本資料への照合訂正の反映のみ実施）。
- `docs/` 配下には既存の未コミット変更が多数ある。編集時は注意。
- 行番号は調査・照合時点（2026-11-17）のもの。コード変更後は再確認が必要。
- 「推測」と明記した箇所や未計測事項は、実機ログまたはテストで確定させること。**未検証を「確認済み」として扱わない。**
