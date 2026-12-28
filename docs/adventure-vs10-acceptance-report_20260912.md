# Adventure Slice VS-10 受入実装・実施記録

作成日: 2026-09-12（Asia/Tokyo）
対象ブランチ: `codex/adventure-vs10-acceptance`

## 結論

VS-10 のため、FakeZone を使わずに Development Unity Client、`AdventureTrailVillage`、
`AdventureTrailGrassland`、Auth、Gateway、ZoneManager を同一ローカル構成で起動する受入入口を追加した。
この担当では Unity.exe を実行しないため、下表の実行結果は**未実施**であり、実装済みであることを
合格とは扱わない。初見プレイテスト（G3）も未実施である。

`Vs10AdventureAcceptanceRunner` は Development/Test build と
`-vs10EnableAcceptanceHarness`、シナリオ名、結果パスの三つが揃う場合だけロードする。通常 Release
build には含まれない。固定 Node までの移動は既存 `MoveInputPacket`、地点操作は
`WorldInteractionPresenter` の permit 付き既存送信、装備は既存 `Client` 装備要求、戦闘は既存
Attack/Dodge 要求を使う。Gateway/Zone の業務状態・座標・クエストを直接変更する probe は追加していない。

## 実行入口

```powershell
# M-01（途中に M-02 の defense 実測も含む）
tools/run-adventure-vs00-e2e.ps1 -Vs10M01

# M-03（別の新規テストユーザー、受注前の素材/合成/装着からの復旧）
tools/run-adventure-vs00-e2e.ps1 -Vs10M03

# M-05（armor 脱着・通常バッグ破棄・再採取/合成/装着、および guardian 受注後の死亡復帰）
tools/run-adventure-vs00-e2e.ps1 -Vs10M05

# M-04（同じ認証情報で checkpoint 終了→再起動し、Client の同期済み状態を厳密比較）
tools/run-adventure-vs00-e2e.ps1 -Vs10M04

# M-06（B を先行同期し、A はM-01を完走。Bの未受注・採取・shared guardian再出現を確認）
tools/run-adventure-vs00-e2e.ps1 -Vs10M06

# M-07（実 Client だけを開発用 UDP relay 経由にし、追加RTT 100/200ms・loss 1%を個別に実行）
tools/run-adventure-vs00-e2e.ps1 -Vs10M07

# M-08（共有storeを保った実Zone/Gateway逐次cutover後、同credentialで往復・状態比較）
tools/run-adventure-vs00-e2e.ps1 -Vs10M08
```

出力は `outputs/adventure-vs10/results/` の run 固有 JSON とする。成功 run では一時 run directory を
削除する既存規約を維持するため、監査が必要なときは `-ResultPath` で同ディレクトリ内の新規パスを明示する。
ユーザー名・パスワード・token・connection key は run ごとに生成され、結果 JSON と文書には保存しない。

## M ケースの状態

| ケース | 実装した実 Client 証跡 | 2026-09-12 の実施状態 | 合格に必要な次の確認 |
| --- | --- | --- | --- |
| M-01 正常一周 | requester→固定採取→practice slime 2体→craft→equip→両報告→guardian の実操作。最終二 quest が `Claimed` の JSON。 | 未実施 | build/run 結果、HUD・会話・報酬各1回を確認。 |
| M-02 装備比較 | M-01内で同一 guardian の被弾 `Amount` を未装備/再装備で取得し差=3を assert。移動・再ログインの防御同期は既存 VS-09自動試験およびM-08と併せて確認。 | 未実施 | 実 JSON の両値と画面の防御表示、転送・再ログイン後の再測定。 |
| M-03 順序違い | 別 user が受注前に ore/fiber→craft→equip。受注後、kill以外の4目的だけが単調補正されたことを assert。 | 未実施 | 素材だけ先行の別分岐も人間チェックシートで実施。 |
| M-04 中断再開 | `-Vs10M04` は cluster を保持し、checkpoint ごとの別 user を seed client 終了→同一 credential restore client として起動する。採取完了、craft直後、equip直後、準備報告直後、guardian撃破後、最終報告直後で、同期済みの全24 inventory slot・quest/objective・Body装備・Level/EXP/quest EXPを厳密比較する。 | 未実施 | aggregate JSON の6 case と各 seed/restore JSONが全一致することを確認。 |
| M-05 死亡と失敗 | `-Vs10M05` は実clientで armor を permit 付きで解除し、既存 Bag の discard request で破棄、固定 ore/fiber Node から再採取→craft→equip を確認する。guardian受注後は既存 Gateway/Zone の三重gate付き SelfDeath と read-only probe で dead/pending→全快復帰を確認してから完走する。 | 未実施 | JSONの discard/recraft/reequip と death pending/respawn を確認。素材不足理由表示と24slot満杯は下記の境界により人間実施が必要。 |
| M-06 二人 | `-Vs10M06` は B を先行起動して initial full-sync/permit の file barrier を待ち、B が未受注のまま固定 ore Node を通常採取してから guardian を観測する。A は別credentialで既存 M-01 を完走し、B は実 packet の guardian spawn→despawn→28秒以上後の別entity spawn をassertする。 | 未実施 | aggregate JSON のA最終2 questとBの未受注・採取・spawn/despawn/respawnを確認。個人会話/signの見た目は人間2台で録画確認。 |
| M-07 遅延 | `-Vs10M07` はsource-linkした`DevUdpRelay`を実Clientだけの前段に置き、baseline 0/0、片道50ms（追加RTT100ms）、片道100ms（追加RTT200ms）、loss 1%を別user/relayで実行する。各Client JSONには`PingMilliseconds` samples/median、guardian action key単位のtimeline受理start/terminal数、duplicate terminal、terminal-without-start、silent timeoutを記録してassertする。relay JSONはready、設定、Forwarded/Droppedを記録する。 | 未実施 | aggregateの4 relay設定/traffic、各実Client JSONのtelemetryを確認。画面上の予兆の視認性・音だけは人間動画を併記。 |
| M-08 ゾーン/接続 | `-Vs10M08` はrun固有Redis/PostgreSQLを共有したまま、phase 1の実Village/Grassland・Gateway・ZoneManagerを同credentialのseed M-01後に正確に停止する。runtime-zone lease失効後、別port・別`GATEWAY_ID`のphase 2 Gateway/ZoneManagerと実built Zoneを起動し、同credentialでVillage→Grassland→Villageを実行する。24slot・quest/objective・Body・Level/EXP/quest EXP snapshotを厳密比較する。 | 未実施 | aggregate JSONのphase別Gateway ID/port、seed/restore JSON、`SnapshotMatches=true`を確認。Dockerが必要。 |

M-04〜M-08 の「未自動化」を既存の FakeZone E2E 成功で置換しない。VS-09 の backend/zone テストは
根拠として参照できるが、ここでの実クライアント受入合格には数えない。

## M-05 満杯の実装境界

新規 Adventure user が通常カタログから入手できる品目は少数で、素材は最大99個まで同一slotへ
stackする。初期の potion と Adventure の素材・armor・drop を正規操作で増やしても、24種類を
同時に持つことはできない。そこで実clientの任意 grant、catalog 汚染、直接 SQL 書換えは追加していない。

`SqlitePlayerProgressStore` は `PlayerProgressSnapshot` と `ProgressSerializer` を使う正規の保存経路を
持つが、現行 parent harness は Gateway 起動後に Auth へ新規登録して初めて user ID が確定する。そのため
起動前 preseed は「Auth user を先に正規作成し、その確定 user ID 向けに isolated `progress.db` を store API
から保存してから Gateway を起動する」専用 parent setup が必要であり、M05 runner だけでは安全に実現できない。
この未実装部分を合格に数えず、既存 `InventoryService` の満杯単体試験と人間チェックで補う。runtime endpoint
や任意所持品付与 API は追加していない。

## M-08 二 Gateway の実装境界

実built `AdventureTrailVillage`/`Grassland` の `GatewayConnector` は単一Gateway endpoint/peerを
前提とするため、同時二GW接続をtest harnessだけで追加しない。代わりにM-08は共有Redis/PostgreSQLを
保った逐次cutoverを行う。phase 1のreal Zone/Gateway/ZoneManagerを停止してruntime-zone lease（15秒）を
失効させ、phase 2で同じruntime zone IDを別Gateway/ZoneManagerに実登録する。従って「対応環境で
別Gatewayへ再接続」は実証するが、同時multi-Gateway ownershipは本sliceの範囲外である。

## 静的検証

- `tools/run-adventure-vs00-e2e.ps1` の PowerShell AST parse: 成功。
- `git diff --check`: 成功。
- `dotnet build backend/gateway/DevUdpRelay/DevUdpRelay.csproj --nologo`: 成功（warning/error 0）。
- `dotnet build backend/gateway/GatewayServer/GatewayServer.csproj --nologo`: 成功（warning/error 0）。
- `dotnet build backend/gateway/ZoneManagerServer/ZoneManagerServer.csproj --nologo`: 成功（warning/error 0）。
- Unity build / Unity EditMode / 実 Client 実行: 本担当では未実行（root の direct build/run 担当）。

## 完了ゲート

G0/G1 の既存証跡は VS-09 報告を参照する。G2 は上表で未実施のため未達。G3 は初見3〜5人による
12〜20分観察、支援回数、装備・予兆・次目的の聞き取りが必要であり、自動 runner の成功では代替できない。
