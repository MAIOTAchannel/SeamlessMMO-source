# E2a native Unity zone-event pair

最終確認: 2026-12-04（develop 6876b29f）

> 現行での位置付け: 以下は `backend/gateway/GatewayServer.Tests/NativeUnityGatewayZoneEventPairTests.cs` とUnity EditModeのC#比較・互換試験であり、C++本番Gateway/ZoneのE2Eではありません。C++側の現行経路は `server-cpp/gateway/src/recovery_event.cpp`、`server-cpp/zone/src/outbox_event_sender.cpp` 等を別途検証してください。
> 未確認: この更新ではテストを実行していません。末尾のpassed件数は旧文書に記録された過去の実績であり、develop 6876b29f の再実行結果ではありません。

`NativeUnityGatewayZoneEventPairTests` is an opt-in pair test. It starts the executable Gateway with Redis and launches the configured Unity Editor in EditMode. Unity composes its production `Server`, `GatewayConnector`, `ZoneManagerRegistrar`, outbox coordinator, runtime host, lifecycle registry, sender, and Gateway transport adapter.

The test makes the first Gateway connection lose the first committed packet before its receipt. A second client admission causes the production Gateway to select the replacement outbound connection. Unity verifies that the replayed Protocol 2 commit is the immutable full tuple, including `AdmissionPurpose = "Initial"` and an empty `TransferId`, then submits two durable events. After the first event reports `DurableEnqueued`, the fixture mutates its local draft through reflection and verifies that the persisted bytes still post `native-first`. The Gateway fixture verifies the current exact receipt, two lease validations, two recorded event posts in sequence, and zero remaining Gateway completion permits.

Run only through `GatewayServer.Tests` with `SEAMLESS_NATIVE_ZONE_EVENT_PAIR_RUN=1`, `SEAMLESS_NATIVE_ZONE_EVENT_UNITY_EDITOR` set to `C:/Program Files/Unity/Hub/Editor/6000.3.16f1/Editor/Unity.exe`, and `SEAMLESS_NATIVE_ZONE_EVENT_UNITY_PROJECT` set to the absolute `unity` directory. The backend fixture supplies isolated lease credentials and storage. The Unity test skips without the opt-in marker and fails when an opt-in run omits required host configuration.

## 過去に記録されたValidation（現在版での再実行は未確認）

- `ProtocolV2WirePacketTests`: 7 passed.
- Unity 6000.3.16f1 EditMode `PacketRoundTripTests`: 37 passed, 0 skipped.
- Native Zone Event pair: backend 1 passed; selected Unity XML contained exactly 1 passed test and 0 skipped tests.
- Native Guild pair: backend 1 passed; selected Unity XML contained exactly 1 passed test and 0 skipped tests.
- After both native runs, no process remained for the configured Unity Editor executable path.

## 現在の実行条件の補足

opt-in未指定に加え、Docker daemonが利用できない場合もFact attributeはskipします。Editorパスは例示であり、その版のインストールや起動可否は未確認です。実行時はインストール済みEditorを明示し、バックエンド結果だけでなくUnity XML内の対象テスト・passed・skippedを確認してください。

```powershell
dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj --filter FullyQualifiedName~NativeUnityGatewayZoneEventPairTests
```

上記は本文のopt-in環境変数を設定した上で実行します。Editorを使用中の場合の同一project同時起動は避けてください。
