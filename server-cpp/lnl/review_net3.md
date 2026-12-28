# LiteNetLib 第3回レビュー対応

## Gateway / ZoneServer 向け公開 API

```cpp
std::optional<int> NetManager::mtu(NetPeer peer) const;
std::optional<ConnectionState> NetManager::connection_state(NetPeer peer) const;
bool NetManager::is_connected(NetPeer peer) const;
```

既存シグネチャの変更はない。実効 MTU と接続状態は manager のロック下で読み出す。ZoneServer の GatewayConnector、Gateway の TryActivateZoneEventCapability（GatewayServer.cs 6246）は有効化前に MTU を照合する。探索無効、override 0 の両実装では 1,024 バイト。`is_connected` は ZoneServer の IsCurrentOutboxPeer / CanQueueInitialAdmissionCleanupControl、GatewayServer.cs 5491 などの Connected 判定に使える。

公開列挙の outgoing / connected / shutdown_requested / disconnected / endpoint_change は LiteNetPeer.cs 18–26 の各値。受理待ちの要求に C# の NetPeer はなく、状態は nullopt。リモート切断の受信時に disconnected が見え、同じ peer の切断イベントを poll するまで待つ必要はない。ローカル切断の開始時は shutdown_requested、移動開始時は endpoint_change。切断済みの数値ハンドルに状態と最終 MTU だけを残し、DisconnectTimeout 経過後の更新・stop・上限 max_peers 件での古い記録の追い出しで忘れる。未知 ID の getter は nullopt、is_connected は false。C# で呼び手が保持する NetPeer 参照と C++ の数値ハンドルの寿命の違いである。

## 指摘別の対応

|対象|実装・根拠・回帰検査|
|---|---|
|完成本文を保持して throw|NetManager.cs 301–329 と NetPacketReader.cs 30–49 は recycle 時に reader の本文を切り離す。C++ の公開イベントは別スレッドでも読める不変 vector。失敗時には容量を manager 全体の失敗配送用予約へ計上してから policy 予約を返す。空き不足なら最後の所有者まで元の policy 予約を保つ。共通枠は max_fragment_bytes、既定 1 MiB。所有参照を保持しただけで無計上の完成本文を増やす経路を閉じた。FailedOwnedPayloadAlwaysHasAByteReservation は 8 バイト枠に 4 バイトの失敗配送を 3 件保持し、移管 2 件・元予約 1 件・全解放を検査する。|
|移動中の切断と期限掃除|shutdown で移動予定を破棄。移動によるタイムアウト免除は connected に限り、期限掃除は状態分岐より前。LiteNetPeer.cs 769–784, 1435–1463。DisconnectDuringMigrationReclaimsSlotWithoutShutdownOk と MigrationDoesNotSuspendAssemblyExpiry でそれぞれ確認。|
|上限近傍での Gateway 受付|Gateway transport.cpp の呼び手は accept_if_key の戻り値を使わない。鍵が正しくても接続枠・Connect イベント登録が足りない場合は、lnl 内で拒否応答とその終了処理を開始する。理由付き拒否や再試行を選ぶ呼び手向けに accept の意味は維持。GatewayKeyDecisionRejectsWhenClosingConsumesLastSlot は closing で満員のときの応答と保留枠回収を確認。|
|wrap の期限切れ|旧 ASan ログは折り返し前の値で停止。C# サーバーの最新は 30,783、C++ クライアントは 30,719、両側の unordered は 30,784。旧試験は途中の各 64 件の末尾エコーを全て次バッチの必須条件にしていた。ReliableSequenced は途中値を省略し得る（SequencedChannel.cs）。現在は ReliableUnordered の受信をバッチの進行条件にし、ReliableSequenced は単調性・最終値・32,768 件超を別に検査する。両方向とも意図的に途中値 30,783 のエコーを省略するので、旧条件のままなら必ず停止する。C# は通常の受信・更新スレッドを使用する。元ログにはパケット追跡がなく、当時そのエコーが戻らなかった個別の理由は断定できない。|
|UDP 廃棄・停止条件|LiteNetManager.Socket.cs 405–406 の設定と同じ各 1 MiB。C# scale サーバーの Stop(false) を通常 Stop() に合わせた。両実装で停止前と停止後のカウンタ取得を分けた。C++ は recvmmsg で一度に最大 32 データグラムを取り出し、endpoint の hash から安定した peer 表 iterator を得る。多数 peer の更新中はおおむね 64 件ごとに manager ロックを譲り、既に待っている受信スレッドに実行機会を渡す。再開は peer ID で探索する。UpdateYieldsToReceiverWithoutKeepingErasedIterator で再開位置の peer が消える場合を検査。|
|索引・ソケット・policy のコスト|MigrationCommitsIndexOnlyIfDestinationStillFree で移動成功と衝突を検査し、ReceiveAndSendBuffersMatchLocalKernelReference で同じ設定をした参照ソケットと比較した。期限掃除は当該 peer の生存中の組立だけを manager ロック下で調べる。利用側 policy が時間を使う間は他の peer も待つ。9,999 接続の試験にはゲーム本文の断片化負荷を含まない。|
|既に解消した契約・範囲外|前回の4契約試験と追加済みの期限・同時発信・一般断片・移動・Merged・closing の回帰試験を全構成に含めた。netpacket の長さ付き byte 配列は README にある意図的な上限。未知 hash の reader 位置は独立レビューが解消と判定。今回の変更範囲は lnl。|

受信バッファの所有・受付失敗時の呼び分けは [利用者向け README](README.md)、TSan 固定配置の再現方法は [相互運用試験手順](interop/README.md) にある。

## ビルドと試験の実測

|構成|単体|相互運用（11 シナリオ × 2 方向）|各プロセスの結果|
|---|---:|---:|---|
|Debug|56/56|22/22|合格|
|ASan + UBSan|56/56|22/22|合格、診断なし|
|TSan|56/56（CTest ラッパー 1/1）|22/22|合格、診断なし。単体 1 プロセスと相互運用 22 プロセスの main 前再起動は計 0 回|

最終コードの各スクリプトは初回の終了コード 0、C++ コンパイル警告 0。各構成の `/build/{lnl,lnl-asan,lnl-tsan}/standalone/net3-accept-{build,test,interop}.log` および TSan の `Testing/Temporary/LastTest.log` に出力を保存した。各構成で両方向とも server 端は unordered=40000 / latest_received=40000、client 端は unordered=40000 / latest_received=39999、全端の latest=39999。各構成で固定 MTU は 4 端とも 1024、両 server 端が次の poll 前に Disconnected を記録した。実 Gateway・Unity を交えた E2E は今回の lnl 試験に含まない。開発途中の初期 TSan 走行では、実行中に同じシェルスクリプトを編集したため、シナリオ終了後に bash が構文エラーを返した。そのプロセスの終了を確認し、最終検証には固定したファイルを使った。

## 多数接続と受信バッファ

実クライアントはフォークの C# NetManager（manual mode）。両サーバーは Release、通常 stop、タイムアウト 5 秒、IPv4 loopback。9,999 クライアントの段階追加、全件確立後 180 秒の維持、サーバー停止、クライアント停止の順。接続・保持の検査はサーバーとクライアントの両方で行い、目標未達は非ゼロ終了とした。UDP RcvbufErrors は全工程の前後差を取り、停止前の `/proc/net/udp` のソケット別 drops と照合した。

### 最終版の同条件比較

各 CPU 制限では同じ CPU 集合・イメージ・クライアントで順番に走らせた。両側での保持中最小・終了時の接続数は全行 9,999、切断は全行 0。次の値は名前空間カウンタの差分で、別走行の累積値を含まない。

|CPU / RAM・CPU 集合|サーバー|client 保持時間|全件確立までの廃棄|確立から停止直前まで|停止開始からクライアント終了まで|全工程|生ログ（/build/lnl/ 以下）|
|---|---|---:|---:|---:|---:|---:|---|
|2 CPU / 2 GiB・0–3|C++|180.115 秒|0|7,009|0|7,009|scale-cpp-9999-ttaakN|
|同上|C#|180.253 秒|12,660|29,089|0|41,749|scale-cs-9999-8NkBhh|
|6 CPU / 4 GiB・8–15|C++|180.076 秒|0|9,027|0|9,027|scale-cpp-9999-WZ7uNn|
|同上|C#|180.187 秒|2,017|38,839|0|40,856|scale-cs-9999-WhRMBp|

両条件とも `compare.sh` 終了 0。停止前のソケット別集計で、全件がサーバーの UDP ポート 29660 に帰属した。この測定では両サーバーが同数の接続を維持し、C++ の全工程廃棄数は C# 以下、停止区間は両者 0 件だった。ホストの他作業を含むスケジューリングの影響があり、一般的な廃棄率の推定ではない。

**調査経過**。バッチ受信前の 2 CPU / 2 GiB・論理 CPU 0–1 固定では C++ は保持中に 563 件切断、廃棄 505,848 件は全て停止前のサーバーソケットだった（`scale-cpp-9999-kpSEKV`）。同じ並行測定の 6 CPU では C++ 208 件、C# 341 件、両方とも停止前のサーバーソケットだった。レビュー条件の CPU 割り当てにして受信だけをバッチ化した試行でも、2 CPU の C++ 25,719 / C# 935、6 CPU の C++ 19,316 / C# 8,107。全て停止前に生じた。単純なバッチ化だけでは、全 peer 更新中の受信待ちを解消できなかった。受信スレッドへのロック引き渡しを加えた中間ビルドは、2 CPU 4,876、6 CPU 11,829 だった。これらは試験時のホスト負荷が揃っていないため、各変更の単独の改善率には使えない。

独立レビューが過去に記録した 1,214 / 2,392 件には停止直前のカウンタがなく、その走行での時点・ソケットは遡及できない。今回フェーズを分けた走行では、廃棄はサーバーの受信キューで起き、停止が始まる前にカウンタが増えていた。名前空間全体の NoPorts は RcvbufErrors と別のカウンタである。対になった生ログの判定は `interop/scale/compare.sh <cpp-directory> <cs-directory>` で再実行できる。C++ の全工程または停止中の廃棄数が C# を上回れば終了 1。中間ビルドの 25,719 対 935 件では実際に終了 1 を確認した。

再実行は [Release の準備手順](review_net2.md) の後、リポジトリ直下で次の 2 コマンドを実行する。各コマンド内では C++ と C# が同じ CPU 集合を順に使う。

```powershell
docker run --rm --network none --cpuset-cpus 0-3 --cpus 2 --memory 2g -v "${PWD}:/src:ro" -v seamless-cpp-build:/build -w /src seamless-cpp-dev:latest bash server-cpp/lnl/interop/scale/run.sh 9999
docker run --rm --network none --cpuset-cpus 8-15 --cpus 6 --memory 4g -v "${PWD}:/src:ro" -v seamless-cpp-build:/build -w /src seamless-cpp-dev:latest bash server-cpp/lnl/interop/scale/run.sh 9999
```
