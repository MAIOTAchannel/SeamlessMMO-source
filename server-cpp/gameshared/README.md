# gameshared

`seamless_gameshared` は Gateway、Progress、ZoneServer の共通コーデック、契約、カタログ、チャネル3の受信ポリシーを収める。収録済みベクタを使う C++ テストに .NET SDK は不要。正本からのベクタ再生成と検証コマンドは [報告書](report.md) を参照。

## .NET の文字列処理

`seamless/gameshared/dotnet_text.hpp` から Ordinal / OrdinalIgnoreCase の比較、大小文字を無視した等値比較とハッシュ、空白判定、Trim、UTF-16 の符号単位数を利用できる。ゾーン名を照合する場合は `equals_ordinal_ignore_case`、順序が必要な場合は `compare_ordinal_ignore_case` を使う。比較の戻り値は負・ゼロ・正をそれぞれ `-1`、`0`、`1` で返す。通常の Ordinal は UTF-16 の符号単位順。参照環境の .NET の OrdinalIgnoreCase は、正しいサロゲート対を単独の UTF-16 符号単位より後に順序付ける。

入力は UTF-8 の `std::string_view`。メモリ内の .NET 文字列を表す場合は、孤立サロゲートの3バイト表現も受け付ける。それ以外の不正な UTF-8 は `std::invalid_argument` で拒否する。ネットワークと JSON の入力には、各デコーダーの UTF-8 規則が適用される。空の文字列と .NET の null は `is_null_or_whitespace` に空のビューで渡せる。Trim は入力を借用するビューを返す。ハッシュはプロセス内で同じ OrdinalIgnoreCase 等値類を同じ値に写す。

## チャネル3の接続

`bounded_event_channel_policy.hpp` の `seamless::gameshared::BoundedEventChannelPolicy` が、ピアの準備と公開、受信可否、アセンブリとリオーダーウィンドウの予約、期限と集計を管理する。対象パケットのハッシュ、容量、期限、必要に応じて単調増加の nanosecond 時計をコンストラクタに渡す。ハッシュには生成済み NetPacket の型に対応する値を渡す。Gateway の受信側では `ZoneProgressEventRequest2Packet`、ZoneServer の受信側では対応する Terminal2 のハッシュを各サービスが選ぶ。

gameshared は lnl への依存を持たない。サービスは `IChannelThreeFragmentPolicy` の薄い adapter で型と戻り値を変換する。adapter は LNL の `Reservation` で共有ポリシーのトークンを保持し、成功時はトークンを渡す。拒否は `Rejection::none` 以外、予約不可は空トークンで表す。C# が返す真偽値・null に加えて、C++ は拒否の理由を返す。経路で配送を判定できる場合は `Delivery::reliable_ordered` を指定する。現在の LNL チャネル3コールバックは ReliableOrdered の経路から呼ばれ、その場合は既定値を使える。

| Gateway の `EventPolicy` | 共有ポリシー |
|---|---|
| `prepare` | `prepare` |
| `publish` | `publish_prepared_current` |
| `invalidate` | `invalidate` |
| `usage` | `statistics`。ウィンドウ件数は reorder bytes を1件の予約量で割る |
| `can_receive` | `can_receive` |
| `try_reserve_reorder_window` | 同名のメソッド。成功時に `Window` を保持 |
| `try_begin` | 同名のメソッド。LNL の先頭 fragment のバイト範囲を渡し、成功時に `Assembly` を保持 |
| `try_retain` / `try_allocate_completed` / `is_expired` | 同名のメソッド。保持した `Assembly` を渡す |
| `release` / `release_reorder_window` | 同名のメソッド。LNL の解放理由を変換し、呼び出し後にトークンの所有を破棄する |

認証と現在の登録をサービスが確認した後、`prepare` → LNL の `activate_channel_three`（reorder window を予約）→ `publish_prepared_current` の順で進める。失敗、切断、交代時は `invalidate` を先に呼び、LNL の `purge_channel_three` で保持データとトークンを解放する。invalidate 後は retain と complete が拒否され、予約量は purge の release 処理で減る。期限到達は `is_expired` で判定し、保持データを purge した際の `release(expired)` で期限切れを計上する。

全メソッドはポリシー内の一つのロックで同期する。注入時計はロック中に呼ぶため再入してはいけない。adapter は LNL の管理ロック中に呼ばれ、そこから管理 API を再度呼ばない。登録とピア交代はサービスのメインループが管理する。同じ数値 ID の再利用前に旧ピアを purge するか、adapter が接続世代ごとに異なるキーを割り当てる。トークンを発行したポリシーは解放まで存続させ、すべてのトークンを明示的に解放する。

## カタログ結果

`CatalogResult` は `error`、`exception_type`、`message` を返す。Gateway は `catalog_startup_action(..., false)` が `disable_feature` の場合に空の定義で当該機能を止める。`reject_startup` は C# で例外が起動まで伝播する場合に相当する。Progress の `catalog_startup_action(..., true)` は失敗したカタログを起動拒否にする。Progress の quest と skill が失敗した際のサービス固有の例外メッセージ接頭辞は呼び出し側で付ける。
