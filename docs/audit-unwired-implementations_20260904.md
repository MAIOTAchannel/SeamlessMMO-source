# 全体精査: 「実装したが配線されていない」ものの洗い出し

- 実施日: 2026-09-04（JST）
- 対象: `develop` / `8ad64e5a`
- 分担: Claude（`docs/`）/ Codex（`backend/`）/ Gemini（`unity/` と `deploy/`）
- 方針: **調査のみ。この精査では修正を行っていない。** 修正は本書の優先順位に従って別途行う。

## きっかけ

`44fe617e feat(arch): introduce abstract state store interfaces for session, party, guild, and zone registry` が「Gateway / ZoneManager のステートレス化・外部ストア移行基盤を確立」と称して 4 つのインターフェースを追加したが、**production の呼び出し経路から一度も使われていなかった**。テストが通るのはテストが実装を直接 `new` しているためで、本番の経路は 1 本も通っていない。

同種のもの（実装・文書・計測が「ある」ように見えて、実際には効いていない）が他にもないかを 3 者で領域を分けて洗い出した。

## 深刻度つき一覧

深刻度は「誤った判断を招くか」で付けている。単に死んでいるだけのコードより、**間違った安心を与えるもの**を上に置く。

### 高: 実害があるか、判断を誤らせる

| # | 対象 | 主張 | 実際 | 検証 |
|---|---|---|---|---|
| A-1 | `GatewayServer.cs:2144`（`FinalizeJoin`）と `:2829`（転送コミット） | クエストの「ゾーン到達」進行を反映する | **反映するが保存されない。** `MarkPlayerDirty` の本番呼び出しは `:1271`（撃破）と `:3396`（クライアント制御パケットの入口）の 2 箇所だけ。初回参加時はその時点でまだ `SessionsByClient` に載っておらず、転送コミットは**ゾーン peer** から届くため、どちらも `:3396` の対象外。保存対象は `_dirtyUserIds` のみ（`PlayerProgressCoordinator.cs:240`） | **Claude が独立に確認済み。** 到達目的を達成した直後に切断・再起動すると進行が消える |
| A-2 | `ISessionDirectory` / `IPartyStore` / `IGuildStore` / `IZoneRegistryStore` | ステートレス化・外部ストア移行の基盤 | **本番経路に未接続。** `ISessionDirectory` 参照 0 件、`IZoneRegistryStore` 0 件、`IPartyStore`/`IGuildStore` は単体テストのみ。本番は `SessionsById`（19 箇所）、`Parties`（15 箇所）、`Guilds`（17 箇所）、`ZoneRegistry.Zones`（16 箇所）を直接使用 | Claude が独立に確認済み |
| A-3 | `LoadZoneServer.cs:202` / `--fault zonemanager-restart` | ZoneManager 再起動後、ゾーンが再登録されて復旧する | **再登録できない。** 再起動後の registry は空で、heartbeat は古い zone-id を送り続ける。ZoneManager は `ZoneManagerServer.cs:290-304` で `Accepted=false` を返すが、ハーネス側は応答を捨てている（`LoadZoneServer.cs:202`）。`RegisterWithZoneManager` は起動時（`:160`）にしか呼ばれない | Codex 報告。**このシナリオで私が「既存セッションは無影響」と報告した値は正しいが、「復旧を測った」ことにはならない**（測っていたのは registry が空のまま続く状態） |
| A-4 | `AuthGrpcService.cs:11` の XML | 認証エンドポイントは IP とユーザー名の両方でレート制限し、全試行を監査ログに残す | Login のみ両方。**Register は IP のみ**、**ValidateToken はレート制限も監査も無い**（`auth.validate` の参照 0 件） | Codex 報告 |
| A-6 | `deploy/pi/import-and-deploy.sh:30-41` | このスクリプトだけで Pi へ 3 サーバーをデプロイできる | **新規クラスタでは必ず失敗する。** `auth-secret` は生成するが、`gateway.yaml:63-72` が要求する `gateway-secret`（`GATEWAY_SERVER_SECRET` / `GATEWAY_CONNECTION_KEY`）を生成しない。そのまま `gateway.yaml` を apply するため Pod は `CreateContainerConfigError` で起動しない。**これが実機で観測した 88 分停止の根本原因** | Gemini 検出 → **Claude が確認済み**。スクリプト内の `gateway-secret` 生成: 0 件。A-5 は「手順の抜け」ではなく「スクリプトの欠陥」だった |
| A-7 | `CommandMenuPresenter.cs:72-86` | 「各ページの Presenter が自分で自己追加するので、ここでは並べ替えて拾うだけ」 | **自己追加の経路は存在しない。** `AddPage` の呼び出しは `CollectPages()` 内の 7 行だけで、`ShopMenuPage` / `HudLayoutEditorPage` / `SkillLoadoutMenuPage` / `CraftingMenuPage` は登録されない。ショップ・HUD配置編集・スキル入替・合成の 4 画面は**プレイヤーが開けない**。`ShopMenuPage` は `ClientRuntimeFeatureInstaller.cs:25` で AddComponent されるので存在はするが到達不能、他 3 つは参照 0 件で生成すらされない | Gemini 検出 → **Claude が確認済み**。`AddPage` 参照は `CollectPages` のみ、他 3 ページのコード参照 0 件 |
| A-8 | `deploy/pi/README.md:16,65` | Auth は `LoadBalancer 7070`、クライアント接続先は `<NodeIP>:7070` | **実際は `ClusterIP`**（`auth.yaml:99`、平文 HTTP を外部公開しない方針のため）。外部公開は Ingress の TLS 終端経由に限定。README のとおり `<NodeIP>:7070` へ繋いでも到達しない | Gemini 検出 → **Claude が実機で確認**（`kubectl get svc auth -o jsonpath='{.spec.type}'` → `ClusterIP`） |
| A-5 | `system-gap-analysis.md` §10「3.1 シークレット管理 → 完了」 | `gateway.yaml` が `gateway-secret` を参照する形に修正済み | マニフェストは正しいが、**Pi に Secret が存在せず gateway が 88 分以上 `CreateContainerConfigError` で起動できていなかった**。作成・起動確認の工程が「完了」条件に入っていない | Claude が実機で確認 |

### 中: 死んでいる、または文書と挙動が食い違う

| # | 対象 | 内容 |
|---|---|---|
| B-1 | `gateway_zone_transfers_total{outcome="error"}` | 登録されているが `Inc()` される箇所が無い。転送・復旧の失敗経路は存在するのに、この系列は常に 0。ダッシュボードとアラートを誤らせる |
| B-2 | `gateway_progress_commit_duration_seconds{outcome="noop"}` | `Observe` はあるが到達不能。`TryPrepareSaveItems` が true を返すのは保存対象がある時だけで、no-op は enqueue されない（`PlayerProgressCoordinator.cs:240-244`）。`GatewayServer.cs:3494` の `WritesCount == 0` 分岐も同様に死んでいる |
| B-3 | `--input-hz` の 0 以上 1 未満 | 受理して「その Hz で動く」と表示するが、実行時は `Math.Max(1, inputHz)` で 1Hz に丸められる（`LoadBot.cs:364`）。低レートの計測ができない。**Claude がこの検証を追加した際の見落とし** |
| B-4 | `ReleaseZoneReservationAsync`（`GatewayServer.cs:2653`） | 「予約を解除する」と書いてあるが、空の `GetZone` は旧予約を消して**別ゾーンに新しい予約を作る**。15 秒間、実効人数が歪む |
| B-5 | `--fault zone-drop` の説明 | 「TTL で registry から外れる」と書いたが、実際の `TryRemove` は `GET /api/zones` ハンドラの中だけ（`ZoneManagerServer.cs:59-73`）。TTL は選択対象から外すだけで、レコードと `zonemanager_registered_zones` は API 呼び出しがあるまで残る。**Claude の記述** |
| B-6 | ZoneManager の drain | コメントは「在席プレイヤーを退避させる」と読めるが、backend 側は `DrainRequested` を立てて選択対象から外すだけ。退避を行うコードは backend に無い（外部の Zone 実装が担う可能性はある） |
| B-7 | `RelayToOtherZones<T>`（`GatewayServer.cs:2480`）/ `PeerManager.GetPeer` | 呼び出し元が無い。現在の経路は `RelayGhostToAdjacentZones` と `GetPeers`。古い XML コメントが残っており、読むと routing の理解を誤る |
| B-8 | `docs/build-automation-spec.md` | 「確定仕様」として `tools/build-server.ps1` ほか 4 本と受け入れ条件を定義しているが、`tools/` に 1 本も存在しない。実際のビルドは `BuildCli.BuildServer` の `-executeMethod` 経由 |
| B-9 | LiteNetLib のバージョン | Unity **2.1.3** / backend **2.1.4**。両者の XML doc を突き合わせた差分は `SendToAll` の 2 オーバーロード追加のみで、channel / delivery の意味論に差は無いことを確認済み。ただし意図せずズレている |
| B-10 | `AuthServer.cs:17` の Main 概要 | 「本番相当では平文 HTTP を拒否する」と読めるが、`AUTH_REQUIRE_HTTPS=false` で唯一の拒否条件が無効になる。オプション側の文書には可変と書いてあるので、Main の要約が強すぎる |
| B-12 | `ZoneServerMetrics` の physics cast | `zoneserver_physics_casts_total{type="sphere"}` と `{type="ray"}` は**常に 0**。`IncrementPhysicsCast` の本番呼び出しは Capsule（`PlayerMovement.cs:494`）と Check（`:472`）のみ。実際には `ProjectileMovement.cs:147` で `SphereCastNonAlloc`、`EnemySpawner.cs:278` と `EnemyBase.cs:731` で `Raycast` が動いているのに加算が漏れている。§8.3 の「physics cast 削減」を測る指標が、削減対象の一部を数えていない |
| B-13 | `deploy/pi/import-and-deploy.sh` | `networkpolicies.yaml` と `backup-cronjob.yaml` を apply しない（GitHub Actions の CD では適用済み）。このスクリプトで作った環境には**通信境界も DB の定期バックアップも無い** |
| B-14 | `deploy/docker/zoneserver.Dockerfile:33-35` | 既定 CMD に `-zoneIntId` が無く、複数コンテナを立てると全て既定値になりルーティングが衝突しうる。メトリクス用の `11000/tcp` も `EXPOSE` されていない |
| B-15 | `CharacterClassChangeRequestPacket` | Gateway 側にハンドラ（`GatewayServer.cs:508`）があるが、**Unity クライアントに送信側が無い**。クラスチェンジがクライアントから実行できない |
| B-11 | `UserStore.cs:5` の XML | 「ローカルテスト向けの最小実装」と書いてあるが、**本番の唯一のアカウントストア**。代替実装も環境分岐も無い |

### 低: 実害は小さいが、読者を迷わせる

- `AuthTokenCodec.TryValidate` は「形式を検証する」とあるが、発行時刻フィールド（`fields[1]`）を一度も解析していない。署名が正しければ発行時刻が壊れていても通る（署名鍵が要るので実害は小さい）
- 死んだ API: `SkillService.GetLearnedSkillIds` / `ProgressWriteQueue.PendingQueueCount`（キュー深度が観測できない）/ `ZoneManagerServer.DrainRequestedUtc`（書くだけで誰も読まない）/ `LoginRateLimiter.TrackedKeyCount`（「監視用」とあるが監視していない）/ `AuthServerOptions.IsDevelopment` / `GatewaySecurityOptions.IsDevelopment`
- ハーネスの診断値が report に出ていない: `ControlSent` / `EchoedPackets` / `EchoedBytes` / 中継の `Forwarded` / `Dropped` / `DumpServerOutput`。集計コストだけ払って捨てている
- `gateway_zonemanager_getzone_duration_seconds` の `mode` ラベルは `async` しか出ない（同期経路を消したため）。情報を持たないラベル
- `ZoneManagerServer/Properties/launchSettings.json` の `applicationUrl` は実際の listener に影響しない（`ListenAnyIP` が上書き）
- Gateway の `Main(string[] args)` は引数を読まない。CLI オプションは黙って無視される
- 空クラスだけのパケット定義ファイル 5 本（`ChatPackets.cs` / `DebugPackets.cs` / `PartySocialPackets.cs` / `QuestPackets.cs` / `EnterLeavePackets.cs`）。中身は `public class X { }` のみで参照 0 件。実際のパケットは別ファイルに分散定義されている
- 未配置のコンポーネント: `FakePlayerInput`（シーン・Prefab・コードいずれからも参照 0）、`BotSwarmSpawner`（型参照 1 件のみで生成されない）
- `NetworkTargetKind.Area` は `NetworkSendQueue.cs:86` の `switch` に分岐が無い。現状は誰も指定しないため実害なし
- 起動引数パーサーの二重実装: `ServerLaunchArgs` と `NetworkEndpointConfig.GetLaunchArgument` が別々に `Environment.GetCommandLineArgs()` を解析している
- `uptime-kuma.yaml:7-8` と `deploy/pi/README.md:17` は「Gateway は UDP のため Kuma で監視できない」と書いているが、実際には `gateway-metrics:9184` を対象にした HTTP モニターが `uptime-kuma-monitors.json:24-31` に定義済み
- 旧仕様書の「現状」記述が実在しないファイル・型を指す: `InventoryPackets.cs` / `EnemyAI.cs` / `LoginRequestPacket`（現 `SessionHelloPacket`）

### 保留（スコープを跨ぐため単独では判定できない）

- backend 側で「受信のみ」28 種・「送信のみ」21 種のパケット型がある。多くは Unity 側に相手がいるはずで、Codex は `unity/` を見ていないため断定していない。**Gemini の結果と突き合わせて初めて確定する**
- `ValidateToken` RPC は公開されているが backend にクライアントもテストも無い。Gateway は `GatewaySecurityOptions.cs:174` でローカル検証している

## 3 者の結果が出そろった

Gemini（`unity/` と `deploy/`）の結果を統合済み。高深刻度の 3 件（A-6・A-7・A-8）は Claude が独立に再確認した。

**Codex が「保留」としたパケットの片側実装について**: Gemini は Unity 側を見たうえで `CharacterClassChangeRequestPacket` の送信側欠落（B-15）だけを挙げた。残りの「受信のみ 28 種・送信のみ 21 種」は Unity 側に相手がいるという想定が裏づけられた形になる。ただし Gemini も網羅的な突き合わせ表は作っていないため、**個々の型については未確認**である。

**Gemini が「該当なし」と報告した領域**: `[SerializeField]` 182 個すべてに読み取り経路があること、Behavior Graph のノードが `.asset` に正しく登録されていることを確認済み。

## 読み方についての注意

- 「Confirmed」と「Hypothesis」を Codex に分けて報告させ、Claude 側で A-1・A-2・A-5 を独立に再確認した。それ以外は Codex の報告をそのまま採っている
- Codex はサンドボックスの制約で `dotnet test` を実行できていない。この精査に**実行時の裏付けは含まれていない**（コード読解と grep による）

---

## 対応状況（2026-09-06 更新）

| # | 状態 | commit / 内容 |
|---|---|---|
| A-1 | **修正済み** | 到達進行を保存対象に載せた |
| A-2 | **修正済み** | 4 つのストアすべてを本番経路へ接続。`IZoneRegistryStore` / `IPartyStore`（`54480de4`）、`IGuildStore`（`6d3ab4d5`）、`ISessionDirectory`（`3dd9c86b`）。使い道の無かったメンバー（`TryGetGuildByName`・`ActiveSessionCount`）は残さず削除した |
| A-6 | **修正済み** | `import-and-deploy.sh` が `gateway-secret` を生成し、事前チェックも入れた |
| A-7 | **修正済み** | 到達できなかった 4 ページを登録し、誤ったコメントを消した |
| A-8 | **修正済み** | README を実際の `ClusterIP` に合わせた |
| B-8 | **修正済み**（`42cb50b5`） | 仕様を実態に合わせた。`tools/*.ps1` は書かれず、役割は `tools/control-panel` が担っている |
| B-9 | **修正済み**（`be23c669`） | Unity 側を 2.1.4 へ。EditMode 371 件すべて成功し、ログで新しい DLL パスの読み込みを確認 |
| NAT rebind（#30 の小項目） | **実装済み**（`cc897b92`） | 「識別できるなら維持」を採用。素で `AllowPeerAddressChange` を有効にすると **NetPeer をキーにした表が全滅する**ことが分かり（`GetHashCode` がアドレス由来で、`FinishEndPointChange` が書き換える）、参照同一性でハッシュする比較子へ切り替えた |
| ZoneServer の 30FPS 判定 | **修正済み**（`02a25386`） | アラートとダッシュボードが見ていた `zoneserver_tick_duration_seconds` はポーリング専用で 0.6μs。`zoneserver_frame_interval_seconds` へ差し替えた |

| A-3 | **修正済み** | ハーネスが `Accepted=false` を見て再登録するようにした |
| A-4 | **修正済み** | Register の IP 制限と ValidateToken の監査を実装し、クラスの説明を実態に合わせた |
| B-1 / B-2 | **修正済み** | 転送失敗を数えるようにし、到達不能だった `noop` 系列を消した |
| B-3 | **修正済み**（`dc9138fd`） | `--input-hz` が 1Hz へ丸められていた。送信周期とループの刻みを分離。0.5Hz で 20 秒 4 体＝40 件を実測して確認 |
| B-4 | **修正済み**（`66541cf2`） | 「予約解除」が別ゾーンへ予約を作り直していた。専用の `ReleaseZone` RPC を追加 |
| B-5 | **修正済み**（`c9158c81`） | TTL の掃除が `/api/zones` ハンドラの中だけにあり、本番では誰も呼ばないので動いていなかった。タイマーで回すようにした |
| B-6 / B-10 / B-11 / B-12 / B-13 / B-14 | **修正済み** | 説明を実態に合わせ、抜けていた physics cast の加算・マニフェスト適用・Dockerfile の既定値を入れた |
| B-7 | **修正済み**（`66541cf2`） | `RelayToOtherZones` は既に削除済み。残っていた `PeerManager.GetPeer` も削除 |
| B-15 | **修正済み**（`466694b8`） | Gateway 側にハンドラがあるのにクライアントに送信側が無く、職を変更できなかった。送信経路と選択 UI を追加 |
| 低: 死んだ API | **一部対応**（`d4da821d`） | `PendingQueueCount` は消さずに `gateway_pending_progress_saves` として公開（キューは無制限なので滞留が見えないままだった）。`GetLearnedSkillIds` と `GatewaySecurityOptions.IsDevelopment` は削除。`TrackedKeyCount` は「テスト用」と説明を直して残す |
| 低: 捨てられていた診断値 | **修正済み**（`0d184765`） | `ControlSent` / `Echoed*` / リレーの `Forwarded`・`Dropped` を report に載せ、Gateway のループ間隔・1 周回の作業・CPU も段ごとに残すようにした |
| 低: 空のパケット定義 5 本 / `NetworkTargetKind.Area` / 起動引数パーサーの二重実装 / Gateway の引数無視 / uptime-kuma の記述 / 旧仕様書の参照 | **修正済み**（`9beb0ce9`） | 詳細はコミットメッセージ |
| 低: `AuthTokenCodec` の発行時刻 | **修正済み** | `issuedUnix` を解析し `issued > expires` を弾くようになっている |
| 低: `FakePlayerInput` / `BotSwarmSpawner` | **対応不要** | どちらも「空の GameObject に手で付けて使う」検証用ツールで、参照 0 件は想定どおり。各クラスの説明にそう書いてある |

残っているのは以下だけ:

- `gateway_zonemanager_getzone_duration_seconds` の `mode` ラベルが `async` しか出ないこと。
  これは意図的で、`sync` が復活していないことを読み取るために残してある（メトリクス側にコメント済み）。
- 「受信のみ 28 種・送信のみ 21 種」のパケットの網羅的な突き合わせ表。B-15 以外に片側実装は見つかっていないが、
  個々の型は未確認のまま。
