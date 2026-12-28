# netpacket 実装報告

## ワイヤ互換性

.NET SDK 10.0.404 を使い、四つのアセンブリにリンクした実ファイルの型を比較した。**196 ワイヤ型、362 宣言、重複 166 宣言**。同じ完全修飾名でプロパティ順・名前・型の不一致は 0 件。各ワイヤ型の2ケースを重複側でも本物の C# LiteNetLib で直列化し、バイト差も 0 件だった。

C++ の一致検査は全 196 型の計 392 ベクタを JSON から読み、入力値からの直列化と、C# から受信して再直列化する経路を走らせる。一致検査のほか、途中で切れたヘッダ・ペイロード・数値・文字列、過大な長さ、不正 UTF-8、UTF-16 長制限、未登録ハッシュ、連結パケットを検査する。

### 定義元

件数はファイルごとの宣言数。完全修飾名が同じ定義は集約する。

| ファイル | 宣言数 |
|---|---:|
| `backend/gateway/GatewayServer/GatewayControlPackets.cs` | 157 |
| `backend/gateway/GatewayServer/TradeProofPackets.cs` | 3 |
| `backend/gateway/LoadTest/UnityGameplayPackets.cs` | 3 |
| `unity/Assets/_Client/Scripts/ActivityLogClientPackets.cs` | 1 |
| `unity/Assets/_Client/Scripts/ChatClientPackets.cs` | 2 |
| `unity/Assets/_Client/Scripts/FriendClientPackets.cs` | 10 |
| `unity/Assets/_Client/Scripts/GatewayClientPackets.cs` | 12 |
| `unity/Assets/_Client/Scripts/GuildClientPackets.cs` | 21 |
| `unity/Assets/_Client/Scripts/InventoryClientPackets.cs` | 19 |
| `unity/Assets/_Client/Scripts/PartyClientPackets.cs` | 9 |
| `unity/Assets/_Client/Scripts/QuestClientPackets.cs` | 6 |
| `unity/Assets/_Client/Scripts/SkillClientPackets.cs` | 5 |
| `unity/Assets/_Client/Scripts/StatusClientPackets.cs` | 2 |
| `unity/Assets/_Client/Scripts/TradeClientPackets.cs` | 1 |
| `unity/Assets/_Server/Scripts/Packets/GatewayControlPackets.cs` | 70 |
| `unity/Assets/_Shared/Scripts/Admin/AdminPackets.cs` | 5 |
| `unity/Assets/_Shared/Scripts/Networking/ZoneTransferOrchestrationProtocol.cs` | 8 |
| `unity/Assets/_Shared/Scripts/Packets/AdminWorldSceneBindingPacket.cs` | 1 |
| `unity/Assets/_Shared/Scripts/Packets/CombatPackets.cs` | 13 |
| `unity/Assets/_Shared/Scripts/Packets/EntityPackets.cs` | 3 |
| `unity/Assets/_Shared/Scripts/Packets/MovementPackets.cs` | 2 |
| `unity/Assets/_Shared/Scripts/Packets/StarterTownServicePackets.cs` | 4 |
| `unity/Assets/_Shared/Scripts/Packets/TradePackets.cs` | 2 |
| `unity/Assets/_Shared/Scripts/Packets/ZoneTransferPackets.cs` | 3 |

調査範囲の C# パケット候補ファイルはリンクできた。Unity 依存でリンクを見送った定義ファイルは 0 件。`unity/Assets/_Server/Scripts/Packets/QueuePackets.cs` はコンパイル対象に含む。そこにある `OutgoingPacket` は送信待ちキュー用の struct なのでワイヤ型集計から除外した。`LifecycleRecoveryWireProtocol.cs` の抽象ベースは、具象派生型の継承プロパティを得るためにリンクした。型選定ルールは [生成器の手順](generator/README.md) を参照。

### フィールド型

- 196 型で観測した型は `bool`、`int`、`uint`、`long`、`ulong`、`float`、`double`、`string`、`byte[]`。
- 直列化ライブラリは加えて `byte`、`sbyte`、`short`、`ushort`、`char`、`Guid`、プリミティブおよび文字列の配列、非 null List、列挙型の整数表現、32-bit 長の文字列に対応する。C# の `NetSerializer` 自身が列挙型の基底型を `byte` と `int` に制限する。
- `IPEndPoint`、独自の `INetSerializable`、`RegisterNestedType` で登録する型、nullable unmanaged、List の null 表現、入れ子のパケット宣言は生成対象外。現在の 196 型には該当フィールドがない。生成器は未対応のプロパティ型に出会うとエラーにする。
- このモジュールのスキーマ検証は型、プロパティ順、ワイヤバイトを対象とする。セッション、配送チャネル、フレームの nonce、ペイロードの意味上の妥当性は利用側で判定する。

### byte[] を持つ5型の長さ制限

生成済み196型のうち `byte[]` を持つ型を、Gateway と ZoneServer のソースで追跡した。65,536バイト以上については、直列化前に許容される経路と、通常の生成元で実際にそのサイズになるかを分けて記載する。

| パケットとフィールド | C# の長さ制限と到達性 |
|---|---|
| `TargetedPacket.Payload` | ZoneServer の `SendTargetedPacket(string, byte[])` は配列をそのまま渡し、`SendTargetedPayload` の通常経路は個別長を検査せずに直列化する。admission 待ち中は合計1 MiBまでで、65,536バイトを許容する。従って送信入口へその長さを渡せば到達しうる。Gateway がデコード後に受け取るフィールドは ushort 長の範囲内になる。通常運用での発生は未計測。根拠は `GatewayConnector.cs:276–277,5312–5317,5345–5368` と `NetworkManagerBase.cs:205–209`。 |
| `TargetedMovementSnapshotPacket.Payload` | ZoneServer の確認済み生成経路は固定長 `MoveUpdatePacket` を1個ずつ直列化する。32バイトのフィールドと8バイトのハッシュで計40バイト。ラッパーの送信経路に配列の明示上限はなく、Sequenced の MTU 制限は直列化後に掛かる。根拠は `GatewayConnector.cs:4686–4725,5452–5472`、`MovementPackets.cs:24–34`、`NetworkManagerBase.cs:213–220`、`LiteNetPeer.cs:641–647`。 |
| `NetworkPackets.Zone.ZoneFramePayloadPacket.Payload` | Gateway の `CreateZoneFramePayload` は nonce を確認し、配列を複製して個別長の確認をせず直列化する。Zone パケットからデコードした入力は最大65,535バイト。Redis 経由の `TargetedForwardEnvelope` は既定の上限が65,536バイトで、等値も検証を通るため、条件を満たす転送レコードからは65,536バイトが外側の直列化に到達しうる。通例の Zone→Gateway 発行元からその長さのレコードが生じることは確認していない。根拠は `TargetedForwarding.cs:32–59`、`GatewayServer.cs:8501–8521,9168–9169,9198–9206`。 |
| `ZoneLifecycleRecoveredEventOffer2Packet.SavedEventBytes` | 1〜32 KiB。ZoneServer は送信キュー投入前の要求ダイジェスト計算で `LifecycleRecoveryWireShape.TryValidate` を通し、Gateway も要求を検証する。65,536バイトは拒否される。根拠は `ZoneLifecycleRecoveryTransportCoordinator.cs:516–526`、`LifecycleRecoveryWireProtocol.cs:242,411,850–854`、`GatewayLifecycleRecoveryBootstrapCoordinator.cs:1406–1407`。 |
| `ZoneProgressEventRequest2Packet.SavedBytes` | 1〜32 KiB、パケット全体は34 KiB以下。ZoneServer は送信前に、Gateway は受信ハンドラで検証する。ZoneServer のイベント保存バイト生成にも32 KiB上限がある。65,536バイトは拒否される。根拠は Unity 側 `GatewayControlPackets.cs:494–508`、`GatewayZoneEventTransportAdapter.cs:36`、`ZoneProgressEvent.cs:84,107` と、Gateway 側 `GatewayControlPackets.cs:720–734`、`GatewayServer.cs:6115–6117`。 |

## 手書きの形式

| 場所 | 内容 |
|---|---|
| `unity/Assets/_Shared/Scripts/Networking/LifecycleRecoveryWireProtocol.cs` | ライフサイクル回復要求のダイジェスト用正規化バイト列と回復ワイヤの構造検証。派生クラスの通常のパケット符号化のみ今回の対象。 |
| `unity/Assets/_Shared/Scripts/Networking/ZoneTransferSkillHandoffProtocol.cs` | 転送先の admission とスキル cooldown を含む独自バイナリを生成し、Base64 で運ぶ。 |
| `unity/Assets/_Shared/Scripts/Networking/ZoneTransferOrchestrationProtocol.cs` | 転送オーケストレーションの正規化要求と MAC 入力を組み立てる。8 個のパケットクラスの通常の直列化は今回の対象。 |
| `backend/Shared/ZoneProgressEventSavedBytesCodec.cs` | 進捗ジャーナルの保存済み ZPEV バイト列に対する版、イベント種別、長さ、UTF-8 とフィールド値の検証。 |
| `backend/gateway/GatewayServer/GatewayServer.cs` の `CreateZoneFramePayload` | 現行の Gateway は `BindingNonce` と既存のバイト列を `NetworkPackets.Zone.ZoneFramePayloadPacket` に入れ、実際には `NetPacketProcessor` 経由で外側を符号化する。外側のパケット型は生成済み。内側の解釈と nonce による配送条件は利用側の範囲。 |

`BoundedEventChannelPolicy.cs` の別実装も .NET UTF-16 コードユニットごとに XOR と乗算を行う。C++ 側は同じハッシュ計算を `packet_hash` で提供する。

## 実行結果

初回の実装時に開発用コンテナ内で実行した。

| コマンド（dev.ps1 経由） | 結果 |
|---|---|
| `dotnet build … --artifacts-path /build/netpacket-gen` | 終了 0、0 Warning(s)、0 Error(s)。 |
| `dotnet /build/netpacket-gen/bin/Generate/debug/Generate.dll /src /build/netpacket-gen` | 終了 0、`196 wire types, 362 declarations, 166 duplicate declarations matched.` |
| `cmake -S server-cpp -B /build/netpacket -G Ninja` | 終了 0、`Build files have been written to: /build/netpacket`。 |
| `cmake --build /build/netpacket` | 終了 0、netpacket のコンパイルとリンクに警告なし。他担当の `lnl/tests/manager_test.cpp:49` に警告 1 件。専用ターゲット指定の再確認も終了 0。 |
| `ctest --test-dir /build/netpacket --output-on-failure` | 終了 8、netpacket 8 件は成功。全体は 18/23 件成功。並行作業中の common で Http 2 件、GrpcWeb 2 件、Metrics 1 件が失敗。 |
| `ctest --test-dir /build/netpacket -R '^Net(Data\|Packet)' --output-on-failure` | 終了 0、`100% tests passed, 0 tests failed out of 8`。一致検査の GoogleTest XML で `wire_types=196`。正規表現の縦線の前のバックスラッシュは表のエスケープ。 |

コーディネーターの指示に基づき、作業の合否は netpacket のターゲットとテストで判定した。ネットワーク互換性の独立レビューはコーディネーター側の工程。

独立レビュー指摘の修正後、開発用コンテナで `cmake --build /build/netpacket --target seamless_netpacket seamless-netpacket-test` が警告なしで成功した。`ctest --test-dir /build/netpacket -R '^Net(Data|Packet)' --output-on-failure` は終了0で9件すべて成功した。未登録ハッシュの直後から読み出せること、65,535バイトを `FF FF` と全データで出力できること、65,536バイトを拒否して既存出力を保持すること、全196型の C# バイト一致を確認した。
