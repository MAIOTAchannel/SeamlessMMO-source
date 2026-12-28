# アドミンクライアント実装

> 2026-09-22統合追記: 以下の検証記録は元ブランチの履歴です。現在の統合結果は [統合検証記録](consolidation-validation_20260922.md) を参照してください。登録V1/V2/V3の形式は保持し、統合後のUnity Zoneは座標付きV4を送信します。Gateway・Unity client/serverは対応する成果物へ揃えて更新してください。

## 対象と受入条件

登録済みアセットを使う管理者専用クライアントを既存の認証、Gateway、Zone Serverに接続する。

| 段階 | 受入条件 |
| --- | --- |
| 1 | 通常ログイン後、サーバー側の許可ユーザーだけが管理操作を実行できる。稼働ゾーン選択とフリーカメラを提供する。 |
| 2 | NPC召喚、配置物の編集・削除、Enemy調整をサーバーで確定し、他クライアントと遅延参加クライアントへ反映する。 |
| 3 | 永続配置・スポナー・Enemy設定を版付きで保存し、同じ版から復元する。一時召喚やプレイヤー進行は保存しない。 |
| 4 | 保存版を固定してクライアントと専用サーバーを生成する。同じワールドJSONを同梱し、結果を管理画面で確認できる。 |

## 構成

- クライアントは通常のログイン経路を使い、管理要求をControl channelでGatewayへ送る。
- Gatewayは受信peerのセッションとサーバー側allowlistを照合する。クライアント申告の権限を信用しない。
- Zone Serverは登録済みGatewayの要求だけを実行する。要求ID、対象インスタンス、編集版を束縛し、再送と競合を処理する。
- 9月21日の単独ブランチではZone登録V3で登録世代と起動識別子をGatewayへ渡した。旧V1/V2のパケット形式は変更していない。9月22日の統合版はV1/V2/V3を保持したうえで、Unityサーバーの送信を座標付きV4へ更新した。
- ワールド保存は論理ゾーンと永続配置の設計データを対象とする。戦闘状態やユーザー進行のスナップショットではない。
- ビルドは固定された保存版のジョブをローカルworkerが取得し、Unity Editorで実行する。ビルドとデプロイは分離する。
- 複数管理者による同時編集は版不一致で拒否し、最新状態を再取得する。

## 作業分担と検証

専用worktree `P:/UnityProjects/SeamlessMMO-admin-client`、ブランチ `codex/admin-client-20260921`、基点 `cd8b520b` を使用する。元の作業ツリーの未コミット変更は含めない。

Gateway・共有契約とUnity実行時を別担当で実装し、別担当が認証・永続化・ゾーン遷移を独立レビューする。ビルドworkerの失敗・再開・パス検証をNodeテスト、Gatewayを.NETテスト、実行時とビルド入力をUnityテストで確認する。成果物の起動確認はテスト結果と区別して記録する。

## 起動と操作

1. 通常のAuthアカウントを作成し、そのuserIdをGatewayの `SEAMLESS_ADMIN_USER_IDS` に設定する。複数指定はカンマ区切り。ユーザー名ではなく認証済みuserIdを指定し、Gatewayを再起動する。開発用トークンでは管理権限を取得できない。
2. `SEAMLESS_ADMIN_WORLD_STORE` に保存先の絶対パスを指定する。未指定時はGatewayの作業ディレクトリ下の `admin-worlds`。ビルドする場合は `SEAMLESS_ADMIN_BUILD_QUEUE` を専用checkoutの `outputs/admin-build-jobs` に設定し、[workerの手順](../tools/admin-build/README.md)で起動する。キュー未設定でもGatewayは起動でき、ビルドだけが無効になる。
3. 通常クライアントでログインし、F10で管理画面を開く。サーバー移動タブでインスタンスを選ぶ。自由カメラはWASD・Q/E、右ドラッグ、ホイールで操作する。「プレイ確認に戻る」で通常操作へ戻す。
4. 配置タブで素材、ID、位置、回転、サイズを指定する。地面配置プレビューは左クリックで確定、Escで取り消す。登録済みプリミティブ3種とEnemy定義を使用する。直接召喚したEnemyは一時個体、繰り返し出現させる永続配置はスポナーを選ぶ。
5. Enemy数値タブでは、対象個体・スポナー・種類の適用範囲と絶対値を指定する。保存対象は永続配置、スポナー、種類/スポナーに対する設定。プレイヤー進行や一時個体の戦闘状態は保存しない。
6. 保存・ビルドタブでワールドIDを指定して保存する。保存版IDは履歴一覧から選べる。複数ゾーンを同じワールドIDへ保存すると、他ゾーンの保存済み配置を保持して対象ゾーンを更新する。復元は選択中のサーバーへ適用するため、複数ゾーンを揃える場合は各サーバーに同じ保存版を指定する。
7. 保存版を選んでビルドする。Windowsクライアントと、選択したOSのゾーン別専用サーバーを生成する。「進捗を確認」でジョブ結果を取得する。保存後の編集は実行中ジョブの入力を変更しない。

### 成果物を起動するとき

各 `Server/<ZoneName>` を、その論理ゾーン名を指定して起動する。例: `MmoServer.exe -batchmode -nographics -zoneName Zone_Default -zonePort 10000 -zoneIntId 1`。ZoneManager接続先は `ZONEMANAGER_ADDRESS`、Gatewayと共通の接続キーは `GATEWAY_CONNECTION_KEY`、サーバー間認証は `GATEWAY_SERVER_SECRET` で指定する。複数インスタンスはUDPポートとruntime zone idを重複させない。

クライアントとサーバーは同じ保存JSONを `StreamingAssets/AdminWorld/world.json` に持つ。`build-manifest.json` のSHA-256と実行ファイル一覧を照合できる。既存の認証・Gateway・ZoneManagerは別途起動する。

### 初期版の範囲

- 任意ファイルのインポート、地形編集、Unity Editor操作は対象外。カタログ登録済みの素材だけを使用する。
- wire JSON上限はUTF-8で56,000バイト。無制限サイズのワールド配信は行わない。
- ビルドworkerは同じキューのジョブを直列に処理し、中断したジョブを自動再実行しない。ロック復旧はworker手順を参照する。
- サーバーへのデプロイや稼働中バイナリの置換は、ビルド完了とは別の操作。

## 検証記録

2026-09-21、上記専用worktreeで検証した。

| 検証 | 結果 | 記録 |
| --- | --- | --- |
| Node build worker | 9/9 passed | `node --test tools/admin-build/worker.test.mjs` |
| Gateway保存処理 | 6/6 passed | `AdminWorldStoreTests` |
| 管理系backend E2E | 8/8 passed | `outputs/admin-tests/admin-e2e-final.trx` |
| Unity管理機能EditMode | 17/17 passed | `outputs/admin-tests/unity-admin-final.xml` |
| 実ビルドしたUnity専用サーバー | 1/1 passed | `outputs/admin-tests/admin-artifact-v3.trx` |
| 保存版から再ビルドしたUnity専用サーバー | 1/1 passed | `outputs/admin-tests/admin-artifact-saved.trx` |
| 管理UI | 4タブを描画し配置・文字・操作欄を確認 | `outputs/admin-tests/ui/admin-page-1.png` ～ `admin-page-4.png` |

実サーバーのテストでは、初期ワールド読込、配置、遅延参加へのサイズ同期、版競合拒否、未登録素材拒否、NPC召喚、個体のEnemy調整、永続スポナー、保存、削除、保存版からの復元、遠方のカメラ観測を確認した。通常クライアントと同様に、テストクライアントもowner spawn後に表示範囲設定を送信する。

そのテストの保存操作で `artifact-world` revision 1（SourceRevision 4）を作成し、GatewayのBuildWorldが作成したジョブ `bb2ea00182d545afbc577eff41a9629a` を変更せずworkerへ渡した。WindowsクライアントとWindows専用サーバーの生成が成功し、そのサーバーを起動した上記再検証も成功した。

- 成果物: `outputs/admin-build-jobs/artifacts/bb2ea00182d545afbc577eff41a9629a/`
- クライアント: `Client/MmoClient.exe`
- 専用サーバー: `Server/Zone_Default/MmoServer.exe`
- 同梱world.jsonのSHA-256（両者一致）: `2589c1babcd1504b177ac82b7a1bc8cd89e5d64f66eaedb30e7204742c4b2f84`

実ビルドによってV2登録では起動識別子が伝わらない問題を検出し、V3登録へ修正した。修正後に上記の結合テストを通過している。テストの表示範囲設定不足と旧ログを読むready判定も修正した。

検証範囲の制限:

- Gateway全体テストは作業途中に1488 passed / 3 skipped（計1491件）。最終V3登録修正後は上記の管理系E2Eと保存処理テストを再実行した。
- Unity全EditModeテストは600秒でタイムアウトし、全件完走していない。最終管理機能17件は完走した。
- 実成果物はWindows・単一ゾーンで確認した。複数サーバーへの移動はbackend E2Eで確認したが、異なるUnityシーン間を移動する実クライアントの通し操作とLinux成果物の起動は未検証。
- シーン切替ではbootstrapを保持し、環境rootを入れ替える。シーン固有のライティング設定切替は今後の検証・拡張対象。
- 配布・デプロイは実施していない。
