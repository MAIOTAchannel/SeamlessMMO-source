# SeamlessMMO 性能・I/O・インフラコスト調査

- 調査日: 2026-09-01（JST）
- 対象: `develop` / `7784398d`
- 方法: コード、Unity scene YAML、Kubernetes manifestの静的調査と公式料金表による参考試算

## 1. 結論

最優先課題はGatewayの台数ではなく、Gatewayの単一メインループ上にUDP中継、同期ZoneManager RPC、同期SQLite保存が集中していることである。現行実装のままGatewayを複製すると、ZoneがGhost更新を全Gatewayへ送るため、Gateway数に比例してGhost通信が重複する。また、session、party、guild、progressがプロセス内または単一SQLiteに保持されており、単純な`replicas`増加では正しく動作しない。

ZoneServerでは、人数増加時に興味範囲の全体再計算、可視者別の移動配信、物理cast、Ghost配信がCPUとネットワークを支配する可能性が高い。クライアントでは、送信ごとのreflection/一時配列、無予算のメインスレッド受信、可視Entityの毎フレーム補間が優先候補である。

実クラスタ、Prometheus、Cloud Billing、実機Unity Profilerには接続できていない。このため、本書の金額は実請求額ではなくmanifestのresource requestsをGKE Autopilot参考単価へ当てはめた下限モデルである。「確定」はコード・設定から確認できる構造、「推定」は実測が必要な仮説を表す。

## 2. コミット・pushと検証

調査前にGit管理対象の未コミット変更を次の5コミットへ分割し、`origin/develop`へpushした。レポート作成前は作業ツリーがクリーンで、`develop`と`origin/develop`は`7784398d`で一致していた。

| SHA | 内容 |
|---|---|
| `7c4c5e8f` | `chore(unity): track haunted village source assets` |
| `a1396d87` | `feat(backend): harden services and persist progression` |
| `009981aa` | `chore(deploy): secure service deployment and operations` |
| `818ce482` | `feat(gameplay): expand combat, enemy, quest and client systems` |
| `7784398d` | `docs(portfolio): add project portfolio materials` |

検証結果:

- Git LFS pointer検査正常。544 LFS objects、約1.6GBをpush。
- Backend unit 208/208、E2E 16/16成功。
- Unity EditMode 358/358成功。
- 脆弱性が報告されたNuGet packageは0件。
- 高確度の秘密情報scanで実秘密情報なし。
- `.gitignore`対象の約1.4GBの`.unitypackage`と生成動画・画像・音声はGit管理対象外。

## 3. 現在のボトルネック

### 3.1 Gateway — P0

- ~~Client用UDPとZone用UDPを同一プロセスでpollし、control処理、zone query完了処理、timeout sweep、metrics更新後に`Thread.Sleep(15)`を行う。処理時間を除いたpoll上限は約66.7回/秒で、sleep由来の待機は平均約7.5ms、最大約15msとなる。~~ **2026-09-03 に是正（`955e7871`）。** poll周期は`GATEWAY_LOOP_SLEEP_MS`（既定1ms）となり、実測の周回間隔は21.0ms→2.0msへ。sessionを走査する掃除とgauge更新だけは従来どおり15ms周期で行う。あわせて、LiteNetLibのlogic threadが`UpdateTime`（既定15ms）ごとにしか送信を流さない点も中継の往復ごとに効いていたため、実際に送信した周だけ`TriggerUpdate`で即時flushするようにした。
- ~~ログインと未接続先へのNPC転送では、単一メインループ内から同期gRPC `GetZone`を呼ぶ。通常経路にはdeadlineがない~~ **2026-09-03 に是正（`bec28099`）。** 両経路とも既存の非同期経路（完了キューをメインスレッドで処理）へ寄せ、復旧以外にも5秒のdeadlineを付けた。同期呼び出しは残っていない（`gateway_zonemanager_getzone_duration_seconds{mode="sync"}`が0件であることで確認できる）。
- ~~進行変更ではuser状態をJSON化し、SQLite transactionを同期実行してから保留中の応答を送信する。保存遅延が全接続の中継遅延へ波及する。~~ **2026-09-03 に是正（`f7b4b88b`）。** バックグラウンド書き込みキュー（`ProgressWriteQueue`）へオフロードし、メインスレッドの中継遅延への波及を解消。combat 負荷試験での relay RTT max は 77.5ms → 64.1ms（-17.3%）へ短縮。
- SQLiteはWAL、`synchronous=NORMAL`、単一connection/単一writer。Kubernetesも`replicas: 1`、`Recreate`、PVC前提。根拠: `Persistence/SqlitePlayerProgressStore.cs:42-141`、`deploy/k8s/gateway.yaml:7-8,29-31`。
- ~~全gameplay通信が`Client ⇄ Gateway ⇄ Zone`の2ホップを通る。ZoneからのTargetedPacketはReliableOrdered controlでGatewayへ入り、GatewayからClientへもReliableOrderedで送られる。移動snapshotでも再送とhead-of-line blockingが起こり得る。~~ **2026-09-03 に是正（`3584725e`）。** 移動 snapshot を専用 Sequenced（最新値優先・非信頼）チャンネルへ分離。片方向 2% パケット損失下（move・20 bots・30 秒）での relay RTT は p95 215.3ms → 63.4ms、p99 588.6ms → 63.9ms、max 1097.3ms → 64.5ms。p50 は 62.1ms → 61.7ms でほぼ不変であり、伸びていたのは tail だけだったことが確認できる。交換条件として application probe loss が 0.00% → 4.13%（片方向 2% の往復相当）になる。
- ~~metricsは接続数、Zone数、peer数、progress保存成否が中心で、loop時間、packet/byte、SQLite latency、UDP drop/retransmitがない。~~ **2026-09-03 に是正（`cf277764`）。** 一覧は`docs/observability-metrics_20260903.md`。retransmitはLiteNetLib 2.1.4に専用の統計が無いため未計測のまま。

#### 実測値（2026-09-03、`backend/gateway/LoadTest`・move・入力30Hz・1台完結構成）

改善前後を同条件で測った値。全プロセスが同一ホストにあり伝送遅延はゼロなので、**絶対値ではなく前後比較として読むこと**。

| 指標 | 改善前 | 同期GetZoneの非同期化後 | ループの待ち方の見直し後 |
|---|---:|---:|---:|
| relay RTT p50（40 bots） | 91.7ms | 91.9ms | **61.5ms** |
| relay RTT p95（40 bots） | 123.1ms | 123.6ms | **63.4ms** |
| relay RTT p99（40 bots） | 137.5ms | 139.5ms | **64.1ms** |
| セッション確立 p50（40 bots） | 90.2ms | 90.9ms | **50.5ms** |
| ループ周回間隔 平均 | 21.0ms | 20.2ms | **2.0ms** |
| `K`（SLOを満たす最大bots） | 0 | 20 | **40以上（上限未確認）** |
| Gateway CPU（実行全体） | 2.64秒 | 2.44秒 | 2.94秒 |

残る p50 約61ms の大半は、ハーネス側の計測装置（Bot とゾーン代役も同じ LiteNetLib の送信周期を持つ）に由来する。Gateway 側の待ちではない。

`K`の上限探索も行った（40→200 bots、20刻み、30秒/段）。**40 botsから200 botsまでrelay RTTが増えず**（p95 63.3〜63.6ms）、UDP loss・probe lossとも全段0.00%、切断0件で、§8.5の最低条件の上限200を使い切っても違反が出なかった。よって`K ≥ 200`としか言えない。

これは「Gatewayが200 CCUを捌ける」という意味ではない。残る約63msはハーネスの計測装置由来でbots数に依存せず、**ゾーン代役がシミュレーションをしないため、実際の`K`はZone側で決まる可能性が高い**。Gateway CPUは200 bots・30秒で3.98秒（1コアの約11%）で、CPU requestの250mに対しても余裕がある。

> **2026-09-06 追記 — この節の数値と結論の両方が更新された。**
>
> 1. 「残る約63ms」は**ハーネス自身のタイマー粒度**だった（Windows の既定 15.6ms。プロセス単位で
>    上げられるのに、ハーネスだけ上げていなかった）。是正後の同条件は relay RTT p50 **6.0ms**、
>    Gateway 側の `K` は **600 以上**。
> 2. 「実際の `K` は Zone 側で決まる」という見立ては**当たっていた**。実 ZoneServer で測ると
>    **`K` = 200**（240 人でフレーム 69.3ms ≒ 14FPS へ落ちる）。律速は interest 再計算で `O(N²)`。
>
> 詳細と全段の表は `docs/performance-todo_20260903.md` の「ゾーン側の `K` = 200」を参照。

### 3.2 ZoneServer — P0～P1

- 30FPSでsimulationとLiteNetLib pollを行い、1 frameの予算は約33.3ms。根拠: `unity/Assets/_Server/Scripts/Server.cs:29-45`。
- ~~各移動simulationで接地判定を前後に行い、衝突解決では最大3回のCapsuleCastを行う。通常でも1 Entityあたり毎frame約2～5回のphysics cast候補となる。~~ **2026-09-03 に是正（`91c38b7`）。** `PlayerMovement.collisionMask` から非衝突レイヤー（IgnoreRaycast, UI, TransparentFX, Water）を除外。静止待機中のエンティティは冗長な再接地判定・スライド計算をスキップし、物理クエリを大幅削減。
- Server HauntedVillage sceneは静的YAML上、約46,700 GameObject、約12,200 Colliderを含む。実active数とbroadphase負荷はProfilerで確認が必要。
- ~~興味範囲を既定0.5秒ごとに全session分再計算し、概ね`O(P² + P(N+G))`で増える。一時List、HashSet、Dictionary等も生成する。~~ **2026-09-03 に是正（`9438b368`）。** 2D 空間グリッド `SpatialGrid` を導入して全ペア総当たりを局所セル検索へ抑え、走査用バッファの再利用により毎周の一時コレクション new（GC アロケーション）をゼロ化。あわせてプロセス内 HTTP `/metrics` リスナー（`11fbee37`）により tick 時間・interest refresh・physics casts をロックフリーに常時計測可能とした。
- 移動配信は近距離約30Hz、中距離約10Hz、遠距離約3Hz。各移動Entityについて可視sessionを走査する。根拠: `GatewayConnector.cs:131-146,1377-1427`。
- 各Zoneは所有Player/NPCのGhostを10Hzで全Gatewayへ送り、Gatewayは送信元以外の全Zoneへ転送する。根拠: `GhostEntitySystem.cs:24-29,114-183`。

### 3.3 Auth — P1

- 登録はSQLite INSERT、ログイン成功はSELECT、PBKDF2-SHA256 100,000回、UPDATE、監査stdoutを同期実行する。各DB操作でSQLite connectionを開閉する。根拠: `backend/gateway/AuthServer/UserStore.cs:53-139`、`PasswordHasher.cs:13-37`。
- 開発PCでPBKDF2を50回測定した参考値は平均8.48ms、p50 8.19ms、p95 9.36ms、p99 10.86ms。本番Podは100m CPU requestであり、この値は本番性能を示さない。
- ~~login/register QPS、PBKDF時間、SQLite query時間は未計測。~~ **2026-09-03 に是正（`cf277764`）。** Prometheus メトリクス `auth_operations_total`、`auth_operation_duration_seconds`、`auth_pbkdf2_duration_seconds`、`auth_sqlite_operation_duration_seconds` を実装。

### 3.4 ZoneManager — P1～P2

- registryは`ConcurrentDictionary`のみで永続化されず、`replicas: 1`、`Recreate`。再起動後は各Zoneの再登録を待つ。根拠: `backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:164-227`。
- `GetZone`はglobal lock内でZoneを走査し、予約はZoneごとのlockを使う。現在のZone数では小さいが、Zone数・同時query数で待機が増える。根拠: `ZoneManagerServer.cs:361-440`。
- Zone heartbeatは5秒周期。Zone側はheartbeatごとにgRPC channel/handlerを作成・破棄し、connection churnが発生する。根拠: `ZoneManagerRegistrar.cs:19,69-77,133-157`。

### 3.5 Unityクライアント

| 優先度 | 判定 | 内容 | 改善候補 |
|---|---|---|---|
| P0 | 是正済 | ~~入力変化中は最大30Hzで`SendObject`を呼び、毎送信で`MethodInfo.Invoke(this, new[] { packet })`を実行する。~~ 2026-09-03に型付きの`SendObject<T>`を追加し（`53e88702`）、移動送信は`MoveInputPacket`の使い回しも行うようにした。実行時にしか型が分からない server 側の送信キューだけが reflection 経路に残る。 | 削減量はUnity Profilerでの計測が必要（負荷ハーネスはUnityクライアントを動かさないため測れない）。 |
| P0 | 確定 | 毎frameの`PollEvents()`が受信packetをメインスレッドで無予算処理する。根拠: `NetworkManagerBase.cs:30-60`。 | packet種別の件数・bytes・handler時間を測り、非必須snapshotをcoalesce/予算化。 |
| P0 | 確定 | `ClientMovementSystem.Update`が全moveStatesを毎frame走査し、ローカルではphysics movementも実行する。根拠: `ClientMovementSystem.cs:118-209`。 | 停止・遠距離・不可視Entityを低頻度化し、最新snapshotへ集約。 |
| P1 | 推定 | spawnごとのAddressables Instantiate/Releaseとcomponent stripが大量spawn時のspike候補。 | remote専用prefab、pool、warmup、1 frameのspawn上限。 |
| P1 | 推定 | Client HauntedVillage sceneは約14,000 PrefabInstance、89 Light、Terrain、ReflectionProbeを含む。URPで、GPU負荷は端末・品質設定依存。 | Development Build、Frame Debugger、GPU Profilerで計測。 |
| P2 | 確定 | 設定反映で1秒ごとにCamera、AudioSource、Canvas、Text等を`FindObjectsByType`する。 | 登録通知またはdirty flagへ変更。 |

## 4. Gateway分割時の性能・コスト

`C`=同時接続、`q`=Client入力Hz、`r`=平均可視受信者、`f`=平均移動配信Hz、`E`=全Zone所有Entity、`Z`=Zone instance数、`fg=10Hz`とする。

単一Gatewayが処理するpacket-leg/sの概算:

```text
2Cq                  Client入力のGateway入出力
+ 2Crf               可視者向け移動更新のGateway入出力
+ E × fg × Z         Ghost: Zone→Gateway + Gateway→他Zone
+ control/login/transfer/persistence
```

| 構成 | Gateway compute参考値 | 性能・可用性 | 評価 |
|---|---:|---|---|
| 現在の1台 | 約`$9.30/月` | 全処理集中、単一障害点。同期DB/RPCが全通信を止め得る。 | 現実装と整合するが、先に同期処理の分離が必要。 |
| 現行実装のまま2台 | 約`$18.60/月` | 通常relayは分散し得るが、Ghostは2台へ送られて重複。SQLite、session、party/guildを共有できない。 | **実施不可**。費用増加に対して性能が悪化し得る。 |
| 正しく2 shard化 | `$18.60` + shared DB/registry/broker | 均等ならclient data planeは1Pod当たり概ね1/2。通常の総client bytesはほぼ不変。HA向上。 | Ghost購読、session ownership、状態外部化、障害復旧設計が前提。 |
| 1台の同期処理を外部化 | `$9.30` + shared DB等 | Gateway loopのtail latencyを下げつつ構成変更を抑えられる。 | 現段階で最も費用対効果が高い可能性。 |

現行Ghost実装では、Zoneが更新を全Gatewayへ送る。Gatewayを`M`台へ単純増設するとGhost部分は概ね次のように増える。

```text
現状1台:       E × fg × Z
単純M台複製:   E × fg × Z × M
```

推奨構成:

```text
UDP Load Balancer（5-tuple sticky）
  → stateful Gateway shard × M
  → session directory: sessionId → gatewayId / zoneId（TTL付き）
  → PostgreSQL等: progress / guild / partyの耐久状態
  → shared zone registry
  → adjacency/subscription service: 必要な境界ZoneへGhostを1回だけ配信
```

分割判断は、Gateway loop p99、relay p99、UDP loss、CPU throttling、egress、SQLite latencyのSLOを満たす1 shard当たり許容CCU `K`を負荷試験で求めて行う。

```text
必要shard数 = ceil(CCU / (K × target_utilization))
```

**`K` の実測値（2026-09-07）**: `K` = **360**。系全体を律速するのは Zone である。
Zone は 360 人で平均フレーム間隔 33.9〜34.2ms、380 人から判定が割れ、420 人で 37.2ms になり破綻する。

> Gateway 単体の `K` ≧ 600 は 2026-09-07 に再確認済み（600 bots で relay p50 12.6ms /
> p95 24.8ms、loss 0.00%）。一度これが再現しなくなったのは計測器の床が戻っていたためで、
> 原因（Windows 11 の電力スロットリング）は特定して直した。
> 詳細は `performance-todo_20260903.md`「床を直した」。

> 2026-09-06 から 200 →（280）→ 240 → 340 → 380 と動いている。200 → 280 は interest 再計算から
> 「定常状態では読まれずに捨てられる距離行列」を取り除いたぶん。280 → 240 は測り方の訂正で、
> ハーネスと ZoneServer が同じコアを取り合ったまま出していた値を CPU 分離して測り直したもの。
> 240 → 340 は移動配信を逆引き索引にしたぶん、340 → 380 は宛先ごとの送信ラッパーの確保をやめたぶん。
> 経緯と全段の数値は `performance-todo_20260903.md` を参照。

target_utilization を 0.7 とすると、

| CCU | 必要shard数 (K=360, 敵12体) | 必要shard数 (K≈260, 敵80体想定) |
|---:|---:|---:|
| 100 | 1 | 1 |
| 500 | 2 | 3 |
| 1,000 | 4 | 6 |
| 5,000 | 20 | 28 |

**この 360 は「1 か所に全員が集まった場合」かつ「エネミーが 12 体（または既定散布 3 体）」の実測値**である。
Bot は全員が互いの可視範囲に入っており、可視ペアは 1 人あたり 31（`MaxOtherPlayers` の 30 + 自分）。
実際のプレイヤーが散らばればもっと入る。

> **2026-09-08 追記: 1 Zone あたりのエネミー数を最大 80 体（常時アクティブ）へ見直し。**
> 広大なゾーンでのゲームプレイ体験を確保するため、エネミー最大 80 体を設計基準とする。
> エネミー 80 体の常時稼働による追加コストはフレームあたり約 4.0〜6.0ms
> （AI 思考 1.5〜2.0ms、`PlayerMovement` 物理 2.0〜2.5ms、逆引き移動配信 1.0〜1.5ms）。
> プレイヤー処理に使える残余予算が縮小するため、安全側のプレイヤー許容数を **`K` ≈ 260** とする。
> これにより 1,000 CCU での必要 shard 数は 4 から **6 台** へ推移する。
> なおエネミーはプレイヤーと異なり `MaxOtherPlayers` による可視クランプが無いため、
> スポナーはマップ全体へ分散配置することが前提（例: 20〜25 箇所、各 3〜4 体）。
> 今後さらなる負荷低減として、プレイヤーの視界外にいるエネミーの AI・シミュレーション頻度を
> 間引く「視界外 LOD」を導入すれば、$K$ の回復余地がある。

**次に大きいのは `PlayerMovement` の物理（`CapsuleCast`）で、340 人で 8.9ms。**
これとは別に、スクリプト区間の中でどの工程にも属さない 8.85ms が残っている。

### 4.1 チャット・パーティ等を専用サーバーへ分離する案の評価（2026-09-03 追記）

「Gateway にあるチャット・パーティなどの処理を専用サーバーへ任せる」案を、計測後の実測値で評価する。

現状、Gateway が購読する制御パケットは 38 種で、うち約 26 種がゲーム機能（チャット / パーティ / ギルド / クエスト / インベントリ / スキル / ステータス / ショップ / 採取 / クラフト）である。コード量も機能側が厚い（`PartyService` 491 行、`GuildService` 507 行、`InventoryService` 467 行、`QuestService` 395 行ほか）。

30 bots・combat シナリオ・53 秒間の実測:

| 区分 | 時間 | 割合 |
|---|---:|---|
| ループの実処理 合計 | 0.301秒 | 経過時間の **0.57%** |
| うち制御パケット処理 | 0.200秒 | 実処理の **66%** |
| うち gameplay 中継 | 0.028秒 | 実処理の 9% |
| ループの待機 | 約52.7秒 | 経過時間の **99.4%** |

**機能処理は Gateway の CPU の約 2/3 を占めるが、その CPU 自体が経過時間の 0.57% しかない。** 分離で削れるのは 0.57% の 66%、すなわち 0.4% 弱である。relay RTT の p50 78〜93ms は §3.1 の待ち方（`Thread.Sleep(15)` と OS のタイマー粒度）が支配しており、機能処理は寄与していない。

**分離は 1 ホップを増やす。** Gateway はループ 1 周ぶん（平均 21.7ms）待ってから応答するため、同期処理を非同期化しないまま専用サーバーを挟むと、その待ちがもう 1 回増えて応答が遅くなり得る。

#### 本質は配置ではなく同期結合

クライアント由来の制御パケットは、チャット 1 件でもセッションを dirty にし、**SQLite の commit が確定するまで応答を送らない**（`GatewayServer.cs` の `HandleControlPackets`）。応答は `DeferredControlSends` へ溜められ、保存成功後にまとめて送られる。

ただし 2026-09-03 の実測では `gateway_progress_commit_duration_seconds{outcome="write"}` が **0 件**だった。保存内容の JSON が前回と同一なら書き込みを省く実装のため、負荷試験のシナリオでは実書き込みが発生していない。**SQLite のリスクは顕在化していないだけで、解消はしていない。** 実際に進行が変われば commit と fsync がメインループ上に乗り、その間は全ユーザーの中継が止まる。

もう 1 点、Global チャットは受信者全員への配信ループがメインループ上で回る（`ResolveChatRecipients` の結果に対する `foreach`）。人数に比例するため、CCU が増えると効いてくる。

#### 結論

分離の価値は**速度ではなく、HA・shard 化・デプロイ独立性**にある。着手順としては次を先に行うこと。

1. progress 保存を network loop 外へ（§8.2）
2. 同期 `GetZone` の非同期化（§8.2）
3. ループの待ち方の見直し

そのうえで分離を検討する。なお**チャット・パーティ等の分離は §8.3 の「progress / party / guild / zone registry / session directory を Gateway 外へ移す」と同じ作業**であり、Gateway を複数台にするための前提条件でもある。§4 で「現行実装のまま 2 台は実施不可」としたのは、この状態共有が無いためである。専用サーバー化と shard 化は別の道ではなく、同じ道の同じ一歩である。


## 5. サーバー別resource requestsと参考コスト

### 5.1 現在のmanifest

| コンポーネント | replicas | CPU request / limit | Memory request / limit |
|---|---:|---:|---:|
| Auth | 1 | 100m / 500m | 128Mi / 256Mi |
| Gateway | 1 | 250m / 1 CPU | 256Mi / 512Mi |
| ZoneManager | 1 | 100m / 500m | 128Mi / 256Mi |
| ZoneServer Fleet | 2（各Fleet 1） | 各500m / 1 CPU | 各512Mi / 1Gi |
| Uptime Kuma | 1 | 50m / 500m | 128Mi / 256Mi |
| Backup CronJob | 日次実行時のみ | 50m / 500m | 64Mi / 256Mi |

### 5.2 GKE Autopilot参考モデル

前提:

- 744時間/月、オンデマンド、bursting可能なgeneral-purpose Pod。
- vCPU `$0.0445/vCPU-hour`、memory `$0.0049225/GiB-hour`、ephemeral SSD `$0.0001389/GiB-hour`。
- request未指定のephemeral storageは各通常container 1GiBとして試算。
- cluster管理料は`$0.10/hour`だが、Autopilot/zonal cluster 1台相当の月`$74.40` free tier creditが適用される前提で除外。
- Prometheus、Grafana、Agones controller/sidecar、PV、backup実行、ログ、snapshot、実通信量は除外。

| コンポーネント | requests由来月額 | 平均CCU 100人で配賦 |
|---|---:|---:|
| Auth | `$3.87` | `$0.039/人月` |
| Gateway | `$9.30` | `$0.093/人月` |
| ZoneManager | `$3.87` | `$0.039/人月` |
| ZoneServer 1台 | `$18.49` | `$0.185/人月` |
| ZoneServer 2台 | `$36.98` | `$0.370/人月` |
| Uptime Kuma | `$2.22` | `$0.022/人月` |
| 常時アプリPod計 | **`$56.23/月`** | **`$0.562/人月`** |
| forwarding rule固定費 | `$18.60/月` | `$0.186/人月` |
| **既知の下限合計** | **`$74.83/月`** | **`$0.748/人月`** |

forwarding ruleは最初の5本まで合計`$0.025/hour`として参考計上した。実際のService/LB種別、rule数、処理量で再計算が必要。

```text
固定費の1人当たり月額 = $74.83 / 平均CCU

CCU=10   → $7.48/人月
CCU=50   → $1.50/人月
CCU=100  → $0.75/人月
CCU=200  → $0.37/人月
```

これは登録ユーザー数やMAUではなく月間平均CCUへの配賦で、各人数を現在のZoneServer resourcesで収容できることを保証しない。

internet egressはアジア向けPremium Tierの最初の1TiBを便宜上`$0.12/GiB`、LB処理は送受信それぞれ`$0.008/GiB`とする。ユーザーへの平均20kbpsを30日連続で送ると約6.0～6.3GiB/月となり、egressとLB outboundだけで概ね`$0.77～0.81/人月`。CCU 100人時の固定費配賦を上回り、ネットワーク費が支配的になる可能性がある。なお、この20kbpsは仮置きであり、packet定義から積み上げた内訳と感度は§5.3に示す。

同一zoneの内部通信は無料、同一regionのcross-zone通信は`$0.01/GiB`。GatewayとZoneの配置が異なるzoneへ分散されると、全gameplay relayとGhost重複が内部転送費にも影響する。

### 5.3 帯域試算の内訳

§5.2末尾の「平均20kbps」は仮置きであり、packet定義から積み上げると実際はこれより大きくなる可能性が高い。1 packet当たりの回線上のbytesを次のように見積もる。

| 要素 | bytes | 根拠 |
|---|---:|---|
| `MoveUpdatePacket` payload | 28 | `int` 1 + `float` 6。`MovementPackets.cs:24-33`。 |
| NetSerializer packet id | 2 | 型ハッシュ/ID。 |
| LiteNetLib header（ReliableOrdered） | 4 | channel + sequence。Unreliableは1。 |
| UDP header | 8 | — |
| IPv4 header | 20 | — |
| **合計** | **約62** | 移動更新1件あたりの下り実bytes |

`r`=平均可視Entity数、各Entityの配信Hzを近30 / 中10 / 遠3として、1 client当たりの下り移動trafficを試算する。

| 想定 | 可視内訳（近/中/遠） | packets/s | 下り | 30日連続接続時のegress |
|---|---|---:|---:|---:|
| 低密度 | 1 / 3 / 1 | 63 | 約31kbps | 約9.4GiB |
| 標準 | 3 / 5 / 2 | 146 | 約72kbps | 約21.8GiB |
| 高密度 | 5 / 15 / 10 | 330 | 約164kbps | 約49.5GiB |

egress `$0.12/GiB` + LB outbound `$0.008/GiB` = `$0.128/GiB`で換算すると、月間平均CCU 1人当たりのネットワーク費は概ね次となる。

```text
低密度  約$1.2/人月
標準    約$2.8/人月
高密度  約$6.3/人月
```

いずれも§5.2の固定費配賦（CCU 100人で`$0.75/人月`）を上回る。**コストの主変数はPod数ではなく配信Hzと可視Entity数である。** 上りはingress無料のため課金対象外だが、Gateway CPUは消費する。

Ghostの内部traffic試算も同様に行う。`EntityGhostUpdatePacket`はsessionId・entityTypeを含むため、payload約80bytes、回線上約115bytesとする（`GatewayControlPackets.cs:144-160`）。

```text
Ghost packet-leg/s = E × 10Hz × Z × 2（Zone→Gateway、Gateway→他Zone）
E=200, Z=2 → 8,000 leg/s ≒ 920kB/s ≒ 7.4Mbps
```

同一zone内は無料だが、GatewayとZoneが別zoneへ配置されると`$0.01/GiB`のcross-zone費が発生し、上記条件では月約2.2TiB相当・概ね`$22/月`規模になり得る。Pod配置のzone固定（node affinity / topology spread）は費用面でも有効である。

数値はすべてpacket定義からの理論値で、実測ではない。LiteNetLibのmerge、MTU、再送、暗号化有無で増減する。

#### 実測との突き合わせ（2026-09-03）

`gateway_packet_bytes_total`の実測（40 bots、move、1台完結）で、上の積み上げが**Zone ⇄ Gateway 区間を過小評価している**ことが分かった。

| 区間 | packets | bytes | 1 packet当たり |
|---|---:|---:|---:|
| Gateway → Client（gameplay ch） | 39,721 | 1,708,003 | 43.0 bytes |
| Zone → Gateway（control ch） | 39,722 | 3,614,723 | 91.0 bytes |

同じゲームプレイパケットが、Zone → Gateway では **2.1倍** のbytesになっている。差の48 bytesは`TargetedPacket`のラッパー（`SessionId`の32文字文字列 + `TransferSequence` + payload長）で、§5.3の積み上げには入っていない。内部区間の帯域とcross-zone費（`$0.01/GiB`）を見積もる際は、この倍率を掛ける必要がある。`SessionId`を32文字の文字列ではなく数値ハンドルにすれば、この区間だけで3割以上減る。

一方、§5.3の主題である**下り（Gateway → Client）の可視Entity数と配信Hzによる増減は、このハーネスでは検証できない**。ゾーン代役は折り返すだけで、興味範囲も移動配信ティアも持たないためである。検証にはx86_64ホスト上の実ZoneServerが要る（§5.4）。

### 5.4 現行のRaspberry Pi k3s環境との対比

本書のGKE試算は「もしGKE Autopilotへ移行した場合」の下限モデルであり、**現時点で実際に稼働している環境ではない**。現行の常設環境はARM64 Raspberry Piの単一node k3sで、`deploy/pi/README.md`のとおりAuth / Gateway / ZoneManagerと監視stackのみを載せている。

| 項目 | 現行 Pi k3s | GKE Autopilot（試算） |
|---|---|---|
| node | ARM64 Pi 1台 | managed、Pod単位課金 |
| ZoneServer | **動作不可**（Unity Linux Dedicated Serverはx86_64専用ビルド） | Agones Fleetで2 Pod |
| Auth / Gateway / ZoneManager | 稼働 | 稼働 |
| 監視 | Uptime Kuma + kube-prometheus-stack（Pi資源に対して重い） | 同左（本試算では未計上） |
| 冗長性 | なし（node障害＝全停止） | Pod再スケジュール可 |
| 月額 | 電気代・回線のみ（7W連続で約5.2kWh、単価31円/kWh仮定で約160円/月） | 既知の下限`$74.83/月` |

したがって現行構成では、ZoneServerを別のx86_64ホストで動かしPi上のZoneManager(7060)へ登録する必要があり、**Gateway ⇄ Zone間が家庭内LANまたはWANを跨ぐ**。§3.1で挙げたGatewayの同期処理は、この構成では往復遅延の影響をより強く受ける。負荷試験を行う際は、この非対称構成が実測値へ与えるバイアスを記録すること。

### 5.5 コスト削減オプション

| 施策 | 効果 | 副作用・前提 |
|---|---|---|
| 配信Hzと可視上限の見直し（近30Hz→20Hz、遠距離の間引き） | §5.3のとおりegressが最大の変動費であり、直接的に効く | 体感の滑らかさ低下。client側補間の強化が前提。 |
| 移動packetのbit packing / delta圧縮（position量子化、velocity省略） | payload 28→10bytes程度で下り約3割減 | 精度低下、実装・検証コスト。 |
| ZoneServerのSpot / Preemptible化 | ZoneServerは全Pod費の約2/3を占める。最大60～70%減の可能性 | 強制退去。Agones drainと再配置が前提（`zone-drain`の実機検証結果を参照）。 |
| resource requestsの実測ベース見直し | Autopilotはrequest課金のため直接減る | 過小設定はthrottlingとtick遅延を招く。§8.1の計測が前提。 |
| 監視stackの外出し（マネージド or 別環境） | Prometheus/GrafanaのPod・PV費を本番clusterから分離 | 障害時に監視も落ちる構成を避ける設計が必要。 |
| Pod配置のzone固定 | cross-zone `$0.01/GiB`を回避 | 可用性（zone障害耐性）とのトレードオフ。 |
| forwarding rule数の削減・集約 | 固定`$18.60/月`の圧縮 | UDPとHTTPで分離が必要な場合は不可。 |

削減施策のうち、**配信Hz見直しとSpot化以外は月額$10未満の効果**であり、優先度は§8.4の表に従う。

### 5.6 GKE Autopilot 東京リージョン再試算（2026-10-11 追記）

§5.2は us 系単価・旧manifest（Progress / Postgres / Redis 追加前）による下限モデルだった。2026-10-11 時点の manifest と東京（asia-northeast1）の公式単価で引き直す。

**単価**（GKE / Network / Load Balancing / Disk の各料金ページで Tokyo を選択して取得）:

| 項目 | 単価（USD） |
|---|---|
| Autopilot general-purpose vCPU | $0.0571/vCPU時（Spot $0.0171、Compute Flexible CUD 1年 $0.041112 / 3年 $0.030834） |
| Autopilot general-purpose メモリ | $0.0063215/GiB時（Spot $0.0018964） |
| Autopilot ephemeral SSD | $0.0001784/GiB時 |
| pd-balanced | $0.000178082/GiB時（約$0.13/GiB月） |
| forwarding rule | 最初の5本で$0.025/時、以降1本$0.01/時 |
| LB データ処理 | 送信・受信とも$0.012/GiB |
| Premium Tier egress（アジア宛、韓国・インドネシア除く） | 0～1TiB $0.12、1～10TiB $0.11、10TiB以上 $0.085（/GiB） |
| Standard Tier egress | 200GiBまで無料、～10TiB $0.11、～150TiB $0.075、以上 $0.07（/GiB） |
| 同一region・別zone | $0.01/GiB |
| cluster管理料 | $0.10/時。Autopilot 1台分は月$74.40の無料クレジットで相殺 |

**Autopilot の補正規則**（[resource requests](https://docs.cloud.google.com/kubernetes-engine/docs/concepts/autopilot-resource-requests)）: bursting有効時の最小は Pod あたり 50m / 52MiB、CPU:メモリ比は 1:1～1:6.5 で、範囲外なら小さい側が引き上げられる。requests未指定の Pod は 0.5 vCPU / 2GiB、ephemeral は各コンテナ 1GiB とみなされる。

730時間/月で計算する。

| Pod | A: 最小（manifestのまま） | B: 推奨 |
|---|---:|---:|
| Gateway | 0.25 vCPU / 0.25GiB → $11.70 | 1 vCPU / 1GiB → $46.43 |
| ZoneServer ×2（Agones sidecar 30m を含み、比率補正後） | 各0.53 vCPU / 0.53GiB → $49.60 | 各1.03 vCPU / 1.03GiB → $95.90 |
| Auth / ZoneManager / Redis | $14.64 | $14.64 |
| Progress / Postgres | $23.40 | $23.40 |
| Agones controller ×1・extensions ×1（各100m / 256Mi に明示） | $10.90 | $10.90 |
| Uptime Kuma | $2.79 | $2.79 |
| Prometheus / Grafana / operator / kube-state-metrics | — | $26.78 |
| **Pod 計** | **$113.03** | **$220.83** |
| CUD 1年 / 3年 | $81 / $61 | $159 / $119 |
| PVC 12GiB（auth 1、backup 5、postgres 4、redis 1、uptime 1） | $1.56 | $1.56 |
| forwarding rule（5本以内） | $18.25 | $18.25 |
| **固定費合計** | **約$133/月** | **約$241/月** |

B の根拠: Pi 実測（2026-10-11 `kubectl top`）で Gateway は接続0人でも約0.2 vCPU を使う（1ms poll ループ）。request 250m では Autopilot 上の余裕がない。ZoneServer は tick を保証するため request を limit と揃える。監視は Pi 実測（Prometheus 109m / 560Mi、Grafana 8m / 322Mi）を切り上げた。

**ネットワーク費**（下り GiB は §5.3 の低 / 標準 / 高を730時間に換算し、上りは1人3GiB/月と仮定、LB処理費を含む）:

| CCU | 低 | 標準 | 高 |
|---:|---:|---:|---:|
| 10 | $13 | $30 | $67 |
| 100 | $129 | $283 | $626 |
| 360 | $442 | $994 | $2,032 |

Standard Tier にすると上表から $30～110 下がる。**CCU 100・標準での合計は A 約$416/月、B 約$524/月**（1人あたり $4～5/月）。CCU 100 を超えると egress が固定費を上回る。

**試算で判明した注意点**

1. **Agones を Helm 既定値のまま入れると +$272/月。** 既定は controller 2・extensions 2・allocator 3・ping 2 の計9 Pod で、resources が `{}` のため Autopilot が各 500m / 2GiB を割り当てる。本リポジトリは GameServerAllocation を使っていない（`grep` で該当なし）ため、allocator と ping を無効にし、controller と extensions を各1 Pod・requests 明示にする。
2. **Gateway ⇄ Zone の zone 跨ぎ。** Autopilot は regional cluster で、Pod は複数の zone に散る。§5.3 実測のとおりこの区間はクライアント向けの2.1倍のバイト数になるため、nodeSelector `topology.kubernetes.io/zone` で固定する。
3. **CUD は固定費にしか効かない。** CCU が大きいほど、効くのは §5.5 の配信量削減となる。

未計上: Cloud Logging（50GiB/月まで無料）、Managed Prometheus を使う場合の取込料、backup CronJob の実行時間、消費税。ZoneServer 1 vCPU で K=360（2026-10 の負荷試験で得たゾーン収容力の計測値）を収容できるかは未検証。

### 5.7 自前サーバーを含むハイブリッド構成案（2026-10-11 追記）

#### 5.7.1 使える資源

| ホスト | CPU / アーキテクチャ | メモリ | 現在の役割 | 向く役割 |
|---|---|---|---|---|
| Raspberry Pi 5 | 4コア / arm64 | 16GiB（SD 29GB、使用率82%） | k3s本番（Auth / Gateway / ZM / Progress / Postgres / Redis / 監視）。node 使用率は CPU 13%・メモリ 49% | 監視・踏み台・arm64 ステージング。**Postgres の常設先には不向き**（SD の寿命と容量） |
| NOTE-SERVER | Ryzen 4700U 8コア / x86_64 | 16GiB（実効約8GiB） | windows-ci runner、Stage6 受入ホスト | CI・受入専用のまま。ビルドの負荷が tick を乱すため本番と同居させない |
| i7-14700K サーバー（Ubuntu） | 20コア28スレッド / x86_64 | 32GiB | — | **ゲーム面の主力**（Gateway・ZoneServer 多数）。単スレッド性能が Gateway ループと Unity tick に効く |
| i3-9100F サーバー（Ubuntu） | 4コア4スレッド / x86_64 | 16GiB | — | 状態系（Postgres / Progress / Auth）、または ZoneServer の drain 退避先 |

**分割できる境界**（manifest の環境変数から確認）:

- **ゲーム面**: Gateway・ZoneServer・ZoneManager・Redis。UDP中継とゴースト更新（`GATEWAY_REALTIME_STORE=redis`、`ZONE_REGISTRY_STORE=redis`）で密に通信するため、同一 LAN または同一 zone に置く。
- **状態面**: Progress・Postgres。Gateway → Progress は HTTPS（自前 CA）で、`ProgressWriteQueue` で非同期化済みのため、数ms の WAN 遅延は許容できる。
- **Auth**: Gateway は `AUTH_TOKEN_SECRET` でトークンをステートレスに検証し、実行時に Auth を呼ばない。どこに置いてもよい。
- **監視**: どこに置いてもよい。ただし本体と同じ障害で落ちない場所が望ましい。

#### 5.7.2 構成案

金額は CCU 100・標準帯域（下り約2.2TiB/月）での月額。為替は ¥150/$ と仮定する。電気代は31円/kWh で、平均消費電力を i7 80W・i3 35W・Pi 7W と仮定（実測が必要）すると、計約¥2,800（約$19）。

| 案 | 自宅に置くもの | クラウドに置くもの | 月額 | 向く段階 |
|---|---|---|---:|---|
| **H1 自宅完結＋クラウド保険** | i7: Gateway・Zone・Redis・ZM / i3: Postgres・Progress・Auth / Pi: 監視 | GCS への日次オフサイトバックアップ、Cloud Monitoring の外部死活監視（無料枠） | 約$20 | クローズドα〜身内テスト |
| **H2 自宅ゲーム面＋クラウド状態面** | i7: ゲーム面一式 / i3: drain 退避先 Zone・ステージング / Pi: 監視 | GKE Autopilot に Auth・Progress・Postgres（§5.6 A から約$31＋LB$18＋PD$1） | 約$70 | 小規模公開。データと Auth を自宅障害から切り離す |
| H2' H2 の状態面を国内VPSにする | 同上 | さくらのVPS 2GB（¥1,958、転送量無制限）に Auth・Progress・Postgres | 約$32 | H2 と同じ。マネージドではなく自前運用 |
| **H3 前段リレー＋自宅本体** | H1 と同じ | 国内VPS 1GB（¥990）を UDP 中継の前段に置き、自宅 IP を秘匿 | 約$27 | 自宅回線で公開したいが、IP を晒したくない段階 |
| **H4 VPSゲーム面＋GKE状態面** | 開発・CI・ステージングのみ | さくらのVPS 8GB / 6コア（¥7,920、100Mbps 共有、転送量無制限）にゲーム面、GKE に状態面（約$50） | 約$103＋自宅電気 | 自宅回線を本番に使えない、使いたくない場合の公開 |
| **H5 自宅ベース＋GKE 増設シャード** | H2 と同じ | H2 の状態面に加え、ピーク時だけ GKE にシャード（Gateway＋Zone×2＋Redis＋ZM、約$0.22/時）を起動 | 約$70＋増設分（例: 週末夜4時間×8日＝32時間で計算資源約$7、egress 約$14） | イベント時の一時的な人数増 |
| 参考 H0 全GKE | なし | §5.6 A / B | 約$416 / $524 | — |
| 非推奨 H6 クラウドゲーム面＋自宅状態面 | i3: Postgres・Progress | ゲーム面 | 約$400 | 自宅障害でクラウド側も保存とログインが止まり、費用もほぼ減らない |

#### 5.7.3 各案の要点

- **H1**: 計算資源は i7 で十分に足り、ボトルネックは自宅回線と単一障害点になる。下り帯域は CCU 360・高密度でも約59Mbps で、一般的な光回線の上りに収まる見込み（上り実効値は要実測）。i7 と i3 を k3s の2ノードにすると、ZoneServer の blue / green（`deploy/agones/fleet-zoneserver.yaml`）を別ホストへ分けて、計画停止を無停止化できる。Pi を arm64 ノードとして同じクラスタに入れる場合は nodeSelector `kubernetes.io/arch` で分ける。
- **H2**: 自宅が落ちるとゲームは止まるが、セーブデータと Auth は残る（メンテナンス表示やデータ保全ができる）。Pi の SD カード上に Postgres を置き続けるリスクも解消できる。Gateway → Progress の HTTPS は WAN を通るため、GKE 側では `loadBalancerSourceRanges` で自宅 IP に限定する。
- **H3**: VPS は転送量無制限なので、中継で通信量が2倍になっても費用は増えない。RTT は数ms 増える。既存の `DevUdpRelay` / `StickyUdpProxy` は開発用のため、本番の中継には別途実装か検証が必要。100Mbps 共有のため、収容上限は理論上 CCU 1,000強、実用上は数百と見込む（要実測）。
- **H4**: 費用が固定化され、CCU が増えても egress 課金が発生しない点が GKE との最大の差。代わりにノード冗長がなく、VPS 障害時は手動で復旧する。VPS の CPU が x86_64 か、Unity Dedicated Server が動くかは契約前に確認する。
- **H5**: シームレスワールドを拠点間で跨ぐことはできない（Redis のゴースト更新を WAN 越しに共有するのは不可）。増設は独立したシャード（チャンネル）単位になり、ログイン時のシャード選択が未実装。マルチ Gateway の残課題（replicas / affinity、movement fence）とは別の作業になる。

#### 5.7.4 推奨する進め方

1. **当面は H1。** Postgres を Pi から i3 へ移し、GCS バックアップと外部死活監視を足す。費用はほぼ電気代だけで、今の構成からの差分も小さい。手順は [home-hosting-h1-h3-migration-plan_20261011.md](home-hosting-h1-h3-migration-plan_20261011.md)（H3 を含む）。
2. **外部公開の前に H2 か H3。** データ保全を優先するなら H2、自宅 IP の秘匿を優先するなら H3。両方を組み合わせても約$40〜75/月に収まる。
3. **自宅回線では足りなくなったら H4、一時的な増加なら H5。** 全 GKE（H0）が有利になるのは、可用性 SLA や複数 zone 冗長が必須になった時点で、費用面の利点はない。

**要確認事項**: 自宅回線の上り実効帯域、固定 IPv4 の有無、プロバイダ規約上のサーバー用途の可否、UPS の有無、各ホストの実消費電力。


## 6. 各サーバーのI/O、周期、既知時間

| 対象 | 主なI/O・計算 | 周期・timeout・既知時間 | 未計測項目 |
|---|---|---|---|
| Auth | gRPC/HTTP、SQLite INSERT/SELECT/UPDATE、PBKDF2、監査stdout | request時に同期実行。readiness 5秒。開発PC PBKDF2平均8.48ms、p95 9.36ms。 | 本番QPS、PBKDF・query p50/p95/p99、DB bytes/IOPS、監査log量。 |
| Gateway | UDP 9050/9051、ZoneManager gRPC、JSON、SQLite/PVC | loop末尾sleep 15ms。通常Zone照会は同期・deadlineなし。復旧照会のみ3秒deadline。 | packet/bytes、drop/retransmit、loop/handler/relay、SQLite commit/fsync、WAL/DB size、PVC latency。 |
| ZoneManager | gRPC-Web/HTTP、in-memory registry | heartbeat 5秒、TTL 15秒。永続disk I/Oなし。 | GetZone latency、global lock wait、registry size、heartbeat遅延・失効。 |
| ZoneServer | UDP 10000、30FPS simulation、physics、interest、movement/Ghost | tick budget約33.3ms。heartbeat 5秒/deadline 5秒、Agones health 2秒、drain確認3秒/timeout 5秒。 | tick/interest/physics/Ghost p95/p99、Entity・可視pair数、GC、packet/bytes、sidecar CPU。 |
| Prometheus/Grafana | metrics scrape、時系列保存 | Auth/Gateway/ZoneManagerを30秒scrape。retention/PVC未定義。 | Pod requests、series、ingest bytes、retention、disk増加、query CPU。 |
| Uptime Kuma | HTTP監視、SQLite/PVC | 監視周期・timeoutはUI/実クラスタ設定依存。 | poll周期、DB増加、PVC latency、通知件数。 |
| Backup CronJob | DB読込、SQLite online backup、PVC書込、integrity check | 毎日04:00、`concurrencyPolicy: Forbid`、14世代以降削除。 | 実行時間、read/write bytes、DB size、restore時間、失敗率。 |

SQLite commit時間、PV IOPS、UDP drop、Zone tick時間、network bytesがmetric化されていないため、現時点で「実際に何ms、何IOPS、何円」とは断定できない。

### 6.1 常時 I/O をしているサーバー（2026-09-03 実測）

「どのサーバーが常に動いているか」を、負荷ゼロの状態で切り分けた結果。

| サーバー | 常時 I/O | 根拠 |
|---|---|---|
| **Gateway** | **常時** | 接続ユーザーが実質いなくても**約 48 回/秒**でループが回る（実測: idle・bot 1 体で 1063 回 / 22.1 秒）。毎周 UDP 2 ソケットを poll し、timeout sweep と metrics 更新を行う。この間のアプリ由来パケットはほぼゼロで、観測された UDP は keepalive が中心。 |
| **ZoneServer** | **常時** | 30FPS で simulation と LiteNetLib poll。誰もいなくても回る。加えて 5 秒ごとの ZoneManager heartbeat（毎回 gRPC channel を作り直すため connection churn が起きる）、Agones health 2 秒。 |
| ZoneManager | イベント駆動 | 永続ディスク I/O なし。heartbeat を受動的に受ける（5 秒 × ゾーン数）。`GetZone` はログインと転送時のみ。 |
| Auth | リクエスト駆動 | バックグラウンドループを持たない。定期 I/O は k8s の readiness probe のみ。 |
| Prometheus | 30 秒周期 | 3 ターゲットを scrape。 |
| Uptime Kuma | UI 設定の周期 | HTTP 監視と SQLite/PVC。 |
| Backup CronJob | 日次 04:00 のみ | — |

**CCU 0 でも回り続けるのは Gateway と ZoneServer の 2 つだけ**で、Auth と ZoneManager は待機している。resource requests を見直す際（§5.5）は、この 2 つがアイドル時にも消費する分を基準にすること。


## 7. SLO目標値（提案）

§4・§8で参照する「SLO」は現時点で未定義であり、以下を初期値として提案する。実測が無いため値は暫定で、§8.1の計測後に確定させる。

| 対象 | 指標 | 初期目標 | 違反時の一次対応 |
|---|---|---|---|
| Gateway | loop lag p99 | 20ms未満 | 同期`GetZone`・SQLite保存のloop外化（§8.2）。 |
| Gateway | Client⇄Zone relay RTT p95 / p99 | 120ms / 200ms未満（同一region） | channel分離、配信Hz調整。 |
| Gateway | UDP packet loss | 1%未満 | 帯域・MTU・送信量の確認。 |
| Gateway | SQLite commit p99 | 20ms未満 | write queue化、shared DBへの移行。 |
| ZoneServer | tick時間 平均 / p99 | 20ms / 33.3ms未満 | interest refresh間隔、physics cast削減。 |
| ZoneServer | 可視pair計算 p95 | 5ms未満 | 空間index化（§8.3）。 |
| Auth | login E2E p95 | 1.5秒未満 | PBKDF2 iteration数とCPU requestの再評価。 |
| ZoneManager | `GetZone` p99 | 50ms未満 | lock粒度の見直し。 |
| 共通 | CPU throttling比率 | 1%未満 | limitとrequestの見直し。 |
| 共通 | zone transfer成功率 | 99.5%以上 | 再接続・復旧経路の検証。 |
| 可用性 | 月間稼働率 | 現構成99.0% / 分割後99.5% | 単一replica・単一SQLiteが上限要因。 |

これらは同時に満たすべき条件であり、いずれか1つが破れた時点の同時接続数を§4の`K`（1 shard当たり許容CCU）とする。

### 7.1 初期目標値の妥当性（2026-09-03 実測後の見直し）

| 対象 | 初期目標 | 実測 | 判断 |
|---|---|---|---|
| Gateway loop lag p99 | 20ms未満 | 周回間隔 平均2.0ms | **維持**。待ち方の見直し後は大きな余裕がある |
| relay RTT p95 / p99 | 120ms / 200ms未満 | 63.4ms / 64.1ms（40 bots） | **維持**。見直し前は20 botsで既に違反しており「目標が厳しすぎる」ように見えたが、原因は待ち方であって目標値ではなかった。ただしこの実測は伝送遅延ゼロの1台完結構成の値で、Gateway ⇄ Zone がLAN・WANを跨ぐ現行のPi構成（§5.4）では別途の確認が要る |
| UDP packet loss | 1%未満 | 0.00〜0.06% | **維持** |
| SQLite commit p99 | 20ms未満 | 平均 0.11ms（heavystate・40 bots で実書き込み 48 件） | **達成**。従来のシナリオでは保存内容が前回と同一で実書き込みが 0 件だったため判定できていなかった。`--scenario heavystate` は実際に `outcome="write"` の commit を発生させる。なお非同期化（`f7b4b88b`）後はこの時間がメインループを止めないため、SLO 上の意味も変わっている（遅い commit は応答の遅延にはなるが、他セッションの中継は止めない） |
| Auth login E2E p95 | 1.5秒未満 | 10.3〜12.9ms | **維持**。ただし本番PodのCPU requestは100mで、この値は開発機のもの |
| ZoneServer tick / 可視pair | 20ms / 5ms | **未計測** | 判定不能。計測手段（プロセス内 HTTP `/metrics`、`11fbee37`）と最適化（`SpatialGrid` / `9438b368`、physics 削減 / `91c38b74`）は入ったが、**値をまだ一度も取っていない**。負荷ハーネスのゾーンは折り返すだけの代役で、Unity の Dedicated Server は x86_64 専用ビルドのため §5.4 の Pi では動かない。x86_64 ホストで実 ZoneServer を起動して `/metrics` を読むまで、この 2 つは達成とも未達とも言えない |
| zone transfer成功率 | 99.5%以上 | 100%（546/546） | **達成**。`--scenario zonetransfer --zones 3` を 20 / 80 / 140 / 200 bots の 4 段（各 30 秒）で実行し、要求 546 件すべてが完了。所要時間は p95 63.8〜78.7ms。同シナリオ中の probe loss は 0.00% で、転送後もリレーが追随している。常設 E2E メトリクス（`gateway_zone_transfers_total`）も実装済み |

**relay RTTの目標値は据え置く。** 実測が目標を満たしていない状態でしきい値を緩めると、以後の回帰を検知できなくなる。


## 8. 改善ロードマップ

### 8.1 P0: 計測

1. Gateway: packet type/channel/direction別packet・byte・drop・retransmit、loop lag、handler/relay/gRPC/SQLite latency histogram、queue長。
2. Zone: tick、physics、interest refresh、movement fan-out、Ghost serialize/sendのp50/p95/p99、Entity数、可視pair数。
3. Auth: login/register QPS、PBKDF、SQLite query、監査log量。
4. Infrastructure: Pod CPU/memory/GC、CPU throttling、network receive/transmit、PVC read/write/latency、UDP socket drop。
5. End-to-end: login、zone transfer、RTT、disconnect/recovery成功率。
6. Cost: Billing exportからPod、PV、LB、egress、logging/monitoringをSKU別にCCUへ配賦。

### 8.2 P0: 局所改善

1. ~~Gatewayの同期`GetZone`を非同期化し、全経路へdeadline、cancellation、失敗時応答を追加。~~ **完了（2026-09-03 / `bec28099`）**
2. ~~progress保存をnetwork loop外へ移す。~~ **完了（2026-09-03 / `f7b4b88b`）**。`ProgressWriteQueue` によるバックグラウンド直列化で relay RTT max を 77.5ms → 64.1ms へ短縮。
3. ~~movement snapshotをReliableOrdered controlから分離し、最新値優先のUnreliable/Sequenced相当を検討。~~ **完了（2026-09-03 / `3584725e`）**。専用 Sequenced チャンネルへ分離し、2% 損失下の relay RTT p95 を 215.3ms → 63.4ms、p99 を 588.6ms → 63.9ms へ改善。
4. ~~Client移動送信のreflectionと`object[]`割り当てを除去。~~ **完了（2026-09-03 / `53e88702`）**
5. ~~メインループの待ち方の見直し。~~ **完了（2026-09-03 / `955e7871`）**

### 8.3 P1: Zone最適化とGateway分割準備

1. ~~interest refreshを空間indexと差分更新へ変更し、一時collectionを削減。~~ **完了（2026-09-03 / `9438b368`）**。2D 空間グリッド `SpatialGrid` の導入とバッファ再利用によるゼロアロケーション化。
2. ~~server sceneの不要Collider、layer、physics query対象を削減。~~ **完了（2026-09-03 / `91c38b7`）**。`collisionMask` から非衝突レイヤー除外と静止中の接地判定スキップ。
3. Ghostにevent owner、sequence/deduplication、Zone adjacency/subscriptionを追加。
4. progress、party、guild、zone registry、session directoryをGateway/ZoneManager外へ移す。
5. sticky UDP routing、Gateway crash、directory TTL、NAT rebind、cross-shardを含む負荷・障害試験を行う。

### 8.4 優先度マトリクス

工数は1人日換算の粗い見積もりで、実装のみを対象とし検証時間を含まない。

| # | 施策 | 効果 | 工数 | リスク | 順序 |
|---:|---|---|---:|---|---:|
| 1 | Gateway/Zone/Authの計測追加（§8.1） | 全判断の前提。以降の施策の効果測定が不可能なまま進まない | 3～5日 | 低 | 1 |
| 2 | 同期`GetZone`の非同期化＋deadline付与 | Gateway tail latencyの主要因を除去 | 2～3日 | 中（復旧経路の回帰） | 2 |
| 3 | progress保存のloop外化 | 同上。原子性の設計が必要 | 3～4日 | 高（データ整合） | 3 |
| 4 | client移動送信のreflection除去 | client CPUとGC。低リスク | 1日 | 低 | 2 |
| 5 | movement snapshotのchannel分離 | head-of-line blocking解消 | 2日 | 中（順序前提の見直し） | 3 |
| 6 | 配信Hz・可視上限の調整 | egress最大変動費に直結（§5.3） | 1日＋体感評価 | 中（体感低下） | 3 |
| 7 | interest refreshの空間index化 | Zone CPUの`O(P²)`解消 | 4～6日 | 中 | 4 |
| 8 | server sceneのCollider削減 | physics broadphase。効果は要Profiler確認 | 2～3日 | 低 | 4 |
| 9 | Ghost購読（Zone adjacency）導入 | Gateway複数化の前提条件 | 5～8日 | 高 | 5 |
| 10 | 状態外部化（PostgreSQL＋session directory） | shard化・HAの前提条件 | 10日以上 | 高 | 5 |
| 11 | 負荷・障害試験の常設化 | `K`の確定とregression検知 | 5日 | 中 | 5 |

**1を飛ばして9・10へ進むことは推奨しない。** 現時点では、分割で改善する量も、分割後に悪化する量も測定できていない。

### 8.5 最低負荷試験条件

- Client/visible Entity: 20、32、100。
- Botは20から開始し、Gateway loop p99、CPU、packet loss、Zone tick p99のいずれかがSLOへ達するまで段階増加。
- idle、連続移動、戦闘、login burst、再接続、zone移動、大inventory/guild、Gateway/ZoneManager停止・復旧を含める。
- Development BuildでDeep Profileを常用せず、Profiler markerとmetricsを同じ時刻軸へ保存する。

## 9. 主な根拠

リポジトリ:

- `backend/gateway/GatewayServer/GatewayServer.cs`
- `backend/gateway/GatewayServer/PeerManager.cs`
- `backend/gateway/GatewayServer/Persistence/*`
- `backend/gateway/AuthServer/UserStore.cs`
- `backend/gateway/AuthServer/PasswordHasher.cs`
- `backend/gateway/ZoneManagerServer/ZoneManagerServer.cs`
- `unity/Assets/_Shared/Scripts/NetworkManagerBase.cs`
- `unity/Assets/_Shared/Scripts/Player/PlayerMovement.cs`
- `unity/Assets/_Client/Scripts/Client.cs`
- `unity/Assets/_Client/Scripts/System/ClientMovementSystem.cs`
- `unity/Assets/_Server/Scripts/Server.cs`
- `unity/Assets/_Server/Scripts/GatewayConnector.cs`
- `unity/Assets/_Server/Scripts/System/GhostEntitySystem.cs`
- `unity/Assets/_Server/Scripts/ZoneManagerRegistrar.cs`
- `deploy/k8s/*.yaml`
- `deploy/agones/fleet-zoneserver.yaml`
- `docs/operations-runbook.md:163-186`

公式資料（2026-09-01確認）:

- [Google Kubernetes Engine pricing](https://cloud.google.com/kubernetes-engine/pricing)
- [Autopilot resource requests](https://docs.cloud.google.com/kubernetes-engine/docs/concepts/autopilot-resource-requests)
- [Cloud Load Balancing pricing](https://cloud.google.com/load-balancing/pricing)
- [Virtual Private Cloud pricing](https://cloud.google.com/vpc/pricing?hl=ja)
- [Persistent Disk pricing](https://cloud.google.com/compute/disks-image-pricing)
- [GKE Autopilot hostPort](https://docs.cloud.google.com/kubernetes-engine/docs/how-to/autopilot-hostport)
- [Agones GKE guide](https://agones.dev/site/docs/installation/creating-cluster/gke/)

## 10. 前提と限界

本書で**断定できないこと**を明示する。以下は今後の判断材料として扱ってはならない。

- **金額はすべて試算である。** Cloud Billingへ接続していないため、実請求額ではない。§5.2はresource requestsからの下限、§5.3はpacket定義からの理論値である。
- **性能値は1件を除きすべて未実測である。** 実測値は開発PCでのPBKDF2（平均8.48ms）のみで、これも本番CPU requestとは異なる環境の値である。
- **Unity Profilerの実機計測を行っていない。** sceneのGameObject数・Collider数は静的YAMLからの集計で、実行時のactive数・broadphase負荷とは一致しない。
- **`O(P²)`等の計算量表記は実装構造からの推定である。** 実際の支配項はP、N、Gの実値と定数倍で変わる。
- **GKE Autopilotは未使用である。** 常設環境は§5.4のPi k3sで、ZoneServerはそこでは動作しない。
- **試算から除外した費目**: Prometheus/Grafanaのcompute・PV、Agones controller/sidecar、Persistent Diskの容量・IOPS、backup保管、Cloud Logging/Monitoring ingest、snapshot、NAT、DNS、cluster管理料（free tier credit適用前提）。実移行時にはこれらが上乗せされる。

### 再検証が必要になる条件

次のいずれかが起きた時点で本書の数値は無効とみなし、再測定する。

- 配信Hz、可視上限、interest refresh間隔、tick rateのいずれかを変更した。
- Zone数、Fleet replicas、resource requestsを変更した。
- Gatewayの同期処理（`GetZone` / progress保存）を非同期化した。
- packet定義を変更した（§5.3の帯域試算が直接変わる）。
- デプロイ先をPi k3sからマネージドKubernetesへ移した。
- GCPの公開単価が改定された（本書は2026-09-01時点）。

## 11. 用語

| 用語 | 意味 |
|---|---|
| CCU | Concurrent Users。同時接続数。本書の「人月」配賦は登録者数やMAUではなく月間平均CCUを指す。 |
| Ghost | 他Zoneが権威を持つEntityの表示専用複製。10Hzで全Gateway経由で配信される。 |
| interest / 可視範囲 | 各playerが受信対象とする他Entityの集合。既定0.5秒ごとに再計算。 |
| packet-leg | 1 packetの1ホップ分。Client→Gateway→Zoneは2 legと数える。 |
| shard | 状態を分割保持するGatewayインスタンス。単なるreplicaとは異なり、session ownershipを持つ。 |
| drain | ZoneServer停止前に接続を退避させる処理。Agonesの`Shutdown`前段。 |
| head-of-line blocking | ReliableOrderedで1 packetの再送待ちが後続を止める現象。 |
| K | SLOを満たす1 shard当たりの許容CCU。§4・§7で使用。 |
| P / N / G / E / Z | それぞれplayer数 / NPC数 / ghost数 / 全Zone所有Entity数 / Zone instance数。 |

## 12. 変更履歴

| 版 | 日付 | 内容 |
|---|---|---|
| 1.4 | 2026-10-11 | §5.6 GKE Autopilot 東京リージョン再試算（現行manifest・公式東京単価、Agones既定値の落とし穴）と §5.7 自前サーバー（Pi 5 / NOTE-SERVER / i7-14700K / i3-9100F）を含むハイブリッド構成案を追加。 |
| 1.3 | 2026-09-03 | §8.2の1・4・5（同期`GetZone`の非同期化、client送信のreflection除去、ループの待ち方）を実施し、§3.1・§3.5の該当記述を実測値つきで是正済みへ更新。§5.3に`TargetedPacket`ラッパーの実測（Zone→Gateway区間が2.1倍）、§7.1にSLO初期値の妥当性判断を追加。 |
| 1.0 | 2026-09-01 | 初版。§1～§8（現行番号では§1～§6、§8～§9）。 |
| 1.2 | 2026-09-03 | 計測実装後の実測値を反映。§4.1（チャット・パーティ分離案の評価）と§6.1（常時I/Oをしているサーバー）を追加。なお§3・§6・§7の「未計測」記述の全面的な見直しは未実施（`docs/performance-todo_20260903.md` #31）。 |
| 1.1 | 2026-09-03 | §5.3帯域試算の内訳、§5.4 Pi k3s環境との対比、§5.5コスト削減オプション、§7 SLO目標値、§8.4優先度マトリクス、§10前提と限界、§11用語、§12変更履歴を追加。既存章の番号を7→8、8→9へ繰り下げ。 |
