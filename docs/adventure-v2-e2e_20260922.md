# 現行V2 実クライアント冒険E2E 検証結果

2026-09-22、Windows Development Client と Village / Grassland の実Unity Dedicated Serverを使った冒険E2Eが完走した。`Passed=true`、死亡復帰2回、所持品・クエスト照合6地点がすべて成功。旧Gatewayへの切替や本番の認証・転送ガードの緩和は行っていない。

この結果は `post-consolidation-audit_20260922.md` の「実クライアント冒険E2Eの未完了項目」を現行remote構成で補完する。過去の失敗記録はそのまま保持する。

## 構成と証跡

- GatewayServer: production / remote progress / V2。
- Canonical ProgressServer、スキーマV5 PostgreSQL、Redis、lease対応ZoneManager。
- 実Unity Client、Village (11)、Grassland (12)。診断コマンドは当該テスト環境だけ明示的に有効化。
- 基点 `03d876a83c04d29a9321c45845144c081f230e9b` の検証worktreeへ変更ソースを同期してビルド。
- Run ID: `9730243c20134c089b7aab7229f12f13`。
- 証跡ルート: `P:/UnityProjects/SeamlessMMO-v2-e2e-20260922`（以下のパスは同ルート相対）。
- 結果: `results/adventure-v2-9730243c20134c089b7aab7229f12f13.json`。
- 構成・ソース識別: `runs/9730243c20134c089b7aab7229f12f13/manifest.json`、`run-fourth-source-files.json`。
- 実行ログ: `run-fourth.log`、各プロセスとUnityビルドのログは同runディレクトリ。

ビルド前後でHEADとソース全体のcontent hashを比較し、変化した場合は実行を拒否する。今回のビルドhashは `376e4edce68f4db4b60b8eb1f908ba98f58166b733e0049be71099f945ad3700`。検証worktreeのHEADそのものに未コミット変更が含まれるため、最終コミットと同じHEADだったとは扱わない。同期した8ファイルのSHA256が候補worktreeと一致することを別途確認した。Control panelの変更は独立したNodeテストで検証した。

## 修正した問題

| 問題 | 修正 |
|---|---|
| 既存冒険harnessのLegacyProofは現行ClientのV2接続を拒否する | `tools/run-adventure-v2-e2e.ps1` を追加。現行Gateway、Canonical Progress、lease/outboxを含む専用構成で実行 |
| remoteモードでは冒険診断用の所持品・クエストprobeが応答できない | 現在適用済みのcanonical snapshotをClientと同じ形式へ投影。既存opt-in/authenticated session gateを維持、不正入力は応答しない |
| クエスト受注の非同期反映前に採取したprobeを、反映後のClient状態と比較する | 両側の進捗準備完了を待って照合。digest一致条件と期限は維持 |
| Clientが転送先へ切り替わってもGatewayのsource retirementが完了しておらず、死亡診断要求が拒否される | 現Zoneのauthority probeを待ち、死亡確認までは移動を停止。dead/pending確認後に0.75秒だけ境界入力を送信 |
| authored world復活位置をZone local座標のprobeと直接比較する | current bindingの座標frameを読み、期待位置をlocalへ変換。通常のプレイヤー死亡処理は変更不要 |
| ローカルControl panelがremote Zone起動に必要なoutbox設定を渡さない | storage/lease/上限設定を渡し、不正なrootや上限はspawn前に拒否。Editor予約も解放 |
| Progress healthの認証header欠落 | Progress呼出しだけ `X-Progress-Secret` を付与 |

## 受入結果

| 検証 | 結果 |
|---|---|
| V2接続、Village → Grassland → Village | 成功 |
| 所持品24slot・クエスト5件のClient/Gateway照合 | 6/6地点成功。初期 `q_slime_hunt` 受注状態を両側で確認 |
| Grassland死亡復帰 | 1回、3.097593秒、HP 100/100、効果解除、位置一致 |
| Village死亡復帰 | 1回、3.092005秒、HP 100/100、効果解除、位置一致 |
| 3秒未満のdead/pending観測 | 両Zone成功（0.142893秒 / 0.088270秒） |
| 死亡中に境界入力を送って転送しない | 両Zone成功 |
| 復活位置 | 両Zoneとも期待anchorとの差は約0.03m、許容範囲内 |
| Unity関連EditMode | 13/13成功、`helper-final/client-frame-vs00-editmode.xml` |
| remote probe / 診断command gate | 6/6成功、`tests/probe-gate-reviewed.trx` |
| Control panel全suite | 18/18成功、`control-panel-final.log` |
| 子プロセス引数・環境変数分離 | 実子プロセスで確認、`helper-final/contract.stdout.log` |
| 両Zone readiness | Village登録の重複だけでは合格しないことを確認、`zone-ready-contract/` |
| Client正常終了・後片付け | harness exit 0。run所有プロセス・コンテナの残存なし |

6地点の順序は `initial`, `grassland-after-transfer`, `grassland-after-death`, `village-after-roundtrip`, `village-before-death`, `village-after-death`。ClientとGatewayのdigest一致を毎回要求する。Gateway probeは適用済みsnapshotの照合であり、毎回DBを再読込する検証ではない。

## 途中の失敗と検証範囲

- Run1 `126b25557a844a26b73dbcd17ce99ad8`: Unityによる改行正規化をソース同一性guardが検知し、backend起動前に中止。
- Run2 `1624dfc6fbd1412497bcbee4fcc3fced`: V2接続後 `progress-snapshot:initial`。古いprobeと新しいClient状態の比較を修正。
- Run3 `d5c1433aa0924bdbb09c75ddbce79c6e`: `transfer-during-respawn`、死亡0回。retirement中の診断要求拒否と死亡前の逆方向入力を修正。
- Run4は上記修正後の完全実行。途中の失敗を成功件数に含めていない。

Windowsの単一Clientによる機能受入であり、大規模負荷、長時間耐久、Linux gameplay、ARM64実機、全ダンジョン・交易・戦闘シナリオの完走を意味しない。Docker/k3s等の全配置構成の起動を検証したものでもない。以前のGateway全suite・backend E2Eの件数は前報告の履歴であり、今回再実行した件数に加算しない。

実装担当と独立したSolレビューで診断・転送待機・座標変換・harness・Control panelの差分を確認した。公開操作やpushは行っていない。検証worktreeの以前の変更は `refs/e2e-backup/20260922/validation-a` に保持した。

## 検証中の認証情報の取り扱い事故

Unityテスト担当がプロセスのCommandLineを診断出力した際、Unity CLI/Hubがtest Editorへ渡した `-accessToken` が担当ツール出力へ混入した。値の再取得・再出力は停止し、当該test Editorの終了を確認した。値はこの報告・コード・コミットに含めていない。トークンの種類・有効期限・失効は未確認で、Unity側の認証セッション失効・更新が残る。Editor終了だけで失効したとは扱わない。
