# 取引Progressの有限負荷・DB停止復旧実証

## 実行条件と対象

2026-09-10に統合ブランチ `codex/persistence-completion` の `58728fe0` と、旧世代のhealth=503を必須にするハーネス変更で測定した。単一Windowsホスト（Windows 10.0.26200、論理32プロセッサ、.NET 10.0.9）上のProgressと使い捨てPostgreSQL 16 Alpineへ直接HTTPで接続した。Unityのビルド・クライアントと、この作業の他のDBテストは測定中に停止した。OS全体の無負荷は保証しない。

これは**30,000 CCUの証明ではない**。Gateway・Zone・外部ネットワーク・同期スタンバイを負荷経路に含めず、CPU使用率も測っていない。ユーザー数は登録対象数で、ゲーム接続数ではない。短時間の有限測定であり、長時間安定性や限界容量を示さない。

```powershell
dotnet run --project backend/gateway/CapacityProof -c Release -- --users 32 --read-rounds 16 --concurrency 8 --output <result-directory>
```

同様に128ユーザー/同時16、512ユーザー/同時32を順次実行した。全条件で読取16ラウンド。オプション上限はユーザー2～512（偶数）、ラウンド1～100、同時1～128。Docker DesktopのLinux containerと.NET SDK 10が必要。

## 実測値

各条件1回。分位はnearest-rank、遅延はHTTP往復、単位ms。ops/sは各フェーズ全体の壁時計時間から算出する。Create/Cancelはユーザーペアにつき各1回なので、特に32ユーザーのp99は少数標本の最大値と同じになる。

|ユーザー/同時|操作|件数|p50 ms|p95 ms|p99 ms|最大 ms|ops/s|
|---|---|---:|---:|---:|---:|---:|---:|
|32/8|GetPlayer|512|6.18|7.86|17.11|19.41|1219.18|
|32/8|CreateTrade|16|23.02|57.16|57.16|57.16|194.89|
|32/8|CancelTrade|16|20.43|26.72|26.72|26.72|334.78|
|128/16|GetPlayer|2048|7.44|10.92|17.54|23.76|2009.18|
|128/16|CreateTrade|64|26.98|80.27|82.74|82.74|391.42|
|128/16|CancelTrade|64|28.63|39.98|40.39|40.39|514.07|
|512/32|GetPlayer|8192|9.18|12.57|15.84|28.58|3346.63|
|512/32|CreateTrade|256|30.26|83.65|84.10|85.65|844.91|
|512/32|CancelTrade|256|30.81|38.83|40.01|40.77|981.35|

全操作が期待結果（Ok / Created / Cancelled）になり、全条件で `Passed=true`。SLOのしきい値や30,000 CCUへの外挿は行わない。原データは[32](validation/capacity-20260910/users-32.json)、[128](validation/capacity-20260910/users-128.json)、[512](validation/capacity-20260910/users-512.json)に保存した。

## DB停止と旧世代の排除

各測定後、別の取引でA=125 Gold/ポーション4個、B=75 Gold/6個を確定する。PostgreSQLを停止して新規mutationを送り、成功を返さないことを確認する。許容結果はUnavailableまたはNoHttpResponseで、Recorded=falseが必須。応答がないことだけから未実行・rollbackを断定しない。

同じ公開ポートでDBを再起動し、**元のProgressが両者の確定資産を読み戻すまで最大30秒待つ**。revision・Gold・stack ID・数量の一致が必須。その後に後継Progressを起動して世代を更新し、資産を再確認する。停止中の操作は同じキーで結果照会し、CreatedまたはRetrySameCommandへ収束することを検証する。

|ユーザー条件|停止中の応答|元Progressの復旧|結果照会|復旧時間 ms|旧世代mutation|旧世代health|
|---|---|---|---|---:|---|---:|
|32|Unavailable|Ok/Ok|RetrySameCommand|1485.29|Unavailable|503|
|128|Unavailable|Ok/Ok|RetrySameCommand|1676.86|Unavailable|503|
|512|Unavailable|Ok/Ok|RetrySameCommand|1503.35|Unavailable|503|

復旧時間はDB再起動開始から、元Progressの資産読込と後継Progressの起動・両者の資産読込まで。障害検出や人の判断時間は含まない。全条件で資産一致、公開ポート維持を確認した。元Progressの復旧を先に確認するため、DB停止中の故障を後継起動によるfenceと取り違えない。

初期ブランチではhealth固定200だったが、統合後はDB接続・起動世代を検証する。ハーネスも旧世代の503を必須とする。これはactive/passiveの世代排除であり、Progressを同じDBでactive/activeにして処理能力を増やす検証ではない。

## 分離と限界

ハーネスはランダムなコンテナ名・秘密値とloopbackポートを使い、終了時に自分のコンテナとvolumeだけを削除する。既存DBを使わず、秘密値をコマンド引数やレポートへ出さない。

この試験は同一DBプロセスの停止・再起動だけを対象とする。同期レプリカの別実証は[同期レプリカ検証](synchronous-replica-proof_20260910.md)を参照。いずれも単一ホスト上の検証であり、ホスト・ストレージ喪失や自動昇格、実運用のRPO/RTO保証を示さない。

## 起動モード変更後の回帰確認（2026-09-13）

現在のProgressServerは明示的な実行モードを必須とするため、旧ハーネスは初回起動で `ProgressRuntimeModeInvalid`（exit 78）となった。初回・後継の両プロセスに `PROGRESS_RUNTIME_MODE=IsolatedProof` と `PROGRESS_ISOLATED_REWARD_PROOF_MODE=false` を渡すよう修正した。レポートの対象記述にも取引実証モードを明記し、Canonical V2の参加・Gateway負荷検証とは区別する。

32ユーザー、読取16ラウンド、同時8で再実行し `Passed=true`。512回の読取、取引作成16件、取消16件が成功した。停止中はUnavailable、元Progress復旧はOk/Ok、確定資産は一致し、停止中の要求照会はRetrySameCommand、後継起動後の旧Progress書込みはUnavailable・healthは503だった。検証用コンテナは終了時に削除済み。他の実装・テストと並行した機能回帰確認であるため、上の性能測定値は更新しない。

原レポート: `P:/Temp/persistence-completion-final/capacity-runtime-aligned/capacity-proof-report.json`。SHA256: `BBE4C30C53CD6EC56C2F254F7833491EAC0E607EDDA6F4C1EF830EC665BEDEE4`。
