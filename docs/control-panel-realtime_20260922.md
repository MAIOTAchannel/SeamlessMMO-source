# リアルタイム通信表示

ネットワーク画面で、実サーバーの通信・処理カウンターの差分を約2秒ごとに表示する。移動、攻撃・回避・スキル、ゾーン、認証、進行、ソーシャル、その他のカテゴリと計測インスタンスで絞り込める。通信の方向、活動を表す粒子、処理量、最終更新、取得不可・未計測を表示する。

## 計測の範囲

| 経路 | 観測値 |
| --- | --- |
| Client群 ↔ Gateway ↔ ZoneServer群 | Gatewayで実際に扱ったアプリケーションパケットの件数・bytes・分類・記録可能なエラー |
| Client群 → Auth → SQLite | 認証処理数、認証結果、認証/DB処理時間 |
| Gateway → ZoneManager | GetZone問い合わせ処理数・時間（失敗を含む） |
| ZoneServer群 → ZoneManager | ハートビート処理数 |
| Gateway → Redis / Progress | 計測した依存呼出しの処理数・結果・時間 |
| ZoneManager → Redis | Redis接続状態・クライアント操作数（保守・監視を含む） |
| Progress → PostgreSQL | Npgsqlコマンド観測数・時間・読み書き合計bytes |

粒子は集計期間の活動表示であり、個々のパケットを再現しない。パケット送達保証やRTTではない。Npgsql 10.0.3の利用中の計測にはコマンド失敗種別が含まれないため、PostgreSQLの失敗数は未計測とする。DBのSQL文、キー、プレイヤーID、セッション、秘密情報は収集ラベルやSSEに含めない。プレイヤー個別の追跡ではなくClient/ZoneServerの群表示。

localはプロセスごと、Dockerは対象Composeのコンテナごと、k3sはPod UIDと再起動数で識別して取得する。初回・再起動・カウンターリセット・取得復帰時は基準を取り直す。対象切替前の遅延応答は捨てる。収集は最大32インスタンス、同時4件、タイムアウトとサイズ上限を設ける。停止・取得不可のレプリカも取得範囲に残し、一部成功を全台成功として表示しない。

## 検証

- Node全46件成功・skipなし（traffic単体13件を含む）。実PostgreSQL/Redisを使うパネルCRUD、UDP劣化プロキシ、起動回帰を含む。
- Gateway計測テスト4件成功。実LiteNetLibクライアントから実Gateway受信経路へUnityと同じMoveInputPacket/AttackRequestPacketを送り、移動・戦闘の増分と不正パケットのエラー1回計上を検証。実DodgeRequestPacket分類も確認。
- Gateway実UDPを60秒間流す任意の検証モードでブラウザーまで確認。移動/戦闘の別曲線・粒子、約30packet/sの増分、カテゴリを外した時の非表示、インスタンス絞込、線のキーボード選択を確認。
- 実Authの登録・ログイン経路で80回のログイン成功、Auth/SQLiteの処理数と時間をブラウザーに表示。カテゴリフィルター・視覚表示停止も確認。
- ZoneManager/Redis計測1件、Progress/PostgreSQL計測とHTTP実行試験3件が成功。いずれも隔離した実DBを使用。
- k3s（Pi 192.168.0.71）へGateway・Auth・ZoneManager・Progressの計測対応イメージを反映済み。4 PodのReady、再起動0、配布digest一致を確認。実SSH / Kubernetes API proxy経由の計測取得と、パネルの「観測中」「ソース4 / offline 0」、異なる収集時刻の全ソースfresh、ブラウザーエラーなしを確認した。
- ARM64配布前のCIは2369件成功・4件skip・失敗0。skipはUnityネイティブ成果物が必要な試験。Gatewayのコンテナ書込み権限修正後は、アプリケーションソースがそのCI対象から不変であることを検査し、非rootの実entrypoint起動とARM64コンテナの権限を追加確認した。
- ローカル原本の作業ツリーでGateway・GatewayLegacyProof・Auth・ZoneManager・ProgressのReleaseビルド成功。Gateway系には既存コードのnullable/未使用フィールド警告あり、エラーなし。通常パネルlocalhost:8081の再起動と通信画面、ブラウザーエラーなしを確認。
- Terra実装の後、独立したレビュー工程で指摘を修正し承認。Solレビュー担当を再開できなかったため、利用可能な上位モデルAstraで独立レビューした。

Unityの実画面を操作する移動・戦闘・全アクションのE2Eは今回未実施。実UDP試験はプロトコルと実Gatewayの受信経路を検証するもので、ゲーム全体の操作確認ではない。k3s確認時の登録ZoneServer・プレイヤーは0で、移動・戦闘の線は実通信が発生した時点で表示される。

## k3s反映記録

通常パネルは `http://localhost:8081`、対象は `k3s` / `remote`。Auth・ZoneManager・Progressはアプリケーションrevision `9e6b2a69`、Gatewayは同じアプリケーションソースにコンテナ権限修正を加えた `9f7a0249` を使用し、すべてdigestで固定した。

以前のGateway・ZoneManagerはConfigMapの古い実行ファイルをコンテナへ重ねていたため、イメージ更新だけでは計測が有効にならなかった。旧バイナリの登録・転送診断・所有権処理を独立レビューで照合し、該当mountと組立initContainerだけを解除した。復旧用ConfigMap・旧revision・CA・catalog・既存認証設定は保持している。

Gatewayの初回更新では管理ワールド用ディレクトリの権限不足を検出し、旧版へ戻した後に修正版を再反映した。専用の `/var/lib/seamless/admin-worlds` だけを非rootユーザー所有にしており、`/app` 全体の書込み権限は変更していない。この管理ワールド保存先はコンテナ内であり、永続利用には別途volumeが必要。

配布・検証の詳細とdigestは `outputs/panel-realtime/k3s/` の `rollout-notes.md`、`published-images.json`、`after-pods.json`、`metrics-after.json`、`traffic-after-1.json`、`traffic-after-2.json` に記録。配布専用branchの一時CI設定はdevelopへマージしない。
