# 統合後の追加監査・検証（2026-09-22）

追記: 本報告で未完了だった実クライアント冒険E2Eは、その後の現行V2構成で完走した。結果と変更点は [現行V2 E2E検証結果](adventure-v2-e2e_20260922.md) を参照。以下は当時の検証記録として保持する。

基点は `c4c857a6951a85b0406482c76f1c1e602681614c`。前回の統合検証とは別に、未実施だったビルド対象、実行環境、境界値、管理操作を検証した。証跡保存先は `P:/UnityProjects/SeamlessMMO-audit-20260922/`。

## 修正した問題

| 問題 | 修正・確認 |
|---|---|
| Gateway Dockerが共有ソースを含まずコンパイルできない | Dockerfileとコンテキスト許可リストにAdminContracts/AdminPackets/ZoneCoordinateFrameを追加。最終ソースでARM64ビルド成功 |
| 各Zone snapshotが合法でも合成保存後に56,000 byteを超え、load/buildや応答が成立しなくなる | 保存メタデータ確定後の最終JSONを永続化前に検査。超過時は旧版・request履歴を変更せず拒否。ASCII/JSON escapeされる日本語、旧版の再読込、同requestの再試行を検証 |
| 管理画面が全インターフェイスで管理APIを待ち受け、外部Originや巨大本文を拒否しない | HTTP loopback限定、Host/Origin/Fetch Metadata検証、64KiB上限、JSON検証、途中切断後もサーバー生存を確認。UDPテストプロキシの既存バインドは維持 |
| kubectlのSSHコマンドが入力をshell文字列へ直結 | 全引数をPOSIX quoteし、Kubernetes名・種別・レプリカ数を検査。StatefulSetの種別正規化も修正 |
| 転送・ghostのNaN/Infinity速度が通過し、転送先状態やRedis JSON化を壊し得る | Gateway入口と最終変換、coordinatorのキャッシュ更新前に拒否。NPC寿命も有限値とし、負値sentinelは維持。正常リトライ・転送の継続を確認 |
| additive sceneの別Zone原点を参照して登録し得る | connector自身のscene root配下からだけ原点を取得 |
| root位置とframe移動量が個別に有限でも、和がfloat範囲を超える | 全rootの移動後座標を先に検査し、失敗時に部分移動やbinding/ready更新を行わない。additive loadも全rootを変更せずエラー報告 |
| 冒険E2Eが本番remote Gatewayへ旧embedded DB設定を渡して起動前exit78となる | 既存stage6方針に沿って専用GatewayLegacyProofServerを選択。proofであることを表示し、子プロセスは非表示のまま、C# callbackでstdout/stderrを親ログへ転送（stub確認済み）。冒険完走は下記の理由で未完了 |

## 完了した検証

| 対象 | 結果 | 証跡 |
|---|---|---|
| Gateway全suite | **1,577成功、0失敗、3スキップ / 1,580** | `NEW/gateway-final.trx`、`.log` |
| バックエンドE2E | **83成功、0失敗、1スキップ / 84** | `NEW/e2e-final.trx`、`.log` |
| 非有限値の追加・関連テスト | 69/69成功。初回1件は配送先のないfixtureの期待値を修正後、再実行成功 | `finite-ingress-targeted.trx` |
| 保存上限回帰 | 修正前2件のassert失敗を確認。修正後管理系8/8成功 | `world-size-before.trx`、`admin-regression.trx` |
| Unity座標・原点 | **14/14成功**。修正前3件の期待値不一致を確認 | `coordinate-before3.xml`、`coordinate-after3.xml` と各log |
| Control panel | **14/14成功**（root 12 + 既存contract 2）、実HTTPサーバーの正常200/拒否403/413/400、途中切断後200を含む | `control-panel-all-final.log` |
| Bounded LiteNetLib | 27/27成功 | `bounded-network.trx` |
| DevUdpRelay Release | 警告0、エラー0 | `dev-udp-relay-build.log` |
| VS-00 Unity Job終了処理自己検査 | 成功、専用Job配下のみ終了 | `vs00-unity-job-selftest.log` |
| VS-00 ProjectSettings復元自己検査 | 成功 | `vs00-project-settings-restore-selftest.log` |
| Gateway Linux ARM64 Docker | 最終修正ソースで成功 | `NEW/gateway-linux-arm64-final-build.log` |
| Unity Linux x64 Dedicated Server | Developmentビルド成功 | `linux-server-build2.log`、`linux-artifact-hashes.json` |
| Linux Unity/ZoneManager | WSL Ubuntuで登録成功、TTL 15秒を超える18.06秒後も同じ登録を維持 | `linux-runtime-result.txt`、`linux-zones-initial.json`、`linux-zones-heartbeat.json` |
| Progress/PostgreSQL限定検証 | 32ユーザー/並列8、read512件、create/cancel各16件成功。停止中Unavailable、復旧後Ok、保存資産保持、旧プロセスwrite拒否・health503 | `capacity-proof/capacity-proof-report.json` |

Gatewayの3スキップは通常設定のNative Unity連携ケース。バックエンドE2Eの1スキップはAdmin Unity artifactのopt-inケース。前回の統合検証では別途実行済みだが、今回の全suite成功件数に含めていない。

Unity追加テストの初回は、binding overflowのassert失敗以外に、EditMode非対応SceneManager.CreateSceneと未保存sceneへのadditive作成でテスト初期化が失敗した。これらは製品バグの再現証拠とはしない。専用preview sceneへ変更した `coordinate-before3.xml` では、binding受理、部分的なroot移動、server IsReadyの3件がいずれも期待値不一致となり、修正後 `coordinate-after3.xml` で全14件成功した。

Unity Linux x64 Dedicated Serverのビルドと、その成果物による登録・heartbeat確認は基点c4c857a6のUnityソースで行い、その後の座標修正を含む最終Linuxバイナリの再ビルドではない。座標修正後はUnity EditModeとWindows Client/Serverビルドを検証した。

Linux初回ビルドは検証側の出力先がツールの許可範囲外だったため拒否された。`outputs/`配下に変更して再ビルドした。WSLにはICUがなく、このZoneManager起動確認のみ `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` を使用した。起動作業ディレクトリは公開済みバイナリのフォルダに固定した。

## 実クライアント冒険E2Eの未完了項目

最終runtimeソースをvalidation Aへ同期し、Windows Client/2 ZoneのDevelopmentビルドに成功。GatewayLegacyProofServer/Auth/ZoneManagerを起動し、実Clientの認証成功と2 Zoneの登録を確認したが、結果は **`Passed=false`, `timeout:AwaitSession`**。証跡は `vs00-final-attempt/result.json` と同フォルダのclient/village/grassland/buildログ、`vs00-runtime3.log`。

コード上、現行Unity Clientは通常接続で `SessionHello2Packet` を送り、LegacyProof側 `OnSessionHello2` は `ProtocolMismatch` で拒否する。この非互換は既存の `UnityAuthSessionE2ETests.LegacyGateway_RejectsV2SessionHello` にも明示され、今回のバックエンドE2Eでも成功している。したがって、LegacyProofへのartifact選択修正だけでは現行Clientによる冒険受入は成立しない。remote Gateway/Progress/Redis/Zone outboxを揃えた冒険harnessへの移行が残る。本番のV2制約を緩めたり、LegacyProof結果をremoteの合格として扱ったりしていない。

初回はUnityの改行正規化によりソース同一性guardが拒否した（Gitの内容差分なし）。次は旧DB設定をremote artifactが拒否して起動timeout。その後LegacyProofへ修正した実行が上記のセッション待ち失敗となった。最後の非表示出力転送修正はAST・stubで検証し、冒険が完走したという証拠にはしていない。

## 証拠の範囲と残項

- Linux確認は登録・ハートビートの範囲。Linuxゲームプレイ、ARM64実機での起動・性能は未確認。
- CapacityProofは独立したProgress HTTPと使い捨てPostgreSQLの小規模検証。Gateway経由の負荷、canonical V2 admission、CCU、本番容量の証明ではない。
- 冒険E2EはLegacyProof構成であり、remote productionの冒険受入と区別する。
- admin build workerは完了request/status/artifactを保持し、pollも全requestを列挙する。長期運用時の履歴保持・削除方針と負荷測定は残る。保存履歴を独断で削除する変更は加えていない。
- doubleの巨大な原点を共有プロトコルが表現できても、Unity endpointにはfloat範囲の制約がある。既存のendpoint拒否を維持し、プロトコルの範囲を一律に縮める変更はしていない。

## 作業保全・レビュー

メインEditorと分けた既存の専用作業ツリーでUnityビルド・テストを実施した。validation Aの既存変更は `refs/audit-backup/20260922/validation-a` (`e6947c3ae1e119d8cfb2c1d2e53101417a30c7cc`) に保存、validation Bの開始前差分は証跡 `B-before-linux/` に保持した。

保存上限・通信境界・管理画面・座標・harnessはいずれも実装と別工程で差分を確認した。保存上限/通信境界/harnessは別担当の独立レビューを実施。公開操作、push、既存環境へのデプロイは行っていない。

コード修正を `develop` へfast-forwardした後、メインUnity Editorでも再コンパイル完了を確認した。`isPlaying=false`, `isCompiling=false`, `isUpdating=false`, `scriptCompilationFailed=false`, active scene `isDirty=false`。新しいscene限定origin検索とatomic root移動メソッドがロード済みであることをreflectionで確認した。統合前のHEADは `refs/audit-backup/20260922/main-before-fixes` に保持した。
