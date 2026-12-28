# LNL 独立レビューへの対応

比較対象は同一チェックアウトの `third_party/Seamless.LiteNetLib.Bounded/LiteNetLib/` と、フォーク直下の `BoundedForkContractTests.cs`。以下の番号は依頼の重要指摘と対応する。13 件はすべて修正対象と判断した。

| 番号 | C# の照合箇所 | 修正と検証 |
| --- | --- | --- |
| 1 | LiteNetPeer.cs:1117、NetPacketReader.cs:42 | 完成予約をイベントに移し、バッファ破棄後に解放。自動返却の反復、アプリ所有の参照を stop 後に返却するケースを検証。 |
| 2 | NetManager.cs:21,106、ReliableChannel.cs:209 | purge は該当ピアのチャネル 3 受信イベント、並べ替え保留・組立・予約を回収。送信キュー、再送待ち、シーケンスを保持。別ピア・別チャネルの配送順を検証。 |
| 3 | NetManager.cs:239,303 | チャネル 3 ハンドラ例外を捕捉し、同じピアの保留受信を回収して切断。残りのイベントを配る。配送中の解放失敗とポリシー各段の例外も検証。 |
| 4 | LiteNetPeer.cs:899 | 正常な期限切れは該当組立だけ解放。窓予約と接続を保ち、同一断片 ID で再開できることを固定時計で検証。 |
| 5 | LiteNetManager.cs:737、GatewayServer.cs:39、GatewayExecutableRun.cs:442 | 接続上限と要求上限を分離。接続満員でも要求を通知し、利用側が理由付きで拒否できる。既定値と要求上限のメモリ根拠は README に記載。 |
| 6 | NetPeer.cs:195、GatewayServer.cs:5723,5796,6228 | `packets_count_in_reliable_queue` を公開。チャネルと ordered/unordered 別に、送信前の断片数を取得。ACK 待ちへの移動後、purge 後のキューも検証。 |
| 7 | LiteNetManager.cs:356、GatewayExecutableRun.cs:457 | Connect を登録できるまで接続成立を確定しない。Disconnect は通常イベントの上限にかかっても登録。受信待ち 8,192 件で受理再試行と切断通知を検証。 |
| 8 | LiteNetManager.cs:1414 | 同一宛先の connected/outgoing は既存 ID、closing は新 ID と次の ConnectionNumber。3→0 の折り返しを単体試験、切断直後の再発信を C# と両方向で確認。 |
| 9 | LiteNetPeer.cs:1217、LiteNetManager.cs:714,737、ConnectionRequest.cs:32 | 相互発信の時刻と同時刻時の逆順アドレス比較、closing の同時刻受理、待機中の要求更新を修正。更新前に取得したハンドルを使ったキー照合も検証。 |
| 10 | LiteNetPeer.cs:287、NetManager.cs:283、LiteNetManager.cs:925 | 変更要求で MTU を戻し、poll で新宛先を適用して旧宛先を通知。相手からの PeerNotFound 初段でも MTU を戻す。ループバック中継の送信元ポートを切り替え、新経路での往復を検証。 |
| 11 | LiteNetManager.cs:1480 | stop はソケットを閉じる前に接続済み・発信中のピアへ Disconnect を送信。クライアント通常停止を双方のサーバーで remote close として確認。 |
| 12 | ReliableChannel.cs:235 | ACK 窓先頭の相対位置・長さをビット適用前に検証。進みすぎた窓の未反映と、正しい窓の部分 ACK・欠番計数を単体試験。 |
| 13 | LiteNetManager.cs:1487 | start と stop のスレッド生成・join・fd 更新を専用ロックで直列化。複数スレッドでの反復と、その後の再起動を検証。 |

軽微指摘も LNL 範囲は修正した。

- ACK を更新時にまとめて送る。既受信 Ping を除外し、Pong 計時を停止し、未応答 Ping の時間も RTT に反映する。再送判定は小数ミリ秒。損失は ACK の欠番と Sequenced 系の欠落を計数する。参照は ReliableChannel.cs:270,298、SequencedChannel.cs:91、LiteNetPeer.cs:1327,1341,1496。
- リモート Disconnect を受理する状態を限定し、相互切断通知の重複を防止。終了再送は 300 ms、発信は初回送信と設定回数の再試行。参照は LiteNetPeer.cs:426,711,1457,1471。
- 未知ピアの ACK・Pong・MTU への PeerNotFound、Merged の正常な先頭要素の配送、MTU 探索失敗の終了状態を修正。参照は LiteNetManager.cs:1011、LiteNetPeer.cs:1176,1301。
- 起動後の `set_update_time` を追加。Sequenced と Unreliable は更新時に送信する。参照は LiteNetManager.cs:113,1315、SequencedChannel.cs:42、LiteNetPeer.cs:385。
- 追加依頼の ReliableUnordered は早着分を一度だけ配信し、到着順と独立に断片を組み立てる。ReliableSequenced は最新の未確認パケットだけを再送し、4 バイト ACK を用いる。イベントは両方式を区別する。参照は ReliableChannel.cs:423、SequencedChannel.cs:27,66、NetPeer.cs:352。単体試験で早着・重複・逆順断片、旧 ACK、最新版再送、断片化禁止を照合した。

## 実行証拠

並行作業中の auth・zonemanager の生成途中ソースによって全体 configure が失敗したため、LNL を単独 configure して各指定ディレクトリ配下の `standalone` に構築した。親 CMake ファイルの変更はない。

| 構成 | LNL の GoogleTest | C# 相互運用 |
| --- | --- | --- |
| Debug | 37/37 | 両方向、各 8 シナリオ |
| ASan + UBSan | 37/37 | 両方向、各 8 シナリオ |
| TSan | CTest 1 スイート内の 37/37 | 両方向、各 8 シナリオ |

シナリオは reject、timeout、stop、reconnect、simultaneous、migration、limit、loss。loss は損失 8%・遅延 3〜35 ms の設定で約 22 秒間、5 方式を同時に往復させる。ReliableOrdered はチャネル別の順序と全データを 220 件照合。ReliableUnordered は 50,000 バイトを含む 40 件を全件・重複なしで照合。ReliableSequenced は欠落を許して単調増加と最終値 39 を照合。ログの `received=220`、`unordered=40 latest=39` がこの判定に対応する。実際に損失・逆転したパケット件数は未計測。

各構成の `standalone/final-ctest.log` と `standalone/final-interop.log` にコンテナ出力を保存した。TSan は WSL2 のランダムなメモリ配置で shadow 領域が衝突し、プログラムの起動前に失敗することがあった。`tsan_start.sh` はランタイムの明示的な配置エラー、または動的ローダーのトレースで preinit 中と確認できた無出力の SIGSEGV だけを再試行する。プログラム初期化後の失敗と sanitizer の診断はその終了コードで失敗扱いにする。ホストのメモリ配置設定・Docker 権限は変更していない。

## 残る差と検証範囲

- C# の Reader リサイクルを C++ では共有所有権で表す。オブジェクトプールの内部再利用は移植対象外。同じイベント形状を繰り返し届け、各予約が 1 回ずつ返ることを確認した。
- 受信要求のメモリ予算、切断理由の列挙名、制限超過時に C++ が送る終了通知は C# と差がある。フォークの強制切断はローカルで通知し、ネットワークへ終了パケットを送らない場合がある。C# の参照箇所は LiteNetPeer.cs の FailClosedChannelThree と LiteNetManager.cs の DisconnectPeerForce。
- レビューに併記された netpacket 2 件は別担当の編集範囲。9,999 ピアの実負荷、実 Gateway / ZoneServer E2E、修正後の独立再レビューはこの試験に含まれない。
