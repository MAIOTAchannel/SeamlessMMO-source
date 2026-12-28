# ブランチ・ワークツリー統合検証（2026-09-22）

## 対象と復元手段

統合先は元の `P:/UnityProjects/SeamlessMMO` の `develop`。検証用ブランチは `codex/consolidate-20260922`、検証作業場所は `P:/UnityProjects/SeamlessMMO-consolidation`。
元の7ワークツリーの変更は `P:/UnityProjects/SeamlessMMO-consolidation-backup-20260922-023034` にファイル内容・SHA-256・差分・index情報を保存した。
`refs/consolidation-backup/20260922-023034/tree-0` ～ `tree-6` も復元用に保持する。
元の作業場所へは検証済みcommitをfast-forwardする。反映前の未コミット状態もstashと固定backup refで保存し、元の作業差分は再適用しない（tree-0として統合済み）。実行結果・適用commit・stashはバックアップ内 `main-promotion-result.json` に記録する。旧作業ツリー・branch参照は復元用に保持し、通常作業先を上記developに一本化する。

| 元の作業 | 統合方針 | 受け入れ条件 |
| --- | --- | --- |
| develop/main作業中変更 | tree-0を基点に最新origin/develop/mainを統合 | UI・Editor構成・認証・転送の現行修正を保持 |
| fix-remote-prewarm-transfer | tree-1を統合、重複実装は現行を保持 | 予約失敗時に誤ったabortをしないこと |
| login-recovery-deploy | developに含まれる履歴を保持 | same-auth recovery hintによる復旧 |
| zone-local-coordinates | tree-3を統合 | 登録・転送・ghost・client frame・scene originの整合 |
| admin-client | 5688c273を統合 | 管理操作・保存・ビルド・登録互換テスト |
| build-login-fix | tree-5を統合、最終差分なし | 最新修正に同等内容が含まれること |
| unity-auth-editor-transport | ce07c259の完成済み変更を統合 | fresh-auth drainと現行復旧を両立 |

非稼働の旧ローカルブランチは、developにpatch同等または同件名の更新後commitがあることを確認した。古い実装を再投入せず、参照は復元用に残す。

## 採用しない未完成変更

`tree-6` の未コミットreconciliation草稿はバックアップに保存するが実行対象から外す。
開始処理・要求送信・結果適用が未接続で、Unityに構文エラーがあり、hash生成とauthority tuple照合も不整合だった。完成済み機能とは扱わない。
生成された実行ファイル、テスト出力、Unity `_Recovery` sceneもソース統合対象外とする。

## 検出した問題と修正

- Normal retirementの終端記録消去後、Applied再送へ確認応答できない。exact receipt/AppliedIdを上限付きで保持し、同一Zone世代の再接続に追従、旧peerを拒否する。
- 座標情報を既存登録packetへ追加するとwire互換性が壊れる。V1/V2/V3を固定し、座標情報を新しいV4へ分離する。
- remote Zoneの全接続を単一Gatewayへ制限する処理は、既存のsession単位所有権と複数Gateway契約に反する。明示的な接続数上限とsession単位検証へ戻す。
- frame変更前の未生成管理object状態を、変更後に再利用しない。binding世代変更時に保留状態を破棄する。
- 専用server/非development clientで存在しない開発用アニメーターへの参照を、型定義と同じコンパイル条件に合わせる。
- 初回参加のexact C2受理後・gameplay activation通知の発行前に切断すると、再送前に参加状態を破棄する問題を修正。完全一致tupleとfresh current peerだけに再接続を許し、同じdurable状態と参加枠を再利用する。activation発行後・非同期spawn中の切断は既存のabandon/recovery経路を維持する。
- イベントsenderのpeer上限へplacement数Aを渡していた不整合を、設定済みpeer数Pへ修正する。
- 復旧完了workerがauthorityを閉じてplacementを除去する間に、登録issuer取得がObjectDisposedExceptionになる競合を修正。handle lock内で閉鎖判定とissuer取得を一括し、閉鎖後はfalseを返す。native観測側も同じlock内で一貫したsnapshotを読む。
- PendingDeathテストの疑似leaseがcaptureごとに期限を変えるためexact proof比較が間欠失敗。期限を生成時に固定し、旧状態で原因を再現した後、修正版で200回の繰り返し確認に成功。本体のproof照合は維持。
- Debug scene再構成でStart/Loginのbuild登録が消える問題を修正し、順序・重複排除・enabled状態の回帰テストを追加する。

- native接続fixtureでTCPの空きportをUDPへ流用し、WindowsのUDP予約範囲に当たる問題を修正。Zone用portはUDP socketでbind確認し、HTTP用はTCPのままにする。
- native復旧fixtureの完了判定は全eventのsubmit成功とdurable enqueueの両方を待つ。native再接続fixtureは実切断handlerをC2受理直後・FixedUpdate前に同期実行し、後続の実transport切断で再接続を確認する。

- nativeイベントfixtureの疑似Progressサーバーがevent refresh用query/ackに未対応で完了通知を止めていた。実プロトコルのcurrent consumer照合・query・ackと検証を補い、本体の通知条件は維持する。

## 検証記録

| 検証 | 結果 | 制約 |
| --- | --- | --- |
| ProgressServer全体 | 408/408成功 | 125ファイルの関連source hash一致を再確認済み |
| LegacyProgressMigration全体 | 296/296成功 | 同上 |
| 初期Gateway対象テスト | 119/119成功 | 統合完了後の全体試験とは区別 |
| 転送診断対象テスト | 3/3成功 | 同上 |
| 認証・実DB対象テスト | 初回79/80、Applied再送1件失敗 | 修正後はGateway全体試験で成功 |
| 管理build worker | 9/9成功 | Unity成果物ビルド自体とは区別 |
| Windows Dedicated Server build | 成功、188 MB | 最終runtime修正後の `unity-server-build-final.log` |
| Windows Client build | 成功、200 MB | 最終runtime修正後の `unity-client-build-final.log` |
| 実Unityサーバー成果物E2E | 1/1成功 | 編集・late join・保存復元。最終serverによる `tests/admin-artifact-final.trx` |
| Unity初期修正対象再試験 | 47/47成功 | 全体再試験とは区別 |
| 再接続・上限修正対象 | 85/86＋設定補完後1/1成功 | 同一実行の86/86とは区別。新規切断境界テストを含む |
| Unity全体（3回目） | 1190成功・失敗0・3スキップ、1193件 | `unity-editmode-3.xml`。最後のatomic recovery修正前。最終候補は4回目で確認 |
| Unity全体（4回目・最終runtime） | 1191成功・失敗0・3スキップ、1194件 | `unity-editmode-4.xml`。最終opt-in再接続fixtureのみ別実行で確認 |
| atomic recovery対象 | 72/72成功 | `unity-lifecycle-atomic-targeted.xml` |
| 実Gateway・Unity ZoneEvent連携 | 1/1成功 | `tests/native-zone-event-rerun8.trx`。Unity XMLも成功。event seq 1→2、query/ack各2、terminal drainまで確認 |
| 実Gateway・Unity復旧連携 | 2/2成功 | UDP port修正後 `tests/native-lifecycle-final/result.trx`。Gather記録あり/なし両方 |
| 実Gateway・Unity Guild連携 | 1/1成功 | `tests/native-guild-rerun4.trx`、対応Unity XMLも成功 |
| PendingDeath間欠失敗 | 旧状態で再現、修正後200反復成功 | 検証用Repeat属性は一時作業ツリーだけ。成果物には含めない |
| E2E全体（3回目） | 83成功・失敗0・1スキップ、84件 | `tests/e2e-full-3.trx`。skipの実成果物1件は別途成功 |
| ZoneManager単独 | 73/73成功 | solution外のtest projectも明示実行 |
| 統合Release solution build | 成功、0 errors | 全体試験前の候補 |
| Stage6 deployment validator | 成功 | manifest検証。実デプロイは行わない |
| Control-panel Node | 7/7成功 | 起動設定・再接続peer容量の契約 |
| 依存package脆弱性監査 | 設定済みsourceで該当なし | 実行時点の報告 |
| Unity meta GUID | 2137件、重複なし | 新規originテストmetaを含む |
| Gateway全体（3回目） | 1516成功・失敗0・3スキップ、1519件 | native Unity連携3件は別途実行。`tests/gateway-full-3.trx` |

全Gateway初回は1490成功・26失敗・3スキップ（1519件）。新frame受信fixture、ACK非同期タイミング、新規retirementテストの遷移を修正し、全体3回目は失敗0。単独再試験のみを全体成功扱いにしていない。

Unity全体2回目は1186成功・1失敗・3スキップ（1190件）。残ったPendingDeathは上記の疑似lease不整合で、修正後の全体3回目は1190成功・失敗0・3スキップ（1193件）。最後のatomic recovery修正を含む全体4回目は1191成功・失敗0・3スキップ（1194件）。opt-inのnative Guild/ZoneEvent/Lifecycleも個別に実行し、通常skipを成功扱いしない。

通常suiteは全体再実行で失敗0を確認した。最終runtimeと通常Unityテストは全体4回目で確認し、その後変更したopt-in ZoneEvent fixtureはnative連携試験で別途確認した。各修正は実装と独立レビューを分けて確認した。

ビルド成果物のmanifestと埋め込みworld.jsonは入力worldのSHA-256と一致。実行ファイル・managed assemblyのhashはバックアップ内 `artifact-verification-final.json` に記録する。

## 適用範囲と未実施

Windows上の自動テスト、実GatewayとUnity Editor間のnative連携、Windows Dedicated Server/Client buildおよび実サーバー成果物E2Eを対象にした。Raspberry Pi/Linux実機、本番・公開環境へのデプロイ、実人数での負荷試験、全画面の目視操作は実施していない。V4登録と座標frameを使う構成ではGateway・Zone・Clientを対応する版で揃える。

通常suiteでopt-in nativeがskipになることと、そのnativeを別プロセスで成功確認したことを分けて記録する。過去の失敗ログは削除せず、最終試験の成功と混同しない。
