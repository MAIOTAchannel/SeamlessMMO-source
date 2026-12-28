# seamless_lnl

公開 API に次の取得関数を追加した。

```cpp
std::optional<int> NetManager::mtu(NetPeer peer) const;
std::optional<ConnectionState> NetManager::connection_state(NetPeer peer) const;
bool NetManager::is_connected(NetPeer peer) const;
```

`ConnectionState` の outgoing / connected / shutdown_requested / disconnected / endpoint_change は C# と同じ 2 / 4 / 8 / 16 / 32。状態はピアのレコードから atomic に読み、切断通知の poll 前にも相手からの切断を反映する。未受理要求・未知 ID の状態は nullopt、is_connected は false。NetPeer のコピーが生きている間は、同じ manager から切断済み世代の最終状態と MTU を読める。別の manager のハンドルと無効ハンドルは nullopt。ZoneServer の IsCurrentOutboxPeer / CanQueueInitialAdmissionCleanupControl や GatewayServer.cs 5491 行付近で Connected を要求する箇所には `is_connected(peer)` を使う。

`mtu` は現在の実効 MTU をロック下で取得し、peer がなければ `std::nullopt` を返す。Gateway の ZoneEvent（GatewayServer.cs の TryActivateZoneEventCapability、6246 行付近）と ZoneServer の GatewayConnector は、チャネル 3 の有効化直前に固定 MTU と照合する。探索無効・override 0・PacketLayer なしの場合は C# と同じ 1,024 バイト。

Linux 用の C++20 UDP ライブラリ。CMake ターゲットは `seamless_lnl`、名前空間は `seamless::lnl`。ワイヤ形式の基準はリポジトリ内の LiteNetLib 2.1.4 bounded フォーク。

## Gateway / ZoneServer からの利用

| 公開ヘッダ | API と C# 側の対応 |
| --- | --- |
| `include/seamless/lnl/net_manager.hpp` | `Settings` でチャネル数、接続・更新・タイムアウト間隔、MTU、統計、アドレス変更、断片上限を指定。`NetManager::start`、`stop`、`connect`、`local_port`、`remote_endpoint` がソケットとピアを管理する。 |
| 同上 | `poll_events(listener)` が C# の INetEventListener に相当。呼び出したスレッド上で、接続要求、接続成立、受信、切断、アドレス変更を通知。接続要求には `accept_if_key`、`accept`、理由データ付きの `reject` を使う。 |
| 同上 | `NetPeer` は世代を保持するコピー可能なハンドル。`send`、`disconnect`、`rtt` に渡す。`trigger_update` はロジックスレッドを起床させる。`statistics` は累計スナップショットを返す。 |
| `include/seamless/lnl/channel_three_policy.hpp` | `IChannelThreeFragmentPolicy` と予約トークン。受信可否、並べ替え窓、断片保持、再構築、期限、解放を判定。 |
| `include/seamless/lnl/wire.hpp` | `Bytes` と `View`、ヘッダ検査、接続要求の解析、ConnectAccept の符号化、マージ分解、シーケンス差、ACK 窓。ビューの寿命は元バッファに従う。 |

アプリケーションが認証したピアについて `activate_channel_three` を呼ぶ。失効時には `purge_channel_three` を呼ぶ。ポリシーは受信・更新スレッドなどからマネージャーのロック下で呼ばれるため、コールバックから同じマネージャーに再入しないこと。接続イベントは受理済みピアの登録後、ConnectAccept を送る前にキューに入る。アプリケーションのイベント処理には定期的な `poll_events` が必要。

Unreliable のワイヤ形式にはチャネル番号がなく、受信イベントのチャネルは 0。Sequenced と ReliableOrdered の順序はチャネル単位。送信 API の失敗は戻り値で確認する。接続要求データや切断理由はバイト列として扱い、上位の NetDataReader/Writer は利用側が用意する。

## 並行性とロック順序

- `send` と送信キューの件数取得は、ハンドルの世代にひも付いた atomic な `weak_ptr` を `shared_ptr` に昇格してピアを保持する。削除・停止はこの参照を無効にする。接続状態と MTU は atomic に参照する。並行した切断より先に受理された送信も、切断時点で送信キューに残っていれば配送されないことがある。
- 送信はパケットプールで本文を作り、チャネル別または Unreliable の送信キューへ積む。チャネル生成とスケジュール登録は短いピア単位のロックで保護する。断片列は同じキューロック内でまとめて公開し、Sequenced 系の送信処理はキューを交換してからソケットへ書く。
- 受信・更新のプロトコル状態、ルーティング、接続処理、チャネル 3 のポリシーフックは従来どおりマネージャーのロックで直列化する。イベントキュー、統計、更新スレッドの起床条件はそれぞれ専用のロックを使う。マネージャー側からこれらのロックやチャネル・プールのロックを取得する。イベント・起床条件のロックを持った状態からマネージャーのロックは取得しない。
- `poll_events` は配送スレッドを直列化し、イベントキューを交換して FIFO で取り出す。イベント用ロックはキューと未配送件数・バイト数の更新時だけ保持する。コールバック中も配送の直列化は維持する。要求の確認、アドレス変更、完成予約の回収にはマネージャーのロックを使う。チャネル 3 の purge と停止は交換済みキューも対象にする。

## 接続数と受付制御

`Settings::max_peers` の既定値は Gateway に合わせた 9,999。発信中・接続済み・ローカル切断の終了確認待ちを数える。上限でも受信要求イベントを配る。利用側は満員時に `reject(peer, reason)` を呼べる。`accept` が false を返した場合、受付処理は未完了なので、利用側で再試行または理由付きで拒否する。`accept_if_key` は鍵の不一致、接続枠不足、Connect イベントの登録失敗で要求へ拒否を送るので、戻り値を使わない Gateway のハンドラでも要求が保留され続けることはない。

`max_pending_requests` は未決要求の独立上限で既定 128。未決要求にはワイヤ ID を払い出さず、同じ宛先の新しい要求は既存のハンドルを更新する。`max_retained_peers` は未決要求・生きている peer・切断後に利用側が保持する世代を合わせた絶対上限で既定 32,768。これは 9,999 接続と二世代分の切断記録、未決要求を収容するサイズで、上限に達すると新しいハンドルの割り当てが失敗する。受理時に要求本文の保存領域を解放する。`Event::data` は配信時のスナップショットで、`accept_if_key` は受理時に最新データをロック内で検証する。

未配送の受信イベントは全 peer 合計で Settings::max_receive_events 件（既定 8,192）まで受け付ける。この件数に達している間は、新しいデータパケット（Channeled、ReliableMerged、Unreliable）をチャネルへ渡す前に捨てる。ACK を返さないので、信頼チャネルの送信側が再送し、poll_events が進めば受け取れる。peer は切断しない。捨てた数は Statistics::backpressure_drops に積む。ACK、Ping、Pong はこの枠に関係なく処理する。C# 版の受信キューには上限がなく、この受付制御は C++ 版だけのもの。合計バイト数は 16 MiB と max_fragment_bytes の大きい方まで。受付済みの 1 パケットが並べ替え待ちの 1 ウィンドウ分をまとめて解放することがあるので、件数による切断（チャネル 3 は invalid_protocol、他の信頼チャネルは resource_limit）は max_receive_events + 32,768 件を超えたときだけ起きる。接続・切断通知はこの枠の外に置く。一般チャネルの既定は 65,535 断片、93,190,770 バイト（C# の最大受信データグラム 1,432 バイトから断片ヘッダ 10 バイトを引いた値の 65,535 倍）。max_fragments と max_fragment_bytes で運用上限を絞れる。max_merge_depth は 0 でデータグラム長による自然な上限、正数で外側を含む最大階層数を指定する。所有イベントのバイト枠は別に設定する。

## 受信バッファと配送方式

`poll_events` ではハンドラ終了時まで完成バッファを保持する。非同期処理へ所有権を渡す場合は `poll_events_owned` の `shared_ptr<const Event>` を保持し、処理後に解放する。正常配送では最後の参照を返すまでチャネル 3 の完成予約も残る。purge と stop は待機中のイベントを回収する。引き渡し済みのバッファは利用側が最後の参照を返す。所有 API は配送前に全イベントの本文の vector 容量と件数を共通枠（既定 16 MiB、8,192 件）へ予約する。最後の参照が消えるまで、非断片・結合内の単体・完成断片とも課金する。チャネル 3 のコールバック例外では完成予約を強制回収し、保持済み本文はこの共通枠に残る。借用 API ではコールバックの終了時または例外時に回収する。所有枠が満杯で受信を渡せないときは、チャネル 3 で invalid_protocol、他チャネルで resource_limit の切断となる。受信ハンドラ例外と完成予約の解放失敗時は `invalid_protocol` で当該 peer を切断し、その切断ハンドラの例外も隔離する。

`Event::method` は ReliableOrdered、ReliableUnordered、Sequenced、ReliableSequenced、Unreliable を区別する。Gateway の中継では `send(peer, event.data, event.channel, event.method)` に渡す。チャネル 3 はフォーク専用の ReliableOrdered 経路。ReliableUnordered は断片化でき、早着したメッセージをその時点で配る。ReliableSequenced は最新版だけを ACK まで再送し、断片化できない。

`packets_count_in_reliable_queue(peer, channel, ordered=true)` は更新待ちのパケット数。false は ReliableUnordered を選ぶ。送信済みの ACK 待ちは含まない。更新間隔は `set_update_time(milliseconds)` で変更できる。`Statistics::packet_loss` は ACK の未受領ビットと Sequenced 系の欠番、`resent` は再送回数。`Event::previous_endpoint` はアドレス変更前のアドレスとポートを返す。新しい宛先は通知時に `remote_endpoint(peer)` から読める。

## 検証

共通 CMake ツリーから取り込めるほか、他モジュールの編集中は LNL 単独でビルドできる。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp/lnl -B /build/lnl/standalone -G Ninja -DCMAKE_BUILD_TYPE=Debug
./server-cpp/tools/dev.ps1 cmake --build /build/lnl/standalone -j2
./server-cpp/tools/dev.ps1 ctest --test-dir /build/lnl/standalone --output-on-failure
./server-cpp/tools/dev.ps1 bash server-cpp/lnl/interop/run.sh /build/lnl/standalone
```

ASan + UBSan は `/build/lnl-asan/standalone` と `-DSEAMLESS_SANITIZE=ON`、TSan は `/build/lnl-tsan/standalone` と `-DSEAMLESS_LNL_TSAN=ON` を用いる。C# 出力先は各構成とも `/build/lnl-interop/`。現在の API、契約試験、停止を含む 9,999 接続の比較結果は [第3回レビュー対応報告](review_net3.md) を参照。

NatPunch、UnconnectedMessages、CRC/XOR PacketLayer、ネイティブソケット最適化、NTP は対象外。

## C# と意図的に違う点

アドレス移動通知を poll する前に、アプリが旧宛先へ再発信して peer が新世代に差し替わった場合、C++ は古い世代の移動通知を破棄し、旧宛先から新世代への経路を維持する。C# は保留中の通知を配送し、旧宛先の値で経路を削除して、移動先に旧世代を再登録する。根拠はフォークの NetManager.cs 283–297 行、LiteNetManager.HashSet.cs 99・189 行。正当に張り直した接続を維持するために承認された例外である。

差分試験 LnlApprovedStaleMigration は poll 前後の両宛先の経路所有者を照合する。C++ では新世代が ConnectAccept を受理し、旧宛先で受信・送信できる。C# では同じ操作列で新世代は Outgoing のままであり、旧宛先からのデータへ PeerNotFound を返した。

GatewayExecutableRun.cs 434–439 行のクライアント用ハンドラは、移動通知ごとに PeerAddressChanges を加算し、SessionsByClient からセッション ID を引いて旧・新アドレスをログに出す。このハンドラにはセッション表の更新がない。C++ の例外条件では古い世代についての加算・ログは発生せず、再接続した新世代の接続・受信イベントは通常どおり届く。この記録への影響は Gateway のソース照合で確認した。

発信して確立した peer に同じ接続時刻の接続要求が届いたときは、**内部の処理だけが異なる**。C# では発信コンストラクタが応答を保存しないため、再送時に NullReferenceException が生じる。通常の受信スレッドでは外側の捕捉節がエラーを記録して次の受信へ進む。C++ は保存済み応答が空なら何も送らず Connected を維持する。両者とも応答はなく、その後の通常パケットを受信できる。着信を受理した側は保存済みの ConnectAccept を再送する。根拠は LiteNetPeer.cs 414–429、432–445、1243 行と、LiteNetManager.Socket.cs 246–257、268–277、319–324、378–389 行。通常のスレッドモードが対象である。

Gateway はゾーンへ能動接続し（GatewayServer.cs 4923、4960、5452 行）、ゾーン用リスナーの着信要求を拒否する（GatewayExecutableRun.cs 445 行）。Unity Zone は待ち受けて接続キーを検証する（Server.cs 60、137–143 行）。この通常の組合せで Zone が同時刻の要求を Gateway に送り返す経路は確認されていない。既存 peer の再要求判定は接続要求イベントの前に行われるため、Gateway の拒否ハンドラだけでこの条件を防ぐわけではない（LiteNetManager.cs 692–725、901–915 行）。

### 接続 ID とチャネル 3 の登録キー
NetPeer::id() は C# の NetPeer.Id と同じ FIFO 再利用の整数で、未決の要求では UINT32_MAX。世代を識別するマップのキーには NetPeer 自体を使う。NetPeer::policy_key() const noexcept は、同じ世代の全コピーに対して同じ uint32_t を返す。未決要求と無効ハンドルは 0。Gateway と ZoneServer の登録・publish・失効は policy_key() を台帳に渡し、ポリシーフックは受け取った整数をそのまま台帳に渡す。C# の BoundedEventChannelPolicy.cs:50–54,79–82 は NetPeer の参照でこれらを区別している。整数だけを保持する台帳からは登録の寿命を取得できないため、C++ は過去に払い出したキーも再利用しない。プロセス全体で 4,294,967,295 個を払い出すと、新規 peer への ID 割当は再起動まで失敗し、既存の登録は保持される。

### 移動先を別の発信 peer が取得した場合
移動通知を poll する前にアプリが移動先へ能動 connect し、別 peer がその宛先を取得し、移動元が同じ世代のままの場合に適用する。C# は移動元の経路を削除し、移動先への登録が失敗しても移動した peer を Connected にして移動を通知する。結果、その peer に届く受信経路はなくなる。C++ は移動先の所有者を維持し、移動した peer を切断する。Gateway と ZoneServer は PeerNotFound の切断通知を受け取り、アドレス変更通知は受け取らない。NetManager.cs:283–297、LiteNetPeer.cs:294–311、LiteNetManager.HashSet.cs:272–277。試験 check_occupied_destination.pl は両実装の経路所有者、状態、通知列を個別に照合する。

NetManager owns its transport threads and sockets. Pass it by reference. For the identity accepted by a request, use accept_peer(NetPeer) or accept_peer_if_key(const Event&, const std::string&), both returning std::optional<NetPeer>. An endpoint may already have acquired a peer by the time the request is decided. In that case acceptance returns that owner.

一般チャネルの未完成断片は、受け取った part だけを保持する。各 manager の Settings::max_incomplete_fragment_bytes は、メッセージ表・part 表・保持本文がアロケータへ要求するバイトを全 peer の合計で制限する。既定の 0 は無制限。設定する場合は minimum_incomplete_fragment_budget() 以上とする。既定の断片設定では 101,579,506 バイトで、正規の最大長 1 件を空の台帳から受け付けられる。枠不足は確保前に検出し、該当する未完成組立を破棄し、接続中の peer を resource_limit で切断する。既に切断処理中の peer の通知は重複しない。受信ソケット・パケットプール・完成本文・所有イベント・チャネル 3 の専用台帳はそれぞれ別に扱う。接続や切断の通知は受信イベントの 8,192 件枠を消費しない。
