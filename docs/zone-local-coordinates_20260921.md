# ゾーンごとのローカル座標

> 2026-09-22統合追記: 以下の検証記録は元ブランチの履歴です。現在の統合結果は [統合検証記録](consolidation-validation_20260922.md) を参照してください。登録V1/V2/V3の形式は保持し、統合後のUnity Zoneは座標付きV4を送信します。Gateway・Unity client/serverは対応する成果物へ揃えて更新してください。

## 目的と座標規約

ゾーンを越えるたびに Unity の座標値が増え続ける状態を解消する。各論理ゾーンに固定原点を持たせ、物理・移動同期・描画ではその原点からの `float` 座標を使う。境界の数値は固定しない。

原点を `O`、ゾーン内位置を `p` とすると、A から B への変換は次の式になる。

```text
pB = pA + (OA - OB)
```

原点差は `double` で計算する。巨大な絶対位置を一度 `float` で作ってから引く方法は使わない。軸と縮尺は共通で、平行移動だけを扱う。速度・回転には原点差を加えない。

例えば原点間隔が 1,200 m の隣接ゾーンなら、A の X=600.2 は B の X=-599.8 になる。境界を越えた 0.2 m を保持し、逆方向も同じ式で戻す。ゾーンの原点はプロセスの再起動やプレイヤーごとの転送で変えない。

## 転送と表示の整合

- 転送要求の位置は送信元ローカル座標のまま保持する。転送先が確定した段階で、そのゾーンのローカル座標へ変換する。事前準備と本転送で同じ位置を二重変換しない。
- 転送確定の通知でクライアントの座標系を切り替え、地形・プレイヤー・カメラ・移動補間を同じ差分で動かしてから確認応答を返す。
- クライアント向けゾーンデータには binding を識別する情報を付ける。古い binding のデータを新しい座標系へ適用しない。
- 隣接ゾーンのゴーストと NPC の越境にも同じ位置変換を使う。転送失敗やキャンセルでクライアントの原点を先に切り替えない。

既存シーンの編集座標を維持し、サーバー起動時とクライアントの binding 切替時に実行時座標へ変換する。シーン内 Transform 以外に保持されたスポーン位置、落下判定、採取地点なども同じ座標規約に揃える必要がある。

## 運用上の範囲

Gateway、ゾーンサーバー、クライアントの wire 契約を変更するため、対応するビルドを揃えて更新する。同一論理ゾーンの稼働中に原点設定だけを変更しない。

この変更はゾーン間移動に伴う座標の増大を防ぐ。巨大な絶対座標で既に作成されたシーンの精度を復元したり、遠方の全地形を無制限に常駐させたりする機能ではない。各ゾーンの寸法と境界周辺の重複範囲は、必要な物理・描画精度に収まるように設計する。

## 原点の設定

サーバーシーンの `ServerZoneCoordinateOrigin` に原点を設定する。起動引数 `-zoneOriginX` / `-zoneOriginY` / `-zoneOriginZ`、環境変数 `ZONE_ORIGIN_X` / `ZONE_ORIGIN_Y` / `ZONE_ORIGIN_Z` による上書きも用意する。優先順位は起動引数、環境変数、シーン設定の順。

Debug の4区画は既存の区画中心を原点として使う。AdventureTrail は `AdventureWorldLayout` の各ゾーンの `Bounds.center` の X/Z を使い、Y 原点は 0 とする。原点設定だけを既存シーンへ追加し、地形や境界を再生成しない。ゾーン幅や境界位置を後で変更した場合は、レイアウトと原点の対応も確認する。

Editor の設定入口は `Seamless.EditorTools.DebugSceneServerConfigurator.ConfigureCoordinateOriginsOnly()` と `AdventureTrailWorldConfigurator.ConfigureCoordinateOriginsOnly()`。既存の境界を保持して設定を再適用できる。現在の AdventureTrail の原点は Village `(110, 0, -180.25)`、Grassland `(110, 0, -30.25)`。Z 方向へ移るとローカル Z から 150 が引かれ、逆方向では 150 が加わる。

原点コンポーネントのない既存シーンは原点 0 として扱う。新しいゾーンへ導入する場合は原点を明示して設定する。起動済みの baked NavMesh と非ゼロ原点の組み合わせは、物理との不一致を防ぐため登録を拒否する。この構成の NavMesh 移行は今回の対象外。

## 受入条件

1. 任意の原点間隔で A→B→C と進んでも、位置は移動先のローカル座標になる。往復、境界超過距離、速度を保持する。
2. 事前準備、本転送、NPC、ゴーストの各経路で変換は一度だけ適用される。
3. キャンセル・失敗時は元の座標系を維持する。旧 binding の遅延データや非同期生成物を新しい座標系へ混入させない。
4. 原点切替の前後で、プレイヤー・地形・カメラの相対位置が一致する。スポーン・落下復帰・位置を用いる操作も整合する。
5. 既存の転送・境界・ゴースト関連テストと、新しい座標変換・frame 切替テストを実行する。

## 検証記録

- Backend の実 Gateway による座標変換・binding 関連 E2E: 5 件すべて成功。非ゼロ原点での事前準備、往復転送、NPC、ゴースト、速度保持と確認応答の制御を含む。
- Backend の座標・転送・通信関連テスト: 70 件中 69 成功、既存の Native Unity 実機テスト 1 件をスキップ。
- 正式な remote 転送 handshake を通る実 Gateway host の関連 4 件がすべて成功。転送先が current と pending の両方になっている期間も、確認応答後のデータが一致する nonce の frame でクライアントに届くことを確認した。既存の転送配置・オーケストレーションも最終版で 16 件すべて成功。
- Unity のコンパイル: エラーなし。
- EditMode 全体: 1,051 件中 1,004 成功、44 失敗、3 スキップ。変更前は 1,046 件中 998 成功、45 失敗、3 スキップで、変更後の失敗はすべて変更前の失敗項目に含まれる。既存失敗が解消済みという意味ではなく、今回の実行で新規失敗が増えていないことを確認した。
- 全体実行に含まれる追加 5 件（固定地点のローカル変換、クライアント原点切替 2 件、敵配置、予兆再利用）はすべて成功。その後追加した Bot の binding / nonce 検証 2 件も、再コンパイル後の単独実行で成功。
- Unity Editor 上でサーバー起動の原点 `(100,20,300)` を実測し、親子位置、Gateway の復帰位置、焼き込み済み復帰位置、落下閾値の変換を確認した。

証拠は `outputs/zone-local-coordinates/` の `baseline-unity-result.json`、`final-unity-result.json`、`bot-frame-tests.json`、`server-origin-probe-result.json` に保存する。全体実行後の変更は Bot の入力検証とそのテストであり、最後の版で全体 1,053 件を一括再実行したという記録ではない。

Backend の証拠は `backend/TestResults/zone-frame-direct/direct-and-binding.trx` と `backend/TestResults/zone-frame-unit/unit-and-transport.trx`。別途試みた remote 転送 E2E は、FakeZone が転送確定の handshake を実装しておらずタイムアウトしたため、無効な試験をソースから除去した。失敗記録は `backend/TestResults/zone-frame-remote/remote-frame.trx` に保持しており、remote 転送 E2E が成功したという検証記録ではない。

代替の実 host 試験では、テスト用クライアントの受信購読と必須の確認応答を補う前に失敗した。修正後は関連 4 件をまとめて再実行して成功した。最終証拠は `backend/TestResults/zone-frame-actual-host-final/remote-current-pending-all-final.trx` と `backend/TestResults/zone-frame-remote-routing-final/remote-placement-orchestration-final.trx` で、同名のコピーを `outputs/zone-local-coordinates/` に保存した。実 Unity クライアントを使う remote 転送 E2E とは区別する。

実クライアントを複数起動しての目視歩行確認と、稼働環境への再ビルド・配布は行っていない。表示の連続性は Unity 上の位置・速度・カメラ・補間キャッシュの検証による。

## 作業範囲と統合

`codex/zone-local-coordinates-20260921` の専用 worktree で実装・検証した。作業開始時の既存変更を保持しており、共有プロジェクトで実機検証中の別タスクを妨げないよう、元の作業フォルダへの反映は行っていない。

今回分だけの差分は `outputs/zone-local-coordinates/implementation.patch`。作業開始時のファイルを複製した検証用フォルダに対する `git apply --check` で適用可能なことを確認した。元のフォルダは別タスクが更新中のため、統合時にはその時点の差分との照合が必要となる。
