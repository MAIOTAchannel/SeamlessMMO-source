# サーバー遷移（Zone Transfer）フロー 技術資料

最終確認: 2026-12-04（develop 6876b29f）

## 現行実装・配備の確認事項（2026-12-04）

## 対象

現行C++ Gateway/ZoneとProtocol 2のremote Progress転送を説明する。旧Unity Zoneの `GatewayConnector` と旧 `CompleteHandoff` / `TransferReady` だけでコミットする手順は現行本番フローではない。C#・Unity側は比較・互換試験用の実装として残る。

## 処理の順序

1. Gatewayはsourceのcurrent zone登録、有効admission、sessionとconsumerを照合する。`try_begin_remote_transfer` はprewarm/recovery要求を通常転送として処理しない。
2. destinationのplacementをprepareする。source/destinationのゾーン座標原点を使い、ローカル座標を引き継ぐ。skill handoffはpayload/hashとACKを照合する。
3. sourceのdrain完了を `ZoneTransferDrainReady2Packet` で受け、transfer identityと署名を検証する。有限のvelocityと入力状態を採用し、source entity IDも保持する。
4. Progressのswitchを行う。完了は対象phaseと照合し、失敗・retry・recovery requiredを分ける。単にReadyを受けたことだけで切替を確定しない。
5. switch後のcommitをdestinationへ送り、`ZoneTransferActivated2Packet` の照合後にactivatedへ進む。業務イベントのadmission/receiptと経路切替を混同しない。
6. source retirementを要求し、`ZoneTransferRetirementApplied2Packet` とhandoff payload hash、最終イベントsequence等を照合する。旧sourceの処理を閉じるまでが後始末の対象となる。

## コード上の入口

| 範囲 | 根拠 |
| --- | --- |
| 転送開始・座標frame | `server-cpp/gateway/src/transfer.cpp` |
| drain/skill ACK/activated/retirementの受信検査 | `server-cpp/gateway/src/transfer_receive.cpp` |
| Progress prepare/switch/cancel、retry、phase進行 | `server-cpp/gateway/src/transfer_pump.cpp` |
| 中断時の回復 | `server-cpp/gateway/src/transfer_recovery.cpp` |
| Zoneのprepare/commit/cancel・handoff受入 | `server-cpp/zone/src/transfer_control.cpp` |
| outbox drain・source retirement | `server-cpp/zone/src/outbox_transfer_drain.cpp`、`outbox_source_retirement.cpp` |

## 中断・ログアウト

転送途中のログアウトはplacementを閉じる経路を持つ（`f7c73760`）。switch中断やZone再起動後のadmission回復は `006b31e3`、転送先への回復引渡しは `b1f32ae0`、置換済みrecovery offerのrouting owner期限処理は `3b43b98f` で修正されている。これらはソース上の変更履歴であり、この文書更新で本番の障害試験を再実行した結果ではない。

## 確認項目と旧説明の扱い

双方向越境、連続入力・速度の継続、切断、destination再起動、ログアウト、再入場を確認する。source/destinationのtransfer tuple、世代、fence、receipt、最終event sequenceを対応付ける。

旧説明の一律8秒タイムアウト、2秒retiring猶予、3秒境界cooldownは、現行C++転送全体の保証値としては未確認: 別々のphase条件を持つため旧値を流用しない。クライアント再利用閾値2mは今回コードで再確認した。Unityクライアントの見た目と予測リセットの実機挙動も未確認: 本更新は静的照合のみ。

ダンジョン・ハウジング専用転送はバックエンドから撤去済み（2026-11-17, `ee5d1f44`）。座標の設計背景は [zone-transfer-handoff-coordinates_20261117.md](zone-transfer-handoff-coordinates_20261117.md) を参照する。

---


プレイヤーがゾーン境界コライダーに入ってから新ゾーンへ完全に移行するまでの、全処理フロー・関数・パケットをまとめた資料です。

---

## 全体アーキテクチャ

```mermaid
graph LR
    Client["Client\n(Unity)"]
    Gateway["Gateway Server\n(C++ / LiteNetLib互換)"]
    ZoneMgr["ZoneManager Server\n(C++ RPC)"]
    ZoneA["Zone Server A\n(C++ runtime)"]
    ZoneB["Zone Server B\n(C++ runtime)"]

    Client <-->|UDP / LiteNetLib| Gateway
    Gateway <-->|UDP / LiteNetLib| ZoneA
    Gateway <-->|UDP / LiteNetLib| ZoneB
    Gateway -->|gRPC-Web| ZoneMgr
    ZoneA -->|gRPC-Web| ZoneMgr
    ZoneB -->|gRPC-Web| ZoneMgr
```

> [!IMPORTANT]
> クライアントは **Gateway にのみ接続** し、ゾーンサーバーの存在を直接知りません。
> ゾーン遷移はクライアントから透過的に行われます。

---

## 主要ファイル一覧

> 現行照合: 元表はUnity/C#比較元の所在も残す。現行本番の対応先は冒頭のC++コード表。旧file URIの行番号は固定せず、関数名で検索する。

| レイヤー | ファイル | 役割 |
|---------|---------|------|
| **Zone Server** | [ZoneBoundaryTrigger.cs](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs) | 境界コライダーの物理検出・方向判定 |
| **Zone Server** | [GatewayConnector.cs](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/GatewayConnector.cs) | Gateway との通信・プレイヤー管理 |
| **Zone Server** | [ZoneManagerRegistrar.cs](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneManagerRegistrar.cs) | ZoneManager への登録・ハートビート |
| **Zone Server** | [Server.cs](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/Server.cs) | LiteNetLib サーバーブートストラップ |
| **Packets** | [GatewayControlPackets.cs](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/Packets/GatewayControlPackets.cs) | Zone↔Gateway 制御パケット定義 |
| **Gateway** | [GatewayServer.cs](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs) | ルーティング・転送オーケストレーション |
| **Gateway** | [GatewayState.cs](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayState.cs) | セッション・ゾーン接続の状態管理 |
| **ZoneManager** | [ZoneManagerServer.cs](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/ZoneManagerServer/ZoneManagerServer.cs) | ゾーン登録・GetZone 問い合わせ |
| **Client** | [ClientEntitySystem.cs](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Client/Scripts/System/ClientEntitySystem.cs) | クライアント側エンティティ管理・遷移処理 |

---

## フェーズ概要

> 現行照合: 検出→事前準備→権威切替→後始末という分解は維持する。現行remoteの切替はProtocol 2のprepare/drain/switch/activate/retireであり、以下の旧TransferReadyフローを現行経路に使わない。

ゾーン遷移は大きく **4 フェーズ** に分かれます：

```mermaid
flowchart TD
    A["Phase 1: 境界検出\n(ZoneBoundaryTrigger)"] --> B["Phase 2: プレウォーム\n(遷移先にエンティティ事前生成)"]
    B --> C["Phase 3: 転送要求 → コミット\n(Gateway がリレーリンク切替)"]
    C --> D["Phase 4: 後始末\n(旧ゾーンのエンティティ破棄)"]
```

---

## Phase 1: 境界コライダー検出

> 現行照合: 以下はUnity比較元の検出ロジックとscene設定。C++はworld-packから境界を読み込む。入口は `server-cpp/zone/src/world_scene.cpp` と転送制御。方向判定・バウンス抑制の仕様説明を残し、個々のscene数値とC++同等動作は未確認とする。

### 概要
プレイヤーが BoxCollider（トリガー）領域に入ると OverlapBox スキャンで検出し、離脱時に **方向判定** を行ってゾーン遷移を開始します。

### 関連クラス・関数

#### [ZoneBoundaryTrigger](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs)

| 関数 | 行 | 説明 |
|------|-----|------|
| [Awake()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L38-L47) | L38 | `GatewayConnector` と `BoxCollider` の参照取得 |
| [FixedUpdate()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L51-L73) | L51 | 毎物理フレームで OverlapBox → 退出セッション検出 → `TryRequestTransfer` |
| [CollectInsideSessions()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L78-L135) | L78 | `Physics.OverlapBoxNonAlloc` でボックス内エンティティを列挙。**新規進入時に `RequestZonePrewarm` を呼ぶ** |
| [TryGetSession()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L149-L163) | L149 | Collider → entityId → sessionId の変換 |
| [TryRequestTransfer()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L172-L199) | L172 | **方向判定**＋クールダウン判定 → `_connector.RequestZoneTransfer()` |
| [SuppressSessionUntilOutside()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L30-L34) | L30 | 遷移直後のバウンス防止（static HashSet で管理） |

### 詳細フロー

```mermaid
sequenceDiagram
    participant Player as プレイヤー
    participant ZBT as ZoneBoundaryTrigger
    participant GC as GatewayConnector
    
    Note over Player,ZBT: プレイヤーがコライダー領域に進入
    ZBT->>ZBT: FixedUpdate() → CollectInsideSessions()
    ZBT->>ZBT: Physics.OverlapBoxNonAlloc()
    ZBT->>ZBT: 新規進入を検出（wasInside == false）
    ZBT->>GC: RequestZonePrewarm(sessionId, position, velocity, targetZoneName)
    Note over ZBT: _prewarmedSessions に追加
    
    Note over Player,ZBT: プレイヤーがコライダー領域から退出
    ZBT->>ZBT: FixedUpdate() → currentInside にセッション無し
    ZBT->>ZBT: TryRequestTransfer()
    
    ZBT->>ZBT: 方向判定（exitSideDistance >= minExitDistance）
    alt 遷移先方向へ抜けた
        ZBT->>GC: RequestZoneTransfer(sessionId, position, velocity, targetZoneName)
    else 遷移元方向へ戻った
        ZBT->>GC: CancelZonePrewarm(sessionId)
        Note over ZBT: ログ: "Ignored exit on source side"
    end
```

### 方向判定ロジック（[TryRequestTransfer](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L172-L199)）

```csharp
// 境界中心からの退出位置を required 方向に射影
Vector3 boundaryCenter = transform.TransformPoint(_boxCollider.center);
float exitSideDistance = Vector3.Dot(exitPosition - boundaryCenter, requiredDirection);
if (exitSideDistance < minExitDistance)  // → 戻った場合は遷移しない
```

- `transferExitDirection`（Inspector で設定）を正規化して `requiredDirection` とする
- **退出位置がコライダー中心から見て遷移先方向に `minExitDistance`（デフォルト 0.05m）以上** であれば転送を開始

### 遷移抑制（バウンス防止）

遷移完了後、プレイヤーが新ゾーンの境界コライダー内にスポーンされた場合、即座に再遷移しないように [SuppressSessionUntilOutside](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/ZoneBoundaryTrigger.cs#L30-L34) で抑制します。

| 関数 | 説明 |
|------|------|
| `SuppressSessionUntilOutside(sessionId)` | static HashSet `SuppressedUntilOutside` にセッションを追加 |
| `CollectInsideSessions()` 内チェック | 抑制中のセッションは `currentInside` に含めない |
| `CollectInsideSessions()` 末尾クリーンアップ | コライダー外に出たら抑制解除 |

---

## Phase 2: プレウォーム（事前エンティティ生成）

> 現行照合: 以下のGatewayConnector、物理停止、prewarm管理はUnity/C#比較元の詳細。現行remote転送はdestination placement prepareとadmissionで受入を管理する。prewarm要求を通常remote transferとして扱わないことは `try_begin_remote_transfer` で検査される。旧経路のCompletePrewarmをC++関数名として読み替えない。

### 概要
プレイヤーが境界コライダーに **入った瞬間** に遷移先ゾーンサーバーへプレウォーム要求を送り、エンティティを **物理停止状態で事前生成** しておきます。これにより実際の遷移時にインスタンシエートの待ち時間が発生しません。

### 関数呼び出しチェーン

```
ZoneBoundaryTrigger.CollectInsideSessions()     ← 新規進入検出
  └→ GatewayConnector.RequestZonePrewarm()       ← Zone→Gateway パケット送信
      └→ GatewayConnector.SendZoneTransferRequest(isPrewarm: true)
          └→ Server.SendControlPacket(ZoneTransferRequestPacket)  ← LiteNetLib 送信
```

### Gateway 側のプレウォーム処理

[GatewayServer.OnZoneTransferRequest()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs#L331-L441):

```
OnZoneTransferRequest(packet, peer)    ← Zone から受信
  ├→ QueryZone(preferredZoneName)      ← ZoneManager に gRPC 問い合わせ
  └→ CompletePrewarm(pending, zone)    ← 遷移先ゾーンが既知の場合
```

[GatewayServer.CompletePrewarm()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs#L586-L620):

```
CompletePrewarm(pending, nextZone)
  ├→ session.PrewarmZonePeer = nextZone.Peer      ← 状態記録
  └→ SendControl(nextZone.Peer, ClientJoinPacket{IsPrewarm=true})  ← 遷移先ゾーンへ通知
```

### 遷移先ゾーンのプレウォーム受入

[GatewayConnector.OnClientJoin()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/GatewayConnector.cs#L156-L170) → [SpawnPlayerAsync()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/GatewayConnector.cs#L172-L237):

```
OnClientJoin(packet{IsPrewarm=true})
  └→ SpawnPlayerAsync(isPrewarm=true)
      ├→ SuppressSessionUntilOutside(sessionId)     ← バウンス防止
      ├→ NetworkEntitySpawner.InstantiateAsync()      ← エンティティ生成
      ├→ movement.Teleport(spawnPos)                  ← 位置設定
      ├→ movement.SetSimulationPaused(true)           ← 物理停止
      ├→ _prewarmedSessions.Add(sessionId)            ← プレウォーム管理
      └→ SendTransferReady(sessionId)                 ← Ready 通知を Gateway へ
```

> [!NOTE]
> プレウォーム中のエンティティは `SetSimulationPaused(true)` により物理シミュレーション停止状態です。
> `_prewarmedSessions` に含まれるセッションにはゲームプレイパケットが送信されません（[SendTargetedPacket](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/GatewayConnector.cs#L419-L436) の冒頭ガード）。

### プレウォームキャンセル

プレイヤーが遷移元方向に戻った場合：

```
ZoneBoundaryTrigger.TryRequestTransfer() → 方向判定失敗
  └→ GatewayConnector.CancelZonePrewarm(sessionId)
      └→ Server.SendControlPacket(ZonePrewarmCancelPacket)
          └→ (Gateway) OnZonePrewarmCancel()
              └→ SendControl(prewarmZonePeer, ClientLeavePacket)  ← プレウォーム先のエンティティ破棄
```

---

## Phase 3: 転送要求 → リレーリンク切替（コミット）

> 現行照合: 旧TransferReady単独によるcommit経路は撤去済み（2026-11-17, `35c9aa55`）。以下の図・関数表は旧経路との比較用に残すが、現行のcommit条件ではない。現行ではsource drain→Progress switch→destination commit/activateを検証し、`transfer_receive.cpp` のactivatedでsessionのzone_peer/current_zoneを更新しpeer linkを切り替える。

### 概要
プレイヤーが境界コライダーを遷移先方向に抜けたとき、実際のゾーン転送が開始されます。Gateway がオーケストレーターとして、新旧ゾーンの切り替えを **TransferReady パケット受信時にアトミックにコミット** します。

### 関数呼び出しチェーン

```
ZoneBoundaryTrigger.TryRequestTransfer()   ← 方向判定成功
  └→ GatewayConnector.RequestZoneTransfer()
      └→ SendZoneTransferRequest(isPrewarm: false)
          └→ Server.SendControlPacket(ZoneTransferRequestPacket)
```

### シーケンス図（現行Protocol 2）

```mermaid
sequenceDiagram
    participant ZoneA as Zone A (source)
    participant GW as Gateway C++
    participant Progress as Progress
    participant ZoneB as Zone B (destination)
    participant Client as Client

    ZoneA->>GW: 境界の転送要求
    GW->>GW: source admission / current registration / owner検証
    GW->>Progress: destination placement prepare
    Progress-->>GW: prepared / retry / rejected
    GW->>ZoneB: destination準備・skill handoff
    ZoneB-->>GW: ZoneTransferSkillHandoffAck2 (payload/hash)
    GW->>ZoneA: source drain要求
    ZoneA-->>GW: ZoneTransferDrainReady2 (motion/input/sequence)
    GW->>GW: identity / MAC / finite motion検査
    GW->>Progress: switch zone placement
    Progress-->>GW: switched / retry / recovery required
    GW->>ZoneB: destination commit
    ZoneB-->>GW: ZoneTransferActivated2
    GW->>GW: activate検査・adopt active placement
    GW->>GW: zone_peer/current_zone更新・peer link切替
    GW->>Client: destinationからのゲームプレイ中継
    GW->>ZoneA: source retirement要求
    ZoneA-->>GW: ZoneTransferRetirementApplied2
    GW->>GW: payload hash / final event sequence照合
```

switch完了前後で失敗時の扱いが変わる。Progressの正本変更とクライアント入力経路の切替を一つのReady通知で代用しない。activatedでownerとdestination peerを照合してから現在Zoneを更新する。

### Gateway の状態遷移（現行の主要phase）

`HostTransferPhase` とplacement側phaseを分けて管理する。概略は以下の通り。

```mermaid
stateDiagram-v2
    [*] --> Prepared: placement prepare成功
    Prepared --> HandoffSent: skill handoff
    HandoffSent --> DrainBegun: exact ACK受理
    DrainBegun --> SwitchInFlight: source drain完了
    SwitchInFlight --> SwitchRetry: 再試行可能
    SwitchRetry --> SwitchInFlight: retry
    SwitchInFlight --> CommitSent: Progress switch成功
    CommitSent --> Activated: destination activate成功
    Activated --> RetireSent: source退役要求
    RetireSent --> ConfirmingRetirement: 退役確認
    ConfirmingRetirement --> [*]: 完了
    SwitchInFlight --> RecoveryRequired: 回復が必要
    CommitSent --> RecoveryRequired: activation拒否等
```

これは主要phaseの概略で、prepare retry/cancel等を含む全列挙の代用ではない。ソースは `transfer_pump.cpp` と `transfer_runtime.hpp`。旧PendingTransferだけの表に対し、Progressの応答と業務上の確定段階を追加して管理する。

### Gateway のキー関数

| 関数 | 行 | 説明 |
|------|-----|------|
| [OnZoneTransferRequest()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs#L331-L441) | L331 | 転送要求の受信・バリデーション・ゾーン解決 |
| [CompleteHandoff()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs#L487-L520) | L487 | 遷移先ゾーンへ `ClientJoinPacket` 送信（リレーリンクはまだ旧） |
| [CompletePrewarm()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs#L586-L620) | L586 | プレウォーム要求を遷移先ゾーンへ送信 |
| [OnTransferReady()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs#L525-L584) | L525 | **★ コミット**: リレーリンク切替・旧ゾーンへ Leave 通知 |
| [OnTargetedPacket()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs#L626-L653) | L626 | 転送中のパケット保留・Retiring ゾーン猶予処理 |
| [SweepTransferTimeouts()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs#L655-L689) | L655 | TransferReady タイムアウト（8秒）のロールバック |
| [OnZonePrewarmCancel()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs#L464-L481) | L464 | プレウォームキャンセル処理 |

### パケット保留メカニズム

TransferReady が届く前に新ゾーンから送られた TargetedPacket（Owner スポーン等）は `PendingTransferPayloads` にバッファリングされます：

```
新ゾーン → (TargetedPacket) → Gateway
    └→ session.PendingTransferPayloads.Add(payload)  ← Ready 前は保留

新ゾーン → (TransferReadyPacket) → Gateway
    └→ OnTransferReady()
        └→ foreach payload → ClientPeer.Send()  ← Ready 後にフラッシュ
```

> [!WARNING]
> Owner スポーンパケットを先にクライアントへ送ると、クライアントの EntityId だけ新ゾーン用になり、
> まだリンク中の旧ゾーンが入力を処理できなくなります。これを防ぐための保留機構です。

---

## Phase 4: 後始末（旧ゾーンのエンティティ破棄）

> 現行照合: 旧ClientLeaveによる破棄の目的は維持するが、現行remoteはsource retirementと最終event sequence/receiptの検証を完了させる。`outbox_source_retirement.cpp` と `transfer_receive.cpp` が根拠。下記2秒retiringは補助中継の説明であり、durable retirementの完了保証ではない。

### 旧ゾーン側

[GatewayConnector.OnClientLeave()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/GatewayConnector.cs#L297-L329):

```
Gateway → ClientLeavePacket (IsZoneTransfer=true) → Zone A
  └→ OnClientLeavePacket()
      └→ OnClientLeave(sessionId, isZoneTransfer=true)
          ├→ 他セッションへ DespawnEntityPacket 送信（自身は除外）
          ├→ _sessionGateways.Remove(sessionId)
          ├→ _sessionEntities.Remove(sessionId)
          ├→ _entitySessions.Remove(entityId)
          └→ NetworkEntityManager.RemoveEntity(entityId)  ← エンティティ破棄
```

### Retiring ゾーン猶予

Gateway はコミット後も旧ゾーンからの TargetedPacket を **2 秒間** 受け付けます：

```csharp
// GatewayState.cs
public NetPeer? RetiringZonePeer { get; set; }
public DateTime RetiringZoneUntilUtc { get; set; }
```

これにより、旧ゾーンが Despawn 等の後始末パケットをクライアントへ確実に届けられます。

---

## クライアント側の処理

> 現行照合: 現行 `ClientEntitySystem.cs` の `MaxSmoothTransferDistance=2f`、TryReuseLocalPlayerForZoneTransfer、ResetEntityStateは今回再確認した。下の再利用規則は維持する。実機の視覚挙動は未確認。

### [ClientEntitySystem.cs](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Client/Scripts/System/ClientEntitySystem.cs)

クライアントはゾーン遷移を直接知りませんが、以下のパケットを処理します：

| パケット | ハンドラ | 処理 |
|---------|---------|------|
| `SpawnEntityPacket` (IsOwner=true) | [OnSpawnEntityReceived()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Client/Scripts/System/ClientEntitySystem.cs#L34-L46) | [TryReuseLocalPlayerForZoneTransfer()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Client/Scripts/System/ClientEntitySystem.cs#L95-L141) で既存エンティティ再利用を試みる |
| `DespawnEntityPacket` | [OnDespawnEntityReceived()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Client/Scripts/System/ClientEntitySystem.cs#L170-L181) | エンティティ削除。自分の場合はカメラ追従も解除 |
| `ZoneTransferredPacket` | [OnZoneTransferred()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Client/Scripts/System/ClientEntitySystem.cs#L164-L168) | `Client.SetCurrentZone(zoneId)` で内部ゾーン ID を更新 |

### エンティティ再利用ロジック

[TryReuseLocalPlayerForZoneTransfer()](file:///p:/UnityProjects/SeamlessMMO/unity/Assets/_Client/Scripts/System/ClientEntitySystem.cs#L95-L141):

```csharp
// 現在位置と新スポーン位置が 2m 以内なら現在位置を維持（スムーズ遷移）
Vector3 reusePosition = Vector3.Distance(currentPosition, position) <= MaxSmoothTransferDistance
    ? currentPosition
    : position;
```

1. 自分が Owner で、既にローカルエンティティがある場合のみ実行
2. `NetworkEntityManager.TryReassignEntityId()` で EntityId を新ゾーン用に差し替え
3. 距離が 2m 以内なら現在位置を維持、超えていたらテレポート
4. `ClientMovementSystem.ResetEntityState()` で予測状態をリセット

---

## パケット一覧

> 現行照合: 下記旧packet表は比較元の型・役割の説明。現行本番のProtocol 2ではSessionHello2、ZoneAdmissionCommitted2、ZoneTransferDrainReady2、ZoneTransferActivated2、ZoneTransferRetirementApplied2等を使い、tuple/署名/hash/sequenceを検証する。現行生成定義は `server-cpp/netpacket/`。旧TransferReadyはremote commitには使わない。

### Zone → Gateway（制御チャンネル）

| パケット | 用途 | 主要フィールド |
|---------|------|----------------|
| `ZoneRegisterPacket` | ゾーン登録 | ServerSecret, ZoneName, ZoneId, ZoneManagerId |
| `ZoneTransferRequestPacket` | 転送要求 | SessionId, TargetZoneName, IsPrewarm, SpawnXYZ, VelocityXYZ |
| `ZonePrewarmCancelPacket` | プレウォームキャンセル | SessionId |
| `TransferReadyPacket` | 転送準備完了 | SessionId, TransferSequence |
| `TargetedPacket` | クライアント宛パケット中継 | SessionId, TransferSequence, Payload |

### Gateway → Zone（制御チャンネル）

| パケット | 用途 | 主要フィールド |
|---------|------|----------------|
| `GatewayHelloPacket` | Gateway 自己紹介 | ServerSecret |
| `ZoneRegisterAckPacket` | 登録応答 | ZoneId, Accepted, Reason |
| `ClientJoinPacket` | クライアント参加通知 | SessionId, UserId, TransferSequence, IsZoneTransfer, IsPrewarm, SpawnXYZ, VelocityXYZ |
| `ClientLeavePacket` | クライアント退室通知 | SessionId, IsZoneTransfer |

### Gateway → Client（制御チャンネル）

| パケット | 用途 |
|---------|------|
| `SessionAcceptedPacket` | セッション受理 |
| `SessionRejectedPacket` | セッション拒否 |

### Zone → Client（ゲームプレイチャンネル、Gateway 中継）

| パケット | 用途 |
|---------|------|
| `SpawnEntityPacket` | エンティティ生成 |
| `DespawnEntityPacket` | エンティティ削除 |
| `ZoneTransferredPacket` | ゾーン遷移完了通知 |

---

## GatewaySession の状態フィールド

> 現行照合: C#比較元の表を保持する。C++対応の状態は `server-cpp/gateway/include/seamless/gateway/session.hpp` とtransfer runtimeの型で管理する。旧NetPeer/DateTime/Listの型表記はC++実装型ではない。

[GatewayState.cs](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayState.cs) で管理される主要フィールド：

| フィールド | 型 | 説明 |
|-----------|-----|------|
| `ZonePeer` | `NetPeer?` | **現在の権威ゾーン** のピア |
| `CurrentZoneId` / `CurrentZoneName` | `int` / `string` | 現在のゾーン識別子 |
| `IsTransferPending` | `bool` | 転送処理中フラグ |
| `PrewarmZonePeer` / `PrewarmZoneId` | `NetPeer?` / `int` | プレウォーム先ゾーン |
| `PendingTransferZonePeer` / `PendingTransferZoneId` | `NetPeer?` / `int` | TransferReady 待ちの移動先 |
| `PendingTransferSequence` | `int` | 転送シーケンス番号（古い Ready を拒否するため） |
| `PendingTransferPayloads` | `List<byte[]>` | Ready 前に新ゾーンから届いたパケット保留バッファ |
| `RetiringZonePeer` / `RetiringZoneUntilUtc` | `NetPeer?` / `DateTime` | コミット後の旧ゾーン猶予（2秒） |
| `LastTransferUtc` | `DateTime` | 最後の転送時刻（クールダウン 2秒） |

---

## ZoneManager の役割

> 現行照合: 現行実装は `server-cpp/zonemanager/`。登録と問い合わせの責務は維持し、Redis共有registry/lease authorityを使う。下のC#サービス名・行番号は比較元の参照で、C++でのGUID採番・TTLの全同等性は未確認。

[ZoneManagerServer.cs](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/ZoneManagerServer/ZoneManagerServer.cs) は 2 つの gRPC サービスを提供：

### ZoneRegistrationService（Zone → ZoneManager）

| RPC | 説明 |
|-----|------|
| [Register()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/ZoneManagerServer/ZoneManagerServer.cs#L109-L128) | ゾーン登録。GUID を払い出して `ZoneRegistry` に記録 |
| [UpdateStatus()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/ZoneManagerServer/ZoneManagerServer.cs#L130-L154) | ハートビート（5秒間隔）。プレイヤー数を更新 |

### GatewayQueryService（Gateway → ZoneManager）

| RPC | 説明 |
|-----|------|
| [GetZone()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/ZoneManagerServer/ZoneManagerServer.cs#L169-L204) | 指定ゾーン名 or 最小プレイヤー数のゾーンを返す |

> [!NOTE]
> ZoneManager は直接遷移を制御しません。ゾーンの IP:Port 解決のみを担います。
> 実際のオーケストレーションは **Gateway** が行います。

---

## タイムアウト・安全機構

> 現行照合: 旧表の数値はそれぞれの比較元の条件として保持する。C++ `placement_recovery.cpp` に8秒の一部期限はあるが、Protocol 2の全phaseに一律適用しない。boundary 3秒・registry TTL15秒・retiring2秒は現在の本番設定との一致が未確認。クライアント2m閾値は再確認済み。

| 機構 | 値 | 処理 |
|------|-----|------|
| TransferReady タイムアウト | 8秒 | [SweepTransferTimeouts()](file:///p:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs#L655-L689): 新ゾーンへ `ClientLeavePacket` 送信しロールバック |
| 転送クールダウン | 2秒 | `OnZoneTransferRequest()`: `LastTransferUtc` からの経過チェック |
| Retiring ゾーン猶予 | 2秒 | `OnTargetedPacket()`: 旧ゾーンからの後始末パケットを猶予期間中は転送 |
| ゾーンオンライン TTL | 15秒 | `ZoneRegistry.OnlineTtl`: ハートビートが途絶えたゾーンをオフライン扱い |
| 境界コライダー クールダウン | 3秒 | `ZoneBoundaryTrigger.cooldownSeconds`: 同一セッションの連続転送を防止 |

---

## 全体シーケンス（エンドツーエンド）

> 現行照合: 以下は旧比較元のシーケンス。現行は冒頭の処理順とPhase 3/4のProtocol 2補足で読む。旧Ready→commit→2秒で終了という前提で運用判断しない。

```mermaid
sequenceDiagram
    participant P as プレイヤー
    participant ZA as Zone A (旧)
    participant GW as Gateway
    participant ZM as ZoneManager
    participant ZB as Zone B (新)
    participant C as Client

    Note over P,ZA: ① 境界コライダー進入
    ZA->>ZA: ZoneBoundaryTrigger.CollectInsideSessions()
    ZA->>GW: ZoneTransferRequestPacket (isPrewarm=true)
    GW->>ZM: gRPC GetZone(targetZoneName)
    ZM-->>GW: ZoneInfo {ip, port}
    GW->>ZB: ClientJoinPacket (IsPrewarm=true)
    ZB->>ZB: SpawnPlayerAsync → エンティティ事前生成（物理停止）
    ZB->>GW: TransferReadyPacket (prewarm ready)
    
    Note over P,ZA: ② 境界コライダー退出（遷移先方向）
    ZA->>ZA: ZoneBoundaryTrigger.TryRequestTransfer()
    ZA->>GW: ZoneTransferRequestPacket (isPrewarm=false)
    
    GW->>GW: CompleteHandoff() ← プレウォーム済みゾーンを使用
    GW->>ZB: ClientJoinPacket (IsZoneTransfer=true, IsPrewarm=false)
    
    ZB->>ZB: ActivatePrewarmedPlayer()<br/>movement.SetSimulationPaused(false)
    ZB->>ZB: SendTargetedPacket(SpawnEntityPacket{IsOwner=true})
    ZB->>GW: TargetedPacket ← PendingTransferPayloads に保留
    ZB->>GW: TransferReadyPacket
    
    Note over GW: ★ コミット ★
    GW->>GW: PeerManager.Link(client, ZoneB)
    GW->>ZA: ClientLeavePacket (IsZoneTransfer=true)
    GW->>GW: PeerManager.Unlink(client, ZoneA)
    GW->>C: PendingTransferPayloads フラッシュ<br/>(SpawnEntityPacket等)
    
    Note over ZA: ③ 旧ゾーン後始末
    ZA->>ZA: OnClientLeave()<br/>エンティティ破棄
    ZA->>GW: TargetedPacket (DespawnEntityPacket等)
    GW->>C: Retiring猶予(2秒)中は転送
    
    Note over C: ④ クライアント処理
    C->>C: TryReuseLocalPlayerForZoneTransfer()<br/>EntityId 差し替え
    C->>C: OnZoneTransferred() → SetCurrentZone()
```
