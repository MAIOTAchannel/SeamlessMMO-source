# シームレスサーバー Gateway 設計メモ

最終確認: 2026-12-04（develop 6876b29f）

## 現行実装・配備の確認事項（2026-12-04）

## 役割と実装

クライアントのGateway接続を維持し、背後の権威Zoneを切り替える。現行はLinux/C++20の `server-cpp/gateway/`。構成入口は `src/host.cpp`、外部I/OはPortsを介し、session・placement・topology・progress・recovery・transfer等の単位を登録する。旧C#実装は `backend/gateway/` に残るが本番配備入口は `deploy/k8s-cpp-prod/`。

Gatewayは単なる不透明バイト中継だけではない。`ports.gameplay` が認可・座標変換・宛先を決定し、`ports.send.enqueue` で元のchannelとdelivery methodを渡す。通常制御はchannel 1、ゲームプレイはchannel 0。実装の分担・メインループ所有と非同期完了は `server-cpp/gateway/README.md`、`SOURCE-MAP.md`、`CONTRACTS.md` を参照する。

## 状態の所有と依存

`ports.state`、session、zone、peerリンクはメインループ所有。非同期処理には識別子・世代・fenceをコピーし、完了を対象Stageで適用する。Progressはremote必須で、共有状態はRedis、進行の正本はProgress PostgreSQL。設定の実装は `src/config.cpp`。既定UDPポート9050、metricsポート9184。資格情報や接続値は配備Secretから渡す。

旧Gateway legacy永続化・fallbackは撤去済み（2026-11-17, `35c9aa55`）。ダンジョン・ハウジングのバックエンドサービスは撤去済み（2026-11-17, `ee5d1f44`）。初期構想の「今後実装」「legacyへ戻す」は現行方針ではない。

## 転送・座標

Protocol 2のremote transferは `src/transfer.cpp`、`transfer_receive.cpp`、`transfer_pump.cpp`、`transfer_recovery.cpp` に分かれる。sourceの有効admissionとcurrent zone登録を確認し、destination placementのprepare、skill handoff、source drain、Progress switch、destination commit/activate、source retirementを進める。詳細は [server_transition_flow.md](server_transition_flow.md)。

座標はゾーンのローカル座標を基準に、source/destinationの原点差で引き継ぐ。drainで受けた有限の速度・入力状態を引き継ぐ実装が `transfer_receive.cpp` にある。関連設計は [zone-transfer-handoff-coordinates_20261117.md](zone-transfer-handoff-coordinates_20261117.md)。Gateway側のゲームプレイentity ID変換もあり、「すべてのpayloadを一切解析しない」という旧説明は適用しない。

## 復旧と検証範囲

転送中の切断、switchの中断、Zone再起動は専用recovery経路で扱い、古い完了を現行のownerへ適用しない。直近修正は `f7c73760`、`006b31e3`、`b1f32ae0`、`3b43b98f`。転送前の入力維持とsource retirementの完了は別々に確認する。

未確認: 本更新はソースと配備定義の静的照合であり、無停止・ヒッチ無し、境界ghost表示品質、負荷上限、現地の高可用性を保証する試験は実施していない。旧設計の性能目標は目標として残り、測定済みの保証値ではない。

---


> 本書は、完全シームレス（境界跨ぎでヒッチ無し）なサーバー移動を実現するための設計判断を
> 1 枚に集約したもの。対話の中で固まった「決まったこと」と「まだ決まっていないこと」を
> 分離して記録し、現行実装と初期の設計判断を対応付ける。
>
> 最終更新: 2026-06-10

> [!NOTE]
> 本書は 2026-06-10 にプロキシ型 Gateway の構想・初期アーキテクチャ方針を定めた設計メモ（歴史的資料）です。
> 現行の位置同期は [ゾーンごとのローカル座標](zone-local-coordinates_20260921.md) を参照してください。本書のグローバル座標表記は初期設計時点のものです。
> 初期設計との差分は各節の現行照合に記す。実装があることと、現行版で試験を通過したことは別に扱う。
> 現在のゾーン遷移フロー・実装詳細については [server_transition_flow.md](server_transition_flow.md) および最新の引き継ぎメモ（[handoff_20260908.md](handoff_20260908.md) / [handoff_20260906.md](handoff_20260906.md)）を参照してください。

---

## 1. 目的とスコープ

- **ゴール**: 複数のゾーンサーバーを跨いでプレイヤーが移動しても、画面が一切止まらない
  「完全シームレス」なサーバー移動を実現する。境界付近では隣ゾーンのエンティティも継ぎ目なく見える。
- **現状**: 「Gateway経由の複数Zone権威型」。クライアントは
  `localhost:9050` に **1 本だけ** 接続する（`Assets/_Client/Scripts/Client.cs:25`）。
  現行は `server-cpp/gateway/` と `server-cpp/zone/` に転送・回復・outboxが実装されている。
- **本書のスコープ**: アーキテクチャ方針と確定済みの技術判断の記録まで。実装・詳細設計は対象外。

---

## 2. 全体アーキテクチャ

プロキシ型 Gateway をデータ経路に挟み、クライアントの接続を切らずに転送先を差し替える。

```
            ┌──────────────┐
Client ───  │   Gateway    │  ← クライアントはここに1本だけ接続（境界を跨いでも切れない）
 (1本)      │ (proxy/edge) │
            └──┬────────┬──┘
               │        │   ← Gatewayが転送先を切替＆境界では両方を購読
        ┌──────┴──┐  ┌──┴──────┐
        │ Zone A  │  │ Zone B  │  ← 権威サーバー群（移動＝裏で状態を引き継ぎ）
        └─────────┘  └─────────┘
              └── サーバー間で状態ハンドオフ ──┘
```

### Gateway の型の選択

| 型 | 説明 | シームレス度 |
|---|---|---|
| (A) 認証・振り分けのみ（データ経路の外） | 認証後、クライアントが各ゾーンへ直接接続。移動＝再接続。 | 一瞬のヒッチが出る |
| **(B) プロキシ型（データ経路に挟む）← 採用** | 全パケットが Gateway を通り、転送先を切替。接続は切れない。 | **完全シームレス** |

**採用理由**: 完全シームレス＝「接続を切らずに転送先を差し替える」が必須要件で、それを成立
させる最短手段が (B)。クライアントは現状の「1 本接続」のまま据え置け、複雑なルーティングと
状態引き継ぎを全てサーバー側に閉じ込められる。(B) を外すと、複数ゾーンへの同時接続・切替制御・
ストリームのマージといった最難関の実装がクライアントへ漏れ出す。

---

## 3. プレーン分離（設計の核）

Gateway は全パケットを理解する必要はない。経路を 2 つに分けるのが肝。

| プレーン | 中身 | Gateway は解析する？ | 経路の決め方 |
|---|---|---|---|
| **データプレーン** | 移動入力・エンティティ更新などゲームパケット | **認可・座標/entity ID変換のため解析する場合がある** | **接続の同一性**で決める（peer → 現在ゾーン） |
| **制御プレーン** | セッション確立・ハンドオフ指示・ゾーン購読 | **する（小さな自前プロトコル）** | Gateway がセッション表を更新 |

ポイント: 「どのゾーンへ流すか」を**ゲームパケットの中に書かない**。Gateway がセッション表
（`clientPeer → 現在のゾーン接続`）を持てば、定常時は必要な認可・変換を行い接続単位で
転送できる。解析が要るのは、その表を更新する瞬間（＝制御メッセージ）だけ。

### 受信の振り分け（Gateway）

> 現行照合: 下のC#コードはchannel分離の説明用擬似コードであり、現行の受信ハンドラそのものではない。C++では `src/host.cpp` と `Ports::gameplay` を通し、`topology_router.cpp` / `topology_targeted.cpp` が配送と変換を行う。

受信時に生バイトを掴んで素通しする。文字列等として解釈してはいけない。

```csharp
listener.NetworkReceiveEvent += (fromPeer, dataReader, channel, deliveryMethod) =>
{
    if (channel == NetChannels.Control)
        HandleControl(fromPeer, dataReader);              // 制御：解析する
    else
    {
        byte[] payload = dataReader.GetRemainingBytes();  // データ：解析しない
        ResolveDestination(fromPeer).Send(payload, channel, deliveryMethod);
    }
    dataReader.Recycle();
};
```

> 既存の別プロジェクト Gateway は `dataReader.GetString(100)` で受信を**文字列として消費**して
> おり、これは中継には不適。`GetRemainingBytes()`（または `RawData` + `Position`）で生バイトを
> 取り出して転送する形に置き換える。

---

## 4. チャンネル設計（LiteNetLib）

> 現行照合: channel 0/1の分離とCountを合わせる契約を維持する。C++移植は `server-cpp/lnl/` と `server-cpp/netpacket/`。以下のNetManager/SendObjectコードはC#比較元または説明用で、C++ API名ではない。

データ/制御の見分けは LiteNetLib の**チャンネル分離**で行う（受信コールバックが渡す `channel`
で振り分けるだけで、ペイロードを 1 バイトも読まずに仕分けできる）。

### 割り当てと共通定数

| 用途 | channel | DeliveryMethod |
|---|---|---|
| ゲームプレイ（データプレーン） | `0`（既存トラフィック据え置き） | `Unreliable` 等 |
| 制御（制御プレーン） | `1` | `ReliableOrdered` |

```csharp
public static class NetChannels
{
    public const byte Gameplay = 0;
    public const byte Control  = 1;
    public const byte Count    = 2;   // 全 NetManager に同じ値を設定
}
```

### ChannelsCount は全 NetManager で揃える（Start 前）

`ChannelsCount` のデフォルトは **1**（＝有効なのは channel 0 だけ）。これを上げないと channel 1
に送れない。**Client / Gateway / Zone すべてで `Start()` の前に同じ値**に設定する。

```csharp
netManager = new NetManager(listener);
netManager.ChannelsCount = NetChannels.Count;   // = 2。Start前に設定
netManager.Start(...);
```

**揃えないと起きること**:

| ズレ方 | 結果 |
|---|---|
| 送る側の ChannelsCount が不足 | `peer.Send(..., 1, ...)` が **ArgumentException で落ちる** |
| 受け取る側の ChannelsCount が不足 | その番号のチャンネル枠が無く、パケットが**無言で捨てられる**（最も追いにくいバグ） |

> Gateway はクライアント側とゾーン側の両方に peer を持ち、`ChannelsCount` は全 peer に効く。
> 中継時に受信チャンネルをそのまま転送するため、システム全体で使う最大チャンネル番号を
> 全ノードがカバーしている必要がある。→ 全員同じ値が安全。
>
> 番号は必ず `< ChannelsCount`。当面 2 で過不足なし（先回りの予約は不要）。増やす必要が出たら
> 共通定数 `NetChannels.Count` の一箇所を変えるだけ。

### 送信側の対応

現状の `NetworkManagerBase.SendObject`（`Assets/_Shared/Scripts/NetworkManagerBase.cs:136`）は
channel 無しオーバーロード（`peer.Send(writer, method)`）で、既存トラフィックは全て channel 0。
channel 付きオーバーロードを追加する：

```csharp
public void SendObject(NetPeer peer, object packet, byte channel, DeliveryMethod method)
{
    if (peer == null) return;
    writer.Reset();
    WritePacket(packet);
    peer.Send(writer, channel, method);   // channel は DeliveryMethod の前
}

// 既存呼び出しを壊さないよう、無印は channel 0 に委譲
public void SendObject(NetPeer peer, object packet, DeliveryMethod method)
    => SendObject(peer, packet, NetChannels.Gameplay, method);
```

---

## 5. ルーティングとハンドオフ

### ルーティング

- 定常時は**接続単位で宛先を決め、必要な認可・変換を行う**。Gateway はセッション表 `clientPeer → 現在のゾーン接続` を保持。
- 双方向の対応表が必要：
  - `clientPeer → 現在のゾーン接続`（client→zone。境界跨ぎでこの向き先を**差し替える**のが核心）
  - ゾーン由来パケット → どの `clientPeer` へ返すか（zone→client）

### ハンドオフ（境界跨ぎ）

**ハンドオフ指示は、権威を持つゾーンサーバーが出す。** クライアントに行き先を自己申告させると
好きなゾーンへ飛べる**チート経路**になるため不可。

```
1. Zone A がプレイヤーの境界跨ぎを検出（位置の権威を持つのは Zone 側）
2. Zone A → Gateway（制御ch）: 「client X の状態はこれ。Zone B へ引き継いで」＋状態データ
3. Gateway: Zone B へ状態を渡して受け入れ確認 → セッション表を X=ZoneB に差し替え
4. 以降、X のゲームパケットは自動で Zone B へ素通し（クライアント接続は切れない＝シームレス）
```

> 境界付近で 1 クライアントに 2 ゾーンを束ねる（fan-in）局面では、出口の多重化のために
> 「封筒 1 バイト（先頭タグで制御/中継や宛先ゾーンを区別）」方式が必要になる場合がある。
> 基本中継は接続単位の素通しで済むため、fan-in 実装時に検討する。

---

## 6. 技術選定の記録

### 全リンク LiteNetLib に統一

- 制御プレーンも、既存の `NetPacketProcessor`（型付きシリアライズ）＋ `ReliableOrdered`
  （信頼性配送）でそのまま表現できる。別スタックは不要。

### リアルタイム経路と非リアルタイムRPCの分離

> 現行照合: リアルタイムUDPの方針は維持するが、ZoneManager登録・問い合わせ等にはRPCが実装済み。C++側は `server-cpp/zonemanager/`、共通スキーマは `backend/Protos/`。下表はデータ中継をHTTPへ置換しないという設計判断であり、裏方RPCが未実装という意味ではない。

| 区間 | gRPC | 理由 |
|---|---|---|
| Client ↔ Gateway | ✕ | 移動入力は UDP/Unreliable 必須。TCP/HTTP2 は HOL ブロッキングでリアルタイムに不適 |
| Gateway ↔ Zone（データ中継） | ✕ | 不透明 UDP 中継で deliveryMethod を保つ設計。TCP 載せ替えは台無し |
| Server ↔ Server（制御） | △ | RPC 的だが必須ではない。LiteNetLib の予約チャンネルで足りる |

- Unity側gRPCライブラリの互換性は利用環境ごとに確認する（未確認: 現在の各ライブラリ版とHTTP/2対応）。
  幸いクライアント↔Gateway は UDP のままなので Unity に gRPC を入れずに済む。
- **棲み分け**: 「リアルタイムは LiteNetLib / 非リアルタイムの裏方サービス（認証DB・永続化・
  マッチメイキング・課金）は将来 gRPC 候補」。そこは request/response 中心で protobuf スキーマや
  エコシステムの恩恵が大きい。

---

## 7. グローバル一意エンティティ ID 方式（確定）

複数ゾーンを跨いでも衝突しない ID を、**調整なし・低コスト**で実現する。

### 採用：32bit 合成 ID ＋ フリーリスト再利用

> 現行照合: 上位8bit/下位24bitは `server-cpp/zone/include/seamless/zone/entity_registry.hpp` に実装されている。以下のID不変を前提とする説明は変更: 現行は転送先IDへの再割当とGatewayのgameplay ID変換を行う。クライアントは `TryReuseLocalPlayerForZoneTransfer` で実体を再利用する。

```
  int (32bit)
┌────────┬───────────────────────┐
│ zoneId │       localId         │
│ 8 bit  │       24 bit          │
└────────┴───────────────────────┘
  256ゾーン   約1,670万 同時/ゾーン
```

- **合成**: 上位 8bit にゾーン識別子、下位 24bit にローカル採番を詰める。各ゾーンは自分の
  プレフィックス内でローカル採番するだけ（中央の払い出し不要・低レイテンシ）。ゾーンごとに
  プレフィックスが違うので衝突しない。
- **再利用**: despawn した local をフリーリスト（空き番号プール）へ戻し、次の spawn で再利用。
  これにより 24bit は「累計スポーン数」ではなく「**同時存在数**」だけを縛る → 事実上無制限。
  ワイヤサイズは現状の 4 バイト（int）のまま。
- **移行時のID再割当**: 現行はdestinationでのentity IDとsourceのIDを対応付ける。Gatewayがgameplay packetの参照IDを変換し、クライアントは既存ローカル実体を新IDへ再登録する。したがってIDを不変とみなしてキャッシュを残さず、session/transferの識別とは分離する。関連実装は `transfer_receive.cpp`、`topology_router.cpp`、`ClientEntitySystem.TryReuseLocalPlayerForZoneTransfer`。


### 不採用案

- **中央採番サービス**: スポーン毎に往復・SPOF・レイテンシ。プロトタイプに重い。
- **GUID（128bit）**: 毎フレーム送る ID が 16 バイトは帯域過大。

### 実装方針（`NetworkEntityManager`）

> 現行照合: このコードは合成・回収の設計例。C++の実体は `entity_registry.hpp` であり、転送処理のID寿命はplacement/retirementと組にして扱う。以下の「産まれゾーンだけ回収」の設計例と現行全経路の一致は未確認。

```csharp
private static readonly Queue<int> freeLocalIds = new();  // 空き番号プール
private static int nextLocalId = 0;
private static int zoneId;  // 起動時設定から注入

public static int SpawnEntityOnServer(GameObject obj)
{
    int local = freeLocalIds.Count > 0 ? freeLocalIds.Dequeue() : nextLocalId++;
    int id = (zoneId << 24) | local;
    entities.Add(id, obj);
    return id;
}

// recycle: true=真の破壊（死亡/切断）, false=ハンドオフ元の破棄（移行先で生存中のため回収しない／第8.5章）
public static void RemoveEntity(int id, bool recycle = true)
{
    if (entities.Remove(id, out var obj))
    {
        if (recycle && (id >> 24) == zoneId)    // 真の破壊 かつ 自ゾーン産まれ のみ回収
            freeLocalIds.Enqueue(id & 0xFFFFFF);
        NetworkEntitySpawner.Release(obj);
    }
}
```

> クライアント側 `RegisterEntity` は受け取った完全 ID をそのまま使うため変更不要。

### 注意点（合成 ID ＋ 再利用に固有）

1. **移行した ID は回収しない**: 別ゾーンに移った実体の local を産まれゾーンが再利用すると、
   移行先で生きている実体と衝突する。よって回収は「**産まれたゾーンで死んだ実体だけ**」
   （上記 `(id >> 24) == zoneId` ガード）。移行後に別ゾーンで消えた ID は漏れるが、累計
   プレイヤー数で頭打ちのため実用上問題なし。短命・大量の弾丸/エフェクト等は普通ゾーンを
   跨がず産まれた場所で死ぬので、ちゃんと再利用される。
2. **遅延パケットの取り違え（ABA 問題）**: id 再利用直後に、遅れて届いた旧実体宛の Unreliable
   パケットが新実体へ誤適用されうる。spawn/despawn は ReliableOrdered で順序保証されるため
   影響を必ず「最大1フレーム」とする保証は未確認: 遅延・再送・世代の条件に依存する。きっちり
   潰すなら下位ビットを `slot + generation`（再利用回数）に分ける「スロットマップ方式」へ拡張可能。

---

## 8. 制御プロトコル定義（確定）

制御プレーン（channel 1 / ReliableOrdered、Gateway が解析する）で扱う、セッションとハンドオフの
ライフサイクルを定める。

### 8.1 経路は「向き」によって非対称

| 向き | 封筒（宛名） | 経路の決め方 |
|---|---|---|
| client → zone | **不要** | 接続の同一性。「この管から来た＝この client の現在ゾーンへ」 |
| zone → client | **必要** | 封筒に書かれた宛名（全員 / 特定 session）で Gateway が配り分ける |

### 8.2 封筒（宛名ラベル）方式 — zone→client の要

> 現行照合: 宛先とゲームpayloadを分離する説明は維持する。ただし現行Gatewayはpayloadの認可・座標・entity ID変換も行い、封筒だけ読むわけではない。下の1byte/4byteレイアウトは初期概念図であり、現行wireのバイト数として使わない。現行生成型は `server-cpp/netpacket/` を参照する。

**問題**: ゾーンが Gateway にパケットを送るとき、Gateway は「誰に届けるか」を知る必要がある。
でもゲームの中身は読ませたくない。どうやって宛先だけ伝えるか？

**郵便局のたとえ**:

| 登場人物 | 役割 |
|---|---|
| Gateway | 郵便局 |
| ゲームパケット | 封をした手紙（局は中を開けない＝解析しない） |
| 封筒の宛名ラベル | 「このゾーンの全員へ」(Broadcast) / 「セッション#42 さんへ」(Peer) |

ゾーンは手紙（ゲームデータ）を封筒に入れ、**表に宛名ラベルだけ**書いて郵便局へ出す。郵便局は
**宛名だけ見て、手紙は開けず**に配達する。これが「手紙は読まず封筒だけ見る」の正体。

**なぜ zone→client だけ封筒が要るのか**:

- **client→zone は宛名いらず**: クライアントの送り先は常に「自分が今いるゾーン」ただ 1 つ。
  Gateway はどの接続（管）から届いたかで送り先が分かる。だから宛名を書く必要がない。
- **zone→client は宛名が要る**: 1 つのゾーンは大勢のクライアントを相手にする。同じ 1 通でも
  「全員宛（ワールド更新）」なのか「1 人宛（あなた自身のスポーン通知）」なのかが変わる。
  Gateway は接続だけからは判別できない。だから宛名ラベルが要る。

**既存の `NetworkSendQueue` にそのまま乗る**:

今 `NetworkSendQueue` は、送信を既に `Broadcast / Peer / ExceptPeer` ＋ 対象で分類している
（`QueuePackets.cs` の `NetworkTargetKind`）。

- **今（単一サーバー）**: その分類を**ローカルの `NetPeer` に解決して直接送信**している。
- **Gateway 構成**: 解決する代わりに、**同じ分類を宛名ラベルとして書いて Gateway に渡す**だけ。
  最終的な宛先解決を Gateway が肩代わりする。

つまり新しい概念を足すのではなく、**既存の宛先指定（target peer）を「宛名ラベル（target
session）」に置き換えて封筒に移すだけ**。

```
zone → Gateway (channel 0):
    [ targetKind:1byte ][ sessionId:4byte（Peer/ExceptPeer のときだけ）] ＋ 不透明ペイロード
       └────── Gateway はここ＝封筒だけ読む ──────┘   └─ 中身は開けず素通し ─┘

client → Gateway (channel 0):
    不透明ペイロードのみ（封筒なし。接続同一性で currentZone へ）
```

Gateway は送信元 peer が「ゾーン」か「クライアント」かを知っているので、その役割で配送ルールを
切り替える（ゾーン由来＝封筒を読んで配り分け / クライアント由来＝そのまま currentZone へ）。

> **精緻化（第 11 章と関連）**: 上の図は「クライアントが封筒を書かない」ことを示す。一方、Gateway が
> **zone へ転送する際は送信元 `sessionId` をスタンプ**する（1 ゾーンが全クライアントの入力を 1 本の
> 接続で受けるため、ゾーンが入力を正しいプレイヤーに帰属させる必要がある）。つまり封筒は
> **Gateway↔Zone 間に両方向**で存在する（受信側＝宛先 session / 送信側＝送信元 session）。
> **クライアントは書かない・見ない**点は不変で、Gateway が付け外しを担う。

### 8.3 制御メッセージ一覧（channel 1 / ReliableOrdered）

> 現行照合: 下のSessionHello/HandoffRequest/HandoffIncoming/HandoffAck/SubscribeNeighborは初期設計上の役割名であり、現行の同名wire型を意味しない。現行入場はSessionHello2/ZoneAdmissionCommitted2、転送はZoneTransfer系Protocol 2。実際の順序・署名・tuple照合は冒頭の現行補足と `server_transition_flow.md`、`transfer_receive.cpp`、`transfer_pump.cpp` を参照。単一ACKでcommitする旧フローは採用しない。

**セッション確立（入室）**
```
C→G  SessionHello   { authToken }                    // 固定 "Player1" を置換
G→Z  ClientJoin     { sessionId, userId, spawnHint }
Z→G  ClientJoinAck  { sessionId, entityId }
```
※ アバターのスポーン通知（`SpawnEntityPacket` / `IsOwner`）は**既存どおりデータプレーン**で
zone→Gateway→client へ封筒(Peer)で流れる。制御プロトコルは関与しない。

**ハンドオフ（境界跨ぎ）** — 主体は権威ゾーン
```
Zsrc→G  HandoffRequest  { sessionId, entityId, toZoneId, stateBlob }  // stateBlob は Gateway に不透明
G→Zdst  HandoffIncoming { sessionId, entityId, stateBlob }
Zdst→G  HandoffAck      { sessionId }
        ── ここで Gateway がセッション表を Zsrc→Zdst に「原子的に」差し替える ──
G→Zsrc  HandoffComplete { sessionId }                 // Zsrc はアバター破棄（ID 回収しない／第8.5章）
```

**退室**
```
G→Z  ClientLeave { sessionId }   // クライアント切断時。ゾーンがアバター破棄
```

**境界 fan-in（フェーズ 2 へ繰延）**
```
Z→G  SubscribeNeighbor / UnsubscribeNeighbor { sessionId, neighborZoneId }
```

### 8.4 セッション表（Gateway 内）

> 現行照合: 現行型は `server-cpp/gateway/include/seamless/gateway/session.hpp` 等。以下は索引の責務を示す概念型。session IDのuint表記は現行wire型の保証ではない。

```
Session {
    uint    sessionId          // Gateway が接続時に発番
    NetPeer clientPeer         // クライアント側接続
    int     currentZoneId      // 現在の権威ゾーン
    NetPeer currentZonePeer    // そのゾーンへの接続
    string  userId / token
}
索引:
    clientPeer → Session       // client→zone 経路用
    sessionId  → Session       // zone の Peer 宛て送信用（封筒の宛名解決）
    zoneId     → Set<Session>  // zone の Broadcast 送信用（在籍者へ fan-out）
```

> **entityId と sessionId は別物**。entityId はアバター（第 7 章の合成 ID）、sessionId は
> クライアント接続のルーティング用ハンドル。ゾーンは「宛先＝sessionId」「対象アバター＝entityId」
> で使い分ける。

### 8.5 ハンドオフ時の ID 回収（第 7 章の追補）

現行の `EntityRegistry::release(id, recycle)` は、実体削除後、recycleが有効かつ `(id.value >> 24) == zone_` のときだけ下位24bitをfree queueへ戻す。登録済みIDの重複拒否と再割当も同クラスが担当する。

- 真の破壊か移行元の後始末かを呼出側が区別し、移行中の実体を早期に再利用しない。
- source/destinationのIDは同一とは限らない。destination採番を含む現在の転送と初期のID不変案を混ぜない。
- 回収可能性だけでsource retirementを省略しない。最終event sequenceと退役通知の完了は別条件。
- 未確認: 高位bitが立つzone IDに対する符号付きshiftと回収の全経路試験。コード上の判定を記載しており、全256値での再利用成功を保証しない。


---

## 9. プレイヤー状態シリアライズ（確定）

ハンドオフ（第 8.3 章 `HandoffRequest.stateBlob`）で運ぶ、プレイヤーの権威状態の中身を定める。
`stateBlob` は Gateway に不透明な `byte[]`。ゾーン間でのみ読み書きする。

### 9.1 何を運ぶか — `PlayerMovement` の状態分類

運ぶのは「設定でも導出でもない、ランタイムの真の状態」だけ。

| 分類 | フィールド | 運ぶ | 理由 |
|---|---|---|---|
| 設定（prefab 由来） | `moveSpeed` `gravity` `jumpSpeed` `collisionMask` `skinWidth` … | ✕ | 移行先 prefab が同じ値を持つ |
| 位置 | `transform.position` | ◎ | 必須 |
| 速度 | `velocity` (Vector3) | ◎ | 特に垂直速度＝ジャンプ／落下の継続に不可欠 |
| 直近入力 | `currentInput` (Vector2), `jumpRequested` | △推奨 | 移行直後 1 フレームの間延び防止（安価） |
| 導出状態 | `isGrounded`, `groundNormal` | ✕ | 到着後 `UpdateGrounded()` が `CapsuleCast` で再計算。運ぶと逆にズレる |

### 9.2 stateBlob v1 レイアウト

> 現行照合: 34byteは初期の移動状態案。現行wireにこのblobが存在すると仮定しない。現行はProtocol 2 drain packetのmotion/inputフィールドとskill handoff payload/hashで引き継ぐ。以下は分類・version管理の設計例として維持する。

```
PlayerState (v1)
  byte   version = 1            // フォーマット進化に備える（先頭固定）
  float  posX, posY, posZ       // 位置（グローバル世界座標）
  float  velX, velY, velZ       // 速度
  float  inputX, inputY         // 直近入力
  bool   jumpRequested
```

合計 約 34 バイト。`entityId` は **blob に入れない**（`HandoffRequest` が持つ）。状態と識別子を分離。

### 9.3 座標系はゾーンごとのローカル座標

現行は各Zoneのローカル座標と原点を使う。sourceの位置をdestinationへ渡す際は `sourceLocal + sourceOrigin - destinationOrigin` で変換する。世界の位置を変えずに各Zoneの数値表現を切り替える。

- source/destinationのframeは `server-cpp/gateway/src/transfer.cpp` で構成する。
- drainで受けたmotionの位置・速度・入力の採用は `transfer_receive.cpp` で検査する。
- 旧「座標変換不要」「ローカル座標は不採用」という方針は現行と矛盾するため置換した。
- 詳細は `zone-transfer-handoff-coordinates_20261117.md`。原点の設定値は各releaseのworld-packと合わせる。

### 9.4 フォーマットと復元

> 現行照合: 下記ApplyStateは初期の状態注入API例。C++実装は `server-cpp/zone/src/transfer_control.cpp` とmovement系、Gateway受信は `transfer_receive.cpp`。状態注入自体は実装済みであり、以下を新規追加する指示ではない。

- **作る**: 既存の LiteNetLib `NetDataWriter` で `PlayerState : INetSerializable` を `byte[]` 化し、
  `HandoffRequest.stateBlob` に載せる（Gateway には不透明）。先頭の version でフォーマット差を検出可能に。
- **復元（移行先ゾーン、`HandoffIncoming` 時）**:
  1. メッセージの `entityId` でアバターをスポーンし、位置を blob の pos に。
  2. velocity／入力を `PlayerMovement` に注入。
  3. `isGrounded` は次フレームで自動再計算。

**初期設計時のコード追補例**: `PlayerMovement.velocity` は private で setter が無いため、状態注入 API を足す。

```csharp
public void ApplyState(Vector3 position, Vector3 vel, Vector2 input, bool jump)
{
    transform.position = position;
    velocity = vel;
    currentInput = input;
    jumpRequested = jump;
}
```

### 9.5 拡張余地

v1 は移動状態のみ。将来 health / inventory 等は **version を上げて追記**する。version が先頭固定
なので、移行先が不一致を検出できる。

---

## 10. ゾーン境界とハンドオフ発火 / fan-in（確定）

> 現行照合: 境界とAOIを分ける仕様を保持する。現行のghost/interest処理は `server-cpp/zone/src/ghost_system.cpp`、`interest_grid.cpp`、Gateway側は `topology.cpp`。SubscribeNeighbor等は以下の概念上の役割名であり、現行wire名・将来着手という意味ではない。AOI幅・角での同時購読の本番設定と視覚品質は未確認。

シームレスの体感を決める部分。「いつハンドオフするか」「境界付近でどう 2 ゾーンを束ねるか」を定める。

### 10.1 「線で即ハンドオフ」はシームレスではない

境界線を跨いだ瞬間に権威を移すだけだと 2 つの問題が出る:

1. **ポップ**: 境界の向こう（隣ゾーン管理）のエンティティが、線を境に出現／消滅する。
2. **スラッシング**: 線上で往復するとハンドオフがバタつく。

→ 解決: **「権威境界」と「関心半径(AOI)」を分け、重なり帯（オーバーラップ）を設ける**。

### 10.2 2 つの境界概念

| 概念 | 意味 | 跨ぐと |
|---|---|---|
| **権威境界**（硬い線） | どのゾーンがそのプレイヤーをシミュレート/所有するか | ハンドオフ発火 |
| **関心半径 AOI**（半径 R） | プレイヤーに見える範囲。隣ゾーンにまたがりうる | AOI に隣ゾーンが入ったら、そのゾーンも購読(fan-in) |

### 10.3 空間分割

- 各Zoneのローカル座標を原点で対応付けた世界領域（第 9.3 章）を、各ゾーンが矩形領域で分担（XZ 平面、Y=高さは分割しない）。
  プロトタイプは**軸並行グリッド**。
- 各ゾーンは設定で「自分の領域」と「隣接ゾーンの領域・接続先」を持つ。
- 重なり帯の幅は AOI 半径以上（＋ヒステリシス余白）に取る。

### 10.4 シームレスな横断シーケンス（ヒステリシス付き）

```
1. 接近: 境界から AOI 以内に入る
   → 権威ゾーンが Gateway に SubscribeNeighbor（第8.3章）
   → Gateway が隣ゾーンを購読集合に追加、隣ゾーンは在圏エンティティのスポーンをキャッチアップ送信
   → 両ゾーンの更新が見える状態に（権威はまだ自ゾーン）

2. 横断: 権威線を跨ぐ
   → 権威ゾーンが HandoffRequest（第8章フロー）→ 権威が隣へ移る

3. 離脱: 旧ゾーン側へ AOI＋余白を超えて離れる
   → UnsubscribeNeighbor → Gateway が旧ゾーンを購読集合から外す
   → クライアントは旧ゾーンのエンティティをデスポーン
```

**「跨ぐ前に購読 / 線で権威交代 / 離れてから購読解除」**。重なり帯がジッタを吸収し、視界は連続。
crossing の検出主体は権威ゾーン（プレイヤー位置の権威を持つ）。

### 10.5 fan-in のルーティング（セッション表の精緻化）

送受信が非対称になる:

- **送信（client→zone）**: 入力は**権威ゾーン (`currentZoneId`) へのみ**（シミュレートする側）。
- **受信（zone→client）**: **権威ゾーン＋購読中の隣ゾーン群**から（fan-in）。

→ セッションに**購読ゾーン集合**を追加。第 8.4 章の索引 `zoneId → Set<Session>` は「Z を購読している
全 session」を引く形に拡張され、`SubscribeNeighbor` / `UnsubscribeNeighbor` がこの集合を増減する。

```
Session {
    ...（第 8.4 章）
    int          currentZoneId      // 権威（入力の送り先）
    HashSet<int> subscribedZones    // 受信する全ゾーン（権威＋fan-in 隣接）
}
```

### 10.6 グローバル ID のおかげで衝突しない

両ゾーンのエンティティは第 7 章の合成 ID で一意。クライアントは両方をそのまま登録でき、重複も
衝突もない。各エンティティの権威ゾーンは領域が含む 1 つだけなので**二重所有も起きない**。

### 10.7 `NetworkTargetKind.Area` の正体

「将来用」だった `Area`（`QueuePackets.cs`）が、まさにこの **AOI/fan-in 配信**。
`Area` =「ある領域/AOI を覆うクライアントへ送る」。

### 10.8 スコープの線引き

- **確定（本章）**: 空間分割方式・2 境界概念・横断シーケンス・fan-in ルーティングモデル。
- **フェーズ 2（詳細実装）**: 非プレイヤーエンティティの per-entity AOI 絞り込み、角での複数隣接
  同時購読、キャッチアップ範囲の厳密化。

---

## 11. セッション/トークン（確定）

入室時の本人確認（第 8.3 章 `SessionHello.authToken`）の発行主体・検証・なりすまし防止を定める。

### 11.1 2 つの概念の分離

- **authToken**: 「誰か」を証明。認証サービスが発行し、`SessionHello` で提示。署名付き。
- **sessionId**: Gateway 内部のルーティングハンドル（第 8 章）。トークン検証後に Gateway が発番。

### 11.2 発行主体と検証フロー

> 現行照合: 現行Authは `server-cpp/auth/`、Gateway側のSessionHello2購読は `server-cpp/gateway/src/session.cpp`。署名検証に加えsession ownership、consumer、routing ownerのfenceを扱うため、「トークンだけ検証すれば全処理が完了」ではない。OAuth/公開鍵方式はここでは選択肢としての例であり、導入済みという意味ではない。

```
[認証サービス] --署名付きauthToken--> [Client] --SessionHello{authToken}--> [Gateway: 署名検証]
```

1. クライアントが認証サービスにログイン（ID/PW・OAuth 等）→ 署名付きトークン取得
   （中身: userId / 発行時刻 / 有効期限 [, nonce]）。
2. Gateway へ接続し `SessionHello{authToken}`。
3. Gateway が**署名を検証**（HMAC 共有秘密 or 公開鍵）。認証サービスへ毎回問い合わせない
   ＝**ステートレス検証でスケールする**。
4. OK なら Session 生成・`sessionId` 発番・`userId` をバインド。
5. ゾーンはトークンを見ない。`ClientJoin` で Gateway が主張する `userId/sessionId` を信頼。

### 11.3 信頼境界 — 検証は Gateway で一度だけ

| 区間 | 信頼 | 検証 |
|---|---|---|
| Client ↔ Gateway | 非信頼（クライアント） | Gateway がトークン署名を検証 |
| Gateway ↔ Zone | 信頼（内部網・非公開） | ゾーンは再検証せず Gateway の主張を信頼 |

→ **ハンドオフでは再認証しない**。セッションは Gateway が保持し、handoff は `currentZoneId` を
変えるだけ。userId はセッションに束縛されたまま。これが「**なぜ Gateway がセッションを持つか**」
の根拠でもある。

### 11.4 入力のなりすまし防止

- クライアント入力（`MoveInputPacket`）は client→Gateway→権威ゾーンと流れる。1 ゾーンが全クライ
  アントの入力を 1 本の Gateway 接続で受けるため、**Gateway は zone へ転送する際に送信元 `sessionId`
  をスタンプ**する（第 8.2 章の精緻化）。
- ゾーンは入力を**そのセッションが所有するエンティティにのみ適用**し、クライアント自己申告の
  `EntityId` を信用しない。

### 11.5 プロトタイプの割り切り

- 認証サービスは `server-cpp/auth/` に実装済み。Productionでは開発用既定secretを拒否し、無検証のuserId申告を本番経路に使わない。署名検証部を独立させる設計意図は維持する。
- トークン失効は有効期限フィールドで対応。リフレッシュトークンはフェーズ 2。

---

## 12. 現状コードとのギャップ一覧（実装で埋める対象）

> 現行照合: 以下6項目は初期プロトタイプの問題と対策の対応を残したチェックリストであり、現行に未実装という意味ではない。1=Client設定とGateway接続、2=entity_registry、3=transfer_controlとmotion、4=Protocol 2、5=Auth/session、6=ghost/interestが実装先。旧行番号と初期スタブ状態は現在には適用しない。各項目の実機受入は未確認。

1. **クライアントの接続先** — Gatewayへ1本接続する原則を維持する。接続先はクライアント設定・起動引数から選び、サーバー側のZone切替のたびにクライアントがZoneへ再接続しない。旧localhostハードコードの行番号は現行の参照に使わない。
2. **エンティティIDの衝突防止** — `server-cpp/zone/include/seamless/zone/entity_registry.hpp` は上位8bitと下位24bitを合成し、登録済みIDを拒否する。配備ごとのzoneIntIdの一意性は運用側でも確認する。転送後のID再割当とクライアント再利用は第7章参照。
3. **プレイヤー状態のハンドオフ** — `transfer_receive.cpp` のdrain受信と `server-cpp/zone/src/transfer_control.cpp` が位置・速度・入力・handoff状態を扱う。固定の `(0, 1.5f, 0)` を全転送の到着位置として使う仕様ではない。座標frameの原点差を反映する。
4. **サーバー間制御** — `server-cpp/netpacket/` に生成型、Gatewayの `transfer_receive.cpp` にProtocol 2の購読がある。旧ZoneTransferPacketsの空スタブという状態は解消済み。tuple・署名・hashとphaseを確認して適用する。
5. **セッションと認証** — `server-cpp/auth/` とGatewayの `session.cpp` に実装がある。SessionHello2のprotocol versionと署名付きclaimsを検証し、userId/authSessionIdと所有権を対応付ける。固定Player1や無検証の自己申告を本番仕様としない。
6. **空間分割と関心管理** — `ghost_system.cpp`、`interest_grid.cpp`、Gatewayの `topology.cpp` が実装先。Area/fan-inの目的は維持する。角の境界・キャッチアップ範囲・高負荷時の視覚品質は別途実機検証が必要であり、今回は未確認。


---

## 13. コア設計の確定状況とフェーズ 2

### コア設計（すべて確定）

| 章 | トピック | 状態 |
|---|---|---|
| 7 | グローバル一意エンティティ ID | ✅ 確定 |
| 8 | 制御プロトコル | ✅ 確定 |
| 9 | プレイヤー状態シリアライズ | ✅ 確定 |
| 10 | ゾーン境界 / fan-in | ✅ 確定 |
| 11 | セッション/トークン | ✅ 確定 |

### フェーズ 2で挙げた課題と現行確認

> 現行照合: 下の課題一覧は設計意図を残す。Authとgameplay状態引継ぎ、AOIには実装があるため一律の未着手一覧ではない。refresh token・角のキャッチアップ品質等は未確認: 対象機能の現行受入を今回実行していない。

- 非プレイヤーエンティティの **per-entity AOI** 絞り込み（第 10.8 章）。
- 角での**複数隣接ゾーン同時購読**、キャッチアップ範囲の厳密化（第 10.8 章）。
- **実際の認証サービス**の実装と**リフレッシュトークン**（第 11.5 章）。
- プレイヤー状態 v2 以降の**ゲームプレイ状態**（health / inventory 等、第 9.5 章）。

---

## 付録: 用語

- **データプレーン / 制御プレーン**: 経路の二分割。前者は素通し、後者は Gateway が解析。
- **ハンドオフ**: あるプレイヤーの権威を Zone A から Zone B へ引き継ぐこと。
- **fan-in**: 境界付近で複数ゾーンのストリームを 1 クライアントへ束ねること。
- **セッション表**: Gateway が持つ `clientPeer ⇄ 現在ゾーン` の双方向対応表。
